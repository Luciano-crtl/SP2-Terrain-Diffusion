using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Ground;
using UnityEngine;
using WaveHarmonic.Crest;

namespace SP2TerrainDiffusion.Water
{
    // The world's raised water near the aircraft. With each generated block the server writes its Crest water levels (blocks\v_bi_bj.f32:
    // 513² float32, m above sea level, rows north to south like the block) or blocks\v_bi_bj.none (nothing but the plain sea there):
    //   lakes and rivers: their water level; the sea: 0; dry land: under the ground (min(h - 2, 0)), and in inland basins below sea level
    //   h - 2, so Crest's endless sea does not show through them.
    // Each block closer than [Water] RadiusKm gets one level input in Texture mode over its 513 samples (texel centres on the samples, so
    // neighbours overlap by one texel and agree on the shared edge). Files are read on worker threads; textures and inputs are made on the
    // main thread, UploadsPerFrame at a time. Next to the vanilla islands (vanilla + procedural) nothing is drawn: the game's own rivers
    // there keep their water.
    // Rivers under 90 m only fit the ground at full detail (their beds are one or two samples wide), so they are not in v_ but in a second
    // file of the same shape with every river, blocks\w_bi_bj.f32, in blocks that have some. It becomes 4 more inputs, one per quadrant,
    // drawn over the block's own and on only while the 30 m tile of the same place is shown.
    // Fine ground (TerrainSR) has the rivers drawn again as curves in beds of their own, so each of its units brings its levels too:
    // blocks\g_u_v.f32, 257² every 15 m, no file where there is only the plain sea. One more input per unit, over the others, on while
    // the unit's 15 m ground (or finer) is shown.
    internal sealed class WaterStreamer
    {
        private const int Samples = BlockTerrain.Samples;
        private const int Half = BlockTerrain.Block / 2;

        private sealed class Entry
        {
            public int Bi, Bj;
            public Task<Loaded> Reading;
            public Loaded Ready;
            public Texture2D Texture;
            public LevelLodInput Input;
            public float Min, Max;
            public bool None;
            public float RetryAt;
            public bool Warned;
            public Quad[] Quads;    // north-west, north-east, south-west, south-east; null without narrow rivers
            public bool Done => Input != null || None;
        }

        private sealed class Quad
        {
            public byte[] Rows;
            public float Min, Max;
            public Texture2D Texture;
            public LevelLodInput Input;
            public Texture2D Foam;        // of the falls in the finest tiles
            public FoamLodInput FoamInput;
        }

        // The water of a fine unit.
        private sealed class Unit
        {
            public int U, V;
            public Task<Loaded> Reading;
            public Quad Water;      // null: nothing but the plain sea, or not read yet
            public bool Read;
            public float RetryAt;
            public bool Warned;
        }

        private sealed class Loaded
        {
            public byte[] Rows;     // south to north, as the texture wants them
            public float Min, Max;
            public bool None, Missing;
            public string Error;
            public Quad[] Quads;
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();
        private readonly List<Entry> uploads = new List<Entry>();
        private readonly List<long> drop = new List<long>();
        private readonly Dictionary<long, Unit> units = new Dictionary<long, Unit>();
        private readonly HashSet<long> unitsWanted = new HashSet<long>();
        private readonly Dictionary<RiverDetail.Result, Quad> details = new Dictionary<RiverDetail.Result, Quad>();
        private readonly List<Streamer.DetailTile> detailTiles = new List<Streamer.DetailTile>();
        private readonly List<RiverDetail.Result> detailDrop = new List<RiverDetail.Result>();
        private readonly string folder;
        private readonly Streamer ground;
        private readonly BlockTerrain full;
        private readonly HybridMask mask;
        private readonly Transform parent;
        private readonly LodInputBlend blend;
        private float nextSelect, nextLog;
        private bool loggedCrest;
        private int levelsState = -1;   // -1 unknown, 0 off, 1 on
        private int made, freed, nones, failed, quadsMade, quadsOn, unitsMade, unitsOn, detailsMade;
        private double uploadMs, uploadMax;
        private float lastSea = float.NaN;

