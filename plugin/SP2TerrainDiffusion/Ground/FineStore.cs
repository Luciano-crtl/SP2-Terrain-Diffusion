using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using SP2TerrainDiffusion.Water;

namespace SP2TerrainDiffusion.Ground
{
    // Worlds with TerrainSR: the 7.5 m ground the server makes from finished blocks (server/sp2td/terrainsr.py). A unit (u, v) is 128 x 128
    // native px (3.84 km at scale 1), four to a 30 m tile, 4 samples per native px: 513² float32, north row first, starting at native
    // pixel (u*128 - 256, v*128 - 256); units share their edge lines. Then the same ground for 15 m tiles, 257² (its river beds are wide
    // enough for 15 m samples). Files blocks\f_<u>_<v>.f32, good while the blocks are.
    internal sealed class FineStore
    {
        public const int Unit = 128;
        public const int Sub = 4;
        public const int Samples = Unit * Sub + 1;   // 513
        public const int Half = Unit * Sub / 2 + 1;  // 257

        private readonly string folder;
        private readonly BlockTerrain full;
        private readonly ConcurrentDictionary<long, float[]> units = new ConcurrentDictionary<long, float[]>();
        private readonly ConcurrentDictionary<long, float[]> halves = new ConcurrentDictionary<long, float[]>();

        private readonly ConcurrentDictionary<long, RiverDetail.Rivers> rivers = new ConcurrentDictionary<long, RiverDetail.Rivers>();
        private readonly float riverSize, vertical;

        public FineStore(string worldFolder, BlockTerrain full, float riverSize, float vertical)
        {
            this.riverSize = riverSize;
            this.vertical = vertical;
            folder = Path.Combine(worldFolder, "blocks");
            this.full = full;
        }

        public int Count => units.Count;

        public static long Key(int u, int v) => ((long)u << 32) ^ (uint)v;

        public bool Has(int u, int v) => units.ContainsKey(Key(u, v));

        // Adds the keys of the units in memory.
        public void Keys(HashSet<long> into)
        {
            foreach (KeyValuePair<long, float[]> kv in units) into.Add(kv.Key);
        }

        // In memory only (any thread).
        public float[] Peek(int u, int v)
        {
            float[] h;
            return units.TryGetValue(Key(u, v), out h) ? h : null;
        }

        // The unit's ground every 15 m (Half² heights).
        public float[] PeekHalf(int u, int v)
        {
            float[] h;
            return halves.TryGetValue(Key(u, v), out h) ? h : null;
        }

        // The unit's rivers, for the ground finer than this (RiverDetail); null until LoadRivers.
        public RiverDetail.Rivers PeekRivers(int u, int v)
        {
            RiverDetail.Rivers r;
            return rivers.TryGetValue(Key(u, v), out r) ? r : null;
        }

        // Worker threads: from the files the server wrote before the unit's ground. A damaged or missing file counts as no river.
        public void LoadRivers(int u, int v)
        {
            long key = Key(u, v);
            if (rivers.ContainsKey(key)) return;
            RiverDetail.Rivers r = new RiverDetail.Rivers();
            try
            {
                string name = u + "_" + v, curves = Path.Combine(folder, "c_" + name + ".bin"), water = Path.Combine(folder, "g_" + name + ".f32");
                if (File.Exists(curves))
                {
                    string error;
                    List<float[]> lines = RiverCurrent.Parse(File.ReadAllBytes(curves), out error);
                    float[] levels = null;
                    byte[] data = File.Exists(water) ? Buffers.ReadFile(water) : null;
                    if (data != null && data.Length == Half * Half * 4)
                    {
                        levels = new float[Half * Half];
                        Buffer.BlockCopy(data, 0, levels, 0, data.Length);
                    }
                    Buffers.ReturnBytes(data);
                    if (error == null && levels != null) r = RiverDetail.Read(lines, levels, BlockTerrain.Spacing, riverSize, vertical);
                }
            }
            catch (Exception e)
            {
                Log.Warn("[STREAM] reading the rivers of fine unit (" + u + "," + v + "): " + e.Message);
            }
            rivers[key] = r;
        }

        // Worker threads: from memory or the disk; false when it has to be made first.
        public bool Load(int u, int v)
        {
            if (Has(u, v)) return true;
            if (!full.DiskOk()) return false;
            try
            {
                string path = Path.Combine(folder, "f_" + u + "_" + v + ".f32");
                if (!File.Exists(path)) return false;
                byte[] data = Buffers.ReadFile(path);
                bool ok = Put(u, v, data);
                Buffers.ReturnBytes(data);
                return ok;
            }
            catch (Exception e)
            {
                Log.Warn("[STREAM] reading fine ground (" + u + "," + v + "): " + e.Message);
                return false;
            }
        }

