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
    internal sealed class WaterStreamer
    {
        private const int Samples = BlockTerrain.Samples;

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
        }

        private sealed class Loaded
        {
            public byte[] Rows;     // south to north, as the texture wants them
            public float Min, Max;
            public bool None, Missing;
            public string Error;
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();
        private readonly List<Entry> uploads = new List<Entry>();
        private readonly List<long> drop = new List<long>();
        private readonly string folder;
        private readonly BlockTerrain full;
        private readonly HybridMask mask;
        private readonly Transform parent;
        private readonly LodInputBlend blend;
        private float nextSelect, nextLog;
        private bool loggedCrest;
        private int levelsState = -1;   // -1 unknown, 0 off, 1 on
        private int made, freed, nones, failed;
        private double uploadMs, uploadMax;
        private float lastSea = float.NaN;

        public WaterStreamer(string worldFolder, BlockTerrain full, HybridMask mask, Transform parent)
        {
            folder = Path.Combine(worldFolder, "blocks");
            this.full = full;
            this.mask = mask;
            this.parent = parent;
            blend = CrestWater.ParseBlend(TdConfig.WaterBlend.Value);
            Log.Info("[WATER] raised water within " + TdConfig.WaterRadiusKm.Value.ToString("0.#", CultureInfo.InvariantCulture) + " km of the camera (blend " +
                     blend + ", queue " + TdConfig.WaterQueue.Value + ")");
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
                KeepHeights();
                if (TdConfig.WaterPrecise.Value && CrestWater.LevelsOn) CrestWater.UsePrecision();
                Report(now);
            }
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

        private void Select(Vector2 camera, float now)
        {
            float size = BlockTerrain.Block * BlockTerrain.Spacing;
            float radius = TdConfig.WaterRadiusKm.Value * 1000f;
            float keep = radius + Mathf.Max(0f, TdConfig.WaterKeepKm.Value) * 1000f;
            bool diskOk = full.DiskOk();
            drop.Clear();
            foreach (KeyValuePair<long, Entry> kv in entries)
                if (!diskOk || Distance(kv.Value.Bi, kv.Value.Bj, camera) > keep) drop.Add(kv.Key);
            foreach (long k in drop) Remove(k);
            if (!diskOk) return;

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
                if (e.Reading != null || e.Ready != null || e.Input != null || e.None || now < e.RetryAt) continue;
                string dir = folder;
                e.Reading = Task.Run(() => Read(dir, bi, bj));
            }
        }

        // ---- reading (worker threads) ---------------------------------------------------------------------------------------------------

        private static Loaded Read(string dir, int bi, int bj)
        {
            try
            {
                string stem = Path.Combine(dir, "v_" + bi + "_" + bj);
                if (File.Exists(stem + ".none")) return new Loaded { None = true };
                string path = stem + ".f32";
                if (!File.Exists(path)) return new Loaded { Missing = true };   // the block is not generated yet
                byte[] data = File.ReadAllBytes(path);
                int row = Samples * 4;
                if (data.Length != Samples * row) return new Loaded { Error = "has " + data.Length + " bytes (being written?)" };
                if (!BitConverter.IsLittleEndian) return new Loaded { Error = "big-endian machine" };
                byte[] rows = new byte[data.Length];
                for (int r = 0; r < Samples; r++)
                    Buffer.BlockCopy(data, (Samples - 1 - r) * row, rows, r * row, row);
                float min = float.MaxValue, max = float.MinValue;
                for (int k = 0; k < data.Length; k += 4)
                {
                    float v = BitConverter.ToSingle(data, k);
                    if (float.IsNaN(v) || float.IsInfinity(v)) return new Loaded { Error = "holds a level that is not a number" };
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
                return new Loaded { Rows = rows, Min = min, Max = max };
            }
            catch (Exception e)
            {
                return new Loaded { Error = e.Message };
            }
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
                if (r.None)
                {
                    e.None = true;
                    nones++;
                }
                else if (r.Missing)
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

        // The culling range of each input follows the sea's height in Unity coordinates (the floating origin can move it).
        private void KeepHeights()
        {
            float sea = CrestWater.SeaLevelY;
            if (sea == lastSea) return;
            lastSea = sea;
            foreach (Entry e in entries.Values)
                if (e.Input != null) CrestWater.UpdateHeights(e.Input, e.Min, e.Max);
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

        private void Remove(long key)
        {
            Entry e;
            if (!entries.TryGetValue(key, out e)) return;
            Free(e);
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
                         " ms each (max " + uploadMax.ToString("0.0", CultureInfo.InvariantCulture) + ")" : "") + "; levels " + (state == 1 ? "on" : "OFF"));
            nextLog = now + every;
        }

        public int Dispose()
        {
            int n = 0;
            foreach (Entry e in entries.Values)
            {
                if (e.Input != null) n++;
                Free(e);
            }
            entries.Clear();
            uploads.Clear();
            CrestWater.RestorePrecision();
            return n;
        }
    }
}
