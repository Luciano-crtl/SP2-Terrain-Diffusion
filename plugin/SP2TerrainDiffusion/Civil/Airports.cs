using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Assets.Scripts.Environment;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // The airports themselves, on the ground levelled for them (Airfields): pavement of our own mesh, buildings of the game, lights at night.
    // Pavement appears once the ground on screen is the levelled one, buildings follow one a frame, lights show from farther. The game's prefabs are
    // loaded in the background when the first airfield comes near.
    internal static class Airports
    {
        private const float Look = 0.5f, Leave = 1.15f;   // s between looks; how much farther something goes than it came
        private const string Bases = "Flight/Locations/SPN/";
        private const string DalandBase = Bases + "Daland/DalandBase", KunimitsuBase = Bases + "Driftwood/KunimitsuBase", HangarA = Bases + "Daland/HangarA";

        private sealed class Port
        {
            public Airfields.Field Field;
            public AirportPlan Plan;
            public GameObject Root, Pavement, Seen, Lights, Fence;   // Seen: the pavement as drawn, lifted with the distance
            public int Next;                                  // the building to put up next
            public GameObject Beacon;
            public readonly List<UnityEngine.Object> Made = new List<UnityEngine.Object>();
            public float Distance;
            public double Ms;
        }

        private static readonly Dictionary<string, Port> ports = new Dictionary<string, Port>();
        private static readonly Dictionary<string, GameObject> prefabs = new Dictionary<string, GameObject>();
        private static readonly HashSet<string> missing = new HashSet<string>();
        private static readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();   // the materials
        private static readonly HashSet<string> complained = new HashSet<string>();
        private static List<string> paths;
        private static ResourceRequest request;
        private static Material[] materials;       // by PavementMesh part; null until the bases are loaded
        private static Material plain, lamp;
        public static Material Lamp => lamp;      // the game's, for glows; null while the surfaces load or when it was not found
        private static BuildingStyle terminal;
        private static GameObject staging;
        private static bool stopped, more;         // more: an airfield came near whose pieces may not be loaded
        private static float nextLook;
        private static int seen = -1;

        public static string Status
        {
            get
            {
                if (stopped) return "stopped by an error (see the log)";
                if (!TdConfig.AirportsEnabled.Value) return "off";
                int n = ports.Values.Count(p => p.Pavement != null);
                return Airfields.All.Length + " known, " + n + " in view" + (ports.Values.Any(p => p.Pavement != null && p.Next < p.Plan.Items.Count) ? ", building" : "");
            }
        }

        public static bool Standing => ports.Count > 0;

        public static bool IsBuilt(Airfields.Field f) => ports.TryGetValue(f.Id, out Port p) && p.Pavement != null && p.Next >= p.Plan.Items.Count;

        public static GameObject RootOf(Airfields.Field f) => ports.TryGetValue(f.Id, out Port p) ? p.Root : null;

        // ---- every frame ------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera)
        {
            if (stopped) return;
            try
            {
                if (!TdConfig.AirportsEnabled.Value)
                {
                    foreach (string id in ports.Keys.ToList()) Remove(id);   // the materials stay: roads use them
                    return;
                }
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera);
                }
                if (ports.Count == 0) return;
                Load();
                BuildNext(ground);
                Lift(camera);
                Blink();
            }
            catch (Exception e)
            {
                Log.Error("[AIR] the airports stopped: " + e);
                Clear();
                stopped = true;
            }
        }

        // Which airfields are near, what of them shows.
        private static void Survey(Streamer ground, Vector2 camera)
        {
            float lights = TdConfig.AirportLightsKm.Value * 1000f, buildings = TdConfig.AirportBuildingsKm.Value * 1000f;
            float far = Mathf.Max(lights, buildings);
            if (seen != Airfields.Version)
            {
                seen = Airfields.Version;
                foreach (string id in ports.Where(p => Array.IndexOf(Airfields.All, p.Value.Field) < 0).Select(p => p.Key).ToList()) Remove(id);
                ground.Sharpen();
                TdFlight.OfferAirports();
            }
            foreach (Airfields.Field f in Airfields.All)
            {
                float d = f.Distance(camera.x, camera.y);
                if (ports.TryGetValue(f.Id, out Port p))
                {
                    p.Distance = d;
                    if (d > far * Leave) Remove(f.Id);
                }
                else if (d < far)
                {
                    p = Add(f);
                    p.Distance = d;
                }
            }
            bool dark = FlightSceneScript.Instance != null && FlightSceneScript.Instance.Environment != null && FlightSceneScript.Instance.Environment.IsDarkOutside;
            foreach (Port p in ports.Values)
            {
                bool level = OnLevelGround(ground, p.Field);
                if (level && p.Pavement == null && materials != null) Pave(p);
                if (p.Pavement != null && p.Pavement.activeSelf != level)      // coarse ground may be metres off: no buildings on it either
                    foreach (Transform child in p.Root.transform)
                        if (p.Lights == null || child.gameObject != p.Lights) child.gameObject.SetActive(level);
                if (p.Next > 0 && p.Distance > buildings * Leave) Demolish(p);
                if (p.Fence != null && p.Pavement.activeSelf && p.Fence.activeSelf != p.Distance < FencesTo) p.Fence.SetActive(p.Distance < FencesTo);
                bool shine = dark && p.Distance < lights && lamp != null && p.Plan.Lamps.Count > 0;
                if (shine && p.Lights == null) Light(p);
                if (p.Lights != null && !shine)      // made anew each time: particles don't outlive being switched off
                {
                    UnityEngine.Object.Destroy(p.Lights);
                    p.Lights = p.Beacon = null;
                }
            }
        }

        // The ground drawn at its ends, its middle and its apron is the levelled one, at 30 m or finer.
        private static bool OnLevelGround(Streamer ground, Airfields.Field f)
        {
            float[] apron = f.Level[1];
            foreach (Vector2 at in new[]
                     {
                         f.At(-0.5f * f.Length, 0f), f.At(0f, 0f), f.At(0.5f * f.Length, 0f), f.At(0.8f * apron[0], 0.5f * (apron[2] + apron[3])),
                         f.At(0.8f * apron[1], 0.5f * (apron[2] + apron[3])),
                     })
            {
                float h = ground.DrawnHeight(at.x, at.y);
                if (float.IsNaN(h) || Mathf.Abs(h - f.HeightAt(at.x, at.y)) > 0.5f) return false;
            }
            return true;
        }

        private static Port Add(Airfields.Field f)
        {
            Port p = new Port { Field = f, Plan = f.Plan };
            p.Root = new GameObject("SP2TD airport " + f.Name);
            p.Root.transform.SetParent(TdFlight.Root.transform, false);
            p.Root.transform.localPosition = new Vector3(f.X, f.Height, f.Z);
            p.Root.transform.localRotation = Quaternion.Euler(0f, f.Heading, 0f);
            ports[f.Id] = p;
            more = true;
            return p;
        }

        // The same in every session (string.GetHashCode is not promised to be).
        internal static int Seed(string id)
        {
            uint h = 2166136261;
            foreach (char c in id) h = (h ^ c) * 16777619;
            return (int)((h ^ h >> 13) & 0xffff);
        }

        private static void Remove(string id)
        {
            Port p = ports[id];
            ports.Remove(id);
            if (p.Root != null) UnityEngine.Object.Destroy(p.Root);
            foreach (UnityEngine.Object o in p.Made)
                if (o != null) UnityEngine.Object.Destroy(o);
        }

        private static void Demolish(Port p)
        {
            for (int k = p.Root.transform.childCount - 1; k >= 0; k--)
            {
                GameObject child = p.Root.transform.GetChild(k).gameObject;
                if (child != p.Pavement && child != p.Lights) UnityEngine.Object.Destroy(child);
            }
            p.Next = 0;
            p.Fence = null;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            foreach (string id in ports.Keys.ToList()) Remove(id);
            if (staging != null) UnityEngine.Object.Destroy(staging);
            staging = null;
            foreach (UnityEngine.Object o in made)
                if (o != null) UnityEngine.Object.Destroy(o);
            made.Clear();
            if (!PieceShow.IsOpen) GamePieces.Forget();   // the materials mended for both
            prefabs.Clear();
            missing.Clear();
            complained.Clear();
            paths = null;
            request = null;
            materials = null;
            plain = lamp = null;
            terminal = null;
            stopped = false;
            seen = -1;
            nextLook = 0f;
        }

        // ---- what comes from the game's files ---------------------------------------------------------------------------------------------

        private static void Load()
        {
            if (paths == null)
                paths = new[] { DalandBase, KunimitsuBase, HangarA }.Concat(ports.Values.SelectMany(p => p.Plan.Items).Select(PathOf)).Distinct().ToList();
            if (request != null)
            {
                if (!request.isDone) return;
                Keep(paths[0], request.asset as GameObject);
                request = null;
            }
            if (paths.Count > 0)
            {
                request = Resources.LoadAsync<GameObject>(paths[0]);
                return;
            }
            if (!more) return;
            more = false;
            foreach (Port p in ports.Values)
                foreach (AirportPlan.Item i in p.Plan.Items)
                {
                    string path = PathOf(i);
                    if (!prefabs.ContainsKey(path) && !paths.Contains(path)) paths.Add(path);
                }
        }

        // The materials by PavementMesh part, for the roads as well; null while they load (ask every frame).
        public static Material[] Surfaces()
        {
            if (materials == null) Load();
            return materials;
        }

        private static string PathOf(AirportPlan.Item i)
        {
            return i.Piece == AirportPlan.Terminal ? GamePieces.StylesPath : GamePieces.Named(i.Piece).Path;
        }

        private static void Keep(string path, GameObject prefab)
        {
            paths.Remove(path);
            prefabs[path] = prefab;
            if (prefab == null && missing.Add(path)) Log.Warn("[AIR] nothing to load at " + path);
            if (materials == null && prefabs.ContainsKey(DalandBase) && prefabs.ContainsKey(KunimitsuBase) && prefabs.ContainsKey(HangarA)) Mix();
        }

        // The materials: the game's own surfaces, the paint made from its asphalt, its runway lamps.
        private static void Mix()
        {
            GameObject daland = prefabs[DalandBase], kunimitsu = prefabs[KunimitsuBase];
            plain = GamePieces.MaterialOf(prefabs[HangarA], "CorrugatedWhite");
            if (!GamePieces.Draws(plain)) plain = null;
            Material dark = Good(GamePieces.MaterialOf(daland, "AsphaltTarmac"), plain), light = Good(GamePieces.MaterialOf(kunimitsu, "Asphalt"), dark);
            Material concrete = Good(GamePieces.MaterialOf(kunimitsu, "ConcreteBareLight"), Good(GamePieces.MaterialOf(daland, "ConcreteBare"), light));
            Material dirt = GamePieces.Earth(concrete, "Rocky_Dirt_6");
            if (dirt != null) made.Add(dirt);
            materials = new[] { dark, light, concrete, dirt ?? concrete, Paint(dark, "white", new Color(1.7f, 1.7f, 1.65f)), Paint(dark, "yellow", new Color(1.75f, 1.15f, 0.15f)) };
            ParticleSystemRenderer lamps = kunimitsu != null ? kunimitsu.GetComponentsInChildren<ParticleSystemRenderer>(true).FirstOrDefault(r => r.name.Contains("Runway Lights")) : null;
            lamp = lamps != null && GamePieces.Draws(lamps.sharedMaterial) ? lamps.sharedMaterial : null;
            Log.Info("[AIR] airport materials: " + string.Join(", ", materials.Select(m => m != null ? m.name : "NONE")) + "; lamps " +
                     (lamp != null ? lamp.name + " <" + lamp.shader.name + ">, " + N(lamps.minParticleSize * 1000f) + "/1000 of the screen at least" : "NONE"));
        }

        private static Material Good(Material m, Material otherwise) => GamePieces.Draws(m) ? m : otherwise;

        private static Material Paint(Material from, string name, Color colour)
        {
            if (from == null) return null;
            Material m = new Material(from) { name = "SP2TD " + name + " paint" };
            m.SetColor("_BaseColor", colour);
            made.Add(m);
            return m;
        }

        // ---- pavement ------------------------------------------------------------------------------------------------------------------------

        private static void Pave(Port p)
        {
            Stopwatch clock = Stopwatch.StartNew();
            Airfields.Field f = p.Field;
            PavementMesh m = PavementMesh.Build(p.Plan, f.Grade);
            p.Pavement = new GameObject("Pavement");
            p.Pavement.transform.SetParent(p.Root.transform, false);

            Mesh mesh = new Mesh { name = "SP2TD pavement", indexFormat = m.Vertices.Count / 3 > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(Points(m.Vertices));
            Vector2[] uv = new Vector2[m.Uvs.Count / 2];
            for (int k = 0; k < uv.Length; k++) uv[k] = new Vector2(m.Uvs[2 * k], m.Uvs[2 * k + 1]);
            mesh.SetUVs(0, uv);
            int[] used = Enumerable.Range(0, PavementMesh.Parts).Where(k => m.Triangles[k].Count > 0).ToArray();
            mesh.subMeshCount = used.Length;
            for (int k = 0; k < used.Length; k++) mesh.SetTriangles(m.Triangles[used[k]], k);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            p.Made.Add(mesh);
            p.Seen = new GameObject("Surface");
            p.Seen.transform.SetParent(p.Pavement.transform, false);
            p.Seen.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = p.Seen.AddComponent<MeshRenderer>();
            r.sharedMaterials = used.Select(k => materials[k]).ToArray();
            r.shadowCastingMode = ShadowCastingMode.Off;

            for (int k = 0; k < 2; k++)
            {
                if (m.ColliderTriangles[k].Count == 0) continue;
                // Only the vertices its triangles use.
                List<Vector3> points = new List<Vector3>();
                Dictionary<int, int> place = new Dictionary<int, int>();
                List<int> triangles = new List<int>();
                foreach (int i in m.ColliderTriangles[k])
                {
                    if (!place.TryGetValue(i, out int to))
                    {
                        place[i] = to = points.Count;
                        points.Add(new Vector3(m.ColliderVertices[3 * i], m.ColliderVertices[3 * i + 1], m.ColliderVertices[3 * i + 2]));
                    }
                    triangles.Add(to);
                }
                Mesh wheels = new Mesh { name = "SP2TD pavement collider" };
                wheels.SetVertices(points);
                wheels.SetTriangles(triangles, 0);
                p.Made.Add(wheels);
                GameObject go = new GameObject(k == 0 ? "Paved" : "Dirt");
                go.transform.SetParent(p.Pavement.transform, false);
                go.layer = GamePieces.RoadLayer;
                if (k == 1) go.tag = "dirt";   // the wheels' dust and grip
                go.AddComponent<MeshCollider>().sharedMesh = wheels;
            }
            p.Ms = clock.Elapsed.TotalMilliseconds;
            Log.Info("[AIR] " + f.Name + " (" + f.Kind + "): pavement of " + m.Triangles.Sum(t => t.Count) / 3 + " triangles, " + N(p.Ms) + " ms; " + p.Plan.Items.Count +
                     " building(s) and pieces to come, " + p.Plan.Lamps.Count + " lamps");
        }

        private static Vector3[] Points(List<float> v)
        {
            Vector3[] p = new Vector3[v.Count / 3];
            for (int k = 0; k < p.Length; k++) p[k] = new Vector3(v[3 * k], v[3 * k + 1], v[3 * k + 2]);
            return p;
        }

        // Far away Unity draws the ground with an error of up to a pixel or so, which would hide the pavement here and there: what is seen of it (not
        // what the wheels touch) rises by as much.
        private static void Lift(Vector2 camera)
        {
            if (Camera.main != null) Lift(Camera.main, camera);
        }

        // For what this camera sees; `at` = where it is.
        public static void Lift(Camera eye, Vector2 at)
        {
            float pixel = 2f * Mathf.Tan(eye.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1, Screen.height);
            foreach (Port p in ports.Values)
            {
                if (p.Seen == null) continue;
                float high = eye.transform.position.y - p.Root.transform.position.y, d = p.Field.Distance(at.x, at.y);
                float up = Mathf.Max(0f, Mathf.Sqrt(d * d + high * high) - 200f) * pixel * TdConfig.AirportPixelError.Value;
                if (Mathf.Abs(p.Seen.transform.localPosition.y - up) > 0.02f) p.Seen.transform.localPosition = new Vector3(0f, up, 0f);
            }
        }

        // ---- buildings -----------------------------------------------------------------------------------------------------------------------

        // One a frame, the nearest airport first.
        private static void BuildNext(Streamer ground)
        {
            Port p = null;
            foreach (Port q in ports.Values)
                if (q.Pavement != null && q.Pavement.activeSelf && q.Next < q.Plan.Items.Count && q.Distance < TdConfig.AirportBuildingsKm.Value * 1000f &&
                    (p == null || q.Distance < p.Distance)) p = q;
            if (p == null) return;
            AirportPlan.Item item = p.Plan.Items[p.Next];
            string path = PathOf(item);
            if (!prefabs.TryGetValue(path, out GameObject prefab)) return;   // still loading
            p.Next++;
            Stopwatch clock = Stopwatch.StartNew();
            if (prefab != null) Put(p, item, prefab, ground);
            p.Ms += clock.Elapsed.TotalMilliseconds;
            if (p.Next == p.Plan.Items.Count) Log.Info("[AIR] " + p.Field.Name + " is up: " + p.Next + " pieces, " + N(p.Ms) + " ms in all");
        }

        private static void Put(Port p, AirportPlan.Item item, GameObject prefab, Streamer ground)
        {
            if (staging == null)
            {
                staging = new GameObject("SP2TD airport pieces, waiting");   // off, and near the origin: exact sizes
                staging.SetActive(false);
            }
            if (p.Next == 1) Enclose(p);
            GameObject holder = new GameObject(item.Piece);
            holder.transform.SetParent(staging.transform, false);
            try
            {
                List<string> notes = new List<string>();
                if (item.Piece == AirportPlan.Terminal)
                {
                    if (terminal == null) terminal = GamePieces.Styles(prefab).FirstOrDefault(s => s.StyleName == "B11") ?? GamePieces.Styles(prefab).FirstOrDefault();
                    if (terminal == null) throw new InvalidOperationException("no building styles in the prefab");
                    GamePieces.Building(terminal, Mathf.RoundToInt(AirportPlan.TerminalLength / terminal.TileWidth), Mathf.RoundToInt(AirportPlan.TerminalDepth / terminal.TileWidth), 1,
                                        holder.transform, p.Root.transform);
                }
                else
                {
                    GamePieces.Piece piece = GamePieces.Named(item.Piece);
                    Transform from = GamePieces.Find(prefab, piece.Child) ?? throw new InvalidOperationException("no child " + piece.Child);
                    GamePieces.Copy(from, holder.transform, piece.Sink, out Vector3 size, notes);
                    List<string> bad = GamePieces.Mend(holder, plain);
                    if (bad.Count > 0) notes.Add("material(s) that don't draw: " + string.Join(", ", bad));
                    // Swapped by the turn or not, a piece that outgrew its room would stand in another.
                    float wide = Mathf.Max(size.x, size.z), room = Mathf.Max(item.SizeX, item.SizeZ);
                    if (wide > room + 4f && item.Piece != "Windsock") notes.Add("SIZE " + N(size.x) + " x " + N(size.z) + " m, planned " + N(item.SizeX) + " x " + N(item.SizeZ));
                    if (bad.Count == 0 && wide <= room + 4f) notes.Clear();
                }
                float slope = Mathf.Atan(p.Field.Grade) * Mathf.Rad2Deg, y = p.Field.Grade * item.Z + PavementMesh.Top + 0.01f;
                if (!item.Tilted) y -= Mathf.Abs(p.Field.Grade) * item.SizeZ / 2f;      // no gap under its low side
                // The levelled strip may end under the outer lights of the PAPI: they stand on the highest ground there.
                if (item.X * p.Field.Side < 0f)
                    for (int k = -2; k <= 2; k++)
                    {
                        Vector2 at = p.Field.At(item.Z, item.X + 0.25f * k * item.SizeX);
                        float h = ground.DrawnHeight(at.x, at.y) - p.Field.Height;
                        if (h > y) y = Mathf.Min(h, y + 2f);
                    }
                holder.transform.SetParent(p.Root.transform, false);
                holder.transform.localPosition = new Vector3(item.X, y, item.Z);
                holder.transform.localRotation = (item.Tilted ? Quaternion.Euler(-slope, 0f, 0f) : Quaternion.identity) * Quaternion.Euler(0f, item.Turn, 0f);
                if (notes.Count > 0 && complained.Add(item.Piece)) Log.Warn("[AIR] " + item.Piece + ": " + string.Join("; ", notes));
            }
            catch (Exception e)
            {
                UnityEngine.Object.Destroy(holder);
                if (complained.Add(item.Piece)) Log.Warn("[AIR] " + item.Piece + " can't be put up: " + e);
            }
        }

        // ---- fences ------

        private const float FenceHigh = 2.4f, FencesTo = 1800f;

        // Posts, rails and wires of the plan's fences in one mesh; plain boxes to run into.
        private static void Enclose(Port p)
        {
            if (p.Plan.Fences.Count == 0 || plain == null) return;
            List<Vector3> points = new List<Vector3>();
            List<int> triangles = new List<int>();
            p.Fence = new GameObject("Fence");
            p.Fence.transform.SetParent(p.Root.transform, false);
            foreach (float[] s in p.Plan.Fences)
            {
                Vector3 a = new Vector3(s[0], p.Field.Grade * s[1], s[1]), b = new Vector3(s[2], p.Field.Grade * s[3], s[3]);
                float l = (b - a).magnitude;
                if (l < 0.5f) continue;
                int n = Mathf.Max(1, Mathf.RoundToInt(l / 3.5f));
                for (int k = 0; k <= n; k++) Bar(points, triangles, Vector3.Lerp(a, b, (float)k / n) - 0.3f * Vector3.up, Vector3.Lerp(a, b, (float)k / n) + FenceHigh * Vector3.up, k == 0 || k == n ? 0.07f : 0.04f);
                foreach (float h in new[] { 0.15f, 0.6f, 1.05f, 1.5f, 1.95f, FenceHigh - 0.05f }) Bar(points, triangles, a + h * Vector3.up, b + h * Vector3.up, h > 2f ? 0.03f : 0.012f);
                GameObject wall = new GameObject("Fence collider") { layer = GamePieces.StructureLayer };
                wall.transform.SetParent(p.Fence.transform, false);
                wall.transform.localPosition = 0.5f * (a + b) + 0.5f * FenceHigh * Vector3.up;
                wall.transform.localRotation = Quaternion.LookRotation(b - a);
                wall.AddComponent<BoxCollider>().size = new Vector3(0.12f, FenceHigh, l);
            }
            Mesh mesh = new Mesh { name = "SP2TD airport fence", indexFormat = points.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(points);
            mesh.SetUVs(0, points.Select(q => new Vector2(q.x + q.z, q.y) * 0.2f).ToArray());
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            p.Made.Add(mesh);
            p.Fence.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = p.Fence.AddComponent<MeshRenderer>();
            r.sharedMaterial = plain;
            r.shadowCastingMode = ShadowCastingMode.Off;
        }

        // A square bar between two points, open at its ends.
        private static void Bar(List<Vector3> points, List<int> triangles, Vector3 a, Vector3 b, float half)
        {
            Vector3 d = (b - a).normalized, u = Vector3.Cross(d, Mathf.Abs(d.y) > 0.9f ? Vector3.right : Vector3.up).normalized, v = Vector3.Cross(d, u);
            for (int side = 0; side < 4; side++)
            {
                Vector3 n = side == 0 ? u : side == 1 ? v : side == 2 ? -u : -v, t = side == 0 ? v : side == 1 ? -u : side == 2 ? -v : u;
                int k = points.Count;
                points.Add(a + half * (n - t));
                points.Add(a + half * (n + t));
                points.Add(b + half * (n + t));
                points.Add(b + half * (n - t));
                triangles.AddRange(new[] { k, k + 1, k + 2, k, k + 2, k + 3 });
            }
        }

        // ---- lights --------------------------------------------------------------------------------------------------------------------------

        private static Color32 Shade(AirportPlan.Colour c)
        {
            switch (c)
            {
                case AirportPlan.Colour.Green: return new Color32(60, 255, 120, 255);
                case AirportPlan.Colour.Red: return new Color32(255, 50, 40, 255);
                case AirportPlan.Colour.Blue: return new Color32(70, 110, 255, 255);
                default: return new Color32(255, 240, 205, 255);
            }
        }

        private static void Light(Port p)
        {
            p.Lights = new GameObject("Lights");
            p.Lights.transform.SetParent(p.Root.transform, false);
            float g = p.Field.Grade;
            Lamps(p.Lights.transform, "Lamps", p.Plan.Lamps.Select(l => new KeyValuePair<Vector3, Color32>(new Vector3(l.X, g * l.Z + 0.45f, l.Z), Shade(l.Colour))).ToArray(), 0.6f, 2f);
            if (p.Plan.BeaconHeight > 0f)
                p.Beacon = Lamps(p.Lights.transform, "Beacon", new[]
                {
                    new KeyValuePair<Vector3, Color32>(new Vector3(p.Plan.BeaconX, g * p.Plan.BeaconZ + p.Plan.BeaconHeight, p.Plan.BeaconZ), Shade(AirportPlan.Colour.White)),
                }, 2.5f, 4f);
        }

        // Standing particles in the game's lamp material, never smaller on the screen than `pixels`.
        internal static GameObject Lamps(Transform parent, string name, KeyValuePair<Vector3, Color32>[] at, float size, float pixels)
        {
            GameObject go = new GameObject(name);
            go.SetActive(false);
            go.transform.SetParent(parent, false);
            ParticleSystem s = go.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = s.main;
            main.playOnAwake = false;
            main.loop = false;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.maxParticles = at.Length;
            main.startSpeed = 0f;
            main.startLifetime = 1e6f;
            main.duration = 1e5f;
            main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
            ParticleSystem.EmissionModule emission = s.emission;
            emission.enabled = false;
            ParticleSystem.ShapeModule shape = s.shape;
            shape.enabled = false;
            ParticleSystemRenderer r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = lamp;
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.minParticleSize = pixels / Mathf.Max(1, Screen.height);
            go.SetActive(true);
            ParticleSystem.Particle[] all = new ParticleSystem.Particle[at.Length];
            for (int k = 0; k < all.Length; k++)
                all[k] = new ParticleSystem.Particle { position = at[k].Key, startColor = at[k].Value, startSize = size, startLifetime = 1e6f, remainingLifetime = 1e6f, randomSeed = (uint)k + 1 };
            s.SetParticles(all, all.Length);
            s.Pause();
            return go;
        }

        // White and green in turn, as at a civil airport.
        private static void Blink()
        {
            float t = Mathf.Repeat(Time.time, 3f);
            bool on = t < 0.35f || t > 1.5f && t < 1.85f;
            foreach (Port p in ports.Values)
            {
                if (p.Beacon == null || !p.Lights.activeSelf) continue;
                Renderer r = p.Beacon.GetComponent<Renderer>();
                if (r.enabled == on) continue;
                r.enabled = on;
                if (!on) continue;
                ParticleSystem s = p.Beacon.GetComponent<ParticleSystem>();
                ParticleSystem.Particle[] one = new ParticleSystem.Particle[1];
                if (s.GetParticles(one) == 0) continue;
                one[0].startColor = Shade(t < 1f ? AirportPlan.Colour.White : AirportPlan.Colour.Green);
                s.SetParticles(one, 1);
            }
        }

        // ---- an aircraft is about to stand on it ------------------------------------------------------------------------------------------------

        // The pavement of the airfield at this place, now; its ground must be drawn already. False: there is none, or it can't be.
        public static bool PaveNow(Streamer ground, float x, float z)
        {
            if (stopped || !TdConfig.AirportsEnabled.Value) return false;
            Airfields.Field f = Airfields.At(x, z);
            if (f == null) return false;
            if (!ports.TryGetValue(f.Id, out Port p)) p = Add(f);
            p.Distance = 0f;
            if (p.Pavement != null && p.Pavement.activeSelf) return true;
            if (!OnLevelGround(ground, f))
            {
                Log.Info("[AIR] " + f.Name + ": its ground is not drawn, or not levelled yet");
                return false;
            }
            if (materials == null)
            {
                if (paths == null) Load();
                foreach (string path in new[] { DalandBase, KunimitsuBase, HangarA })
                    if (!prefabs.ContainsKey(path))
                    {
                        if (request != null && paths[0] == path) request = null;
                        Keep(path, Resources.Load<GameObject>(path));
                    }
                if (materials == null) return false;
            }
            if (p.Pavement == null) Pave(p);
            p.Pavement.SetActive(true);
            Physics.SyncTransforms();
            return true;
        }

        private static string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        private static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