        public bool Put(int u, int v, byte[] data)
        {
            if (data == null || data.Length != (Samples * Samples + Half * Half) * 4 || !BitConverter.IsLittleEndian) return false;
            float[] h = new float[Samples * Samples], half = new float[Half * Half];
            Buffer.BlockCopy(data, 0, h, 0, h.Length * 4);
            Buffer.BlockCopy(data, h.Length * 4, half, 0, half.Length * 4);
            halves[Key(u, v)] = half;   // first: Has looks at units
            units[Key(u, v)] = h;
            return true;
        }

        // Its ground changed on the disk (or has to be made again).
        public void Drop(int u, int v)
        {
            long key = Key(u, v);
            float[] dropped;
            RiverDetail.Rivers gone;
            rivers.TryRemove(key, out gone);
            units.TryRemove(key, out dropped);
            halves.TryRemove(key, out dropped);
        }

        public void Trim(Func<int, int, bool> keep)
        {
            foreach (long key in units.Keys)
            {
                float[] dropped;
                if (keep((int)(key >> 32), (int)(uint)key)) continue;
                RiverDetail.Rivers gone;
                rivers.TryRemove(key, out gone);
                units.TryRemove(key, out dropped);
                halves.TryRemove(key, out dropped);
            }
        }

        // The level of the water at the place (worker threads: may read the unit's rivers); NaN where its ground is not in memory.
        public float Water(float x, float z)
        {
            const int side = Half - 1;
            double fi = (-z / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub / 2, fj = (x / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub / 2;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj), u = LowGridStore.FloorDiv(i, side), v = LowGridStore.FloorDiv(j, side);
            if (!Has(u, v)) return float.NaN;
            RiverDetail.Rivers r = PeekRivers(u, v);
            if (r == null)
            {
                LoadRivers(u, v);
                r = PeekRivers(u, v);
            }
            if (r == null || r.Levels == null) return 0f;
            float[] w = r.Levels;
            int k = (i - u * side) * Half + (j - v * side);
            float ti = (float)(fi - i), tj = (float)(fj - j), top = w[k] + (w[k + 1] - w[k]) * tj, low = w[k + Half] + (w[k + Half + 1] - w[k + Half]) * tj;
            return top + (low - top) * ti;
        }

        // Of the ground every 15 m as Unity draws it; NaN where there is none.
        public float HeightHalf(float x, float z)
        {
            const int side = Half - 1;
            double fi = (-z / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub / 2, fj = (x / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub / 2;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj), u = LowGridStore.FloorDiv(i, side), v = LowGridStore.FloorDiv(j, side);
            float[] h = PeekHalf(u, v);
            if (h == null) return float.NaN;
            int k = (i - u * side) * Half + (j - v * side);
            float ti = (float)(fi - i), tj = (float)(fj - j);
            return ti + tj < 1f ? h[k] + (h[k + 1] - h[k]) * tj + (h[k + Half] - h[k]) * ti
                                : h[k + Half + 1] + (h[k + Half] - h[k + Half + 1]) * (1f - tj) + (h[k + 1] - h[k + Half + 1]) * (1f - ti);
        }

        // Bilinear on the units in memory; NaN where there is none.
        public float Height(float x, float z, bool drawn = false)
        {
            double fi = (-z / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub;
            double fj = (x / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj);
            int u = LowGridStore.FloorDiv(i, Unit * Sub), v = LowGridStore.FloorDiv(j, Unit * Sub);
            float[] h = Peek(u, v);
            if (h == null) return float.NaN;
            int k = (i - u * Unit * Sub) * Samples + (j - v * Unit * Sub);
            float ti = (float)(fi - i), tj = (float)(fj - j);
            if (drawn)   // the two triangles Unity makes of a square, split from its south-west to its north-east corner
                return ti + tj < 1f ? h[k] + (h[k + 1] - h[k]) * tj + (h[k + Samples] - h[k]) * ti
                                    : h[k + Samples + 1] + (h[k + Samples] - h[k + Samples + 1]) * (1f - tj) + (h[k + 1] - h[k + Samples + 1]) * (1f - ti);
            float top = h[k] + (h[k + 1] - h[k]) * tj;
            float bottom = h[k + Samples] + (h[k + Samples + 1] - h[k + Samples]) * tj;
            return top + (bottom - top) * ti;
        }
    }
}
