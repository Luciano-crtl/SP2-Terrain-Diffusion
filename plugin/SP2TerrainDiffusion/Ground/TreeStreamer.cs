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
        }

        private readonly Streamer ground;
        private readonly TreePlanter planter;
        private readonly UnityEngine.Object owner;
        private readonly GPUIProfile profile;
        private readonly int[] keys;                     // the instancer's, one a model
        private readonly int[] capacity;
        private readonly List<int>[] byKind = new List<int>[8];   // models of each TreeKind
        private readonly Dictionary<long, TreePlanter.Cell> cells = new Dictionary<long, TreePlanter.Cell>();
        private readonly Dictionary<long, Task<TreePlanter.Cell>> planting = new Dictionary<long, Task<TreePlanter.Cell>>();
        private readonly Dictionary<long, float> notBefore = new Dictionary<long, float>();
        private readonly List<long> gone = new List<long>();
        private Task<Batch> gathering;
        private Vector3 origin;
        private bool changed, told;
        private float lastUploadMs;
        private float nextSelect, nextGather, nextLog, distance, density;
        private int uploads;
        private double uploadMs, uploadMax, gatherMs, plantMs;
        private int plantCount;

        public int Trees { get; private set; }
        public int Waiting => planting.Count;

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
            planter = new TreePlanter(ground.Climate, ground.Field, worldFolder);
            List<TreeModels.Model> models = TreeModels.Models;
            for (int k = 0; k < byKind.Length; k++) byKind[k] = new List<int>();
            for (int m = 0; m < models.Count; m++) byKind[(int)models[m].Kind].Add(m);
            profile = GPUIProfile.CreateNewProfile("SP2TD trees", TreeModels.Profile != null ? TreeModels.Profile : GPUIProfile.DefaultProfile);
            ReadSettings();
            keys = new int[models.Count];
            capacity = new int[models.Count];
            for (int m = 0; m < models.Count; m++)
            {
                GPUIPrototype s = models[m].Source;
                GPUIPrototype p = new GPUIPrototype(s.prefabObject, profile)
                {
                    layer = s.layer, isGenerateBillboard = s.isGenerateBillboard, isBillboardReplaceLODCulled = s.isBillboardReplaceLODCulled,
                    billboardDistance = s.billboardDistance, billboardAsset = s.billboardAsset, isRequireTreeProxy = s.isRequireTreeProxy, name = s.name,
                };
                if (!GPUICoreAPI.RegisterRenderer(owner, p, out keys[m])) Log.Warn("[TREES] the instancer refused the model " + models[m].Name);
            }
            origin = GameWorld.Instance.FloatingOriginOffset;
            GameWorld.Instance.FloatingOriginChanged += OnOriginChanged;
            Log.Info("[TREES] trees within " + (distance / 1000f).ToString("0.#", CultureInfo.InvariantCulture) + " km, up to " +
                     density.ToString("0", CultureInfo.InvariantCulture) + " a hectare");
        }

        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        private bool ReadSettings()
        {
            float d = Mathf.Clamp(TdConfig.TreeDistanceKm.Value, 0.5f, 10f) * 1000f, per = Mathf.Clamp(TdConfig.TreesPerHectare.Value, 1f, 400f);
            if (d != distance)
            {
                distance = d;
                profile.minMaxDistance = new Vector2(0f, d);
                profile.customShadowDistance = d;
                profile.SetParameterBufferData();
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
                cells.Clear();
                notBefore.Clear();
                planting.Clear();   // what they are making is dropped
                changed = true;
                nextSelect = 0f;
            }
            Collect(now);
            if (now >= nextSelect)
            {
                nextSelect = now + 0.25f;
                Select(camera, now);
            }
            Hand(now);
            Report(now);
        }

        // ---- squares ----

        private void Collect(float now)
        {
            if (planting.Count == 0) return;
            gone.Clear();
            foreach (KeyValuePair<long, Task<TreePlanter.Cell>> kv in planting)
                if (kv.Value.IsCompleted) gone.Add(kv.Key);
            foreach (long key in gone)
            {
                Task<TreePlanter.Cell> job = planting[key];
                planting.Remove(key);
                if (job.IsFaulted)
                {
                    Log.Warn("[TREES] planting a square: " + job.Exception.GetBaseException().Message);
                    notBefore[key] = now + 30f;
                    continue;
                }
                TreePlanter.Cell old;
                bool same = cells.TryGetValue(key, out old) && old.Trees.Length == 0 && job.Result.Trees.Length == 0;
                cells[key] = job.Result;
                if (!job.Result.Climate) notBefore[key] = now + 2f;
                if (!same && (job.Result.Trees.Length > 0 || old != null)) changed = true;
            }
        }

        private void Select(Vector2 camera, float now)
        {
            float size = TreePlanter.CellSize, keep = distance + 2f * size;
            gone.Clear();
            foreach (long key in cells.Keys)
                if (Distance(key, camera) > keep) gone.Add(key);
            foreach (long key in gone)
            {
                if (cells[key].Trees.Length > 0) changed = true;
                cells.Remove(key);
                notBefore.Remove(key);
            }
            planter.Trim(camera, distance + 5000f);

            int most = Mathf.Clamp(TdConfig.TreeWorkers.Value, 1, 8);
            if (planting.Count >= most) return;
            int a0 = Mathf.FloorToInt((camera.x - distance) / size), a1 = Mathf.FloorToInt((camera.x + distance) / size);
            int b0 = Mathf.FloorToInt((camera.y - distance) / size), b1 = Mathf.FloorToInt((camera.y + distance) / size);
            List<KeyValuePair<float, long>> todo = new List<KeyValuePair<float, long>>();
            for (int a = a0; a <= a1; a++)
            for (int b = b0; b <= b1; b++)
            {
                long key = Key(a, b);
                float d = Distance(key, camera), at;
                if (d > distance || planting.ContainsKey(key) || (notBefore.TryGetValue(key, out at) && now < at)) continue;
                TreePlanter.Cell c;
                // Once on the 30 m ground, and again when the 7.5 m ground is there.
                if (cells.TryGetValue(key, out c) && c.Climate && (c.Fine || !FineAt(a, b))) continue;
                if (!GroundAt(a, b)) continue;
                todo.Add(new KeyValuePair<float, long>(d, key));
            }
            todo.Sort((p, q) => p.Key.CompareTo(q.Key));
            foreach (KeyValuePair<float, long> t in todo)
            {
                if (planting.Count >= most * 4) break;   // squares are short work: a few waiting for each worker
                int a = (int)(t.Value >> 32), b = (int)(uint)t.Value;
                float per = density;
                bool fine = FineAt(a, b);
                planting[t.Value] = Task.Run(() =>
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    TreePlanter.Cell cell = planter.Plant(a, b, per);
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

        private static float Distance(long key, Vector2 p)
        {
            float size = TreePlanter.CellSize, x = (int)(key >> 32) * size, z = (int)(uint)key * size;
            float dx = Mathf.Max(0f, Mathf.Max(x - p.x, p.x - x - size)), dz = Mathf.Max(0f, Mathf.Max(z - p.y, p.y - z - size));
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // The 30 m blocks under the square are in memory (its corners).
        private bool GroundAt(int a, int b)
        {
            float size = TreePlanter.CellSize;
            for (int k = 0; k < 4; k++)
            {
                int bi, bj;
                BlockTerrain.BlockOf((a + k % 2) * size, (b + k / 2) * size, out bi, out bj);
                if (ground.Full.Peek(bi, bj) == null) return false;
            }
            return true;
        }

        private bool FineAt(int a, int b)
        {
            float px = BlockTerrain.Spacing;
            int u = Mathf.FloorToInt((-(b + 0.5f) * TreePlanter.CellSize / px + BlockTerrain.Block / 2) / FineStore.Unit);
            int v = Mathf.FloorToInt(((a + 0.5f) * TreePlanter.CellSize / px + BlockTerrain.Block / 2) / FineStore.Unit);
            return ground.HasFineUnit(u, v);
        }

        // ---- to the graphics card ----

        private void Hand(float now)
        {
            if (gathering != null)
            {
                if (!gathering.IsCompleted) return;
                Task<Batch> done = gathering;
                gathering = null;
                if (done.IsFaulted)
                {
                    Log.Warn("[TREES] gathering the trees: " + done.Exception.GetBaseException().Message);
                    changed = true;
                }
                else Upload(done.Result);
            }
            if (!changed || now < nextGather) return;
            changed = false;
            nextGather = now + Mathf.Max(0.2f, Mathf.Max(TdConfig.TreeUpdateSeconds.Value, lastUploadMs * 0.05f));   // millions of trees: less often
            TreePlanter.Cell[] all = cells.Values.ToArray();
            Vector3 at = GameWorld.Instance.FloatingOriginOffset;
            gathering = Task.Run(() => Gather(all, at));
        }

        private Batch Gather(TreePlanter.Cell[] all, Vector3 at)
        {
            Stopwatch clock = Stopwatch.StartNew();
            List<TreeModels.Model> models = TreeModels.Models;
            Batch r = new Batch { Lists = new Matrix4x4[models.Count][], Counts = new int[models.Count], Origin = at };
            int[] need = new int[models.Count];
            foreach (TreePlanter.Cell c in all)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    int m = ModelOf(t);
                    if (m >= 0) need[m]++;
                }
            for (int m = 0; m < models.Count; m++) r.Lists[m] = Buffers.Rent<Matrix4x4>(Mathf.NextPowerOfTwo(Mathf.Max(need[m], 1024)));
            foreach (TreePlanter.Cell c in all)
                foreach (TreePlanter.Tree t in c.Trees)
                {
                    int m = ModelOf(t);
                    if (m < 0) continue;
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
                if (t.Kind == (byte)TreeKind.Dead || t.Kind == (byte)TreeKind.Bush || t.Kind == (byte)TreeKind.Cactus) return -1;
                of = byKind[(int)TreeKind.Broadleaf];
                if (of.Count == 0) of = byKind[(int)TreeKind.Conifer];
                if (of.Count == 0) return -1;
            }
            return of[t.Pick * of.Count / 256];
        }

        private void Upload(Batch r)
        {
            Stopwatch clock = Stopwatch.StartNew();
            int total = 0;
            for (int m = 0; m < keys.Length; m++)
            {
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
            origin = GameWorld.Instance.FloatingOriginOffset;
            if (origin != r.Origin) Shift(r.Origin - origin);   // it moved while a worker made the lists
            Trees = total;
            double ms = clock.Elapsed.TotalMilliseconds;
            uploads++;
            if (!told && total > 0)
            {
                told = true;
                Log.Info("[TREES] first " + total + " trees handed to the instancer in " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms: " +
                         string.Join(", ", TreeModels.Models.Select((m, i) => m.Name + " " + r.Counts[i])));
            }
            uploadMs += ms;
            lastUploadMs = (float)ms;
            uploadMax = Math.Max(uploadMax, ms);
            gatherMs = r.Ms;
        }

        // The game moved its floating origin: everything moves with it, at once.
        private void OnOriginChanged(object sender, FloatingOriginChangedEventArgs e)
        {
            try
            {
                Vector3 now = GameWorld.Instance.FloatingOriginOffset;
                if (now == origin) return;
                Shift(origin - now);
                origin = now;
            }
            catch (Exception ex)
            {
                Log.Warn("[TREES] moving the trees with the floating origin: " + ex.Message);
                changed = true;
            }
        }

        private void Shift(Vector3 by)
        {
            for (int m = 0; m < keys.Length; m++)
                if (keys[m] != 0 && capacity[m] > 0) GPUITransformBufferUtility.ApplyMatrixOffsetToTransforms(keys[m], Matrix4x4.Translate(by));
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
                Log.Info("[TREES] " + Trees + " trees in " + cells.Count + " squares; planted " + planted + " (" + (planted > 0 ? plant / planted : 0).ToString("0.0", inv) +
                         " ms each, off-thread), handed over " + uploads + " time(s), main thread " + (uploads > 0 ? uploadMs / uploads : 0).ToString("0.0", inv) +
                         " ms, max " + uploadMax.ToString("0.0", inv) + " ms; gathering " + gatherMs.ToString("0", inv) + " ms off-thread");
                uploadMs = uploadMax = 0;
                uploads = 0;
            }
            nextLog = now + every;
        }

        public void Dispose()
        {
            if (GameWorld.Instance != null) GameWorld.Instance.FloatingOriginChanged -= OnOriginChanged;
            foreach (int key in keys)
                if (key != 0) GPUICoreAPI.DisposeRenderer(key);
            if (profile != null) UnityEngine.Object.Destroy(profile);
            cells.Clear();
            planting.Clear();
        }
    }
}