        public WaterStreamer(string worldFolder, Streamer ground, HybridMask mask, Transform parent)
        {
            folder = Path.Combine(worldFolder, "blocks");
            this.ground = ground;
            full = ground.Full;
            this.mask = mask;
            this.parent = parent;
            blend = CrestWater.ParseBlend(TdConfig.WaterBlend.Value);
            Log.Info("[WATER] raised water within " + TdConfig.WaterRadiusKm.Value.ToString("0.#", CultureInfo.InvariantCulture) + " km of the camera (blend " +
                     blend + ", queue " + TdConfig.WaterQueue.Value + ")");
        }

        // A second place to keep water at, besides the camera (the destination of a teleport).
        public Vector2? Focus;

        public bool ReadyAt(float x, float z)
        {
            int bi, bj;
            BlockTerrain.BlockOf(x, z, out bi, out bj);
            Entry e;
            return entries.TryGetValue(Key(bi, bj), out e) && e.Done;
        }

        // The level of a generated block's water at (x, z), from its file (0: only the sea there).
        public float LevelAt(float x, float z)
        {
            int bi, bj;
            BlockTerrain.BlockOf(x, z, out bi, out bj);
            if (NearVanilla(mask, bi, bj)) return 0f;
            float fineLevel;
            if (TdConfig.RiversEnabled.Value && FineLevelAt(x, z, out fineLevel)) return fineLevel;
            string path = Path.Combine(folder, "w_" + bi + "_" + bj + ".f32");
            if (!TdConfig.RiversEnabled.Value || !File.Exists(path)) path = Path.Combine(folder, "v_" + bi + "_" + bj + ".f32");
            if (!File.Exists(path)) return 0f;
            float s = BlockTerrain.Spacing;
            int row = Mathf.Clamp(Mathf.RoundToInt(-z / s) - (bi * BlockTerrain.Block - Half), 0, Samples - 1);
            int col = Mathf.Clamp(Mathf.RoundToInt(x / s) - (bj * BlockTerrain.Block - Half), 0, Samples - 1);
            byte[] four = new byte[4];
            using (FileStream f = File.OpenRead(path))
            {
                f.Seek((row * Samples + col) * 4L, SeekOrigin.Begin);
                if (f.Read(four, 0, 4) != 4) return 0f;
            }
            float level = BitConverter.ToSingle(four, 0);
            return float.IsNaN(level) ? 0f : level;
        }

        // The same on fine ground: what the unit's own file says.
        private bool FineLevelAt(float x, float z, out float level)
        {
            level = 0f;
            float s = BlockTerrain.Spacing * 0.5f;
            int row = Mathf.RoundToInt(-z / s) + BlockTerrain.Block, col = Mathf.RoundToInt(x / s) + BlockTerrain.Block;   // from sample -256 px on
            int n = FineStore.Half - 1;
            int u = LowGridStore.FloorDiv(row, n), v = LowGridStore.FloorDiv(col, n);
            if (!ground.HasFineUnit(u, v)) return false;
            string path = Path.Combine(folder, "g_" + u + "_" + v + ".f32");
            if (!File.Exists(path)) return true;
            byte[] four = new byte[4];
            using (FileStream f = File.OpenRead(path))
            {
                f.Seek(((row - u * n) * FineStore.Half + col - v * n) * 4L, SeekOrigin.Begin);
                if (f.Read(four, 0, 4) != 4) return false;
            }
            level = BitConverter.ToSingle(four, 0);
            if (float.IsNaN(level)) level = 0f;
            return true;
        }

        public int Inputs
        {
            get
            {
                int n = 0;
                foreach (Entry e in entries.Values)
                    if (e.Input != null) n++;
                return n;
            }
        }

        public void Tick(Vector2 camera)
        {
            float now = Time.unscaledTime;
            CollectReads(now);
            Upload(now);
            if (now >= nextSelect)
            {
                nextSelect = now + 0.5f;
                Select(camera, now);
                SelectUnits(now);
                KeepHeights();
                if (TdConfig.WaterPrecise.Value && CrestWater.LevelsOn) CrestWater.UsePrecision();
                CrestWater.UseGround(TdConfig.WaterCalm.Value, Inputs > 0 ? TdConfig.WaterShoreFoam.Value : float.MaxValue, Inputs > 0 ? TdConfig.WaterShoreFoamPart.Value : 1f);
                Report(now);
            }
            ShowRivers();
            ShowUnits(now);
            ShowDetails();
        }

