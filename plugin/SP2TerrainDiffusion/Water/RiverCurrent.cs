using System;
using System.Collections.Generic;
using SP2TerrainDiffusion.Ground;

namespace SP2TerrainDiffusion.Water
{
    // The current and the foam of a square of rivers, on worker threads: plain numbers, nothing of Unity's or Crest's.
    //
    // A river's file (valleys.pack_lines) gives points going downstream: row and column (native px), water level (m), width (m).
    // Its discharge is the one a natural river that wide carries (Q = (w / 7.2)², as the server has it) and the speed follows from the slope of the water by
    // Manning's formula for a wide bed: v = (Q / w)^0.4 S^0.3 / n^0.6, n = 0.035. Foam comes where the water falls steeply, in patches.
    internal static class RiverCurrent
    {
        internal sealed class Options
        {
            public float RiverSize = 1f;    // the world's: rivers are this many times wider than natural
            public float Speed = 1f;        // scales the current
            public float MaxSpeed = 5f;     // m/s
            public float FoamFrom = 0.006f, FoamFull = 0.035f;   // slope of the water (m/m)
        }

        internal sealed class Result
        {
            public int N;
            public ushort[] Flow;      // N x N x (east, north) m/s as half floats, rows south to north
            public ushort[] Foam;      // N x N, 0..1; null: none
            public float Fastest;

            // Once its textures are made.
            public void Recycle()
            {
                Buffers.Return(Flow);
                Buffers.Return(Foam);
                Flow = Foam = null;
            }
        }

        private const float Roughness = 7.474f;    // 0.035^-0.6

        // Lines of 4 floats a point from a file's bytes; null and the reason when it is damaged.
        public static List<float[]> Parse(byte[] d, out string error)
        {
            error = null;
            List<float[]> lines = new List<float[]>();
            if (d.Length < 4)
            {
                error = "is cut short";
                return null;
            }
            int count = BitConverter.ToInt32(d, 0), at = 4;
            for (int k = 0; k < count; k++)
            {
                int n = at + 4 <= d.Length ? BitConverter.ToInt32(d, at) : -1;
                at += 4;
                if (n < 0 || n > (d.Length - at) / 16)
                {
                    error = "is cut short";
                    return null;
                }
                float[] p = new float[n * 4];
                Buffer.BlockCopy(d, at, p, 0, n * 16);
                at += n * 16;
                if (n >= 2) lines.Add(p);
            }
            return lines;
        }

