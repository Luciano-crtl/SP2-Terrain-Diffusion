using System;
using System.Collections.Concurrent;
using System.IO;
using SP2TerrainDiffusion.Ground;

namespace SP2TerrainDiffusion.Civil
{
    // Where there is water under a road, and how high: the levels the server wrote with each block (w_ with the narrow rivers, or v_; none: the sea).
    // Read by the workers that build the roads, a few blocks kept.
    internal sealed class RoadWater
    {
        private const int Kept = 24;
        public readonly string Folder;
        private readonly ConcurrentDictionary<long, float[]> levels = new ConcurrentDictionary<long, float[]>(), grounds = new ConcurrentDictionary<long, float[]>();

        public RoadWater(string folder)
        {
            Folder = folder;
        }

        // The water's level at the place, negative infinity on dry ground. The levels go on under the banks, so only samples under water count.
        public float Level(double x, double z)
        {
            double fi = -z / BlockTerrain.Spacing + BlockTerrain.Block / 2, fj = x / BlockTerrain.Spacing + BlockTerrain.Block / 2;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj), bi = LowGridStore.FloorDiv(i, BlockTerrain.Block), bj = LowGridStore.FloorDiv(j, BlockTerrain.Block);
            float[] ground = Read(grounds, bi, bj, "b_", null);
            if (ground == null) return float.NegativeInfinity;
            float[] level = Read(levels, bi, bj, "w_", "v_");
            int k = (i - bi * BlockTerrain.Block) * BlockTerrain.Samples + j - bj * BlockTerrain.Block;
            float best = float.NegativeInfinity;
            foreach (int c in new[] { k, k + 1, k + BlockTerrain.Samples, k + BlockTerrain.Samples + 1 })
            {
                float w = level != null ? level[c] : 0f;
                if (ground[c] < w && w > best) best = w;
            }
            return best;
        }

        private float[] Read(ConcurrentDictionary<long, float[]> from, int bi, int bj, string name, string otherwise)
        {
            long key = ((long)bi << 32) ^ (uint)bj;
            if (from.TryGetValue(key, out float[] v)) return v;
            string path = Path.Combine(Folder, name + bi + "_" + bj + ".f32");
            if (!File.Exists(path) && otherwise != null) path = Path.Combine(Folder, otherwise + bi + "_" + bj + ".f32");
            if (File.Exists(path))
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length == BlockTerrain.Samples * BlockTerrain.Samples * 4)
                {
                    v = new float[BlockTerrain.Samples * BlockTerrain.Samples];
                    Buffer.BlockCopy(data, 0, v, 0, data.Length);
                }
            }
            else if (name == "b_") return null;   // not generated yet: ask again
            if (from.Count >= Kept) from.Clear();
            from[key] = v;
            return v;
        }
    }
}
