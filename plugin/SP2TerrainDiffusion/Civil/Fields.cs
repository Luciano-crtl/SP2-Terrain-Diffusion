using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Vegetation;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // The farmland in the flight, square by square (Farms.Square): a sheet for each crop on the ground as it is drawn there, made by a worker and made again when
    // finer ground appears; near the camera also fences, vines and sprinklers. Nothing of it stops an aircraft. The plants, trees and cattle are TreePlanter's.
    internal static class Fields
    {
        private const float Look = 0.4f, Leave = 1.12f, ThingsNear = 1000f, ThingsLeave = 1300f;
        private const int Workers = 2;

        private sealed class State
        {
            public Farms.Square Square;
            public GameObject Root, Sheet, Things;
            public Mesh Seen, Thin;
            public Task<FieldMesh> Making;
            public double Ground = double.NaN, MakingFrom;    // what the ground was like that it is made for
            public int Level, MakingLevel;
            public bool WithThings, MakingThings;
            public float Distance, NotBefore;
            public int Triangles, Lost;
        }

        public static int Version { get; private set; }       // goes up when Farms.Shown changes

        private static readonly Dictionary<Vector2, State> squares = new Dictionary<Vector2, State>();
        private static readonly List<Vector2> gone = new List<Vector2>();
        private static Task<TreeTextures.Picture[]> painting;
        private static TreeTextures.Picture[] pictures;
        private static readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();
        private static Material[] materials;                  // the crops' and then the thin things'
        private static float nextLook;
        private static bool stopped, told;
        private static int built;
        private static double worstMs, workMs;
        private static RoadWater waters;

        public static string Status
        {
            get
            {
                if (stopped) return "stopped by an error (see the log)";
                if (!TdConfig.FarmsEnabled.Value) return "off";
                Farms f = Farms.Shown;
                return f.Estates.Count + " known, " + f.Km2.ToString("#,0", CultureInfo.InvariantCulture) + " km2 of fields; " + squares.Values.Count(On) + " square(s) in view";
            }
        }

        private static bool On(State s) => s.Root != null && s.Root.activeSelf;

        // ---- every frame --------------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera)
        {
            if (stopped) return;
            try
            {
                Farms now = TdConfig.FarmsEnabled.Value ? Farms.Known : Farms.Empty;
                if (now != Farms.Shown) Learn(ground, now);
                if (now.Count == 0 || !Paint()) return;
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera);
                }
                Put();
                if (Camera.main != null) Lift(Camera.main);
            }
            catch (Exception e)
            {
                Log.Error("[FARMS] the fields stopped: " + e);
                Drop();
                stopped = true;
            }
        }

        // Another region's farms came: the squares that are the same stay until they are made again (its roads may cross them).
        private static void Learn(Streamer ground, Farms now)
        {
            Farms old = Farms.Shown;
            Farms.Shown = now;
            Version++;
            ground.FarmsChanged(old, now);
            Dictionary<Vector2, Farms.Square> all = new Dictionary<Vector2, Farms.Square>();
            foreach (Farms.Square q in now.Squares) all[new Vector2(q.X, q.Z)] = q;
            gone.Clear();
            foreach (KeyValuePair<Vector2, State> kv in squares)
            {
                if (!all.TryGetValue(kv.Key, out Farms.Square q)) gone.Add(kv.Key);
                else
                {
                    kv.Value.Square = q;
                    kv.Value.Ground = double.NaN;
                }
            }
            foreach (Vector2 k in gone) Remove(k);
            nextLook = 0f;
        }

        private static void Survey(Streamer ground, Vector2 camera)
        {
            StreamField field = ground.Field as StreamField;
            if (field == null) return;
            float far = TdConfig.FarmsKm.Value * 1000f;
            foreach (Farms.Square q in Farms.Shown.Squares)
            {
                float dx = Mathf.Max(0f, Mathf.Abs(q.X - camera.x) - 0.5f * q.Size), dz = Mathf.Max(0f, Mathf.Abs(q.Z - camera.y) - 0.5f * q.Size);
                if (dx > far * Leave || dz > far * Leave) continue;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                Vector2 key = new Vector2(q.X, q.Z);
                if (!squares.ContainsKey(key) && d < far) squares[key] = new State { Square = q };
            }
            gone.Clear();
            foreach (KeyValuePair<Vector2, State> kv in squares)
            {
                Farms.Square q = kv.Value.Square;
                float dx = Mathf.Max(0f, Mathf.Abs(q.X - camera.x) - 0.5f * q.Size), dz = Mathf.Max(0f, Mathf.Abs(q.Z - camera.y) - 0.5f * q.Size);
                kv.Value.Distance = Mathf.Sqrt(dx * dx + dz * dz);
                if (kv.Value.Distance > far * Leave) gone.Add(kv.Key);
            }
            foreach (Vector2 k in gone) Remove(k);

            int making = squares.Values.Count(s => s.Making != null);
            foreach (State s in squares.Values.OrderBy(s => s.Distance))
            {
                Farms.Square q = s.Square;
                int level = ground.DrawnLevel(q.X, q.Z);
                bool drawn = level != Streamer.NotDrawn, things = s.Distance < (s.WithThings ? ThingsLeave : ThingsNear);
                if (s.Root != null && s.Root.activeSelf != drawn) s.Root.SetActive(drawn);
                if (s.Things != null && s.Things.activeSelf != things) s.Things.SetActive(things);
                if (!drawn || s.Making != null || making >= Workers || Time.unscaledTime < s.NotBefore) continue;
                level = Math.Max(level, -2);
                double like = Like(field, q, level);
                if (double.IsNaN(like) || like.Equals(s.Ground) && level == s.Level && (s.WithThings || !things)) continue;
                s.MakingFrom = like;
                s.MakingLevel = level;
                s.MakingThings = things;
                RoadNet roads = Roads.Net;
                Villages villages = Villages.Known;
                RoadWater water = Water();
                int cells = Mathf.Max(1, Mathf.RoundToInt(q.Size / BlockTerrain.Spacing)) << -level;
                s.Making = Task.Run(() =>
                {
                    System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                    FieldMesh m = FieldMesh.Build(q, cells, (x, z) => field.AtLevel(x, z, level), (x, z) => Dry(field, water, level, x, z), roads, villages, things);
                    workMs = Math.Max(workMs, clock.Elapsed.TotalMilliseconds);
                    return m;
                });
                making++;
            }
        }

        public const float BankRoom = 9f;     // m of wild ground beside a river, where bushes and trees of the bank stand

        // m away from water, as far as its height over it tells.
        private static float Dry(StreamField field, RoadWater water, int level, float x, float z)
        {
            float w = level < 0 ? field.FineWater(x, z) : float.NaN;
            if (float.IsNaN(w))
            {
                float wet = water.Wet(x, z), room = water.FromRivers(x, z) - BankRoom;
                return wet > 0f ? Mathf.Min((0.3f - wet) * BlockTerrain.Spacing, room) : room;
            }
            float h = field.AtLevel(x, z, level);
            return float.IsNaN(h) ? 100f : (h - w - 0.4f) * 5f;
        }

        // A number that changes when other ground is in memory there; NaN where there is none.
        private static double Like(StreamField field, Farms.Square q, int level)
        {
            double sum = level;
            for (int k = 0; k < 9; k++) sum = 1.7 * sum + field.AtLevel(q.X + (k % 3 - 1) * 0.49f * q.Size, q.Z + (k / 3 - 1) * 0.49f * q.Size, level);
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
            {
                if (s.Making == null || !s.Making.IsCompleted) continue;
                Task<FieldMesh> job = s.Making;
                s.Making = null;
                nextLook = Mathf.Min(nextLook, Time.unscaledTime + 0.05f);
                if (job.IsFaulted) throw job.Exception.GetBaseException();
                FieldMesh m = job.Result;
                if (m == null)       // its ground is not all there yet
                {
                    s.NotBefore = Time.unscaledTime + 2f;
                    continue;
                }
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                Show(s, m);
                worstMs = Math.Max(worstMs, clock.Elapsed.TotalMilliseconds);
                built++;
                if (!told || built % 300 == 0)
                {
                    told = true;
                    Log.Info("[FARMS] " + built + " square(s) of fields built, the slowest " + worstMs.ToString("0.0", CultureInfo.InvariantCulture) + " ms on the main thread and " +
                             workMs.ToString("0", CultureInfo.InvariantCulture) + " ms off it; this one: " + s.Square.Fields.Length + " field(s), " + s.Triangles + " triangles");
                }
                m.Recycle();
                return;
            }
        }

        // ---- meshes --------------------------------------------------------------------------------------------------------------------------------

        private static readonly VertexAttributeDescriptor[] Layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position), new VertexAttributeDescriptor(VertexAttribute.Normal),
            new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4), new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
        };

        private const MeshUpdateFlags Quick = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;

        private static void Show(State s, FieldMesh m)
        {
            Free(s);
            s.Ground = s.MakingFrom;
            s.Level = s.MakingLevel;
            s.WithThings = s.MakingThings;
            s.Lost = m.Lost;
            s.Root = new GameObject("SP2TD fields");
            s.Root.transform.SetParent(TdFlight.Root.transform, false);
            s.Root.transform.localPosition = new Vector3(s.Square.X, m.Y, s.Square.Z);
            Bounds bounds = new Bounds();
            bounds.SetMinMax(new Vector3(m.Low[0], m.Low[1], m.Low[2]), new Vector3(m.High[0], m.High[1], m.High[2]));
            s.Seen = Make(m.Sheets, 0, bounds, "Crops", s.Root, out s.Sheet, ref s.Triangles);
            s.Thin = Make(m.Things, Farms.Crops, bounds, "Fences and vines", s.Root, out s.Things, ref s.Triangles);
        }

        private static Mesh Make(FieldMesh.Part[] parts, int first, Bounds bounds, string name, GameObject root, out GameObject on, ref int triangles)
        {
            on = null;
            int points = parts.Sum(p => p.Points), indices = parts.Sum(p => p.Indices.Count);
            if (indices == 0) return null;
            Mesh mesh = new Mesh { name = "SP2TD " + name };
            mesh.SetVertexBufferParams(points, Layout);
            mesh.SetIndexBufferParams(indices, IndexFormat.UInt32);
            mesh.subMeshCount = parts.Count(p => p.Indices.Count > 0);
            List<Material> used = new List<Material>();
            int v = 0, i = 0;
            for (int k = 0; k < parts.Length; k++)
            {
                FieldMesh.Part p = parts[k];
                if (p.Indices.Count == 0) continue;
                mesh.SetVertexBufferData(p.Data, 0, v * FieldMesh.Width, p.Data.Count, 0, Quick);
                mesh.SetIndexBufferData(p.Indices, 0, i, p.Indices.Count, Quick);
                mesh.SetSubMesh(used.Count, new SubMeshDescriptor(i, p.Indices.Count) { baseVertex = v, firstVertex = v, vertexCount = p.Points, bounds = bounds }, Quick);
                used.Add(materials[first + k]);
                v += p.Points;
                i += p.Indices.Count;
            }
            mesh.bounds = bounds;
            mesh.UploadMeshData(true);
            triangles += indices / 3;
            on = new GameObject(name);
            on.transform.SetParent(root.transform, false);
            on.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = on.AddComponent<MeshRenderer>();
            r.sharedMaterials = used.ToArray();
            r.shadowCastingMode = first > 0 ? ShadowCastingMode.On : ShadowCastingMode.Off;
            return mesh;
        }

        // What is seen rises with the distance by as much as the ground on screen may be off, as the roads do.
        public static void Lift(Camera eye)
        {
            float pixel = 2f * Mathf.Tan(eye.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1, Screen.height) * TdConfig.RoadPixelError.Value;
            Vector3 at = eye.transform.position;
            foreach (State s in squares.Values)
            {
                if (s.Sheet == null) continue;
                float up = Mathf.Max(0f, (at - s.Root.transform.position).magnitude - 0.7f * s.Square.Size - 150f) * pixel;
                if (Mathf.Abs(s.Sheet.transform.localPosition.y - up) > 0.02f) s.Sheet.transform.localPosition = new Vector3(0f, up, 0f);
            }
        }

        // ---- materials -------------------------------------------------------------------------------------------------------------------------------

        private const int PictureSize = 512;

        // Drawn by a worker, then handed to the graphics card one a frame. True once all are there.
        private static bool Paint()
        {
            if (materials != null) return true;
            if (painting == null)
            {
                painting = Task.Run(() =>
                {
                    TreeTextures.Picture[] all = new TreeTextures.Picture[Farms.Crops + 3];
                    Parallel.For(0, all.Length, new ParallelOptions { MaxDegreeOfParallelism = 2 },
                        k => all[k] = k < Farms.Crops ? CropArt.Above((Crop)k, PictureSize) : CropArt.Thing((FieldMesh.Thin)(k - Farms.Crops), 128));
                    return all;
                });
                return false;
            }
            if (pictures == null)
            {
                if (!painting.IsCompleted) return false;
                if (painting.IsFaulted) throw painting.Exception.GetBaseException();
                pictures = painting.Result;
            }
            string used = "Universal Render Pipeline/Particles/Simple Lit";     // it multiplies the vertices' colours; the tiles' skirts are drawn with it too
            Shader shader = Shader.Find(used) ?? Shader.Find(used = "Universal Render Pipeline/Lit");
            int done = made.Count / 2;
            if (done < pictures.Length)
            {
                TreeTextures.Picture p = pictures[done];
                string name = "SP2TD " + (done < Farms.Crops ? ((Crop)done).ToString() : ((FieldMesh.Thin)(done - Farms.Crops)).ToString());
                Texture2D t = new Texture2D(p.Width, p.Height, TextureFormat.RGBA32, p.Mips.Length, false) { name = name, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 8 };
                for (int m = 0; m < p.Mips.Length && m < t.mipmapCount; m++) t.SetPixelData(p.Mips[m], m);
                t.Compress(false);
                t.Apply(false, true);
                Material c = new Material(shader) { name = name };
                c.SetTexture("_BaseMap", t);
                c.SetColor("_BaseColor", Color.white);
                c.SetFloat("_Smoothness", 0f);
                c.SetFloat("_Cull", done == Farms.Crops + (int)FieldMesh.Thin.Metal || done == Farms.Crops + (int)FieldMesh.Thin.Fence ? 0f : 2f);
                made.Add(t);
                made.Add(c);
                return false;
            }
            materials = made.OfType<Material>().ToArray();
            pictures = null;
            painting = null;
            Log.Info("[FARMS] " + materials.Length + " pictures of crops drawn; fields use " + used);
            return true;
        }

        // ---- for the self-test -------------------------------------------------------------------------------------------------------------------------

        public sealed class Shown
        {
            public Farms.Square Square;
            public int Level, Triangles, Lost;
            public bool Things;
            public Renderer Sheet;
        }

        public static List<Shown> All() => squares.Values.Where(On).OrderBy(s => s.Distance).Select(s => new Shown
        {
            Square = s.Square, Level = s.Level, Triangles = s.Triangles, Lost = s.Lost, Things = s.Things != null && s.Things.activeSelf, Sheet = s.Sheet != null ? s.Sheet.GetComponent<Renderer>() : null,
        }).ToList();

        // The square's sheets made once more, for the test to look at.
        public static FieldMesh Again(Streamer ground, Shown s)
        {
            StreamField field = (StreamField)ground.Field;
            RoadWater water = Water();
            int cells = Mathf.Max(1, Mathf.RoundToInt(s.Square.Size / BlockTerrain.Spacing)) << -s.Level;
            return FieldMesh.Build(s.Square, cells, (x, z) => field.AtLevel(x, z, s.Level), (x, z) => Dry(field, water, s.Level, x, z), Roads.Net, Villages.Known, false);
        }

        public static bool Busy => TdConfig.FarmsEnabled.Value && !stopped && Farms.Known.Count > 0 && (materials == null || Farms.Shown != Farms.Known || squares.Values.Any(s => s.Making != null || s.Root == null && s.Distance < 2000f));

        // ---- going away ------------------------------------------------------------------------------------------------------------------------------------

        private static void Free(State s)
        {
            if (s.Seen != null) UnityEngine.Object.Destroy(s.Seen);
            if (s.Thin != null) UnityEngine.Object.Destroy(s.Thin);
            if (s.Root != null) UnityEngine.Object.Destroy(s.Root);
            s.Seen = s.Thin = null;
            s.Root = s.Sheet = s.Things = null;
            s.Triangles = 0;
        }

        private static void Remove(Vector2 k)
        {
            Free(squares[k]);
            squares.Remove(k);
        }

        private static void Drop()
        {
            foreach (State s in squares.Values) Free(s);
            squares.Clear();
            nextLook = 0f;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            Drop();
            Farms.Shown = Farms.Empty;
            foreach (UnityEngine.Object o in made) UnityEngine.Object.Destroy(o);
            made.Clear();
            materials = null;
            pictures = null;
            painting = null;
            waters = null;
            stopped = told = false;
            built = 0;
            worstMs = workMs = 0.0;
        }
    }
}