        // n x n samples `step` m apart, the first (north-west) at (row0, col0) px of the lines' frame; px: metres per px. (east0, north0): where
        // that sample is in the world (m), so that the foam's patches go on in the next square. Null without a river in reach.
        public static Result Make(List<float[]> lines, double row0, double col0, int n, float step, float px, double east0, double north0, Options o)
        {
            float[] vx = Buffers.Rent<float>(n * n, true), vy = Buffers.Rent<float>(n * n, true), foam = Buffers.Rent<float>(n * n, true),
                    best = Buffers.Rent<float>(n * n);
            for (int k = 0; k < best.Length; k++) best[k] = float.MaxValue;
            bool any = false, foams = false;
            float fastest = 0f;
            foreach (float[] p in lines)
            {
                int m = p.Length / 4;
                float[] x = new float[m], y = new float[m], along = new float[m], speed = new float[m], white = new float[m], tx = new float[m], ty = new float[m];
                for (int i = 0; i < m; i++)
                {
                    x[i] = (float)((p[i * 4 + 1] - col0) * px);   // m east of the first sample
                    y[i] = (float)((p[i * 4] - row0) * px);       // m south of it
                    if (i > 0) along[i] = along[i - 1] + Length(x[i] - x[i - 1], y[i] - y[i - 1]);
                }
                for (int i = 0; i < m; i++)
                {
                    float width = Math.Max(p[i * 4 + 3], 2f);
                    // the water's fall over some 40 m or the river's width each way
                    float reach = Math.Max(40f, width);
                    int a = i, b = i;
                    while (a > 0 && along[i] - along[a] < reach) a--;
                    while (b < m - 1 && along[b] - along[i] < reach) b++;
                    float run = Math.Max(along[b] - along[a], 1f);
                    float slope = Math.Max((p[a * 4 + 2] - p[b * 4 + 2]) / run, 0f);
                    float natural = width / Math.Max(o.RiverSize, 0.1f);
                    float q = natural / 51.84f;   // Q / w, m²/s
                    speed[i] = Math.Min((float)(Math.Pow(q, 0.4) * Math.Pow(Math.Max(slope, 1e-4f), 0.3)) * Roughness * o.Speed, o.MaxSpeed);
                    white[i] = Smooth((slope - o.FoamFrom) / Math.Max(o.FoamFull - o.FoamFrom, 1e-4f));
                    int c = Math.Max(i - 1, 0), e = Math.Min(i + 1, m - 1);
                    float l = Math.Max(Length(x[e] - x[c], y[e] - y[c]), 1e-3f);
                    tx[i] = (x[e] - x[c]) / l;
                    ty[i] = (y[e] - y[c]) / l;
                }
                for (int i = 0; i + 1 < m; i++)
                {
                    float half0 = p[i * 4 + 3] * 0.5f, half1 = p[i * 4 + 7] * 0.5f;
                    // Narrow rivers fill their samples; past the bank the current fades in the ground.
                    float r = Math.Max(half0, half1) + 4f * step;
                    int j0 = Math.Max((int)Math.Ceiling((Math.Min(x[i], x[i + 1]) - r) / step), 0), j1 = Math.Min((int)Math.Floor((Math.Max(x[i], x[i + 1]) + r) / step), n - 1);
                    int i0 = Math.Max((int)Math.Ceiling((Math.Min(y[i], y[i + 1]) - r) / step), 0), i1 = Math.Min((int)Math.Floor((Math.Max(y[i], y[i + 1]) + r) / step), n - 1);
                    if (j0 > j1 || i0 > i1) continue;
                    float dx = x[i + 1] - x[i], dy = y[i + 1] - y[i], l2 = Math.Max(dx * dx + dy * dy, 1e-6f);
                    for (int row = i0; row <= i1; row++)
                    for (int col = j0; col <= j1; col++)
                    {
                        float ox = col * step - x[i], oy = row * step - y[i];
                        float f = Math.Min(Math.Max((ox * dx + oy * dy) / l2, 0f), 1f);
                        float d = Length(ox - f * dx, oy - f * dy);
                        float half = half0 + (half1 - half0) * f;
                        float beyond = d - half;
                        int k = row * n + col;
                        if (beyond > 3f * step || beyond >= best[k]) continue;
                        best[k] = beyond;
                        float v = speed[i] + (speed[i + 1] - speed[i]) * f;
                        // slower along the banks of a wide river
                        float middle = 1f - Math.Min(d / Math.Max(half, 1f), 1f) * Math.Min(d / Math.Max(half, 1f), 1f);
                        float wide = Smooth((half - 1.5f * step) / (2f * step));
                        v *= 1f - wide * 0.65f * (1f - middle);
                        v *= 1f - Smooth((beyond - step) / (2f * step));
                        float ux = tx[i] + (tx[i + 1] - tx[i]) * f, uy = ty[i] + (ty[i + 1] - ty[i]) * f, l = Math.Max(Length(ux, uy), 1e-3f);
                        vx[k] = v * ux / l;
                        vy[k] = -v * uy / l;   // north
                        if (v > fastest) fastest = v;
                        float w = white[i] + (white[i + 1] - white[i]) * f;
                        if (w > 0f)
                        {
                            double wx = east0 + col * (double)step, wy = north0 - row * (double)step;
                            float patch = 0.6f * Noise(wx / 37.0, wy / 37.0, 1) + 0.4f * Noise(wx / 16.0, wy / 16.0, 2);
                            // more and more of the river is white the steeper it falls
                            w *= Smooth((patch - 0.75f + 0.65f * w) / 0.3f) * (1f - Smooth(beyond / step));
                        }
                        foam[k] = w;
                        any = true;
                        if (w > 0.01f) foams = true;
                    }
                }
            }
            Buffers.Return(best);
            Result result = !any ? null : new Result
            {
                N = n, Flow = Buffers.Rent<ushort>(n * n * 2), Foam = foams ? Buffers.Rent<ushort>(n * n) : null, Fastest = fastest,
            };
            if (any)
            for (int row = 0; row < n; row++)
            for (int col = 0; col < n; col++)
            {
                int from = row * n + col, to = (n - 1 - row) * n + col;
                result.Flow[to * 2] = Half(vx[from]);
                result.Flow[to * 2 + 1] = Half(vy[from]);
                if (foams) result.Foam[to] = Half(foam[from]);
            }
            Buffers.Return(vx);
            Buffers.Return(vy);
            Buffers.Return(foam);
            return result;
        }

        private static float Length(float x, float y) => (float)Math.Sqrt(x * x + y * y);

        private static float Smooth(float t)
        {
            t = t < 0f ? 0f : t > 1f ? 1f : t;
            return t * t * (3f - 2f * t);
        }

        // Value noise, 0..1.
        internal static float Noise(double x, double y, int salt)
        {
            double fx = Math.Floor(x), fy = Math.Floor(y);
            long i = (long)fx, j = (long)fy;
            float u = Smooth((float)(x - fx)), v = Smooth((float)(y - fy));
            float a = Hash(i, j, salt), b = Hash(i + 1, j, salt), c = Hash(i, j + 1, salt), d = Hash(i + 1, j + 1, salt);
            return a + (b - a) * u + (c - a + (a - b - c + d) * u) * v;
        }

        internal static float Hash(long i, long j, int salt)
        {
            unchecked
            {
                ulong h = (ulong)i * 0x9E3779B97F4A7C15UL ^ (ulong)j * 0xC2B2AE3D27D4EB4FUL ^ (ulong)salt * 0x165667B19E3779F9UL;
                h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
                h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
                h ^= h >> 31;
                return (h >> 40) / 16777216f;
            }
        }

        // IEEE half float (small numbers become 0, the rest is far inside the range).
        internal static ushort Half(float v)
        {
            int sign = v < 0f ? 0x8000 : 0;
            float a = Math.Abs(v);
            if (!(a >= 6.104e-5f)) return (ushort)sign;
            int bits = BitConverter.SingleToInt32Bits(Math.Min(a, 65000f)) + 0x1000;   // rounds
            return (ushort)(sign | ((bits >> 13) - (112 << 10)));
        }
    }
}
