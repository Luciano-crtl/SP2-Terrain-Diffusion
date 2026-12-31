using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Assets.Scripts.Environment;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // The buildings of the villages and cities in the flight, square by square (Villages.Square): the whole thing (HouseMesh, with collision) near the
    // camera, plain shapes farther away. A square is made by a worker from the ground in memory and made again when finer ground arrives.
    internal static class Houses
    {
        private const float Look = 0.5f, Leave = 1.12f;
        private const int Workers = 2;

        // One of a square's two looks.
        private sealed class Face
        {
            public GameObject Root, Walls;
            public Mesh Seen, Solid;
            public Task<HouseMesh> Making;
            public double Ground = double.NaN, MakingFrom;     // what the ground was like that it is made for
            public float NotBefore;
            public List<HouseMesh.Stood> Stands;
            public int Triangles;
        }

        private sealed class State
        {
            public Villages.Square Square;
            public readonly Face Near = new Face(), Far = new Face();
            public float Distance;
            public double Like = double.NaN;
            public float NextLike;        // when to look at the ground again: not all squares at once
        }

        private static readonly Dictionary<Vector2, State> squares = new Dictionary<Vector2, State>();
        private static readonly List<Vector2> gone = new List<Vector2>();
        private static Villages known = Villages.Empty;
        private static Material[] materials;
        private static Material plain;
        private static float nextLook;
        private static bool stopped, told;
        private static int built;
        private static double worstMs;
        private static RoadWater waters;

        public static string Status
        {
            get
            {
                if (stopped) return "stopped by an error (see the log)";
                if (!TdConfig.BuildingsEnabled.Value) return "off";
                if (materials == null) return known.Count > 0 ? "loading" : "none known here";
                int near = squares.Values.Count(s => On(s.Near)), far = squares.Values.Count(s => On(s.Far));
                int waiting = squares.Values.Count(s => On(s.Near) && s.Near.Walls != null && !s.Near.Walls.activeSelf);
                return known.Count + " known; " + near + " square(s) in full, " + far + " plain" + (waiting > 0 ? ", " + waiting + " without collision until your aircraft leaves" : "");
            }
        }

        private static bool On(Face f) => f.Root != null && f.Root.activeSelf;

        // ---- every frame --------------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            if (stopped) return;
            try
            {
                if (!TdConfig.BuildingsEnabled.Value)
                {
                    if (squares.Count > 0) Drop();
                    return;
                }
                if (known != Villages.Known) Learn(Villages.Known);
                if (known.Count == 0) return;
                if (materials == null && !Load()) return;
                Night();
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera, aircraft);
                }
                Put();
            }
            catch (Exception e)
            {
                Log.Error("[HOUSES] the buildings stopped: " + e);
                Drop();
                stopped = true;
            }
        }

        // Another region's villages came: the squares that are the same go on standing.
        private static void Learn(Villages now)
        {
            known = now;
            Dictionary<Vector2, Villages.Square> all = new Dictionary<Vector2, Villages.Square>();
            foreach (Villages.Square q in now.Squares) all[new Vector2(q.X, q.Z)] = q;
            gone.Clear();
            foreach (KeyValuePair<Vector2, State> kv in squares)
            {
                Villages.Square old = kv.Value.Square;
                if (all.TryGetValue(kv.Key, out Villages.Square q) && q.Y == old.Y && q.Houses.Length == old.Houses.Length) kv.Value.Square = q;
                else gone.Add(kv.Key);
            }
            foreach (Vector2 k in gone) Remove(k);
            nextLook = 0f;
        }

        private static void Survey(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            StreamField field = ground.Field as StreamField;
            if (field == null) return;
            float far = TdConfig.BuildingsKm.Value * 1000f, near = Mathf.Min(far, TdConfig.BuildingsNearKm.Value * 1000f);
            foreach (Villages.Square q in known.Squares)
            {
                float d = Mathf.Max(0f, Mathf.Sqrt((q.X - camera.x) * (q.X - camera.x) + (q.Z - camera.y) * (q.Z - camera.y)) - 0.5f * Villages.Square.Size);
                Vector2 key = new Vector2(q.X, q.Z);
                if (squares.TryGetValue(key, out State s)) s.Distance = d;
                else if (d < far) squares[key] = new State { Square = q, Distance = d };
            }
            gone.Clear();
            foreach (KeyValuePair<Vector2, State> kv in squares)
                if (kv.Value.Distance > far * Leave) gone.Add(kv.Key);
            foreach (Vector2 k in gone) Remove(k);

            int making = squares.Values.Sum(s => (s.Near.Making != null ? 1 : 0) + (s.Far.Making != null ? 1 : 0));
            foreach (State s in squares.Values.OrderBy(s => s.Distance))
            {
                if (Time.unscaledTime >= s.NextLike)
                {
                    s.NextLike = Time.unscaledTime + UnityEngine.Random.Range(1f, 2f);
                    s.Like = Like(field, s.Square);
                }
                if (s.Distance > near * Leave) Free(s.Near);
                Arrange(s, Drawn(ground, s.Square));
                if (s.Near.Walls != null && !s.Near.Walls.activeSelf && !Occupied(s, aircraft)) s.Near.Walls.SetActive(true);
                if (double.IsNaN(s.Like)) continue;
                bool full = s.Distance < near || s.Near.Root != null;
                making += Start(ground, field, s, full ? s.Near : s.Far, !full, making, aircraft);
                if (full && s.Near.Root != null) making += Start(ground, field, s, s.Far, true, making, null);    // for when the camera leaves
            }
        }

        // The full one if there is one, else the plain one, and only where the ground on screen is fine enough: coarser, it may be metres off.
        private static void Arrange(State s, bool drawn)
        {
            if (s.Near.Root != null && s.Near.Root.activeSelf != drawn) s.Near.Root.SetActive(drawn);
            if (s.Far.Root != null && s.Far.Root.activeSelf != (drawn && s.Near.Root == null)) s.Far.Root.SetActive(drawn && s.Near.Root == null);
        }

        private static int Start(Streamer ground, StreamField field, State s, Face f, bool far, int making, Vector3? aircraft)
        {
            if (f.Making != null || making >= Workers || f.Ground.Equals(s.Like) || Time.unscaledTime < f.NotBefore) return 0;
            Villages.Square q = s.Square;
            // Not under or beside an aircraft that stands there.
            if (f.Root != null && aircraft.HasValue && Mathf.Max(Mathf.Abs(aircraft.Value.x - q.X), Mathf.Abs(aircraft.Value.z - q.Z)) < 0.5f * Villages.Square.Size + 60f &&
                aircraft.Value.y - field.Height(aircraft.Value.x, aircraft.Value.z) < 40f) return 0;
            f.MakingFrom = s.Like;
            RoadWater water = Water();
            f.Making = Task.Run(() => HouseMesh.Build(q, far, field.Lowest, field.Highest, water.Level));
            return 1;
        }

        private static readonly Vector2[] Spots = { Vector2.zero, new Vector2(-0.45f, -0.45f), new Vector2(0.45f, -0.45f), new Vector2(-0.45f, 0.45f), new Vector2(0.45f, 0.45f) };

        private static bool Drawn(Streamer ground, Villages.Square q)
        {
            foreach (Vector2 p in Spots)
                if (float.IsNaN(ground.DrawnHeight(q.X + p.x * Villages.Square.Size, q.Z + p.y * Villages.Square.Size))) return false;
            return true;
        }

        // A number that changes when other ground is in memory there; NaN where there is none.
        private static double Like(StreamField field, Villages.Square q)
        {
            double sum = 0.0;
            foreach (Vector2 p in Spots)
            {
                float x = q.X + p.x * Villages.Square.Size, z = q.Z + p.y * Villages.Square.Size;
                sum = 1.7 * sum + field.Lowest(x, z) + 3.1 * field.Highest(x, z);
            }
            return sum;
        }

        private static RoadWater Water()
        {
            string folder = Path.Combine(WorldStore.FolderOf(TdFlight.World.Id), "blocks");
            if (waters == null || waters.Folder != folder) waters = new RoadWater(folder);
            return waters;
        }

        // One finished square a frame.
        private static void Put()
        {
            foreach (State s in squares.Values)
                if (Finish(s, s.Near, false) || Finish(s, s.Far, true)) return;
        }

        private static bool Finish(State s, Face f, bool far)
        {
            if (f.Making == null || !f.Making.IsCompleted) return false;
            Task<HouseMesh> job = f.Making;
            f.Making = null;
            nextLook = Mathf.Min(nextLook, Time.unscaledTime + 0.1f);     // on with the next ones
            if (job.IsFaulted) throw job.Exception.GetBaseException();
            if (job.Result == null)        // its ground is not all there yet
            {
                f.NotBefore = Time.unscaledTime + 3f;
                s.NextLike = 0f;
                return false;
            }
            f.Ground = f.MakingFrom;
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            Show(s, f, job.Result, far);
            worstMs = Math.Max(worstMs, clock.Elapsed.TotalMilliseconds);
            built++;
            if (!told || built % 200 == 0)
            {
                told = true;
                Log.Info("[HOUSES] " + built + " square(s) built, the slowest " + worstMs.ToString("0.0", CultureInfo.InvariantCulture) + " ms on the main thread; this one: " + job.Result.Count + " of " +
                         s.Square.Houses.Length + " building(s), " + f.Triangles + " triangles" + (far ? ", plain" : ""));
            }
            job.Result.Recycle();
            return true;
        }

        // ---- meshes --------------------------------------------------------------------------------------------------------------------------------

        private static readonly VertexAttributeDescriptor[] NearLayout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position), new VertexAttributeDescriptor(VertexAttribute.Normal), new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2), new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
        };

        private static readonly VertexAttributeDescriptor[] FarLayout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position), new VertexAttributeDescriptor(VertexAttribute.Normal), new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
        };

        private const MeshUpdateFlags Quick = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;

        private static void Show(State s, Face f, HouseMesh m, bool far)
        {
            bool fresh = f.Root == null, active = !fresh && f.Root.activeSelf;
            Free(f);
            f.Ground = f.MakingFrom;
            f.Stands = m.Stands.ToList();
            f.Triangles = m.Indices.Count / 3;
            if (fresh) nextLook = 0f;            // seen once the ground on screen there is known to be fine enough
            f.Root = new GameObject("SP2TD buildings" + (far ? " (plain)" : ""));
            f.Root.transform.SetParent(TdFlight.Root.transform, false);
            f.Root.transform.localPosition = new Vector3(s.Square.X, s.Square.Y, s.Square.Z);
            f.Root.SetActive(active);
            if (m.Indices.Count == 0) return;

            Bounds bounds = new Bounds();
            bounds.SetMinMax(new Vector3(m.Low[0], m.Low[1], m.Low[2]), new Vector3(m.High[0], m.High[1], m.High[2]));
            Mesh mesh = f.Seen = new Mesh { name = "SP2TD buildings" };
            mesh.SetVertexBufferParams(m.Points, far ? FarLayout : NearLayout);
            mesh.SetVertexBufferData(m.Data, 0, 0, m.Data.Count, 0, Quick);
            mesh.SetIndexBufferParams(m.Indices.Count, IndexFormat.UInt32);
            mesh.SetIndexBufferData(m.Indices, 0, 0, m.Indices.Count, Quick);
            List<Material> used = new List<Material>();
            int at = 0, sub = 0;
            mesh.subMeshCount = m.Triangles.Count(t => t.Count > 0);
            for (int k = 0; k < HouseMesh.Parts; k++)
            {
                int n = m.Triangles[k].Count;
                if (n == 0) continue;
                mesh.SetSubMesh(sub++, new SubMeshDescriptor(at, n) { bounds = bounds, vertexCount = m.Points }, Quick);
                used.Add(far ? plain : materials[k]);
                at += n;
            }
            mesh.bounds = bounds;
            mesh.UploadMeshData(true);
            f.Root.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = f.Root.AddComponent<MeshRenderer>();
            r.sharedMaterials = used.ToArray();
            r.shadowCastingMode = far ? ShadowCastingMode.Off : ShadowCastingMode.On;
            if (far || m.SolidTriangles.Count == 0) return;

            f.Solid = new Mesh { name = "SP2TD buildings collider" };
            f.Solid.SetVertexBufferParams(m.SolidVertices.Count / 3, new VertexAttributeDescriptor(VertexAttribute.Position));
            f.Solid.SetVertexBufferData(m.SolidVertices, 0, 0, m.SolidVertices.Count, 0, Quick);
            f.Solid.indexFormat = IndexFormat.UInt32;
            f.Solid.SetTriangles(m.SolidTriangles, 0);
            GameObject solid = new GameObject("Walls") { layer = GamePieces.StructureLayer };
            solid.SetActive(false);      // Survey lets them in
            f.Walls = solid;
            nextLook = 0f;
            solid.transform.SetParent(f.Root.transform, false);
            solid.AddComponent<MeshCollider>().sharedMesh = f.Solid;
        }

        // ---- what comes from the game's files --------------------------------------------------------------------------------------------------------

        private const string Walls = "Environment/Buildings/", Tower = "Flight/Locations/SPN/POIs/POIs Middleton", Factory = "Flight/Locations/SPN/Coughinton/BuildingA_00", Cabin = "Flight/Locations/SPN/POIs/LighthouseCabin";

        // The material of each part: a material by itself, or one found in a prefab; its colour, if not its own; how much of its shine stays.
        private struct Source
        {
            public string Path, Name;
            public float R, G, B, Shine;

            public Source(string path, string name = null, float r = -1f, float g = 0f, float b = 0f, float shine = 1f)
            {
                Path = path;
                Name = name;
                R = r;
                G = g;
                B = b;
                Shine = shine;
            }
        }

        private static readonly Source[] Sources =      // in the order of HouseMesh.Part
        {
            new Source(Walls + "Street_C_01", null, 1f, 0.98f, 0.95f), new Source(Walls + "Facade_C_01", null, 1f, 0.98f, 0.95f),
            new Source(Walls + "Street_C_01", null, 0.95f, 0.8f, 0.56f), new Source(Walls + "Facade_C_01", null, 0.95f, 0.8f, 0.56f),
            new Source(Walls + "Street_C_02", null, 0.72f, 0.67f, 0.63f), new Source(Walls + "Facade_C_02", null, 0.72f, 0.67f, 0.63f),
            new Source(Walls + "Street_C_02", null, 0.95f, 0.65f, 0.5f), new Source(Walls + "Facade_C_02", null, 0.95f, 0.65f, 0.5f),
            new Source(Walls + "Facade_B_02"),
            new Source(Tower, "SidingGreenish", 0.72f, 0.25f, 0.19f, 0.4f), new Source(Tower, "SidingGreenish", 1.1f, 1.08f, 1.04f, 0.4f),
            new Source(Tower, "SidingGreenish", 0.98f, 0.79f, 0.41f, 0.4f), new Source(Tower, "SidingGreenish", 0.5f, 0.62f, 0.74f, 0.4f),
            new Source(Tower, "WoodPlanks", 1f, 0.95f, 0.9f, 0.5f),
            new Source(Factory, "CorrugatedWhite", 0.8f, 0.8f, 0.78f, 0.6f), new Source(Factory, "CorrugatedWhite", 0.46f, 0.48f, 0.5f, 0.6f), new Source(Factory, "CorrugatedWhite", 0.4f, 0.46f, 0.52f, 0.6f),
            new Source(Walls + "Facade_A_01"), new Source(Walls + "Facade_A_02"), new Source(Walls + "Facade_B_01"), new Source(Walls + "Facade_D_01"), new Source(Walls + "Facade_D_02"), new Source(Walls + "Facade_G_01"),
            new Source(Walls + "Street_A_01"), new Source(Walls + "Street_A_02"), new Source(Walls + "Street_B_01"), new Source(Walls + "Street_D_01"), new Source(Walls + "Street_D_02"), new Source(Walls + "Street_G_01"),
            new Source(Walls + "RoofTiles"), new Source(Cabin, "RedRoof", 0.6f, 0.62f, 0.66f, 0.5f),
            new Source(Factory, "CorrugatedWhite", 0.45f, 0.17f, 0.11f, 0.6f), new Source(Factory, "CorrugatedWhite", 0.42f, 0.43f, 0.45f, 0.6f), new Source(Factory, "CorrugatedWhite", 0.24f, 0.34f, 0.28f, 0.6f),
            new Source(Walls + "RooftopGravel"), new Source(Walls + "FacadeTop"), new Source(Tower, "BuildingCastleWall", 1f, 1f, 1f, 0.5f), new Source(Factory, "CorrugatedGate"), new Source(Tower, "WoodBeam"),
        };

        private static readonly Dictionary<string, UnityEngine.Object> loaded = new Dictionary<string, UnityEngine.Object>();
        private static ResourceRequest request;
        private static string asked;

        // One after the other, in the background; true once all are there.
        private static bool Load()
        {
            if (request != null)
            {
                if (!request.isDone) return false;
                loaded[asked] = request.asset;
                request = null;
            }
            foreach (Source s in Sources)
            {
                if (loaded.ContainsKey(s.Path)) continue;
                asked = s.Path;
                request = s.Name == null ? Resources.LoadAsync<Material>(s.Path) : Resources.LoadAsync<GameObject>(s.Path);
                return false;
            }
            Mix();
            return true;
        }

        private static readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();
        private static readonly Dictionary<Material, Color> lamps = new Dictionary<Material, Color>();     // those with windows that shine, and how
        private static bool? dark;

        private static void Mix()
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");      // the same as most of the whole ones, so that both look alike in the shade
            Texture2D dots = new Texture2D(HouseMesh.Parts, 1, TextureFormat.RGBA32, false) { name = "SP2TD colours of buildings", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int k = 0; k < HouseMesh.Parts; k++) dots.SetPixel(k, 0, new Color(HouseMesh.Colours[3 * k], HouseMesh.Colours[3 * k + 1], HouseMesh.Colours[3 * k + 2]));
            dots.Apply(false, true);
            made.Add(dots);
            plain = new Material(shader) { name = "SP2TD buildings far away" };
            plain.SetTexture("_BaseMap", dots);
            plain.SetColor("_BaseColor", Color.white);
            plain.SetFloat("_Smoothness", 0f);
            made.Add(plain);

            Material any = GamePieces.MaterialOf(loaded[Factory] as GameObject, "CorrugatedWhite");
            List<string> missing = new List<string>();
            Material[] all = new Material[HouseMesh.Parts];
            for (int k = 0; k < all.Length; k++)
            {
                Source s = Sources[k];
                Material from = s.Name == null ? loaded[s.Path] as Material : GamePieces.MaterialOf(loaded[s.Path] as GameObject, s.Name);
                bool good = GamePieces.Draws(from);
                if (!good) missing.Add((HouseMesh.Part)k + " (" + (s.Name ?? s.Path) + ")");
                Material m = new Material(good ? from : GamePieces.Draws(any) ? any : plain) { name = "SP2TD " + (HouseMesh.Part)k };
                if (!good) m.SetColor("_BaseColor", new Color(HouseMesh.Colours[3 * k], HouseMesh.Colours[3 * k + 1], HouseMesh.Colours[3 * k + 2]));
                else if (s.R >= 0f) m.SetColor("_BaseColor", new Color(s.R, s.G, s.B));
                if (s.Shine < 1f && m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", m.GetFloat("_Smoothness") * s.Shine);
                if (m.HasProperty("_EmissiveColor") && m.GetColor("_EmissiveColor").maxColorComponent > 0f) lamps[m] = m.GetColor("_EmissiveColor");
                made.Add(m);
                all[k] = m;
            }
            loaded.Clear();
            dark = null;
            materials = all;
            Log.Info("[HOUSES] materials of the buildings: " + (all.Length - missing.Count) + " of " + all.Length + " from the game, " + lamps.Count + " with windows that shine at night" +
                     (missing.Count > 0 ? "; NOT FOUND, painted plain: " + string.Join(", ", missing) : "") + "; far ones drawn with " + shader.name);
        }

        // The windows shine after dark only.
        private static void Night()
        {
            bool now = FlightSceneScript.Instance != null && FlightSceneScript.Instance.Environment != null && FlightSceneScript.Instance.Environment.IsDarkOutside;
            if (dark == now) return;
            dark = now;
            foreach (KeyValuePair<Material, Color> m in lamps) m.Key.SetColor("_EmissiveColor", now ? m.Value : Color.black);
        }

        // ---- for the teleport and the self-test ---------------------------------------------------------------------------------------------------------

        // m from the middle of the player's aircraft to its farthest part, seen from above, and a little.
        public static float Reach()
        {
            FlightScenePlayer player = FlightSceneScript.Instance != null ? FlightSceneScript.Instance.LocalPlayer : null;
            if (player == null) return 2f;
            Bounds b = ((IRepositionable)player).GetBounds().Item1;
            return Mathf.Clamp(Mathf.Sqrt(b.extents.x * b.extents.x + b.extents.z * b.extents.z) + 1f, 2f, 60f);
        }

        // Where the player's aircraft would touch a building it goes to the nearest place where it does not, if there is one within 400 m.
        public static void StepOut(ref float x, ref float z)
        {
            if (stopped || !TdConfig.BuildingsEnabled.Value) return;
            float room = Mathf.Min(Reach(), Villages.Far - 1f);
            Villages all = Villages.Known;
            if (all.Distance(x, z) >= room) return;
            for (float r = 5f; r <= 400f; r += 5f)
            {
                int n = Mathf.CeilToInt(r * 0.8f) + 4;
                for (int k = 0; k < n; k++)
                {
                    float a = 2f * Mathf.PI * k / n, px = x + r * Mathf.Cos(a), pz = z + r * Mathf.Sin(a);
                    if (all.Distance(px, pz) < room) continue;
                    x = px;
                    z = pz;
                    return;
                }
            }
        }

        // m that a silo or a ramp stands out of the plan.
        private static float Beyond(Villages.What kind) => kind == Villages.What.Barn ? 6f : kind == Villages.What.Work || kind == Villages.What.Depot ? 9f : 1f;

        // The player's aircraft stands where these walls are about to come: they wait until it has left, or they would tear it apart.
        private static bool Occupied(State s, Vector3? aircraft)
        {
            Villages.Square q = s.Square;
            if (!aircraft.HasValue || s.Near.Stands == null || Mathf.Max(Mathf.Abs(aircraft.Value.x - q.X), Mathf.Abs(aircraft.Value.z - q.Z)) > 0.5f * Villages.Square.Size + 100f) return false;
            float reach = Reach();
            return s.Near.Stands.Any(h => h.Out == null && aircraft.Value.y - reach < h.Eaves + 15f && q.Houses[h.House].Distance(aircraft.Value.x, aircraft.Value.z) < reach + Beyond(q.Houses[h.House].Kind));
        }

        public sealed class Shown
        {
            public Villages.Square Square;
            public bool Near, Solid;      // Solid: an aircraft meets its walls
            public List<HouseMesh.Stood> Stands;
            public Renderer Picture;
            public int Triangles;
        }

        public static List<Shown> All()
        {
            List<Shown> list = new List<Shown>();
            foreach (State s in squares.Values.OrderBy(s => s.Distance))
                foreach (Face f in new[] { s.Near, s.Far })
                    if (On(f)) list.Add(new Shown { Square = s.Square, Near = f == s.Near, Solid = f.Walls != null && f.Walls.activeSelf, Stands = f.Stands, Picture = f.Root.GetComponent<Renderer>(), Triangles = f.Triangles });
            return list;
        }

        // For a picture: the plain ones in the place of the whole ones, or back.
        public static void Swap(bool plainOnes)
        {
            foreach (State s in squares.Values)
            {
                if (s.Near.Root == null || s.Far.Root == null || !On(s.Near) && !On(s.Far)) continue;
                s.Near.Root.SetActive(!plainOnes);
                s.Far.Root.SetActive(plainOnes);
            }
        }

        // Plain ones where the whole ones should be, and why.
        public static string Lagging()
        {
            float now = Time.unscaledTime;
            return string.Join("; ", squares.Values.Where(s => On(s.Far) && s.Distance < 1000f).OrderBy(s => s.Distance).Take(6).Select(s =>
                (int)s.Square.X + "," + (int)s.Square.Z + " at " + (int)s.Distance + " m: near " + (s.Near.Root == null ? "none" : s.Near.Root.activeSelf ? "on" : "off") + (s.Near.Making != null ? " making" : "") + " ground " + s.Near.Ground +
                " far ground " + s.Far.Ground + " like " + s.Like + " wait " + (s.Near.NotBefore - now) + " next " + (s.NextLike - now)));
        }

        public static bool Busy => TdConfig.BuildingsEnabled.Value && !stopped && known.Count > 0 &&
                                   (materials == null || squares.Values.Any(s => s.Near.Making != null || s.Far.Making != null || s.Distance < 1000f && !double.IsNaN(s.Like) && s.Near.Root == null));

        // ---- going away ------------------------------------------------------------------------------------------------------------------------------------

        private static void Free(Face f)
        {
            if (f.Seen != null) UnityEngine.Object.Destroy(f.Seen);
            if (f.Solid != null) UnityEngine.Object.Destroy(f.Solid);
            if (f.Root != null) UnityEngine.Object.Destroy(f.Root);
            f.Seen = f.Solid = null;
            f.Root = f.Walls = null;
            f.Stands = null;
            f.Ground = double.NaN;
        }

        private static void Remove(Vector2 k)
        {
            Free(squares[k].Near);
            Free(squares[k].Far);
            squares.Remove(k);
        }

        private static void Drop()
        {
            foreach (Vector2 k in squares.Keys.ToList()) Remove(k);
            nextLook = 0f;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            Drop();
            foreach (UnityEngine.Object m in made)
                if (m != null) UnityEngine.Object.Destroy(m);
            made.Clear();
            lamps.Clear();
            loaded.Clear();
            request = null;
            materials = null;
            plain = null;
            dark = null;
            known = Villages.Empty;
            waters = null;
            stopped = told = false;
            built = 0;
            worstMs = 0.0;
        }
    }
}