        // ---- which blocks -------------------------------------------------------------------------------------------------------------

        private static long Key(int bi, int bj) => ((long)bi << 32) ^ (uint)bj;

        // Distance from p (absolute x/z) to block (bi, bj)'s square.
        internal static float Distance(int bi, int bj, Vector2 p)
        {
            float s = BlockTerrain.Spacing;
            float half = BlockTerrain.Block / 2 * s;
            float cx = bj * BlockTerrain.Block * s, cz = -bi * BlockTerrain.Block * s;
            float dx = Mathf.Max(0f, Mathf.Abs(p.x - cx) - half);
            float dz = Mathf.Max(0f, Mathf.Abs(p.y - cz) - half);
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        internal static bool NearVanilla(HybridMask mask, int bi, int bj)
        {
            if (mask == null) return false;
            float s = BlockTerrain.Spacing, size = BlockTerrain.Block * s, margin = 2000f;
            float x0 = (bj * BlockTerrain.Block - BlockTerrain.Block / 2) * s, z0 = -(bi * BlockTerrain.Block + BlockTerrain.Block / 2) * s;
            return mask.Overlaps(x0 - margin, z0 - margin, size + 2f * margin);
        }

        // Their files on the disk are others now.
        public void Again(IEnumerable<Vector2Int> blocks, IEnumerable<Vector2Int> fine)
        {
            foreach (Vector2Int k in blocks)
                if (entries.ContainsKey(Key(k.x, k.y))) Remove(Key(k.x, k.y));
            foreach (Vector2Int k in fine)
                if (units.TryGetValue(Key(k.x, k.y), out Unit u))
                {
                    FreeQuad(u.Water);
                    units.Remove(Key(k.x, k.y));
                }
        }

        private void Select(Vector2 camera, float now)
        {
            float radius = TdConfig.WaterRadiusKm.Value * 1000f;
            float keep = radius + Mathf.Max(0f, TdConfig.WaterKeepKm.Value) * 1000f;
            bool diskOk = full.DiskOk();
            drop.Clear();
            foreach (KeyValuePair<long, Entry> kv in entries)
                if (!diskOk || (Distance(kv.Value.Bi, kv.Value.Bj, camera) > keep &&
                                (!Focus.HasValue || Distance(kv.Value.Bi, kv.Value.Bj, Focus.Value) > keep))) drop.Add(kv.Key);
            foreach (long k in drop) Remove(k);
            if (!diskOk) return;
            if (Focus.HasValue) Want(Focus.Value, 1000f, now);
            Want(camera, radius, now);
        }

        private void Want(Vector2 camera, float radius, float now)
        {
            float size = BlockTerrain.Block * BlockTerrain.Spacing;
            int cbi, cbj;
            BlockTerrain.BlockOf(camera.x, camera.y, out cbi, out cbj);
            int n = Mathf.CeilToInt(radius / size) + 1;
            for (int di = -n; di <= n; di++)
            for (int dj = -n; dj <= n; dj++)
            {
                int bi = cbi + di, bj = cbj + dj;
                if (Distance(bi, bj, camera) > radius) continue;
                long key = Key(bi, bj);
                Entry e;
                if (!entries.TryGetValue(key, out e))
                {
                    if (NearVanilla(mask, bi, bj)) continue;
                    entries[key] = e = new Entry { Bi = bi, Bj = bj };
                }
                if (e.Reading != null || e.Ready != null || e.Done || now < e.RetryAt) continue;
                string dir = folder;
                bool narrow = TdConfig.RiversEnabled.Value;
                float step = BlockTerrain.Spacing, slope = TdConfig.WaterSink.Value * 0.001f;
                e.Reading = Task.Run(() => Read(dir, bi, bj, narrow, step, slope));
            }
        }

        // ---- reading (worker threads) ---------------------------------------------------------------------------------------------------

        private static Loaded Read(string dir, int bi, int bj, bool narrow, float step, float slope)
        {
            try
            {
                string name = bi + "_" + bj;
                if (!BitConverter.IsLittleEndian) return new Loaded { Error = "big-endian machine" };
                // The block is written after its water files, so once it is there they are complete.
                if (!File.Exists(Path.Combine(dir, "b_" + name + ".f32"))) return new Loaded { Missing = true };
                Loaded r = new Loaded();
                string error;
                byte[] land = slope > 0f ? Buffers.ReadFile(Path.Combine(dir, "b_" + name + ".f32")) : null;
                if (land != null && land.Length != Samples * Samples * 4) return new Loaded { Error = "(its ground) has " + land.Length + " bytes (being written?)" };
                if (File.Exists(Path.Combine(dir, "v_" + name + ".none")))
                {
                    r.None = true;
                }
                else
                {
                    string path = Path.Combine(dir, "v_" + name + ".f32");
                    if (!File.Exists(path)) return new Loaded { Missing = true };
                    byte[] data = Buffers.ReadFile(path);
                    if (data.Length != Samples * Samples * 4) return new Loaded { Error = "has " + data.Length + " bytes (being written?)" };
                    if (land != null) LevelSink.Apply(data, land, 0, Samples, step, slope);
                    r.Rows = Cut(data, Samples, 0, 0, Samples, out r.Min, out r.Max, out error);
                    Buffers.ReturnBytes(data);
                    if (error != null) return new Loaded { Error = error };
                }
                string all = Path.Combine(dir, "w_" + name + ".f32");
                if (!narrow || !File.Exists(all))
                {
                    if (land != null) Buffers.ReturnBytes(land);
                    return r;
                }
                byte[] levels = Buffers.ReadFile(all);
                if (levels.Length != Samples * Samples * 4) return new Loaded { Error = "(rivers) has " + levels.Length + " bytes (being written?)" };
                if (land != null)
                {
                    LevelSink.Apply(levels, land, 0, Samples, step, slope);
                    Buffers.ReturnBytes(land);
                }
                r.Quads = new Quad[4];
                for (int k = 0; k < 4; k++)
                {
                    Quad q = r.Quads[k] = new Quad();
                    q.Rows = Cut(levels, Samples, k / 2 * Half, k % 2 * Half, Half + 1, out q.Min, out q.Max, out error);
                    if (error != null) return new Loaded { Error = "(rivers) " + error };
                }
                Buffers.ReturnBytes(levels);
                return r;
            }
            catch (Exception e)
            {
                return new Loaded { Error = e.Message };
            }
        }

        // n x n samples from (row, col) of levels in rows of `width`, turned south to north as the texture wants them.
        private static byte[] Cut(byte[] data, int width, int row, int col, int n, out float min, out float max, out string error)
        {
            byte[] rows = Buffers.RentBytes(n * n * 4);
            for (int r = 0; r < n; r++)
                Buffer.BlockCopy(data, ((row + n - 1 - r) * width + col) * 4, rows, r * n * 4, n * 4);
            min = float.MaxValue;
            max = float.MinValue;
            error = null;
            for (int k = 0; k < rows.Length; k += 4)
            {
                float v = BitConverter.ToSingle(rows, k);
                if (float.IsNaN(v) || float.IsInfinity(v))
                {
                    error = "holds a level that is not a number";
                    return rows;
                }
                if (v < min) min = v;
                if (v > max) max = v;
            }
            return rows;
        }

        private void CollectReads(float now)
        {
            foreach (Entry e in entries.Values)
            {
                if (e.Reading == null || !e.Reading.IsCompleted) continue;
                Loaded r = e.Reading.IsFaulted || e.Reading.IsCanceled
                    ? new Loaded { Error = e.Reading.Exception != null ? e.Reading.Exception.GetBaseException().Message : "cancelled" }
                    : e.Reading.Result;
                e.Reading = null;
                if (r.Missing)
                {
                    e.RetryAt = now + 3f;
                }
                else if (r.Error != null)
                {
                    failed++;
                    e.RetryAt = now + 5f;
                    if (!e.Warned) Log.Warn("[WATER] water of block (" + e.Bi + "," + e.Bj + ") " + r.Error + "; trying again");
                    e.Warned = true;
                }
                else
                {
                    e.None = r.None;
                    if (r.None) nones++;
                    e.Quads = r.Quads;
                    if (r.None) continue;
                    e.Ready = r;
                    uploads.Add(e);
                }
            }
        }

        // ---- Crest inputs (main thread) ----------------------------------------------------------------------------------------------

        private void Upload(float now)
        {
            int budget = Mathf.Max(1, TdConfig.WaterUploadsPerFrame.Value);
            while (budget > 0 && uploads.Count > 0)
            {
                Entry e = uploads[0];
                uploads.RemoveAt(0);
                Loaded r = e.Ready;
                e.Ready = null;
                if (r == null || e.Input != null || !entries.ContainsKey(Key(e.Bi, e.Bj))) continue;
                budget--;
                Stopwatch clock = Stopwatch.StartNew();
                float s = BlockTerrain.Spacing;
                try
                {
                    string name = e.Bi + "," + e.Bj;
                    e.Texture = CrestWater.LevelTexture(Samples, r.Rows, "SP2TD water " + name);
                    Buffers.ReturnBytes(r.Rows);
                    r.Rows = null;
                    e.Min = r.Min;
                    e.Max = r.Max;
                    e.Input = CrestWater.Create(parent, "SP2TD Water " + name, e.Texture, e.Bj * BlockTerrain.Block * s, -e.Bi * BlockTerrain.Block * s,
                                                Samples * s, Samples * s, r.Min, r.Max, blend, TdConfig.WaterQueue.Value);
                    if (e.Input == null) throw new InvalidOperationException("Crest's level input can't be set up");
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn("[WATER] block (" + e.Bi + "," + e.Bj + "): " + ex.Message);
                    Free(e);
                    e.RetryAt = now + 30f;
                    continue;
                }
                double ms = clock.Elapsed.TotalMilliseconds;
                made++;
                uploadMs += ms;
                if (ms > uploadMax) uploadMax = ms;
                if (made <= 3)
                    Log.Info("[WATER] block (" + e.Bi + "," + e.Bj + "): water levels " + r.Min.ToString("0", CultureInfo.InvariantCulture) + ".." +
                             r.Max.ToString("0.#", CultureInfo.InvariantCulture) + " m, input made in " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
            }
        }

        // ---- fine units ---------------------------------------------------------------------------------------------------------------

        // The levels of every fine unit whose ground is in memory: read before its tiles are shown.
        private void SelectUnits(float now)
        {
            unitsWanted.Clear();
            if (TdConfig.RiversEnabled.Value) ground.FineUnits(unitsWanted);
            drop.Clear();
            foreach (long k in units.Keys)
                if (!unitsWanted.Contains(k)) drop.Add(k);
            foreach (long k in drop)
            {
                FreeQuad(units[k].Water);
                units.Remove(k);
            }
            foreach (long k in unitsWanted)
            {
                Unit e;
                if (!units.TryGetValue(k, out e))
                {
                    int u = (int)(k >> 32), v = (int)(uint)k;
                    if (NearVanilla(mask, LowGridStore.FloorDiv(u, 4), LowGridStore.FloorDiv(v, 4))) continue;
                    units[k] = e = new Unit { U = u, V = v };
                }
                if (e.Read || e.Reading != null || now < e.RetryAt) continue;
                string path = Path.Combine(folder, "g_" + e.U + "_" + e.V + ".f32"), under = Path.Combine(folder, "f_" + e.U + "_" + e.V + ".f32");
                float step = BlockTerrain.Spacing * 0.5f, slope = TdConfig.WaterSink.Value * 0.001f;
                e.Reading = Task.Run(() => ReadUnit(path, under, step, slope));
            }
        }

        // The ground's file is written after this one, so without it there is only the plain sea.
        private static Loaded ReadUnit(string path, string under, float step, float slope)
        {
            try
            {
                if (!File.Exists(path)) return new Loaded { None = true };
                int n = FineStore.Half;
                byte[] data = Buffers.ReadFile(path);
                if (data.Length != n * n * 4) return new Loaded { Error = "has " + data.Length + " bytes (being written?)" };
                if (slope > 0f && File.Exists(under))
                {
                    byte[] land = Buffers.ReadFile(under);
                    int skip = FineStore.Samples * FineStore.Samples * 4;      // the ground every 15 m follows that every 7.5 m
                    if (land.Length == skip + n * n * 4) LevelSink.Apply(data, land, skip, n, step, slope);
                    Buffers.ReturnBytes(land);
                }
                Loaded r = new Loaded();
                r.Rows = Cut(data, n, 0, 0, n, out r.Min, out r.Max, out r.Error);
                Buffers.ReturnBytes(data);
                return r;
            }
            catch (Exception e)
            {
                return new Loaded { Error = e.Message };
            }
        }

        private void ShowUnits(float now)
        {
            bool madeOne = false;
            unitsOn = 0;
            foreach (Unit e in units.Values)
            {
                if (e.Reading != null && e.Reading.IsCompleted)
                {
                    Loaded r = e.Reading.IsFaulted || e.Reading.IsCanceled ? new Loaded { Error = "could not be read" } : e.Reading.Result;
                    e.Reading = null;
                    if (r.Error != null)
                    {
                        failed++;
                        e.RetryAt = now + 5f;
                        if (!e.Warned) Log.Warn("[RIVERS] water of fine unit (" + e.U + "," + e.V + ") " + r.Error + "; trying again");
                        e.Warned = true;
                        continue;
                    }
                    e.Read = true;
                    if (!r.None) e.Water = new Quad { Rows = r.Rows, Min = r.Min, Max = r.Max };
                }
                Quad q = e.Water;
                if (q == null) continue;
                if (q.Input == null && !madeOne)
                {
                    madeOne = true;
                    float s = BlockTerrain.Spacing;
                    int px = FineStore.Unit;
                    if (!MakeInput(q, "SP2TD fine rivers " + e.U + "," + e.V, (e.V + 0.5f) * px - Half, (e.U + 0.5f) * px - Half, FineStore.Half, s * 0.5f,
                                   TdConfig.WaterQueue.Value + 2))
                    {
                        e.Water = null;
                        continue;
                    }
                    if (++unitsMade == 1)
                        Log.Info("[RIVERS] first water of the fine ground: unit (" + e.U + "," + e.V + "), levels " +
                                 q.Min.ToString("0", CultureInfo.InvariantCulture) + ".." + q.Max.ToString("0.#", CultureInfo.InvariantCulture) + " m");
                }
                if (q.Input == null) continue;
                bool on = ground.IsFineShown(e.U, e.V);
                if (on) unitsOn++;
                if (q.Input.gameObject.activeSelf != on) q.Input.gameObject.SetActive(on);
            }
        }

        // The finest ground around rivers (RiverDetail) brings its own levels, over all others: streams of their real width, with falls.
        private void ShowDetails()
        {
            detailTiles.Clear();
            if (TdConfig.RiversEnabled.Value) ground.DetailTiles(detailTiles);
            if (details.Count > 0)
            {
                detailDrop.Clear();
                foreach (RiverDetail.Result d in details.Keys)
                {
                    bool there = false;
                    foreach (Streamer.DetailTile t in detailTiles)
                        if (ReferenceEquals(t.Data, d))
                        {
                            there = true;
                            break;
                        }
                    if (!there) detailDrop.Add(d);
                }
                foreach (RiverDetail.Result d in detailDrop)
                {
                    FreeQuad(details[d]);
                    details.Remove(d);
                }
            }
            int budget = 2;   // a frame
            foreach (Streamer.DetailTile t in detailTiles)
            {
                if (budget == 0) break;
                if (details.ContainsKey(t.Data)) continue;
                int bi, bj;
                BlockTerrain.BlockOf(t.X, t.Z, out bi, out bj);
                Quad q = new Quad { Min = t.Data.MinLevel, Max = t.Data.MaxLevel };
                details[t.Data] = q;
                if (NearVanilla(mask, bi, bj)) continue;
                budget--;
                int n = RiverDetail.N;
                q.Rows = Buffers.RentBytes(n * n * 4);
                for (int r = 0; r < n; r++) Buffer.BlockCopy(t.Data.Levels, (n - 1 - r) * n * 4, q.Rows, r * n * 4, n * 4);
                float s = BlockTerrain.Spacing;
                string name = "SP2TD near river " + t.X.ToString("0", CultureInfo.InvariantCulture) + "," + t.Z.ToString("0", CultureInfo.InvariantCulture);
                if (!MakeInput(q, name, t.X / s, -t.Z / s, n, t.Step, TdConfig.WaterQueue.Value + 3)) continue;
                if (++detailsMade == 1)
                    Log.Info("[RIVERS] first water of the rivers' own ground: " + t.Step.ToString("0.0", CultureInfo.InvariantCulture) + " m samples, levels " +
                             q.Min.ToString("0", CultureInfo.InvariantCulture) + ".." + q.Max.ToString("0.#", CultureInfo.InvariantCulture) + " m");
                float strength = TdConfig.FlowEnabled.Value ? TdConfig.FoamStrength.Value * 2f : 0f;
                if (t.Data.Foam == null || strength <= 0f) continue;
                try
                {
                    ushort[] white = Buffers.Rent<ushort>(n * n);
                    for (int r = 0; r < n; r++)
                        for (int c = 0; c < n; c++) white[r * n + c] = RiverCurrent.Half(t.Data.Foam[(n - 1 - r) * n + c]);
                    q.Foam = CrestWater.DataTexture(n, white, TextureFormat.RHalf, name + " foam");
                    Buffers.Return(white);
                    q.FoamInput = CrestWater.CreateFoam(parent, name + " foam", q.Foam, t.X, t.Z, n * t.Step, TdConfig.WaterQueue.Value + 3, strength);
                }
                catch (Exception e)
                {
                    Log.Warn("[RIVERS] " + name + ": no foam: " + e.Message);
                }
            }
        }

        // The narrow rivers: each quadrant's input is made the first time its 30 m tile is shown (one a frame) and then switched with it.
        private void ShowRivers()
        {
            bool made = false;
            quadsOn = 0;
            foreach (Entry e in entries.Values)
            {
                if (e.Quads == null) continue;
                for (int k = 0; k < 4; k++)
                {
                    Quad q = e.Quads[k];
                    if (q == null) continue;
                    bool on = ground.IsFinestShown(e.Bi * 2 + k / 2, e.Bj * 2 + k % 2);
                    if (on && q.Input == null && !made)
                    {
                        made = true;
                        if (!MakeQuad(e, q, k)) e.Quads[k] = null;
                    }
                    if (q.Input == null) continue;
                    if (on) quadsOn++;
                    if (q.Input.gameObject.activeSelf != on) q.Input.gameObject.SetActive(on);
                }
            }
        }

        private bool MakeQuad(Entry e, Quad q, int k)
        {
            string name = e.Bi + "," + e.Bj + " " + k;
            float row = e.Bi * BlockTerrain.Block - Half + (k / 2 + 0.5f) * Half, col = e.Bj * BlockTerrain.Block - Half + (k % 2 + 0.5f) * Half;
            if (!MakeInput(q, "SP2TD rivers " + name, col, row, Half + 1, BlockTerrain.Spacing, TdConfig.WaterQueue.Value + 1)) return false;
            quadsMade++;
            if (quadsMade == 1) Log.Info("[RIVERS] first narrow rivers in the game's water: block (" + name + ")");
            return true;
        }

        // q's input of n x n samples, `step` metres apart, centred on native pixel (row, col).
        private bool MakeInput(Quad q, string name, float col, float row, int n, float step, int queue)
        {
            float s = BlockTerrain.Spacing;
            try
            {
                q.Texture = CrestWater.LevelTexture(n, q.Rows, name);
                Buffers.ReturnBytes(q.Rows);
                q.Rows = null;
                q.Input = CrestWater.Create(parent, name, q.Texture, col * s, -row * s, n * step, n * step, q.Min, q.Max, LodInputBlend.Off, queue);
                if (q.Input == null) throw new InvalidOperationException("Crest's level input can't be set up");
                return true;
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warn("[RIVERS] " + name + ": " + ex.Message);
                FreeQuad(q);
                return false;
            }
        }

        private static void FreeQuad(Quad q)
        {
            if (q == null) return;
            if (q.Input != null) UnityEngine.Object.Destroy(q.Input.gameObject);
            if (q.Texture != null) UnityEngine.Object.Destroy(q.Texture);
            if (q.FoamInput != null) UnityEngine.Object.Destroy(q.FoamInput.gameObject);
            if (q.Foam != null) UnityEngine.Object.Destroy(q.Foam);
            q.Input = null;
            q.Texture = null;
            q.FoamInput = null;
            q.Foam = null;
        }

        // The culling range of each input follows the sea's height in Unity coordinates (the floating origin can move it).
        private void KeepHeights()
        {
            float sea = CrestWater.SeaLevelY;
            if (sea == lastSea) return;
            lastSea = sea;
            foreach (Entry e in entries.Values)
            {
                if (e.Input != null) CrestWater.UpdateHeights(e.Input, e.Min, e.Max);
                if (e.Quads == null) continue;
                foreach (Quad q in e.Quads)
                    if (q != null && q.Input != null) CrestWater.UpdateHeights(q.Input, q.Min, q.Max);
            }
            foreach (Unit e in units.Values)
                if (e.Water != null && e.Water.Input != null) CrestWater.UpdateHeights(e.Water.Input, e.Water.Min, e.Water.Max);
            foreach (Quad q in details.Values)
                if (q.Input != null) CrestWater.UpdateHeights(q.Input, q.Min, q.Max);
        }

        private void Free(Entry e)
        {
            if (e.Input != null)
            {
                UnityEngine.Object.Destroy(e.Input.gameObject);
                e.Input = null;
                freed++;
            }
            if (e.Texture != null)
            {
                UnityEngine.Object.Destroy(e.Texture);
                e.Texture = null;
            }
        }

        private static void FreeQuads(Entry e)
        {
            if (e.Quads == null) return;
            foreach (Quad q in e.Quads) FreeQuad(q);
            e.Quads = null;
        }

        private void Remove(long key)
        {
            Entry e;
            if (!entries.TryGetValue(key, out e)) return;
            Free(e);
            FreeQuads(e);
            entries.Remove(key);
        }

        private void Report(float now)
        {
            if (!CrestWater.HasWater) return;
            if (!loggedCrest)
            {
                loggedCrest = true;
                Log.Info("[WATER] Crest: " + CrestWater.Describe());
            }
            int state = CrestWater.LevelsOn ? 1 : 0;
            if (state != levelsState)
            {
                if (state == 0)
                    Log.Warn("[WATER] the game's \"Rivers and waves\" water setting is off: Crest has no water level data, so lakes and rivers above sea " +
                             "level stay dry (turn it on in the graphics settings)");
                else if (levelsState == 0) Log.Info("[WATER] Crest's water levels are on again: " + CrestWater.Describe());
                levelsState = state;
            }
            float every = TdConfig.WaterLogSeconds.Value;
            if (every <= 0f || now < nextLog) return;
            if (nextLog > 0f)
                Log.Info("[WATER] inputs " + Inputs + " (" + entries.Count + " blocks near, " + nones + " without raised water), made " + made + ", freed " +
                         freed + (failed > 0 ? ", failed " + failed : "") + (made > 0 ? ", " + (uploadMs / made).ToString("0.0", CultureInfo.InvariantCulture) +
                         " ms each (max " + uploadMax.ToString("0.0", CultureInfo.InvariantCulture) + ")" : "") + "; narrow rivers in " + quadsOn + " tile(s), fine ones in " +
                         unitsOn + " unit(s), the finest in " + details.Count + " tile(s); levels " + (state == 1 ? "on" : "OFF"));
            nextLog = now + every;
        }

        public int Dispose()
        {
            int n = 0;
            foreach (Entry e in entries.Values)
            {
                if (e.Input != null) n++;
                Free(e);
                FreeQuads(e);
            }
            entries.Clear();
            uploads.Clear();
            foreach (Unit e in units.Values) FreeQuad(e.Water);
            units.Clear();
            foreach (Quad q in details.Values) FreeQuad(q);
            details.Clear();
            CrestWater.RestorePrecision();
            CrestWater.UseGround(false, float.MaxValue, 1f);
            return n;
        }
    }
}
