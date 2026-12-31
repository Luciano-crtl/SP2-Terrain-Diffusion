using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Assets.Scripts;
using Assets.Scripts.Flight.Events;
using GPUInstancerPro;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // The trees around the camera: the game's models (TreeModels) drawn by the game's GPU Instancer, planted in squares of 480 m (TreePlanter)
    // on worker threads. When the squares change, a worker puts every tree in one list a model and the main thread hands the lists to the
    // graphics card. No colliders yet. Everything of the instancer stays in here, called inside try/catch by TdFlight.
    internal sealed class TreeStreamer
    {
        private sealed class Batch
        {
            public Matrix4x4[][] Lists;
            public int[] Counts;
            public Vector3 Origin;      // the floating origin they were made for
            public double Ms;
            public float[] Own;         // our own trees (Vegetation.OwnTrees), 8 floats each, from Origin
            public int OwnCount;
        }

        // Trees in squares of 480 m, or grass and flowers in squares of 96 m near the camera: each with its own squares and its own models.
        // For the self-test: everything around the place is planted; the nearest one of a kind there.
        public bool Near(float x, float z)
        {
            foreach (Layer l in cover != null ? new[] { trees, cover } : new[] { trees })
                for (int a = -1; a <= 1; a++)
                for (int b = -1; b <= 1; b++)
                {
                    long key = Key(Mathf.FloorToInt(x / l.Size) + a, Mathf.FloorToInt(z / l.Size) + b);
                    if (!l.Cells.TryGetValue(key, out TreePlanter.Cell c) || !c.Climate || l.Planting.ContainsKey(key)) return false;
                }
            return true;
        }

        public bool Nearest(TreeKind kind, float x, float z, out Vector3 at)
        {
            at = default(Vector3);
            float best = 1200f * 1200f;
            foreach (TreePlanter.Cell c in trees.Cells.Values)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    float d = (t.X - x) * (t.X - x) + (t.Z - z) * (t.Z - z);
                    if (t.Kind != (byte)kind || d >= best) continue;
                    best = d;
                    at = new Vector3(t.X, t.Y, t.Z);
                }
            return best < 1200f * 1200f;
        }

        private sealed class Layer
        {
            public bool Cover;
            public float Size, Reach;
            public readonly Dictionary<long, TreePlanter.Cell> Cells = new Dictionary<long, TreePlanter.Cell>();
            public readonly Dictionary<long, Task<TreePlanter.Cell>> Planting = new Dictionary<long, Task<TreePlanter.Cell>>();
            public readonly Dictionary<long, float> NotBefore = new Dictionary<long, float>();
            public readonly HashSet<long> Outdated = new HashSet<long>();   // being planted on ground that changed since
            public Task<Batch> Gathering;
            public bool Changed;
            public float NextGather, LastUploadMs;
            public int Count;
            public double GatherMs;

            public void Clear()
            {
                Cells.Clear();
                NotBefore.Clear();
                Outdated.Clear();
                Planting.Clear();   // what they are making is dropped
                Changed = true;
            }
        }

        private readonly Streamer ground;
        private readonly TreePlanter planter;
        private readonly UnityEngine.Object owner;
        private readonly GPUIProfile profile;
        private readonly List<GPUIProfile> nearProfiles = new List<GPUIProfile>();
        private readonly Vegetation.OwnTrees own;    // null: all trees are the game's
        private readonly int[] keys;                     // the instancer's, one a model
        private readonly int[] capacity;
        private readonly List<int>[] byKind = new List<int>[Enum.GetValues(typeof(TreeKind)).Length];   // models of each TreeKind
        private readonly Layer trees = new Layer { Size = TreePlanter.CellSize };
        private readonly Layer cover;
        private readonly List<long> gone = new List<long>();
        private Vector3 origin;
        private bool told;
        private float nextSelect, nextLog, distance, density, perSquareMetre;
        private int uploads, airfields = -1, fieldsSeen = -1, farmsSeen = -1, groundSeen = -1;
        private double uploadMs, uploadMax, plantMs;
        private int plantCount;

        public int Trees => trees.Count;
        public int Cover => cover != null ? cover.Count : 0;
        public int Waiting => trees.Planting.Count + (cover != null ? cover.Planting.Count : 0);

        // Null with the reason in the log when the game's trees can't be used.
        public static TreeStreamer Create(Streamer ground, string worldFolder, GameObject owner)
        {
            if (TreeModels.Models.Count == 0)
            {
                Log.Warn("[TREES] the game's tree models were not found: no trees");
                return null;
            }
            return new TreeStreamer(ground, worldFolder, owner);
        }

        private TreeStreamer(Streamer ground, string worldFolder, GameObject owner)
        {
            this.ground = ground;
            this.owner = owner;
            planter = new TreePlanter(ground.Climate, ground.Field, worldFolder, Tall);
            List<TreeModels.Model> models = TreeModels.Models;
            for (int k = 0; k < byKind.Length; k++) byKind[k] = new List<int>();
            for (int m = 0; m < models.Count; m++) byKind[(int)models[m].Kind].Add(m);
            profile = GPUIProfile.CreateNewProfile("SP2TD trees", TreeModels.Profile != null ? TreeModels.Profile : GPUIProfile.DefaultProfile);
            if (TdConfig.GroundCover.Value && models.Any(m => m.Cover))
                cover = new Layer { Cover = true, Size = TreePlanter.CoverSize, Reach = Mathf.Clamp(TdConfig.CoverKm.Value, 0.1f, 1f) * 1000f };
            ReadSettings();
            keys = new int[models.Count];
            capacity = new int[models.Count];
            for (int m = 0; m < models.Count; m++)
            {
                if (models[m].Cover && cover == null) continue;
                GPUIPrototype s = models[m].Source;
                GPUIProfile use = profile;
                if (models[m].Distance > 0f)
                {
                    // Plants without a distant picture are only drawn near.
                    use = GPUIProfile.CreateNewProfile("SP2TD near " + models[m].Name, profile);
                    use.minMaxDistance = new Vector2(0f, models[m].Distance);
                    use.customShadowDistance = Mathf.Min(models[m].Distance, 300f);
                    use.SetParameterBufferData();
                    nearProfiles.Add(use);
                }
                GPUIPrototype p = new GPUIPrototype(s.prefabObject, use)
                {
                    layer = s.layer, isGenerateBillboard = s.isGenerateBillboard, isBillboardReplaceLODCulled = s.isBillboardReplaceLODCulled,
                    billboardDistance = s.billboardDistance, billboardAsset = s.billboardAsset, isRequireTreeProxy = s.isRequireTreeProxy, name = s.name,
                };
                if (!GPUICoreAPI.RegisterRenderer(owner, p, out keys[m])) Log.Warn("[TREES] the instancer refused the model " + models[m].Name);
            }
            if (TdConfig.OwnTrees.Value) own = Vegetation.OwnTrees.Create();
            origin = GameWorld.Instance.FloatingOriginOffset;
            GameWorld.Instance.FloatingOriginChanged += OnOriginChanged;
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[TREES] trees within " + (distance / 1000f).ToString("0.#", inv) + " km, up to " + density.ToString("0", inv) + " a hectare" +
                     (cover != null ? "; grass and flowers within " + cover.Reach.ToString("0", inv) + " m, up to " + perSquareMetre.ToString("0.##", inv) + " a square metre"
                                    : "; no grass and flowers"));
        }

        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        private bool ReadSettings()
        {
            float d = Mathf.Clamp(TdConfig.TreeDistanceKm.Value, 0.5f, 10f) * 1000f, per = Mathf.Clamp(TdConfig.TreesPerHectare.Value, 1f, 400f);
            float grass = Mathf.Clamp(TdConfig.CoverPerM2.Value, 0.02f, 3f);
            if (d != distance)
            {
                distance = d;
                trees.Reach = d;
                profile.minMaxDistance = new Vector2(0f, d);
                profile.customShadowDistance = d;
                profile.SetParameterBufferData();
                nextSelect = 0f;
            }
            if (grass != perSquareMetre)
            {
                perSquareMetre = grass;
                if (cover != null) cover.Clear();
                nextSelect = 0f;
            }
            if (per == density) return false;
            density = per;
            return true;
        }

        public void Tick(Vector2 camera)
        {
            float now = Time.unscaledTime;
            if (ReadSettings())
            {
                trees.Clear();
                nextSelect = 0f;
            }
            bool others = Civil.Airfields.Version != fieldsSeen;
            if (others || Civil.Airfields.Version + Civil.Roads.Version + Civil.Fields.Version != airfields || ground.GroundVersion != groundSeen)
            {
                airfields = Civil.Airfields.Version + Civil.Roads.Version + Civil.Fields.Version;
                groundSeen = ground.GroundVersion;
                fieldsSeen = Civil.Airfields.Version;
                bool farms = Civil.Fields.Version != farmsSeen;
                farmsSeen = Civil.Fields.Version;
                PlantAgain(trees, others, farms);
                if (cover != null) PlantAgain(cover, others, farms);
                nextSelect = 0f;
            }
            Collect(trees, now);
            if (cover != null) Collect(cover, now);
            if (now >= nextSelect)
            {
                nextSelect = now + 0.25f;
                Select(camera, now);
            }
            Hand(trees, now);
            if (cover != null) Hand(cover, now);
            if (own != null) own.Tick(distance);
            Report(now);
        }

        // The squares an airfield or a road lies in: planted before it was there, or on the ground from before.
        private static void PlantAgain(Layer l, bool airfields, bool fields)
        {
            foreach (KeyValuePair<long, TreePlanter.Cell> kv in l.Cells)
                if (airfields && Civil.Airfields.Near((int)(kv.Key >> 32) * l.Size, (int)(uint)kv.Key * l.Size, l.Size) != null ||
                    Civil.Airfields.Touches((int)(kv.Key >> 32) * l.Size - 300f, (int)(uint)kv.Key * l.Size - 300f, l.Size + 600f) ||
                    Civil.Roads.Touches((int)(kv.Key >> 32) * l.Size - 60f, (int)(uint)kv.Key * l.Size - 60f, l.Size + 120f) ||
                    fields && Civil.Farms.Known.Touches((int)(kv.Key >> 32) * l.Size - 30f, (int)(uint)kv.Key * l.Size - 30f, l.Size + 60f)) kv.Value.Climate = false;
            foreach (long key in l.Planting.Keys) l.Outdated.Add(key);
        }

        // ---- squares ----

        private void Collect(Layer l, float now)
        {
            if (l.Planting.Count == 0) return;
            gone.Clear();
            foreach (KeyValuePair<long, Task<TreePlanter.Cell>> kv in l.Planting)
                if (kv.Value.IsCompleted) gone.Add(kv.Key);
            foreach (long key in gone)
            {
                Task<TreePlanter.Cell> job = l.Planting[key];
                l.Planting.Remove(key);
                if (job.IsFaulted)
                {
                    Log.Warn("[TREES] planting a square: " + job.Exception.GetBaseException().Message);
                    l.NotBefore[key] = now + 30f;
                    continue;
                }
                TreePlanter.Cell old;
                bool same = l.Cells.TryGetValue(key, out old) && old.Trees.Length == 0 && job.Result.Trees.Length == 0;
                if (l.Outdated.Remove(key)) job.Result.Climate = false;
                l.Cells[key] = job.Result;
                if (!job.Result.Climate) l.NotBefore[key] = now + 2f;
                if (!same && (job.Result.Trees.Length > 0 || old != null)) l.Changed = true;
            }
        }

        private void Select(Vector2 camera, float now)
        {
            planter.Trim(camera, distance + 5000f);
            int most = Mathf.Clamp(TdConfig.TreeWorkers.Value, 1, 8);
            // Grass first: it is near the camera and quick.
            if (cover != null) Select(cover, camera, now, most);
            Select(trees, camera, now, most);
        }

        private void Select(Layer l, Vector2 camera, float now, int most)
        {
            float size = l.Size, reach = l.Reach, keep = reach + 2f * size;
            gone.Clear();
            foreach (long key in l.Cells.Keys)
                if (Distance(key, size, camera) > keep) gone.Add(key);
            foreach (long key in gone)
            {
                if (l.Cells[key].Trees.Length > 0) l.Changed = true;
                l.Cells.Remove(key);
                l.NotBefore.Remove(key);
            }
            if (Waiting >= most * 4) return;   // squares are short work: a few waiting for each worker
            int a0 = Mathf.FloorToInt((camera.x - reach) / size), a1 = Mathf.FloorToInt((camera.x + reach) / size);
            int b0 = Mathf.FloorToInt((camera.y - reach) / size), b1 = Mathf.FloorToInt((camera.y + reach) / size);
            List<KeyValuePair<float, long>> todo = new List<KeyValuePair<float, long>>();
            for (int a = a0; a <= a1; a++)
            for (int b = b0; b <= b1; b++)
            {
                long key = Key(a, b);
                float d = Distance(key, size, camera), at;
                if (d > reach || l.Planting.ContainsKey(key) || (l.NotBefore.TryGetValue(key, out at) && now < at)) continue;
                TreePlanter.Cell c;
                // Once on the 30 m ground, and again when the 7.5 m ground is there.
                if (l.Cells.TryGetValue(key, out c) && c.Climate && (c.Fine || !FineAt(a, b, size))) continue;
                if (!GroundAt(a, b, size)) continue;
                todo.Add(new KeyValuePair<float, long>(d, key));
            }
            todo.Sort((p, q) => p.Key.CompareTo(q.Key));
            foreach (KeyValuePair<float, long> t in todo)
            {
                if (Waiting >= most * 4) break;
                int a = (int)(t.Value >> 32), b = (int)(uint)t.Value;
                float per = l.Cover ? perSquareMetre : density;
                bool fine = FineAt(a, b, size), grass = l.Cover;
                l.Planting[t.Value] = Task.Run(() =>
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    TreePlanter.Cell cell = grass ? planter.PlantCover(a, b, per) : planter.Plant(a, b, per);
                    cell.Fine = fine;
                    lock (planter)
                    {
                        plantMs += clock.Elapsed.TotalMilliseconds;
                        plantCount++;
                    }
                    return cell;
                });
            }
        }

        private static float Distance(long key, float size, Vector2 p)
        {
            float x = (int)(key >> 32) * size, z = (int)(uint)key * size;
            float dx = Mathf.Max(0f, Mathf.Max(x - p.x, p.x - x - size)), dz = Mathf.Max(0f, Mathf.Max(z - p.y, p.y - z - size));
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // The 30 m blocks under the square are in memory (its corners).
        private bool GroundAt(int a, int b, float size)
        {
            for (int k = 0; k < 4; k++)
            {
                int bi, bj;
                BlockTerrain.BlockOf((a + k % 2) * size, (b + k / 2) * size, out bi, out bj);
                if (ground.Full.Peek(bi, bj) == null) return false;
            }
            return true;
        }

        private bool FineAt(int a, int b, float size)
        {
            float px = BlockTerrain.Spacing;
            int u = Mathf.FloorToInt((-(b + 0.5f) * size / px + BlockTerrain.Block / 2) / FineStore.Unit);
            int v = Mathf.FloorToInt(((a + 0.5f) * size / px + BlockTerrain.Block / 2) / FineStore.Unit);
            return ground.HasFineUnit(u, v);
        }

        // ---- to the graphics card ----

        private void Hand(Layer l, float now)
        {
            if (l.Gathering != null)
            {
                if (!l.Gathering.IsCompleted) return;
                Task<Batch> done = l.Gathering;
                l.Gathering = null;
                if (done.IsFaulted)
                {
                    Log.Warn("[TREES] gathering the trees: " + done.Exception.GetBaseException().Message);
                    l.Changed = true;
                }
                else Upload(l, done.Result);
            }
            if (!l.Changed || now < l.NextGather) return;
            l.Changed = false;
            l.NextGather = now + Mathf.Max(0.2f, Mathf.Max(l.Cover ? 0.2f : TdConfig.TreeUpdateSeconds.Value, l.LastUploadMs * 0.05f));   // millions of trees: less often
            TreePlanter.Cell[] all = l.Cells.Values.ToArray();
            Vector3 at = GameWorld.Instance.FloatingOriginOffset;
            bool grass = l.Cover;
            float share = own != null && !grass ? Mathf.Clamp01(TdConfig.OwnShare.Value) : 0f;
            l.Gathering = Task.Run(() => Gather(all, at, grass, share));
        }

        // One of our own trees instead of the game's: a share of the broadleaf ones, by place.
        private static bool Ours(TreePlanter.Tree t, float share)
        {
            return share > 0f && t.Kind == (byte)TreeKind.Broadleaf && Water.RiverCurrent.Hash((int)(t.X * 4f), (int)(t.Z * 4f), 131) < share;
        }

        private Batch Gather(TreePlanter.Cell[] all, Vector3 at, bool grass, float share)
        {
            Stopwatch clock = Stopwatch.StartNew();
            List<TreeModels.Model> models = TreeModels.Models;
            Batch r = new Batch { Lists = new Matrix4x4[models.Count][], Counts = new int[models.Count], Origin = at };
            int[] need = new int[models.Count];
            int ours = 0;
            foreach (TreePlanter.Cell c in all)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    if (Ours(t, share))
                    {
                        ours++;
                        continue;
                    }
                    int m = ModelOf(t);
                    if (m >= 0) need[m]++;
                }
            if (share > 0f)
            {
                r.Own = Buffers.Rent<float>(Mathf.NextPowerOfTwo(Mathf.Max(ours, 1024)) * 8);
                foreach (TreePlanter.Cell c in all)
                    foreach (TreePlanter.Tree t in c.Trees)
                    {
                        if (!Ours(t, share)) continue;
                        float scale = 0.62f + 0.48f * t.Size;
                        int o = r.OwnCount++ * 8;
                        r.Own[o] = t.X - at.x;
                        r.Own[o + 1] = t.Y - at.y - 0.15f * scale;
                        r.Own[o + 2] = t.Z - at.z;
                        r.Own[o + 3] = scale;
                        r.Own[o + 4] = Mathf.Cos(t.Turn);
                        r.Own[o + 5] = Mathf.Sin(t.Turn);
                        r.Own[o + 6] = Water.RiverCurrent.Hash((int)(t.X * 4f), (int)(t.Z * 4f), 132);
                        r.Own[o + 7] = Water.RiverCurrent.Hash((int)(t.X * 4f), (int)(t.Z * 4f), 133);
                    }
            }
            for (int m = 0; m < models.Count; m++)
                if (models[m].Cover == grass) r.Lists[m] = Buffers.Rent<Matrix4x4>(Mathf.NextPowerOfTwo(Mathf.Max(need[m], 1024)));
            foreach (TreePlanter.Cell c in all)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    if (Ours(t, share)) continue;
                    int m = ModelOf(t);
                    if (m < 0 || r.Lists[m] == null) continue;
                    TreeModels.Model model = models[m];
                    float w = (model.Width0 + (model.Width1 - model.Width0) * t.Size), h = (model.Height0 + (model.Height1 - model.Height0) * t.Size);
                    float sx = w * model.PrefabScale.x, sy = h * model.PrefabScale.y, sz = w * model.PrefabScale.z, cos = Mathf.Cos(t.Turn), sin = Mathf.Sin(t.Turn);
                    Matrix4x4 x = new Matrix4x4();
                    x.m00 = cos * sx;
                    x.m02 = sin * sz;
                    x.m11 = sy;
                    x.m20 = -sin * sx;
                    x.m22 = cos * sz;
                    x.m03 = t.X - at.x;
                    x.m13 = t.Y - at.y - model.Sink * sy;
                    x.m23 = t.Z - at.z;
                    x.m33 = 1f;
                    r.Lists[m][r.Counts[m]++] = x;
                }
            r.Ms = clock.Elapsed.TotalMilliseconds;
            return r;
        }

        // The model a tree is drawn with: of its kind, else of the nearest kind the game has. -1: none.
        private int ModelOf(TreePlanter.Tree t)
        {
            List<int> of = byKind[t.Kind];
            if (of.Count == 0)
            {
                TreeKind k = (TreeKind)t.Kind;
                if (k == TreeKind.Cypress) of = byKind[(int)TreeKind.Conifer];
                else if (k == TreeKind.Gnarled) of = byKind[(int)TreeKind.Umbrella];
                else if (k == TreeKind.Banana || k == TreeKind.Fern || k == TreeKind.DesertPlant) of = byKind[(int)TreeKind.Bush];
                else if (k == TreeKind.Olive || k == TreeKind.Fruit) of = byKind[(int)TreeKind.Bush];
                else if (k != TreeKind.Broadleaf && k != TreeKind.Conifer && k != TreeKind.Palm && k != TreeKind.Umbrella && k != TreeKind.Jungle) return -1;
                if (of.Count == 0) of = byKind[(int)TreeKind.Broadleaf];
                if (of.Count == 0) of = byKind[(int)TreeKind.Conifer];
                if (of.Count == 0) return -1;
            }
            return of[t.Pick * of.Count / 256];
        }

        // How far a tree stands out of the ground as it is drawn, m. Called by the workers that plant.
        private float Tall(TreePlanter.Tree t)
        {
            float ours = own != null && Ours(t, Mathf.Clamp01(TdConfig.OwnShare.Value)) ? 20f : 0f;
            int m = ModelOf(t);
            if (m < 0) return ours;
            TreeModels.Model model = TreeModels.Models[m];
            return Mathf.Max(ours, (model.Height0 + (model.Height1 - model.Height0) * t.Size) * (model.Height - model.Sink * model.PrefabScale.y));
        }

        // The trees standing where an airfield limits them: how many, and how many reach over the surface (for the self-test).
        public string Check(Civil.Airfields.Field f)
        {
            int near = 0, over = 0, grass = 0, stones = 0, built = 0;
            float worst = 0f, tallest = 0f;
            foreach (TreePlanter.Cell c in trees.Cells.Values)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    float top = Civil.Clearance.Surface(f, t.X, t.Z);
                    if (top >= Civil.Clearance.Free) continue;
                    float tall = Tall(t);
                    near++;
                    tallest = Mathf.Max(tallest, tall);
                    if (t.Y + tall <= top) continue;
                    over++;
                    worst = Mathf.Max(worst, t.Y + tall - top);
                }
            if (cover != null)
                foreach (TreePlanter.Cell c in cover.Cells.Values)
                    foreach (TreePlanter.Tree t in c.Trees)
                    {
                        if (!f.On(t.X, t.Z)) continue;
                        if (t.Kind == (byte)TreeKind.Pebble) stones++;
                        else grass++;
                        if (f.Built(t.X, t.Z, 0f)) built++;
                    }
            CultureInfo inv = CultureInfo.InvariantCulture;
            return near + " trees and bushes up to " + tallest.ToString("0.0", inv) + " m under its surfaces, " + over + " over them (by up to " + worst.ToString("0.0", inv) + " m); on its level ground " + grass +
                   " tufts and " + stones + " stones, " + built + " of them on pavement";
        }

        private void Upload(Layer l, Batch r)
        {
            Stopwatch clock = Stopwatch.StartNew();
            int total = 0;
            for (int m = 0; m < keys.Length; m++)
            {
                if (r.Lists[m] == null) continue;
                int n = r.Counts[m];
                total += n;
                if (keys[m] != 0)
                {
                    if (capacity[m] < n)
                    {
                        capacity[m] = Mathf.NextPowerOfTwo(Mathf.Max(n, 1024));
                        GPUICoreAPI.SetBufferSize(keys[m], capacity[m]);
                    }
                    if (n > 0) GPUICoreAPI.SetTransformBufferData(keys[m], r.Lists[m], 0, 0, n);
                    if (capacity[m] > 0) GPUICoreAPI.SetInstanceCount(keys[m], n);
                }
                Buffers.Return(r.Lists[m]);
            }
            if (r.Own != null)
            {
                if (own != null) own.Set(r.Own, r.OwnCount, r.Origin);
                total += r.OwnCount;
                Buffers.Return(r.Own);
            }
            origin = GameWorld.Instance.FloatingOriginOffset;
            if (origin != r.Origin) Shift(r.Origin - origin, l.Cover);   // it moved while a worker made the lists
            l.Count = total;
            double ms = clock.Elapsed.TotalMilliseconds;
            uploads++;
            if (!told && !l.Cover && total > 0)
            {
                told = true;
                Log.Info("[TREES] first " + total + " trees handed to the instancer in " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms: " +
                         string.Join(", ", TreeModels.Models.Select((m, i) => m.Name + " " + r.Counts[i]).Where((s, i) => r.Counts[i] > 0)) +
                         (r.Own != null ? "; ours (" + (own != null ? own.Name : "?") + ") " + r.OwnCount : ""));
            }
            uploadMs += ms;
            l.LastUploadMs = (float)ms;
            uploadMax = Math.Max(uploadMax, ms);
            l.GatherMs = r.Ms;
        }

        // The game moved its floating origin: everything moves with it, at once.
        private void OnOriginChanged(object sender, FloatingOriginChangedEventArgs e)
        {
            try
            {
                Vector3 now = GameWorld.Instance.FloatingOriginOffset;
                if (now == origin) return;
                Shift(origin - now, false);
                Shift(origin - now, true);
                origin = now;
            }
            catch (Exception ex)
            {
                Log.Warn("[TREES] moving the trees with the floating origin: " + ex.Message);
                trees.Changed = true;
                if (cover != null) cover.Changed = true;
            }
        }

        private void Shift(Vector3 by, bool grass)
        {
            for (int m = 0; m < keys.Length; m++)
                if (keys[m] != 0 && capacity[m] > 0 && TreeModels.Models[m].Cover == grass) GPUITransformBufferUtility.ApplyMatrixOffsetToTransforms(keys[m], Matrix4x4.Translate(by));
        }

        private void Report(float now)
        {
            float every = TdConfig.StatsSeconds.Value;
            if (every <= 0f || now < nextLog) return;
            if (nextLog > 0f && (uploads > 0 || plantCount > 0))
            {
                CultureInfo inv = CultureInfo.InvariantCulture;
                double plant;
                int planted;
                lock (planter)
                {
                    plant = plantMs;
                    planted = plantCount;
                    plantMs = 0;
                    plantCount = 0;
                }
                Log.Info("[TREES] " + Trees + " trees in " + trees.Cells.Count + " squares" + (cover != null ? ", " + Cover + " tufts in " + cover.Cells.Count : "") + "; planted " + planted + " (" + (planted > 0 ? plant / planted : 0).ToString("0.0", inv) +
                         " ms each, off-thread), handed over " + uploads + " time(s), main thread " + (uploads > 0 ? uploadMs / uploads : 0).ToString("0.0", inv) +
                         " ms, max " + uploadMax.ToString("0.0", inv) + " ms; gathering " + trees.GatherMs.ToString("0", inv) + (cover != null ? "/" + cover.GatherMs.ToString("0", inv) : "") + " ms off-thread");
                uploadMs = uploadMax = 0;
                uploads = 0;
            }
            nextLog = now + every;
        }

        public void Dispose()
        {
            if (GameWorld.Instance != null) GameWorld.Instance.FloatingOriginChanged -= OnOriginChanged;
            if (own != null) own.Dispose();
            foreach (int key in keys)
                if (key != 0) GPUICoreAPI.DisposeRenderer(key);
            if (profile != null) UnityEngine.Object.Destroy(profile);
            foreach (GPUIProfile p in nearProfiles) UnityEngine.Object.Destroy(p);
            trees.Clear();
            if (cover != null) cover.Clear();
        }
    }
}
