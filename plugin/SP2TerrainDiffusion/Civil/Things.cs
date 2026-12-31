using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SP2TerrainDiffusion.Ground;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // The models of the game that stand in villages and cities and at the plants outside: petrol stations, factories, cranes, silos, cooling towers. The
    // server says where (yards.py), Houses which of them are in view and how high they stand; the large ones of the plants are seen from farther than any
    // house, there on the plan's word. Each kind is copied out of its prefab once and mended; the copies come one a frame, the nearest first.
    internal static class Things
    {
        private sealed class Kind
        {
            public readonly string Name;
            public readonly float Width, Depth, Turn;     // as in yards.py; degrees that make its front look along +z
            public readonly bool Big, Open;               // stands on a level base of ours; much air in it: no boxes to fly into where it has no collision of its own
            public GamePieces.Piece Piece;
            public GameObject Template;
            public Vector3 Size;
            public bool Failed;
            public Vector3? Top;                          // its highest place, once found
            public readonly float High, Heavy;            // m, of the kinds of the plants outside (0: others): seen as far as their size asks; many triangles: that times nearer

            public Kind(string name, float width, float depth, bool big = true, float turn = 0f, bool open = false, float high = 0f, float heavy = 1f)
            {
                High = high;
                Heavy = heavy;
                Name = name;
                Width = width;
                Depth = depth;
                Big = big;
                Turn = turn;
                Open = open;
            }
        }

        private static readonly Kind[] Kinds =      // in the order of yards.THINGS
        {
            new Kind("Petrol station", 23f, 36f), new Kind("Shipping container", 8.6f, 3f, false), new Kind("Parking garage", 57f, 69f), new Kind("Tower crane", 9f, 55.7f, open: true),
            new Kind("Building site, tall", 44.7f, 53.1f, open: true), new Kind("Building site, low", 47f, 55.8f, open: true), new Kind("Statue", 8.6f, 7.2f),
            new Kind("Works, two halls", 67.6f, 34.2f), new Kind("Works, tower", 40f, 30.4f), new Kind("Works, long hall", 43.6f, 70f), new Kind("Works, raised roof", 49.6f, 27.4f),
            new Kind("Works, brick", 33.1f, 26.9f), new Kind("Workshop", 29.9f, 16.1f), new Kind("Weaving shed", 29.3f, 36.8f), new Kind("Works, two houses", 24.6f, 47.2f), new Kind("Warehouse, flat", 41.7f, 81.2f),
            new Kind("Grain silo", 9.1f, 11.7f), new Kind("Chimney, 60 m", 9.8f, 9.5f), new Kind("Tank, 25 m", 25.4f, 25.4f), new Kind("Tank, 17 m", 16.9f, 16.9f),
            new Kind("Mine headframe", 52.6f, 57.4f, open: true), new Kind("Fire lookout, tall", 6.2f, 6.2f, open: true), new Kind("Lighthouse, short", 8.8f, 9.5f),
            new Kind("Cooling tower", 141.7f, 141.7f, high: 177.8f), new Kind("Power plant dome", 103.2f, 103.2f, high: 34.4f), new Kind("Turbine hall", 140.8f, 85.8f, high: 28.8f),
            new Kind("Boiler house", 101.1f, 89.1f, high: 119.7f), new Kind("Filters", 72.6f, 86.5f, high: 52.8f), new Kind("Coal silo", 18.5f, 16.3f, high: 60.2f), new Kind("Coal conveyor", 20.2f, 248.3f, high: 26.9f),
            new Kind("Wind turbine", 14.4f, 14.4f, turn: 90f, open: true, high: 183f), new Kind("Stack, 150 m", 15f, 15f, high: 150f), new Kind("Stack, 95 m", 9.1f, 9.1f, high: 95f), new Kind("Stack, 59 m", 9.7f, 9.7f, high: 59f),
            new Kind("Refinery hall A", 45f, 89.8f, high: 21.7f), new Kind("Refinery hall B", 45f, 115.1f, high: 26.5f), new Kind("Refinery hall C", 110.7f, 89.3f, high: 22.4f), new Kind("Refinery hall D", 90.8f, 51.7f, high: 20.3f),
            new Kind("Refinery hall F", 72.1f, 61.9f, high: 15.3f), new Kind("Tank, 90 m", 78.3f, 78.6f, high: 25.1f), new Kind("Tank, 49 m", 49.3f, 48.9f, high: 18.5f), new Kind("Gas sphere", 26.7f, 32.6f, high: 29.6f),
            new Kind("Gas sphere, large", 57.4f, 59.7f, high: 46.6f), new Kind("Columns", 51.6f, 18.7f, high: 52.3f), new Kind("Process plant", 31.2f, 67.7f, high: 28.1f), new Kind("Furnace", 29.5f, 52.1f, high: 47.6f),
            new Kind("Pressure tank", 13.6f, 28.5f, high: 13.7f), new Kind("Storage tank", 50.9f, 59f, high: 38.8f), new Kind("Pipes", 18.7f, 161.7f, high: 11.6f), new Kind("Pipe rack", 15.7f, 174.5f, high: 16.1f),
            new Kind("Chimney with vessels", 21.4f, 47.8f, high: 62.3f, heavy: 1.6f), new Kind("Oil pump", 6.2f, 16.9f, high: 16.3f), new Kind("Lighthouse, tall", 9.5f, 9.5f, high: 35.6f), new Kind("Port crane", 30.3f, 73.5f, open: true, high: 121.6f),
            new Kind("Port barracks", 19.9f, 35.8f, high: 8.2f), new Kind("Satellite dish", 92.2f, 95.9f, high: 124.5f), new Kind("Yacht", 5.9f, 22f, false, high: 9.4f, heavy: 1.8f), new Kind("Guard house", 17f, 13f, high: 7f),
            new Kind("Sheds in a row", 6.4f, 38.2f, high: 6.7f), new Kind("Level crossing signal", 1f, 1f, false), new Kind("Buffer stop", 3f, 2f, false),
        };

        private const int First = (int)Villages.What.Thing;

        private static Kind Of(Villages.What what) => (int)what >= First && (int)what - First < Kinds.Length ? Kinds[(int)what - First] : null;

        public static bool Big(Villages.What what) => Of(what)?.Big ?? false;

        public static string Named(Villages.What what) => Of(what)?.Name ?? "";

        // One that should stand, as Houses sees it.
        public struct Place
        {
            public Villages.House House;
            public float Floor;
        }

        private sealed class Stand
        {
            public Place Place;
            public Kind Kind;
            public GameObject Root, Glow;
            public Collider[] Solid;
            public bool Meets, Wanted;        // Meets: aircraft do
            public float Distance;
            public Transform Rotor;           // of a wind turbine
        }

        private const float Look = 0.5f, Leave = 1.15f;
        private static readonly Dictionary<Vector2, Stand> stands = new Dictionary<Vector2, Stand>();
        private static readonly List<Vector2> gone = new List<Vector2>();
        private static readonly Dictionary<string, GameObject> prefabs = new Dictionary<string, GameObject>();
        private static readonly List<Place> places = new List<Place>();
        private static GameObject staging;
        private static ResourceRequest request;
        private static string asked;
        private static float nextLook;
        private static bool stopped;
        private static int put;
        private static double worstMs;

        public static string Status => stopped ? "stopped by an error (see the log)" : !TdConfig.PiecesEnabled.Value ? "off" : stands.Values.Count(s => s.Root != null) + " standing";

        // ---- every frame --------------------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            if (stopped) return;
            try
            {
                if (!TdConfig.PiecesEnabled.Value || !TdConfig.BuildingsEnabled.Value)
                {
                    if (stands.Count > 0) Drop();
                    return;
                }
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera, aircraft);
                }
                if (stands.Count > 0) PutNext(ground, aircraft);
                foreach (Stand s in turning)
                    if (s.Rotor != null && s.Distance < 9000f) s.Rotor.localRotation = Quaternion.Euler((44f + 9f * Mathf.Repeat(s.Place.House.Luck * 7.3f, 1f)) * Time.time + 360f * s.Place.House.Luck, 0f, 0f);
            }
            catch (Exception e)
            {
                Log.Error("[THINGS] the pieces stopped: " + e);
                Drop();
                stopped = true;
            }
        }

        // m from which one is seen: some hundred times its size, not farther than the houses. The ones of the plants have a limit of their own.
        private static float Range(Kind k)
        {
            if (k.High > 0f) return Mathf.Min(TdConfig.SiteKm.Value * 1000f, Mathf.Max(90f * Mathf.Max(k.High, 0.8f * Mathf.Max(k.Width, k.Depth)) / k.Heavy, 700f) * TdConfig.PieceDetail.Value);
            return Mathf.Min(TdConfig.BuildingsKm.Value * 1000f, Mathf.Clamp(90f * Mathf.Max(k.Width, k.Depth), 700f, 6000f) * TdConfig.PieceDetail.Value);
        }

        private static readonly List<Stand> turning = new List<Stand>();
        private static readonly HashSet<Vector2> judged = new HashSet<Vector2>();       // those Houses has a word on: their real floor, or that they can't stand

        // The large ones of the plants beyond the squares that Houses has.
        private static void Afar(Vector2 camera)
        {
            float most = TdConfig.SiteKm.Value * 1000f;
            foreach (Villages.Place p in Villages.Known.Places)
            {
                if (!p.Site || Mathf.Abs((float)p.X - camera.x) > most + 4000f || Mathf.Abs((float)p.Z - camera.y) > most + 4000f) continue;
                foreach (Villages.House h in p.Houses)
                {
                    Kind k = Of(h.Kind);
                    if (k == null || k.High <= 0f || judged.Contains(new Vector2(h.X, h.Z))) continue;
                    places.Add(new Place { House = h, Floor = h.Floor });
                }
            }
        }

        private static void Survey(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            places.Clear();
            judged.Clear();
            Houses.Pieces(places, judged);
            Afar(camera);
            foreach (Stand s in stands.Values) s.Wanted = false;
            foreach (Place p in places)
            {
                Kind k = Of(p.House.Kind);
                if (k == null || k.Failed) continue;
                Vector2 key = new Vector2(p.House.X, p.House.Z);
                float d = Mathf.Max(0f, Vector2.Distance(key, camera) - 0.5f * Mathf.Max(k.Width, k.Depth)), range = Range(k);
                if (stands.TryGetValue(key, out Stand s) && s.Kind == k)
                {
                    s.Wanted = d < range * Leave;
                    s.Distance = d;
                    if (p.Floor != s.Place.Floor)
                    {
                        s.Place = p;
                        if (s.Root != null && !Under(s, aircraft)) Settle(s, ground);      // finer ground came
                    }
                }
                else if (d < range)
                {
                    if (s != null) Remove(key);
                    stands[key] = new Stand { Place = p, Kind = k, Distance = d, Wanted = true };
                }
            }
            gone.Clear();
            foreach (KeyValuePair<Vector2, Stand> kv in stands)
                if (!kv.Value.Wanted) gone.Add(kv.Key);
            foreach (Vector2 k in gone) Remove(k);
            turning.Clear();
            foreach (Stand s in stands.Values)
            {
                if (s.Rotor != null) turning.Add(s);
                Shine(s);
                if (s.Root == null || s.Meets || Under(s, aircraft)) continue;
                foreach (Collider c in s.Solid) c.enabled = true;
                s.Meets = true;
            }
        }

        // Lamps after dark: red ones on what is tall, white ones where people work through the night.
        private static void Shine(Stand s)
        {
            string name = s.Kind.Name;
            bool tall = name == "Tower crane" || name == "Chimney, 60 m" || name == "Mine headframe" || name == "Building site, tall" || s.Kind.High > 45f, light = name.StartsWith("Lighthouse"), pumps = name == "Petrol station",
                 works = name.StartsWith("Work") || name == "Warehouse, flat" || name == "Parking garage" || name.StartsWith("Refinery hall") || name == "Turbine hall" || name == "Boiler house" || name == "Filters" || name == "Process plant" || name == "Furnace" ||
                         name == "Port barracks" || name == "Guard house" || name == "Sheds in a row" || name == "Storage tank";
            bool now = s.Root != null && (tall || light || pumps || works) && StreetLights.Dark && TdConfig.LightsEnabled.Value && Airports.Lamp != null;
            if (now && s.Glow == null)
            {
                float w = 0.5f * s.Kind.Width, d = 0.5f * s.Kind.Depth;
                List<KeyValuePair<Vector3, Color32>> at = new List<KeyValuePair<Vector3, Color32>>();
                if (tall || light)
                {
                    Vector3 top = Top(s) + new Vector3(0f, light ? -1.5f : 0.5f, 0f);
                    at.Add(new KeyValuePair<Vector3, Color32>(top, light ? StreetLights.Pale : StreetLights.Red));
                    if (name == "Cooling tower")               // all around its rim
                        foreach (Vector3 q in new[] { new Vector3(-top.z, top.y, top.x), new Vector3(-top.x, top.y, -top.z), new Vector3(top.z, top.y, -top.x) }) at.Add(new KeyValuePair<Vector3, Color32>(q, StreetLights.Red));
                    if (s.Kind.High > 90f && name.StartsWith("Stack"))
                        foreach (float side in new[] { -1f, 1f }) at.Add(new KeyValuePair<Vector3, Color32>(new Vector3(side * 0.42f * s.Kind.Width, 0.5f * s.Kind.High, 0f), StreetLights.Red));
                }
                if (pumps)
                    foreach (float a in new[] { -0.5f, 0.5f })
                        foreach (float b in new[] { 0.1f, 0.7f }) at.Add(new KeyValuePair<Vector3, Color32>(new Vector3(a * w, 4.3f, b * d), StreetLights.Cool));
                if (works)
                    foreach (float a in new[] { -0.6f, 0.6f }) at.Add(new KeyValuePair<Vector3, Color32>(new Vector3(a * w, 5f, d + 0.6f), StreetLights.Cool));
                s.Glow = Airports.Lamps(s.Root.transform, "Lamps", at.ToArray(), tall ? 1.4f : light ? 3f : 0.8f, tall || light ? 2.5f : 1.6f);
            }
            else if (!now && s.Glow != null)
            {
                UnityEngine.Object.Destroy(s.Glow);
                s.Glow = null;
            }
        }

        // The highest place of a model, from its foot: felt from above, for few of its meshes can be read.
        private static Vector3 Top(Stand s)
        {
            Kind k = s.Kind;
            if (k.Top.HasValue) return k.Top.Value;
            Vector3 best = new Vector3(0f, k.Size.y, 0f);
            if (k.Name == "Wind turbine") return new Vector3(0f, Hub + 2.6f, -2f);       // on its back, not on a blade
            if (!s.Meets || s.Solid.Length == 0) return best;
            float high = float.MinValue;
            for (float a = -0.5f * k.Width; a <= 0.5f * k.Width; a += 1f)
            for (float b = -0.5f * k.Depth; b <= 0.5f * k.Depth; b += 1f)
            {
                Ray down = new Ray(s.Root.transform.TransformPoint(new Vector3(a, k.Size.y + 5f, b)), Vector3.down);
                foreach (Collider c in s.Solid)
                {
                    if (!c.Raycast(down, out RaycastHit hit, k.Size.y + 5f)) continue;
                    Vector3 p = s.Root.transform.InverseTransformPoint(hit.point);
                    if (p.y <= high) continue;
                    high = p.y;
                    best = p;
                }
            }
            k.Top = best;
            return best;
        }

        // Chimneys that smoke (Houses.Vents).
        public static void Vents(Vector2 camera, float range, List<Vector4> into)
        {
            foreach (Stand s in stands.Values)
            {
                float much = Fumes(s.Kind.Name);
                if (much == 0f || s.Root == null || s.Distance > range * (much < 0f ? 5f : Mathf.Max(1f, much / 5f))) continue;
                into.Add(new Vector4(s.Place.House.X, s.Place.Floor + s.Kind.Size.y - (much < 0f ? 6f : 0f), s.Place.House.Z, much));
            }
        }

        // How much comes out on top; below 0: steam.
        private static float Fumes(string name)
        {
            switch (name)
            {
                case "Chimney, 60 m": return 5f;
                case "Stack, 59 m": return 5f;
                case "Stack, 95 m": return 8f;
                case "Stack, 150 m": return 12f;
                case "Cooling tower": return -60f;
                default: return 0f;
            }
        }

        // The player's aircraft is where it stands: nothing solid may appear or move there.
        private static bool Under(Stand s, Vector3? aircraft)
        {
            return aircraft.HasValue && aircraft.Value.y < s.Place.Floor + s.Kind.Size.y * (1 + (s.Kind.Name == "Shipping container" ? s.Place.House.Floors : 0)) + 30f && s.Place.House.Distance(aircraft.Value.x, aircraft.Value.z) < Houses.Reach() + 3f;
        }

        private static void PutNext(Streamer ground, Vector3? aircraft)
        {
            if (request != null)
            {
                if (!request.isDone) return;
                prefabs[asked] = request.asset as GameObject;
                request = null;
            }
            Stand next = null;
            foreach (Stand s in stands.Values)
                if (s.Root == null && !s.Kind.Failed && (next == null || s.Distance < next.Distance)) next = s;
            if (next == null) return;
            Kind k = next.Kind;
            if (k.Template == null)
            {
                k.Piece = k.Piece ?? GamePieces.Named(k.Name);
                if (!prefabs.TryGetValue(k.Piece.Path, out GameObject prefab))
                {
                    asked = k.Piece.Path;
                    request = Resources.LoadAsync<GameObject>(asked);
                    return;
                }
                Prepare(k, prefab);
                return;                       // the copy next frame
            }
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            next.Root = UnityEngine.Object.Instantiate(k.Template, TdFlight.Root.transform, false);
            next.Root.name = "SP2TD " + k.Name;
            for (int n = 1; n <= next.Place.House.Floors && k.Name == "Shipping container"; n++)       // stacked
            {
                GameObject on = UnityEngine.Object.Instantiate(k.Template, next.Root.transform, false);
                on.transform.localPosition = new Vector3(0.12f * Mathf.Sin(9f * next.Place.House.Luck + 2f * n), n * k.Size.y, 0.08f * Mathf.Cos(7f * next.Place.House.Luck + 3f * n));
                on.SetActive(true);
            }
            if (k.Name == "Wind turbine") next.Rotor = next.Root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "BladeShaft");
            next.Solid = next.Root.GetComponentsInChildren<Collider>(true).Where(c => !c.isTrigger).ToArray();
            if (Under(next, aircraft))
                foreach (Collider c in next.Solid) c.enabled = false;
            else next.Meets = true;
            Settle(next, ground);
            next.Root.SetActive(true);
            put++;
            worstMs = Math.Max(worstMs, clock.Elapsed.TotalMilliseconds);
            if (put % 50 == 0) Log.Info("[THINGS] " + put + " pieces put up, the slowest " + N((float)worstMs) + " ms");
        }

        private static void Settle(Stand s, Streamer ground)
        {
            Villages.House h = s.Place.House;
            float y = s.Place.Floor + 0.01f;
            Quaternion turn = Quaternion.Euler(0f, h.Heading * Mathf.Rad2Deg, 0f);
            if (!s.Kind.Big && ground.Field is StreamField field)
            {
                // On the ground as it slopes.
                float a = 0.45f * h.Width, b = 0.45f * h.Depth;
                float right = Ground(field, h, a, 0f), left = Ground(field, h, -a, 0f), front = Ground(field, h, 0f, b), back = Ground(field, h, 0f, -b);
                if (!float.IsNaN(right + left + front + back))
                {
                    y = Mathf.Max(0.5f * (right + left), 0.5f * (front + back)) + 0.05f;
                    Vector3 across = turn * new Vector3(2f * a, right - left, 0f), along = turn * new Vector3(0f, front - back, 2f * b);
                    turn = Quaternion.LookRotation(along, Vector3.Cross(along, across));
                }
            }
            s.Root.transform.localPosition = new Vector3(h.X, y, h.Z);
            s.Root.transform.localRotation = turn;
        }

        private static float Ground(StreamField field, Villages.House h, float a, float b) => field.Highest(h.X + a * h.CosH + b * h.SinH, h.Z - a * h.SinH + b * h.CosH);

        // ---- the models -----------------------------------------------------------------------------------------------------------------------------------

        private static void Prepare(Kind k, GameObject prefab)
        {
            List<string> notes = new List<string>();
            GameObject holder = null;
            try
            {
                if (staging == null)
                {
                    staging = new GameObject("SP2TD pieces, waiting");      // off, and near the origin: exact sizes
                    staging.SetActive(false);
                }
                if (prefab == null) throw new InvalidOperationException("nothing at " + k.Piece.Path);
                Transform from = GamePieces.Find(prefab, k.Piece.Child) ?? throw new InvalidOperationException("no child " + k.Piece.Child);
                holder = new GameObject(k.Name);
                holder.SetActive(false);
                holder.transform.SetParent(staging.transform, false);
                GameObject inside = new GameObject("Turned");
                inside.transform.SetParent(holder.transform, false);
                GamePieces.Copy(from, inside.transform, k.Piece, out Vector3 size, notes);
                Material plain = Airports.Surfaces()?[2];
                List<string> bad = GamePieces.Mend(holder, plain);
                if (bad.Count > 0) notes.Add("material(s) that don't draw: " + string.Join(", ", bad));
                float turn = k.Turn;
                if (Mathf.Abs(size.x - k.Width) + Mathf.Abs(size.z - k.Depth) > Mathf.Abs(size.x - k.Depth) + Mathf.Abs(size.z - k.Width) + 0.5f)
                {
                    turn += 90f;
                    size = new Vector3(size.z, size.y, size.x);
                }
                inside.transform.localRotation = Quaternion.Euler(0f, turn, 0f);
                if (size.x > k.Width * 1.1f + 1f || size.z > k.Depth * 1.1f + 1f) notes.Add("SIZE " + N(size.x) + " x " + N(size.z) + " m, planned " + N(k.Width) + " x " + N(k.Depth));
                k.Size = size;
                foreach (ParticleSystem p in holder.GetComponentsInChildren<ParticleSystem>(true)) p.gameObject.SetActive(false);
                foreach (Joint j in holder.GetComponentsInChildren<Joint>(true)) UnityEngine.Object.DestroyImmediate(j);
                foreach (Rigidbody b in holder.GetComponentsInChildren<Rigidbody>(true)) UnityEngine.Object.DestroyImmediate(b);
                if (k.High > 0f)       // their coarsest level goes on as far as they are wanted
                    foreach (LODGroup g in holder.GetComponentsInChildren<LODGroup>(true))
                    {
                        LOD[] levels = g.GetLODs();
                        if (levels.Length == 0) continue;
                        levels[levels.Length - 1].screenRelativeTransitionHeight = Mathf.Min(levels[levels.Length - 1].screenRelativeTransitionHeight, 0.003f);
                        g.SetLODs(levels);
                    }
                int own = holder.GetComponentsInChildren<Collider>(true).Count(c => !c.isTrigger), boxes = 0, whole = 0;
                if (k.Name == "Wind turbine")
                {
                    if (own == 0) Tower(holder, size);
                }
                else if (own == 0) Harden(holder, k.Open, ref whole, ref boxes);
                k.Template = holder;
                Log.Info("[THINGS] " + k.Name + ": " + N(size.x) + " x " + N(size.z) + " x " + N(size.y) + " m, " + (own > 0 ? own + " collider(s)" : "no collision of its own: " + whole + " mesh(es), " + boxes + " box(es)") +
                         (notes.Count > 0 ? "; " + string.Join("; ", notes) : ""));
            }
            catch (Exception e)
            {
                k.Failed = true;
                if (holder != null) UnityEngine.Object.Destroy(holder);
                Log.Warn("[THINGS] " + k.Name + " can't be put up: " + e.Message);
            }
        }

        private const float Hub = 124f;      // m of the wind turbine's axle over its foot

        // The post and the engine house of a wind turbine; the blades turn, an aircraft flies through them.
        private static void Tower(GameObject holder, Vector3 size)
        {
            GameObject go = new GameObject("Tower") { layer = GamePieces.StructureLayer };
            go.transform.SetParent(holder.transform, false);
            CapsuleCollider post = go.AddComponent<CapsuleCollider>();
            post.radius = 2.6f;
            post.height = Hub;
            post.center = new Vector3(0f, 0.5f * Hub, 0f);
            BoxCollider house = go.AddComponent<BoxCollider>();
            house.center = new Vector3(0f, Hub, 0f);
            house.size = new Vector3(3f, 4.4f, 10f);
        }

        private static readonly Dictionary<Mesh, Mesh> readable = new Dictionary<Mesh, Mesh>();

        // A mesh of the game that C# may not read, brought back from the graphics card for a collider. Null: it can't be.
        private static Mesh Readable(Mesh from)
        {
            if (readable.TryGetValue(from, out Mesh mesh)) return mesh;
            try
            {
                mesh = from.vertexCount > 60000 ? null : TreeCrowns.Bare(from);
            }
            catch (Exception e)
            {
                Log.Warn("[THINGS] the shape of " + from.name + " can't be read back: " + e.Message);
                mesh = null;
            }
            readable[from] = mesh;
            return mesh;
        }

        // Something to fly into, from what is seen from nearby.
        private static void Harden(GameObject holder, bool open, ref int whole, ref int boxes)
        {
            HashSet<Renderer> coarse = new HashSet<Renderer>();
            foreach (LODGroup g in holder.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] levels = g.GetLODs();
                for (int l = 1; l < levels.Length; l++)
                    foreach (Renderer r in levels[l].renderers) coarse.Add(r);
                if (levels.Length > 0)
                    foreach (Renderer r in levels[0].renderers) coarse.Remove(r);
            }
            foreach (MeshFilter f in holder.GetComponentsInChildren<MeshFilter>(true))
            {
                Renderer r = f.GetComponent<Renderer>();
                if (f.sharedMesh == null || r == null || !r.enabled || coarse.Contains(r)) continue;
                Mesh shape = f.sharedMesh.isReadable ? f.sharedMesh : Readable(f.sharedMesh);
                if (shape != null)
                {
                    f.gameObject.AddComponent<MeshCollider>().sharedMesh = shape;
                    whole++;
                }
                else if (!open)
                {
                    BoxCollider box = f.gameObject.AddComponent<BoxCollider>();
                    box.center = f.sharedMesh.bounds.center;
                    box.size = f.sharedMesh.bounds.size;
                    boxes++;
                }
                else continue;
                f.gameObject.layer = GamePieces.StructureLayer;
            }
        }

        private static string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        // ---- for the lights, the smoke and the self-test -----------------------------------------------------------------------------------------------------

        // Height of the model over its floor; 0 until it was made.
        public static float High(Villages.What what) => Of(what)?.Size.y ?? 0f;

        public sealed class Shown
        {
            public string Name;
            public Villages.House House;
            public float Floor, Distance;
            public GameObject Root;
            public bool Solid;
        }

        public static List<Shown> All() => stands.Values.Where(s => s.Root != null).OrderBy(s => s.Distance).Select(s => new Shown
        {
            Name = s.Kind.Name, House = s.Place.House, Floor = s.Place.Floor, Distance = s.Distance, Root = s.Root, Solid = s.Meets && s.Solid.Length > 0,
        }).ToList();

        public static bool Busy => TdConfig.PiecesEnabled.Value && !stopped && stands.Values.Any(s => s.Root == null && !s.Kind.Failed);

        // ---- going away -----------------------------------------------------------------------------------------------------------------------------------

        private static void Remove(Vector2 key)
        {
            turning.Remove(stands[key]);
            if (stands[key].Root != null) UnityEngine.Object.Destroy(stands[key].Root);
            stands.Remove(key);
        }

        private static void Drop()
        {
            foreach (Vector2 k in stands.Keys.ToList()) Remove(k);
            nextLook = 0f;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            Drop();
            if (staging != null) UnityEngine.Object.Destroy(staging);
            staging = null;
            foreach (Mesh m in readable.Values)
                if (m != null) UnityEngine.Object.Destroy(m);
            readable.Clear();
            foreach (Kind k in Kinds)
            {
                k.Template = null;
                k.Failed = false;
                k.Top = null;
            }
            prefabs.Clear();
            request = null;
            stopped = false;
            put = 0;
            worstMs = 0.0;
        }
    }
}
