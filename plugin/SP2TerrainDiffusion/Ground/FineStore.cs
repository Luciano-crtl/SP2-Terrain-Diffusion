using System;
using System.Collections.Concurrent;
using System.IO;

namespace SP2TerrainDiffusion.Ground
{
    // Worlds with TerrainSR: the 7.5 m ground the server makes from finished blocks (server/sp2td/terrainsr.py). A unit (u, v) is 128 x 128
    // native px (3.84 km at scale 1), four to a 30 m tile, 4 samples per native px: 513² float32, north row first, starting at native
    // pixel (u*128 - 256, v*128 - 256); units share their edge lines. Files blocks\f_<u>_<v>.f32, good while the blocks are.
    internal sealed class FineStore
    {
        public const int Unit = 128;
        public const int Sub = 4;
        public const int Samples = Unit * Sub + 1;   // 513

        private readonly string folder;
        private readonly BlockTerrain full;
        private readonly ConcurrentDictionary<long, float[]> units = new ConcurrentDictionary<long, float[]>();

        public FineStore(string worldFolder, BlockTerrain full)
        {
            folder = Path.Combine(worldFolder, "blocks");
            this.full = full;
        }

        public int Count => units.Count;

        public static long Key(int u, int v) => ((long)u << 32) ^ (uint)v;

        public bool Has(int u, int v) => units.ContainsKey(Key(u, v));

        // In memory only (any thread).
        public float[] Peek(int u, int v)
        {
            float[] h;
            return units.TryGetValue(Key(u, v), out h) ? h : null;
        }

        // Worker threads: from memory or the disk; false when it has to be made first.
        public bool Load(int u, int v)
        {
            if (Has(u, v)) return true;
            if (!full.DiskOk()) return false;
            try
            {
                string path = Path.Combine(folder, "f_" + u + "_" + v + ".f32");
                return File.Exists(path) && Put(u, v, File.ReadAllBytes(path));
            }
            catch (Exception e)
            {
                Log.Warn("[STREAM] reading fine ground (" + u + "," + v + "): " + e.Message);
                return false;
            }
        }

        public bool Put(int u, int v, byte[] data)
        {
            if (data == null || data.Length != Samples * Samples * 4 || !BitConverter.IsLittleEndian) return false;
            float[] h = new float[Samples * Samples];
            Buffer.BlockCopy(data, 0, h, 0, data.Length);
            units[Key(u, v)] = h;
            return true;
        }

        public void Trim(Func<int, int, bool> keep)
        {
            foreach (long key in units.Keys)
            {
                float[] dropped;
                if (!keep((int)(key >> 32), (int)(uint)key)) units.TryRemove(key, out dropped);
            }
        }

        // Bilinear on the units in memory; NaN where there is none.
        public float Height(float x, float z)
        {
            if (units.IsEmpty) return float.NaN;
            double fi = (-z / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub;
            double fj = (x / (double)BlockTerrain.Spacing + BlockTerrain.Block / 2) * Sub;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj);
            int u = LowGridStore.FloorDiv(i, Unit * Sub), v = LowGridStore.FloorDiv(j, Unit * Sub);
            float[] h = Peek(u, v);
            if (h == null) return float.NaN;
            int k = (i - u * Unit * Sub) * Samples + (j - v * Unit * Sub);
            float ti = (float)(fi - i), tj = (float)(fj - j);
            float top = h[k] + (h[k + 1] - h[k]) * tj;
            float bottom = h[k + Samples] + (h[k + Samples + 1] - h[k + Samples]) * tj;
            return top + (bottom - top) * ti;
        }
    }
}
