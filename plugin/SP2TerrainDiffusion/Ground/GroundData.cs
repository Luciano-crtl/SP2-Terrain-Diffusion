using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // A block's low-resolution grid: 65² samples every 8 native px (240 m), from the block itself when it is known (exact samples) or
    // from the server's latent estimate (l_<bi>_<bj>.f32, cheaper, ~30-45 m RMS off). Feeds the far rings (L1..L3) and the wind window.
    internal sealed class LowGridStore
    {
        public const int Step = 8;
        public const int Samples = BlockTerrain.Block / Step + 1;   // 65

        public sealed class Grid
        {
            public float[] Values;
            public bool FromFull;
        }

        private readonly string folder;
        private readonly ConcurrentDictionary<long, Grid> grids = new ConcurrentDictionary<long, Grid>();

        public LowGridStore(string worldFolder)
        {
            folder = Path.Combine(worldFolder, "blocks");
        }

        public int Count => grids.Count;

        private static long Key(int bi, int bj)
        {
            return ((long)bi << 32) ^ (uint)bj;
        }

        // In memory only: safe and cheap on the main thread.
        public Grid Peek(int bi, int bj)
        {
            Grid g;
            return grids.TryGetValue(Key(bi, bj), out g) ? g : null;
        }

        // Worker threads: memory, else derived from a full block on disk, else the latent grid on disk.
        public Grid Load(int bi, int bj, BlockTerrain full)
        {
            Grid g = Peek(bi, bj);
            if (g != null && g.FromFull) return g;
            float[] block = full.GetIfOnDisk(bi, bj);
            if (block != null) return FromFull(bi, bj, block);
            if (g != null) return g;
            try
            {
                string path = Path.Combine(folder, "l_" + bi + "_" + bj + ".f32");
                if (File.Exists(path)) return Put(bi, bj, File.ReadAllBytes(path), false);
            }
            catch (Exception e)
            {
                Log.Warn("[STREAM] reading the low grid of block (" + bi + "," + bj + "): " + e.Message);
            }
            return null;
        }

        public Grid FromFull(int bi, int bj, float[] block)
        {
            float[] v = new float[Samples * Samples];
            for (int r = 0; r < Samples; r++)
            for (int c = 0; c < Samples; c++)
                v[r * Samples + c] = block[(r * Step) * BlockTerrain.Samples + c * Step];
            Grid g = new Grid { Values = v, FromFull = true };
            grids[Key(bi, bj)] = g;
            return g;
        }

        // An answer of /lowres (source "full" = exact samples of the block).
        public Grid Put(int bi, int bj, byte[] data, bool fromFull)
        {
            if (data == null || data.Length != Samples * Samples * 4) return null;
            float[] v = new float[Samples * Samples];
            Buffer.BlockCopy(data, 0, v, 0, data.Length);
            Grid g = new Grid { Values = v, FromFull = fromFull };
            grids.AddOrUpdate(Key(bi, bj), g, (k, old) => old.FromFull && !fromFull ? old : g);
            return Peek(bi, bj);
        }

        // Bilinear on the grids in memory; MissingHeight where there is none.
        public float Height(float x, float z)
        {
            double fi = -z / (double)BlockTerrain.Spacing;
            double fj = x / (double)BlockTerrain.Spacing;
            int i = (int)Math.Floor(fi / Step) * Step;
            int j = (int)Math.Floor(fj / Step) * Step;
            int bi = FloorDiv(i + BlockTerrain.Block / 2, BlockTerrain.Block);
            int bj = FloorDiv(j + BlockTerrain.Block / 2, BlockTerrain.Block);
            Grid g = Peek(bi, bj);
            if (g == null) return BlockTerrain.MissingHeight;
            int li = (i - (bi * BlockTerrain.Block - BlockTerrain.Block / 2)) / Step;   // 0..63
            int lj = (j - (bj * BlockTerrain.Block - BlockTerrain.Block / 2)) / Step;
            float ti = (float)((fi - i) / Step);
            float tj = (float)((fj - j) / Step);
            float[] b = g.Values;
            int k = li * Samples + lj;
            float top = b[k] + (b[k + 1] - b[k]) * tj;
            float bottom = b[k + Samples] + (b[k + Samples + 1] - b[k + Samples]) * tj;
            return top + (bottom - top) * ti;
        }

        public void TrimFar(int bi, int bj, int keepRadius)
        {
            foreach (long key in grids.Keys)
            {
                int ki = (int)(key >> 32);
                int kj = (int)(uint)key;
                if (Math.Abs(ki - bi) > keepRadius || Math.Abs(kj - bj) > keepRadius)
                {
                    Grid dropped;
                    grids.TryRemove(key, out dropped);
                }
            }
        }

        internal static int FloorDiv(int a, int b)
        {
            int q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
            return q;
        }
    }

    // "Vanilla + procedural": the generated ground keeps clear of the vanilla islands. Inside their area (vanilla_footprint.json, or
    // the area measured in game 0.1.100 when there is no file yet) it is pushed deep under their own sea floor; around it a margin of
    // open sea, then a slope back up to the generated ground. P6 replaces this with a lake shaped by the relief.
    internal sealed class HybridMask
    {
        public readonly float MinX, MinZ, MaxX, MaxZ;
        private readonly float margin, falloff, deep, sea;

        private HybridMask(float minX, float minZ, float maxX, float maxZ)
        {
            MinX = minX;
            MinZ = minZ;
            MaxX = maxX;
            MaxZ = maxZ;
            margin = Mathf.Max(0f, TdConfig.HybridMarginKm.Value) * 1000f;
            falloff = Mathf.Max(100f, TdConfig.HybridFalloffKm.Value * 1000f);
            deep = TdConfig.HybridReservedDepth.Value;
            sea = TdConfig.HybridSeaDepth.Value;
        }

        public static HybridMask Load(out string source)
        {
            string path = Addons.VanillaFootprint.FilePath;
            try
            {
                if (File.Exists(path))
                {
                    object json = MiniJson.Parse(File.ReadAllText(path));
                    Dictionary<string, object> area = MiniJson.Obj(json, "heightmapArea");
                    if (area != null)
                    {
                        source = "vanilla_footprint.json";
                        return new HybridMask((float)MiniJson.Num(area, "minX"), (float)MiniJson.Num(area, "minZ"),
                            (float)MiniJson.Num(area, "maxX"), (float)MiniJson.Num(area, "maxZ"));
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("[STREAM] reading " + path + ": " + e.Message);
            }
            source = "built-in area (no vanilla_footprint.json yet)";
            return new HybridMask(0f, -40500f, 16200f, 8100f);
        }

        // Distance from (x, z) to the vanilla area (0 inside).
        public float Distance(float x, float z)
        {
            float dx = Mathf.Max(0f, Mathf.Max(MinX - x, x - MaxX));
            float dz = Mathf.Max(0f, Mathf.Max(MinZ - z, z - MaxZ));
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // The square [x0, x0+size] x [z0, z0+size] touches the vanilla area.
        public bool Overlaps(float x0, float z0, float size)
        {
            return x0 < MaxX && x0 + size > MinX && z0 < MaxZ && z0 + size > MinZ;
        }

        public float Apply(float x, float z, float h)
        {
            float d = Distance(x, z);
            if (d <= 0f) return deep;
            if (d <= margin) return Mathf.Min(h, sea);
            float t = Mathf.Clamp01((d - margin) / falloff);
            t = t * t * (3f - 2f * t);
            return Mathf.Lerp(Mathf.Min(h, sea), h, t);
        }

        public string Text => "vanilla area X " + (MinX / 1000f).ToString("0.#") + ".." + (MaxX / 1000f).ToString("0.#") + " km, Z " +
                              (MinZ / 1000f).ToString("0.#") + ".." + (MaxZ / 1000f).ToString("0.#") + " km, margin " + (margin / 1000f).ToString("0.#") +
                              " km + " + (falloff / 1000f).ToString("0.#") + " km slope";
    }

    // The ground as the wind and the probes see it: full blocks where loaded, else the low grids; the hybrid mask on top.
    internal sealed class StreamField : IHeightField
    {
        private readonly BlockTerrain full;
        private readonly LowGridStore low;
        private readonly HybridMask mask;

        public StreamField(BlockTerrain full, LowGridStore low, HybridMask mask)
        {
            this.full = full;
            this.low = low;
            this.mask = mask;
        }

        public string Describe => "streamed ground (seed " + full.Seed + ")";

        public float Height(float x, float z)
        {
            float h = full.HeightInMemory(x, z);
            if (float.IsNaN(h)) h = low.Height(x, z);
            return mask != null ? mask.Apply(x, z, h) : h;
        }
    }
}
