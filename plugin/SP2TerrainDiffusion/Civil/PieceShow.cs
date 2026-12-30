using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Assets.Scripts;
using Assets.Scripts.Environment;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.WorldMap;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // A trial, opened from the flight panel (docs/CIVILIZATION.md, C2): on a flat slab in front of the camera stand a runway of ours, slabs of the
    // surfaces it could have, every airport piece found in the game's files and buildings of the game's own building maker, all with collisions.
    // The prefabs are loaded in the background, then one piece a frame is put up. The log says what each is made of and which failed.
    internal static class PieceShow
    {
        private const float Ahead = 60f, Gap = 14f, RowWidth = 460f, RunwayLength = 600f, RunwayWidth = 30f;
        private const float Narrowest = 14f;   // room for a piece's name
        private const string Bases = "Flight/Locations/SPN/";
        private const string DalandBase = Bases + "Daland/DalandBase", KunimitsuBase = Bases + "Driftwood/KunimitsuBase", HangarA = Bases + "Daland/HangarA";

        private enum Step { Load, Copy, Ground, Place, Done }

        private sealed class Item
        {
            public string Name, Problem;
            public GameObject Holder;
            public Vector3 Size, At;
            public readonly List<string> Notes = new List<string>();
            public double Ms;
        }

        private static GameObject root, staging;
        private static Step step;
        private static List<string> paths;
        private static int next, failed;
        private static ResourceRequest request;
        private static readonly Stopwatch clock = new Stopwatch(), whole = new Stopwatch();
        private static readonly Dictionary<string, GameObject> prefabs = new Dictionary<string, GameObject>();
        private static readonly List<Item> items = new List<Item>();
        private static readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();   // ours to destroy
        private static List<Action> placing;
        private static Material plain;
        private static Vector3 forward, right, start;   // start: on the slab's near edge, in the middle, absolute
        private static Vector3 runwayStart;
        private static float runwayHeading;

        public static bool IsOpen => root != null;

        // ---- for the self-test (Diagnostics/AutoTest) ----

        public sealed class View
        {
            public string Name;
            public GameObject Holder;
            public Bounds Box;       // in the show's axes: x along the runway, z away from the player
        }

        public static bool IsReady => root != null && step == Step.Done;
        public static Transform Root => root != null ? root.transform : null;
        public static float RunwayHeading => runwayHeading;
        public const float RunwayTop = 0.1f;     // over the slab

        public static List<View> Views()
        {
            return items.Where(i => i.Holder != null && i.Size != Vector3.zero).Select(i => new View { Name = i.Name, Holder = i.Holder, Box = new Bounds(i.At + Vector3.up * i.Size.y / 2f, i.Size) }).ToList();
        }

        public static string Status
        {
            get
            {
                if (root == null) return "off";
                switch (step)
                {
                    case Step.Load: return "loading the game's islands, " + next + " of " + paths.Count;
                    case Step.Copy: return "copying the pieces, " + next + " of " + GamePieces.All.Length;
                    case Step.Ground:
                    case Step.Place: return "putting them up";
                    default: return items.Count + " pieces" + (failed > 0 ? ", " + failed + " with problems (red)" : "");
                }
            }
        }

        public static void Toggle()
        {
            if (IsOpen)
            {
                Close();
                return;
            }
            Close();   // what is left when the scene went away under it
            Camera camera = Camera.main;
            if (TdFlight.Root == null || TdFlight.Field == null || camera == null) return;
            forward = camera.transform.forward;
            forward.y = 0f;
            forward = forward.sqrMagnitude > 0.01f ? forward.normalized : Vector3.forward;
            right = new Vector3(forward.z, 0f, -forward.x);
            start = camera.transform.position + GameWorld.Instance.FloatingOriginOffset + forward * Ahead;

            root = new GameObject("SP2TD piece show");
            root.transform.SetParent(TdFlight.Root.transform, false);   // absolute coordinates inside
            staging = new GameObject("SP2TD piece show, waiting");       // off, and near the origin: exact sizes
            staging.SetActive(false);
            paths = new[] { DalandBase, KunimitsuBase, HangarA, GamePieces.StylesPath }.Concat(GamePieces.All.Select(p => p.Path)).Distinct().ToList();
            step = Step.Load;
            next = failed = 0;
            request = null;
            runwayStart = Vector3.zero;
            whole.Restart();
            Log.Info("[SHOW] pieces: loading " + paths.Count + " prefabs");
        }

        public static void Tick()
        {
            if (root == null) return;
            try
            {
                switch (step)
                {
                    case Step.Load: Load(); break;
                    case Step.Copy: CopyNext(); break;
                    case Step.Ground: LayOut(); break;
                    case Step.Place: PlaceNext(); break;
                }
            }
            catch (Exception e)
            {
                Log.Error("[SHOW] pieces: " + e);
                Close();
            }
        }

        private static void Load()
        {
            if (request == null)
            {
                if (next >= paths.Count)
                {
                    step = Step.Copy;
                    next = 0;
                    plain = GamePieces.MaterialOf(prefabs[HangarA], "CorrugatedWhite");
                    if (!GamePieces.Draws(plain)) plain = null;
                    return;
                }
                clock.Restart();
                request = Resources.LoadAsync<GameObject>(paths[next]);
                return;
            }
            if (!request.isDone) return;
            GameObject prefab = request.asset as GameObject;
            prefabs[paths[next]] = prefab;
            if (prefab == null) Log.Warn("[SHOW] nothing to load at " + paths[next]);
            else Log.Info("[SHOW] loaded " + paths[next] + " in " + clock.ElapsedMilliseconds + " ms");
            request = null;
            next++;
        }

        private static void CopyNext()
        {
            if (next >= GamePieces.All.Length)
            {
                AddBuildings();
                step = Step.Ground;
                return;
            }
            GamePieces.Piece piece = GamePieces.All[next++];
            Item item = new Item { Name = piece.Name };
            items.Add(item);
            clock.Restart();
            try
            {
                GameObject prefab = prefabs[piece.Path];
                Transform from = prefab != null ? GamePieces.Find(prefab, piece.Child) : null;
                if (from == null)
                {
                    item.Problem = prefab == null ? "no prefab" : "no child " + piece.Child;
                    return;
                }
                item.Holder = Holder(item.Name);
                GamePieces.Copy(from, item.Holder.transform, piece.Sink, out item.Size, item.Notes);
                List<string> bad = GamePieces.Mend(item.Holder, plain);
                if (bad.Count > 0) item.Problem = "material(s) that don't draw" + (plain != null ? ", replaced" : "") + ": " + string.Join(", ", bad);
                if (item.Size == Vector3.zero) item.Problem = "nothing to see";
            }
            catch (Exception e)
            {
                item.Problem = e.GetType().Name + ": " + e.Message;
                Log.Warn("[SHOW] " + piece.Name + ": " + e);
            }
            finally
            {
                item.Ms = clock.Elapsed.TotalMilliseconds;
            }
        }

        private static GameObject Holder(string name)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(staging.transform, false);
            return go;
        }

        // Three of the game's styles as they are, and three houses with our sizes and roofs.
        private static void AddBuildings()
        {
            GameObject prefab = prefabs[GamePieces.StylesPath];
            List<BuildingStyle> styles = GamePieces.Styles(prefab);
            Log.Info("[SHOW] building styles: " + (styles.Count > 0 ? string.Join(", ", styles.Select(s => s.name)) : "none found"));
            if (styles.Count == 0)
            {
                items.Add(new Item { Name = "Buildings", Problem = "no building styles in the prefab" });
                return;
            }
            Func<string, BuildingStyle> named = n => styles.FirstOrDefault(s => s.StyleName == n) ?? styles[0];
            AddBuilding("House", named("A12"), 3, 2, 0, true, 4f, 3.2f);
            AddBuilding("House, two floors", named("A11"), 3, 2, 0, true, 4f, 5.8f);   // two rows of windows in one picture
            AddBuilding("Long house", named("B12"), 6, 3, 0, true, 3f, 3.2f);
            AddBuilding("Town building", named("A21"), 5, 3, 2, false, 0f, 0f);
            AddBuilding("Block of flats", named("B11"), 8, 5, 5, false, 0f, 0f);
            AddBuilding("Office", named("C11"), 4, 2, 6, false, 0f, 0f);
        }

        private static void AddBuilding(string name, BuildingStyle style, int x, int z, int floors, bool house, float tile, float floor)
        {
            Item item = new Item { Name = name };
            items.Add(item);
            clock.Restart();
            try
            {
                if (house)
                {
                    style = GamePieces.HouseStyle(style, tile, floor, z, 0.55f);
                    made.Add(style);
                }
                item.Holder = Holder(name);
                GamePieces.Building(style, x, z, floors, item.Holder.transform, root.transform);
                float eaves = house ? 1f : 0f;
                item.Size = new Vector3(x * style.TileWidth + eaves, style.StreetLevelHeight + floors * style.TileHeight + style.RoofProfile.Max(p => p.y), z * style.TileWidth + eaves);
                item.Notes.Add("style " + style.StyleName);
                string bad = string.Join(", ", new[] { style.StreetLevelMaterial, style.FacadeMaterial, style.RoofMaterial, style.SideMaterial, style.RoofTopMaterial }
                    .Where(m => !GamePieces.Draws(m)).Select(m => m != null ? m.name : "none").Distinct());
                if (bad.Length > 0) item.Problem = "material(s) that don't draw: " + bad;
            }
            catch (Exception e)
            {
                item.Problem = e.GetType().Name + ": " + e.Message;
                Log.Warn("[SHOW] " + name + ": " + e);
            }
            finally
            {
                item.Ms = clock.Elapsed.TotalMilliseconds;
            }
        }

        // Rows of pieces behind the runway and the samples; then the slab under everything.
        private static void LayOut()
        {
            float z = 20f + RunwayWidth + 20f;
            float samples = z;
            z += 40f + Gap;
            List<Item> row = new List<Item>();
            float used = 0f;
            Action end = () =>
            {
                float x = -(used - Gap) / 2f, deep = row.Max(i => i.Size.z);
                foreach (Item i in row)
                {
                    float w = Mathf.Max(i.Size.x, Narrowest);
                    i.At = new Vector3(x + w / 2f, 0f, z + i.Size.z / 2f);   // their fronts in line
                    x += w + Gap;
                }
                z += deep + 2f * Gap;
                row.Clear();
                used = 0f;
            };
            foreach (Item i in items.Where(i => i.Holder != null && i.Problem != "nothing to see").OrderBy(i => i.Size.z))
            {
                float wide = Mathf.Max(i.Size.x, Narrowest);
                if (used > 0f && used + wide > RowWidth) end();
                row.Add(i);
                used += wide + Gap;
            }
            if (row.Count > 0) end();
            float half = Mathf.Max(RunwayLength / 2f + 10f, RowWidth / 2f + 30f), depth = z + 10f;

            float top = float.MinValue, low = float.MaxValue;
            for (float a = 0f; a <= depth + 1f; a += 15f)
            for (float b = -half; b <= half + 1f; b += 15f)
            {
                Vector3 p = start + right * b + forward * a;
                float h = Mathf.Max(TdFlight.Field.Height(p.x, p.z), TdFlight.WaterLevel(p.x, p.z));
                top = Mathf.Max(top, h);
                low = Mathf.Min(low, h);
            }
            start.y = top + 0.5f;
            if (top - low > 60f) Log.Warn("[SHOW] the ground here differs by " + (top - low).ToString("0") + " m: the slab stands high; a plain is a better place");
            root.transform.localPosition = start;
            root.transform.localRotation = Quaternion.LookRotation(forward);

            Material asphalt = GamePieces.MaterialOf(prefabs[DalandBase], "AsphaltTarmac"), concrete = GamePieces.MaterialOf(prefabs[DalandBase], "ConcreteBare");
            Material light = GamePieces.MaterialOf(prefabs[KunimitsuBase], "Asphalt"), pale = GamePieces.MaterialOf(prefabs[KunimitsuBase], "ConcreteBareLight");
            foreach (KeyValuePair<string, Material> m in new Dictionary<string, Material> { { "AsphaltTarmac", asphalt }, { "ConcreteBare", concrete }, { "Asphalt", light }, { "ConcreteBareLight", pale } })
                if (!GamePieces.Draws(m.Value))
                {
                    failed++;
                    Log.Warn("[SHOW] runway material " + m.Key + (m.Value == null ? " was not found" : " does not draw: " + (m.Value.shader != null ? m.Value.shader.name : "no shader")));
                }
            Material ground = concrete ?? pale ?? plain;
            placing = new List<Action>
            {
                () => Slab("Slab", new Vector3(0f, 0f, depth / 2f), 0f, 2f * half, depth, 0f, ground, null, 9f, start.y - low + 5f),
                () =>
                {
                    Vector3 middle = new Vector3(0f, 0.05f, 20f + RunwayWidth / 2f);
                    runwayHeading = Mathf.Repeat(root.transform.eulerAngles.y + 90f, 360f);
                    int number = Mathf.RoundToInt(runwayHeading / 10f);
                    if (number == 0) number = 36;
                    int other = number > 18 ? number - 18 : number + 18;
                    Slab("Runway " + number.ToString("00") + "/" + other.ToString("00"), middle, 90f, RunwayWidth, RunwayLength, 0.05f, asphalt ?? ground,
                         RunwayMesh.Marks(RunwayLength, RunwayWidth, number, other), 9.3f, 0.5f);
                    runwayStart = start + right * (-RunwayLength / 2f + 25f) + forward * middle.z + Vector3.up * 0.1f;
                },
            };
            Material dirt = Earth(concrete, "Rocky_Dirt_6", Color.white), grass = Earth(concrete, "Grass_Dry_7", Color.white);
            KeyValuePair<string, Material>[] kinds =
            {
                new KeyValuePair<string, Material>("Light asphalt", light), new KeyValuePair<string, Material>("Dark asphalt", asphalt), new KeyValuePair<string, Material>("Concrete", pale),
                new KeyValuePair<string, Material>("Dirt", dirt), new KeyValuePair<string, Material>("Grass", grass),
            };
            for (int k = 0; k < kinds.Length; k++)
            {
                int n = k;
                placing.Add(() =>
                {
                    if (kinds[n].Value == null) return;
                    Vector3 at = new Vector3((n - 2) * 80f, 0.05f, samples + 12.5f);
                    GameObject go = Slab(kinds[n].Key, at, 90f, 25f, 66f, 0f, kinds[n].Value, null, 9f, 0.5f);
                    if (n >= 3) go.tag = "dirt";   // the wheels' dust and grip
                    Label(kinds[n].Key, at + new Vector3(0f, 4f, 13f), false);
                });
            }
            foreach (Item i in items) placing.Add(() => Place(i));
            next = 0;
            step = Step.Place;
        }

        // The game's ground picture on a plain material (no mirror in it).
        private static Material Earth(Material from, string layer, Color tint)
        {
            TerrainLayer l = TerrainLook.Layers?.FirstOrDefault(t => t.name.IndexOf(layer, StringComparison.OrdinalIgnoreCase) >= 0);
            if (from == null || l == null || l.diffuseTexture == null)
            {
                Log.Info("[SHOW] no ground picture " + layer + " for a sample; there are: " + (TerrainLook.Layers != null ? string.Join(", ", TerrainLook.Layers.Select(t => t.name)) : "none"));
                return null;
            }
            Material m = new Material(from) { name = "SP2TD " + layer };
            m.SetTexture("_BaseMap", l.diffuseTexture);
            if (l.normalMapTexture != null) m.SetTexture("_BumpMap", l.normalMapTexture);
            m.SetTexture("_OcclusionMap", null);
            m.SetColor("_BaseColor", tint);
            m.SetFloat("_Smoothness", 0f);
            made.Add(m);
            return m;
        }

        private static GameObject Slab(string name, Vector3 at, float turn, float width, float length, float lift, Material material, List<RunwayMesh.Mark> marks, float tile, float skirt)
        {
            clock.Restart();
            RunwayMesh r = RunwayMesh.Build(length, width, z => lift, marks ?? new List<RunwayMesh.Mark>(), tile, skirt);
            GameObject go = new GameObject(name);
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = at;
            go.transform.localRotation = Quaternion.Euler(0f, turn, 0f);
            go.layer = GamePieces.RoadLayer;

            Mesh mesh = new Mesh { name = "SP2TD " + name };
            if (r.Vertices.Length / 3 > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(Points(r.Vertices));
            Vector2[] uv = new Vector2[r.Uvs.Length / 2];
            for (int k = 0; k < uv.Length; k++) uv[k] = new Vector2(r.Uvs[2 * k], r.Uvs[2 * k + 1]);
            mesh.SetUVs(0, uv);
            List<Material> materials = new List<Material> { material };
            mesh.subMeshCount = r.Paint.Length > 0 ? 2 : 1;
            mesh.SetTriangles(r.Surface.Concat(r.Skirt).ToArray(), 0);
            if (r.Paint.Length > 0)
            {
                mesh.SetTriangles(r.Paint, 1);
                Material paint = material != null ? new Material(material) { name = "SP2TD runway paint" } : null;
                if (paint != null)
                {
                    paint.SetColor("_BaseColor", new Color(1.7f, 1.7f, 1.65f));   // the asphalt's picture is grey: worn paint
                    made.Add(paint);
                }
                materials.Add(paint);
            }
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterials = materials.ToArray();

            Mesh floor = new Mesh { name = "SP2TD " + name + " collider" };
            floor.SetVertices(Points(r.BaseVertices));
            floor.SetTriangles(r.BaseTriangles, 0);
            go.AddComponent<MeshCollider>().sharedMesh = floor;
            made.Add(mesh);
            made.Add(floor);
            Log.Info("[SHOW] " + name + ": " + Text(length) + " x " + Text(width) + " m, " + (r.Surface.Length + r.Paint.Length + r.Skirt.Length) / 3 + " triangles, material " +
                     (material != null ? material.name : "NONE") + ", " + clock.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
            return go;
        }

        private static Vector3[] Points(float[] v)
        {
            Vector3[] p = new Vector3[v.Length / 3];
            for (int k = 0; k < p.Length; k++) p[k] = new Vector3(v[3 * k], v[3 * k + 1], v[3 * k + 2]);
            return p;
        }

        private static void PlaceNext()
        {
            if (next < placing.Count)
            {
                placing[next++]();
                return;
            }
            step = Step.Done;
            failed += items.Count(i => i.Problem != null);
            Log.Info("[SHOW] pieces: " + items.Count + " tried, " + items.Count(i => i.Problem == null) + " fine" +
                     (items.Any(i => i.Problem != null) ? "; with problems: " + string.Join(", ", items.Where(i => i.Problem != null).Select(i => i.Name)) : "") + "; " +
                     (whole.ElapsedMilliseconds / 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " s in all");
        }

        private static void Place(Item i)
        {
            int triangles = 0, colliders = 0, renderers = 0;
            if (i.Holder != null)
            {
                clock.Restart();
                try
                {
                    i.Holder.transform.SetParent(root.transform, false);
                    i.Holder.transform.localPosition = i.At;
                }
                catch (Exception e)
                {
                    i.Problem = e.GetType().Name + ": " + e.Message;
                }
                i.Ms += clock.Elapsed.TotalMilliseconds;
                foreach (MeshFilter f in i.Holder.GetComponentsInChildren<MeshFilter>(true))
                    if (f.sharedMesh != null)
                        for (int s = 0; s < f.sharedMesh.subMeshCount; s++) triangles += (int)f.sharedMesh.GetIndexCount(s) / 3;
                colliders = i.Holder.GetComponentsInChildren<Collider>(true).Count(c => !c.isTrigger);
                renderers = i.Holder.GetComponentsInChildren<Renderer>(true).Length;
                Label(i.Name + "\n" + Text(i.Size.x) + " x " + Text(i.Size.z) + " m, " + Text(i.Size.y) + " m high", i.At + new Vector3(0f, i.Size.y + 3f, -i.Size.z / 2f), i.Problem != null);
            }
            string line = "[SHOW] " + i.Name + ": " + Text(i.Size.x) + " x " + Text(i.Size.z) + " x " + Text(i.Size.y) + " m, " + triangles + " triangles in all levels, " + renderers +
                          " part(s), " + colliders + " collider(s), " + i.Ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms" + (i.Notes.Count > 0 ? "; " + string.Join("; ", i.Notes) : "");
            if (i.Problem != null) Log.Warn(line + "; PROBLEM: " + i.Problem);
            else Log.Info(line);
        }

        private static string Text(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        private static void Label(string text, Vector3 at, bool red)
        {
            GameObject go = new GameObject("label");
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = at + Vector3.up * 2.5f;
            TMPro.TextMeshPro t = go.AddComponent<TMPro.TextMeshPro>();
            t.text = text;
            t.fontSize = 22f;
            if (red) t.color = new Color(1f, 0.3f, 0.25f);
            t.alignment = TMPro.TextAlignmentOptions.Bottom;
            t.textWrappingMode = TMPro.TextWrappingModes.NoWrap;
        }

        // The aircraft on the start of the test runway.
        public static void GoToRunway()
        {
            if (root == null || step != Step.Done)
            {
                Log.Info("[SHOW] open the airport pieces first and wait until they are up");
                return;
            }
            Teleport.PutDown(runwayStart, runwayHeading);
        }

        public static void Close()
        {
            if (root != null) UnityEngine.Object.Destroy(root);
            if (staging != null) UnityEngine.Object.Destroy(staging);
            foreach (UnityEngine.Object o in made)
                if (o != null) UnityEngine.Object.Destroy(o);
            made.Clear();
            GamePieces.Forget();
            items.Clear();
            prefabs.Clear();
            placing = null;
            request = null;
            plain = null;
            root = staging = null;
        }
    }
}
