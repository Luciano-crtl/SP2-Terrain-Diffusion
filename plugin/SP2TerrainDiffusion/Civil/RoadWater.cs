using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
        private readonly ConcurrentDictionary<long, float[]> levels = new ConcurrentDictionary<long, float[]>(), grounds = new ConcurrentDictionary<long, float[]>(), wide = new ConcurrentDictionary<long, float[]>();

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
            for (int n = 0; n < 4; n++)
            {
                int c = k + (n & 1) + (n >> 1) * BlockTerrain.Samples;
                float w = level != null ? level[c] : 0f;
                if (ground[c] < w && w > best) best = w;
            }
            return best;
        }

        // m to the bank of the nearest narrow river (they are in w_ and as lines in r_, not in v_), 1000 where none is near. Only those of the place's own block.
        public float FromRivers(double x, double z)
        {
            float row = (float)(-z / BlockTerrain.Spacing + BlockTerrain.Block / 2), col = (float)(x / BlockTerrain.Spacing + BlockTerrain.Block / 2);
            int bi = LowGridStore.FloorDiv((int)Math.Floor(row), BlockTerrain.Block), bj = LowGridStore.FloorDiv((int)Math.Floor(col), BlockTerrain.Block);
            Lines l = River(bi, bj);
            if (l == null) return 1000f;
            row -= bi * BlockTerrain.Block;
            col -= bj * BlockTerrain.Block;
            int cell = Math.Min((int)(row / Lines.Cell), Lines.Side - 1) * Lines.Side + Math.Min((int)(col / Lines.Cell), Lines.Side - 1);
            if (l.Near[cell] == null) return 1000f;
            float best = 1000f;
            foreach (int k in l.Near[cell])
            {
                float ar = l.Points[k], ac = l.Points[k + 1], dr = l.Points[k + 3] - ar, dc = l.Points[k + 4] - ac, t = dr * dr + dc * dc;
                t = t > 0f ? Math.Max(0f, Math.Min(1f, ((row - ar) * dr + (col - ac) * dc) / t)) : 0f;
                float er = row - ar - t * dr, ec = col - ac - t * dc;
                best = Math.Min(best, (float)Math.Sqrt(er * er + ec * ec) * BlockTerrain.Spacing - 0.5f * (l.Points[k + 2] + t * (l.Points[k + 5] - l.Points[k + 2])));
            }
            return best;
        }

        // A block's narrow rivers: row, column (samples from its first one) and width (m) of each point, and which stretches come near each square of it.
        private sealed class Lines
        {
            public const int Cell = 16, Side = BlockTerrain.Block / Cell;
            public readonly List<float> Points = new List<float>();
            public readonly List<int>[] Near = new List<int>[Side * Side];

            public Lines(byte[] d)
            {
                int count = d.Length >= 4 ? BitConverter.ToInt32(d, 0) : 0, at = 4;
                for (int line = 0; line < count && at + 4 <= d.Length; line++)
                {
                    int n = BitConverter.ToInt32(d, at);
                    at += 4;
                    if (n < 0 || n > (d.Length - at) / 16) return;
                    int first = Points.Count;
                    for (int k = 0; k < n; k++)
                    {
                        // The points sit on the samples: rounded, or the line would zigzag.
                        int a = at + 16 * Math.Max(0, k - 1), b = at + 16 * k, c = at + 16 * Math.Min(n - 1, k + 1);
                        bool end = k == 0 || k == n - 1;
                        for (int i = 0; i < 8; i += 4) Points.Add(end ? BitConverter.ToSingle(d, b + i) : 0.25f * (BitConverter.ToSingle(d, a + i) + 2f * BitConverter.ToSingle(d, b + i) + BitConverter.ToSingle(d, c + i)));
                        Points.Add(BitConverter.ToSingle(d, b + 12));
                    }
                    at += 16 * n;
                    for (int k = first; k + 3 < Points.Count; k += 3)
                    {
                        float r0 = Math.Min(Points[k], Points[k + 3]) - 3f, r1 = Math.Max(Points[k], Points[k + 3]) + 3f, c0 = Math.Min(Points[k + 1], Points[k + 4]) - 3f, c1 = Math.Max(Points[k + 1], Points[k + 4]) + 3f;
                        for (int i = Math.Max(0, (int)(r0 / Cell)); i <= Math.Min(Side - 1, (int)(r1 / Cell)); i++)
                        for (int j = Math.Max(0, (int)(c0 / Cell)); j <= Math.Min(Side - 1, (int)(c1 / Cell)); j++)
                            (Near[i * Side + j] ?? (Near[i * Side + j] = new List<int>())).Add(k);
                    }
                }
            }
        }

        // The server changed files that may have been read (a reservoir, level ground): every reader starts again.
        private static volatile int changes;
        private int known = changes;

        public static void Changed() => changes++;

        private void Refresh()
        {
            if (known == changes) return;
            known = changes;
            levels.Clear();
            grounds.Clear();
            wide.Clear();
            rivers.Clear();
        }

        private readonly ConcurrentDictionary<long, Lines> rivers = new ConcurrentDictionary<long, Lines>();

        private Lines River(int bi, int bj)
        {
            Refresh();
            long key = ((long)bi << 32) ^ (uint)bj;
            if (rivers.TryGetValue(key, out Lines l)) return l;
            if (!File.Exists(Path.Combine(Folder, "b_" + bi + "_" + bj + ".f32"))) return null;   // not generated yet: ask again
            string path = Path.Combine(Folder, "r_" + bi + "_" + bj + ".bin");
            if (File.Exists(path)) l = new Lines(File.ReadAllBytes(path));
            if (rivers.Count >= Kept) rivers.Clear();
            rivers[key] = l;
            return l;
        }

        // Of the sea, the lakes and the wide rivers: 0 on dry samples of the ground, 1 under water, between them in between: its lines are smooth where the samples are 30 m apart.
        public float Wet(double x, double z)
        {
            double fi = -z / BlockTerrain.Spacing + BlockTerrain.Block / 2, fj = x / BlockTerrain.Spacing + BlockTerrain.Block / 2;
            int i = (int)Math.Floor(fi), j = (int)Math.Floor(fj), bi = LowGridStore.FloorDiv(i, BlockTerrain.Block), bj = LowGridStore.FloorDiv(j, BlockTerrain.Block);
            float[] ground = Read(grounds, bi, bj, "b_", null);
            if (ground == null) return 0f;
            float[] level = Read(wide, bi, bj, "v_", null);
            int k = (i - bi * BlockTerrain.Block) * BlockTerrain.Samples + j - bj * BlockTerrain.Block;
            float ti = (float)(fi - i), tj = (float)(fj - j), sum = 0f;
            for (int n = 0; n < 4; n++)
            {
                int c = k + (n & 1) + (n >> 1) * BlockTerrain.Samples;
                if (ground[c] < (level != null ? level[c] : 0f)) sum += ((n & 1) == 1 ? tj : 1f - tj) * (n >> 1 == 1 ? ti : 1f - ti);
            }
            return sum;
        }

        private float[] Read(ConcurrentDictionary<long, float[]> from, int bi, int bj, string name, string otherwise)
        {
            Refresh();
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
