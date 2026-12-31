using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Ground
{
    // Ground finer than TerrainSR's 7.5 m, only around rivers near the camera: tiles of 3.75 m and 1.9 m samples, made on worker threads from what
    // is there already (the unit's 7.5 m heights, its rivers' curves c_u_v.bin and its water levels g_u_v.f32). Plain numbers, nothing of Unity's.
    //
    // The 7.5 m ground can't draw a bed under 11 m, and most streams are narrower. Here
    //   - the ground is the smooth surface through the 7.5 m samples (waterlines become curves), with a little roughness of its own;
    //   - streams under ~15 m get their own width back: the wide bed is filled up to the bank and a narrow one dug;
    //   - where a stream is steep its water goes down in steps: level, then a fall, with a pool below it and stones in the bed. The steps are
    //     places in the water's level, not along the stream, so units and joining streams agree without knowing each other.
    // A function of the place (and of the sample distance, which the narrowest bed depends on), so tiles meet.
    internal static class RiverDetail
    {
        public const int N = 257;

        private const float Step = 1.2f;          // m: height of a fall
        private const float StepFrom = 0.02f, StepFull = 0.05f;   // slope of the water (m/m) where falls begin, and where all of it is in them
        private const float CoarseHalf = 5.625f;  // m: half of the narrowest bed in the 7.5 m ground (fineriver.LEAST_HALF)
        private const float NarrowFull = 6f, NarrowEnd = 9f;       // half widths (m): redrawn below the first, left as they are from the second on
        private const float Reach = 40f;          // m from the water's edge that a stream knows of (the 15 m levels go on that far beside it)

        internal sealed class Line
        {
            public float[] X, Y, Level, Half, Depth, Slope;   // m east and south of the unit's first sample; m; m; m; m/m
            public float MinX, MaxX, MinY, MaxY;
        }

        // A unit's rivers, ready for use.
        internal sealed class Rivers
        {
            public List<Line> Lines = new List<Line>();
            public float[] Levels;     // the unit's water every 15 m (257²); null: only the sea

            // A river in or right beside the rectangle (m from the unit's first sample).
            public bool Touches(float x0, float y0, float size, float margin)
            {
                foreach (Line l in Lines)
                {
                    for (int i = 0; i < l.X.Length; i++)
                    {
                        float m = margin + l.Half[i];
                        if (l.X[i] > x0 - m && l.X[i] < x0 + size + m && l.Y[i] > y0 - m && l.Y[i] < y0 + size + m) return true;
                    }
                }
                return false;
            }
        }

        internal sealed class Result
        {
            public float[] Heights;    // N x N, row 0 = north
            public float[] Levels;     // the same samples' water levels; null: no river or lake in it
            public float MinLevel, MaxLevel;
            public float[] Bed;        // 0..1: gravel instead of grass, in streams and right beside them; null: none
            public float[] Foam;       // 0..1: white water, at the falls; null: none

            // Only when nobody reads it any more.
            public void Recycle()
            {
                Buffers.Return(Heights);
                Buffers.Return(Levels);
                Buffers.Return(Bed);
                Buffers.Return(Foam);
                Heights = Levels = Bed = Foam = null;
            }
        }

        // lines: RiverCurrent.Parse of the unit's c_ file (native px from its first sample). px: metres per native px.
        public static Rivers Read(List<float[]> lines, float[] levels, float px, float riverSize, float vertical)
        {
            Rivers r = new Rivers { Levels = levels };
            foreach (float[] p in lines)
            {
                int n = p.Length / 4;
                Line l = new Line
                {
                    X = new float[n], Y = new float[n], Level = new float[n], Half = new float[n], Depth = new float[n], Slope = new float[n],
                    MinX = float.MaxValue, MinY = float.MaxValue, MaxX = float.MinValue, MaxY = float.MinValue,
                };
                float[] along = new float[n];
                for (int i = 0; i < n; i++)
                {
                    l.X[i] = p[i * 4 + 1] * px;
                    l.Y[i] = p[i * 4] * px;
                    l.Half[i] = p[i * 4 + 3] * 0.5f;
                    if (i > 0) along[i] = along[i - 1] + Length(l.X[i] - l.X[i - 1], l.Y[i] - l.Y[i - 1]);
                    l.MinX = Math.Min(l.MinX, l.X[i]);
                    l.MaxX = Math.Max(l.MaxX, l.X[i]);
                    l.MinY = Math.Min(l.MinY, l.Y[i]);
                    l.MaxY = Math.Max(l.MaxY, l.Y[i]);
                }
                float low = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    int a = i, b = i;
                    while (a > 0 && along[i] - along[a] < 45f) a--;
                    while (b < n - 1 && along[b] - along[i] < 45f) b++;
                    l.Slope[i] = Math.Max((p[a * 4 + 2] - p[b * 4 + 2]) / Math.Max(along[b] - along[a], 1f), 0f);
                    double q = l.Half[i] * 2f / Math.Max(riverSize, 0.1f) / 7.2;
                    l.Depth[i] = (float)Math.Min(Math.Max(0.35 * Math.Pow(q * q, 0.36), 0.3), 12.0) * vertical;
                    float fall;
                    float level = p[i * 4 + 2];
                    level += Smooth((l.Slope[i] - StepFrom) / (StepFull - StepFrom)) * (Stepped(level, out fall) - level);
                    l.Level[i] = low = Math.Min(low, level);
                }
                r.Lines.Add(l);
            }
            return r;
        }

        // The level z in steps. fall: how far z is along its step in the place of the fall: 0 at its foot, 1 at its lip, beyond 0..1 above and below.
        private static float Stepped(float z, out float fall)
        {
            float u = z / Step, k = (float)Math.Floor(u), t = u - k;
            float at = 0.3f + 0.4f * Hash((long)k, 17, 5);   // where in the step the water falls
            fall = (t - at) / 0.16f + 0.5f;
            return (k + 0.08f * t + 0.92f * Smooth(fall)) * Step;
        }

        // The tile whose first (north-west) sample is sample (oi, oj) of the unit's 513² and which has `sub` samples for each of the unit's (2 or 4).
        // (east0, north0): the unit's first sample in the world (m).
        public static Result Make(float[] unit, int samples, Rivers rivers, int oi, int oj, int sub, float spacing, double east0, double north0, Civil.RoadNet roads = null,
                                  Civil.Farms farms = null, Civil.Villages villages = null)
        {
            float step = spacing / sub;                // m between samples; spacing: the unit's
            Result r = new Result { Heights = Buffers.Rent<float>(N * N) };
            float[] h = r.Heights;
            Smooth(unit, samples, oi, oj, sub, h);
            float x0 = oj * spacing, y0 = oi * spacing, size = (N - 1) * step;

            // What each sample knows of the nearest stream.
            float[] edge = Buffers.Rent<float>(N * N), level = Buffers.Rent<float>(N * N), half = Buffers.Rent<float>(N * N),
                    depth = Buffers.Rent<float>(N * N), slope = Buffers.Rent<float>(N * N);   // all but edge: only where a stream wrote them
            for (int k = 0; k < edge.Length; k++) edge[k] = float.MaxValue;
            float least = 0.75f * step;
            if (rivers != null)
                foreach (Line l in rivers.Lines)
                {
                    float most = 0f;
                    foreach (float v in l.Half) most = Math.Max(most, v);
                    if (l.MaxX < x0 - most - Reach || l.MinX > x0 + size + most + Reach || l.MaxY < y0 - most - Reach || l.MinY > y0 + size + most + Reach) continue;
                    for (int i = 0; i + 1 < l.X.Length; i++) Segment(l, i, x0, y0, step, least, edge, level, half, depth, slope);
                }

            bool water = false, gravel = false, white = false;
            bool road = roads != null && roads.Touches((float)(east0 + x0), (float)(north0 - y0 - size), size);
            bool field = farms != null && farms.Touches((float)(east0 + x0) - 8f, (float)(north0 - y0 - size) - 8f, size + 16f);
            bool lots = villages != null && villages.Touches((float)(east0 + x0), (float)(north0 - y0 - size), size);
            float[] bed = Buffers.Rent<float>(N * N, true), foam = Buffers.Rent<float>(N * N, true);
            float[] levels = Buffers.Rent<float>(N * N);
            float min = float.MaxValue, max = float.MinValue;
            for (int row = 0; row < N; row++)
            for (int col = 0; col < N; col++)
            {
                int k = row * N + col;
                double wx = east0 + x0 + col * (double)step, wy = north0 - y0 - row * (double)step;
                float g = h[k], e = edge[k];
                if (road && roads.Near((float)wx, (float)wy, 14f))
                {
                    // Beside a road the surface doesn't swing between the unit's samples: the road was laid on these as they are drawn at 7.5 m.
                    float flat = Flat(unit, samples, oi, oj, sub, row, col);
                    g = roads.Near((float)wx, (float)wy, 8f) ? flat : 0.5f * (g + flat);
                }
                // So is a field: what grows there is drawn over the same samples. The smooth surface comes back within 8 m of its edge.
                float tilled = 0f;
                if (field && farms.At((float)wx, (float)wy, out float inside) != null && inside > -8f)
                {
                    tilled = Math.Min(1f, 1f + (inside + 1f) / 7f);
                    g += (Flat(unit, samples, oi, oj, sub, row, col) - g) * tilled;
                }
                // And what people laid out: yards, squares, lawns lie on those samples.
                if (lots && tilled < 1f)
                {
                    float near = 1f - Smooth((villages.Distance((float)wx, (float)wy) - 3f) / 7f);
                    if (near > tilled)
                    {
                        g += (Flat(unit, samples, oi, oj, sub, row, col) - g) * near;
                        tilled = near;
                    }
                }
                float uneven = 0f;   // how much the 15 m levels around differ: hardly on a lake, much along a steep stream
                float wide = rivers != null && rivers.Levels != null
                    ? Bilinear(rivers.Levels, (oi + row / (float)sub) / 2f, (oj + col / (float)sub) / 2f, out uneven) : Math.Min(g - 2f, 0f);
                // Roughness of the ground itself, none in or right beside the water.
                // Steepness from the unit's own samples, so tiles agree; towards the unit's sides, which the next one can't see past, none.
                int ui = oi + row / sub, uj = oj + col / sub, side = Math.Min(Math.Min(ui, uj), Math.Min(samples - 1 - ui, samples - 1 - uj));
                float steep = side < 1 ? 0f : Math.Min(Math.Abs(unit[ui * samples + uj + 1] - unit[ui * samples + uj - 1]) / (2f * spacing), 1f) *
                                              Math.Min((side - 1) / 4f, 1f);
                float rough = (Noise(wx / 7.0, wy / 7.0, 11) - 0.5f) * 0.6f + (Noise(wx / 3.1, wy / 3.1, 12) - 0.5f) * 0.4f;
                float fade = g > wide + 0.4f ? Smooth((g - wide - 0.4f) / 1.2f) : 0f;
                if (e < float.MaxValue) fade *= Smooth((e - 2f) / 6f);
                if (fade > 0f && road && roads.Near((float)wx, (float)wy, 4f)) fade = 0f;   // the bed of a road stays level
                fade *= 1f - tilled;
                g += rough * fade * (0.35f + 0.9f * steep);

                float narrow = e < float.MaxValue ? 1f - Smooth((half[k] - NarrowFull) / (NarrowEnd - NarrowFull)) : 0f;
                float own = float.NaN;
                if (narrow > 0f)
                {
                    float d = e + half[k], z = level[k];
                    // Water that is not this stream's (a lake it runs into, the sea) keeps its bed.
                    bool other = g < wide - 0.05f && uneven < 0.04f && d > Math.Max(half[k], CoarseHalf) + 2f;
                    float to = g;
                    if (e > 0f)
                    {
                        float m = 0.24f + 0.35f * Smooth((slope[k] - 0.004f) / 0.04f);
                        float bank = z + 0.06f + Math.Min(m * e, 1.0f + 0.02f * e) * (0.8f + 0.4f * Noise(wx / 5.0, wy / 5.0, 13));
                        // the old, wider bed and its banks give way to the new ones
                        float old = Smooth((d - CoarseHalf - 2.5f) / 8f);
                        to = bank + (Math.Max(g, z + 0.06f + Math.Min(0.1f * e, 0.3f)) - bank) * old;
                    }
                    else
                    {
                        float fall;
                        float falls = Smooth((slope[k] - StepFrom) / (StepFull - StepFrom));
                        Stepped(z, out fall);
                        // deep below a fall, shallow on its lip
                        float pool = 1f + falls * (0.9f * Bump((fall + 0.9f) / 0.9f) - 0.5f * Bump((fall - 1.1f) / 0.6f));
                        to = z - Math.Min(depth[k] * pool * (0.75f + 0.5f * Noise(wx / 6.0, wy / 6.0, 14)), 0.12f + 0.5f * -e);
                        // stones where the bed is wide enough for the water to pass them
                        if (sub >= 4) to = Math.Max(to, z - depth[k] + Stone(wx, wy, falls * Smooth((half[k] - 2.2f) / 1.5f)));
                        foam[k] = falls * Bump((fall - 0.1f) / 0.9f);
                        if (foam[k] > 0.01f) white = true;
                    }
                    bed[k] = narrow * (1f - Smooth((e - 1f) / 3f));
                    if (bed[k] > 0f) gravel = true;
                    if (!other)
                    {
                        g += (to - g) * narrow;
                        if (e <= 1.6f * step) own = narrow >= 0.5f ? z : float.NaN;
                        else own = float.NegativeInfinity;   // dry: under its own ground
                    }
                }
                h[k] = g;
                float w = wide;
                if (float.IsNegativeInfinity(own)) w = Math.Min(wide, g - 0.3f);
                else if (!float.IsNaN(own)) w = own;
                levels[k] = w;
                if (w != 0f && w > g) water = true;
                if (w < min) min = w;
                if (w > max) max = w;
            }
            Buffers.Return(edge);
            Buffers.Return(level);
            Buffers.Return(half);
            Buffers.Return(depth);
            Buffers.Return(slope);
            if (gravel) r.Bed = bed;
            else Buffers.Return(bed);
            if (white) r.Foam = foam;
            else Buffers.Return(foam);
            if (water || (rivers != null && rivers.Levels != null))
            {
                r.Levels = levels;
                r.MinLevel = min;
                r.MaxLevel = max;
            }
            else Buffers.Return(levels);
            return r;
        }

        private static void Segment(Line l, int i, float x0, float y0, float step, float least, float[] edge, float[] level, float[] half, float[] depth, float[] slope)
        {
            float ax = l.X[i] - x0, ay = l.Y[i] - y0, dx = l.X[i + 1] - l.X[i], dy = l.Y[i + 1] - l.Y[i];
            float r = Math.Max(Math.Max(l.Half[i], l.Half[i + 1]), least) + Reach, l2 = Math.Max(dx * dx + dy * dy, 1e-6f);
            int j0 = Math.Max((int)Math.Ceiling((Math.Min(ax, ax + dx) - r) / step), 0), j1 = Math.Min((int)Math.Floor((Math.Max(ax, ax + dx) + r) / step), N - 1);
            int i0 = Math.Max((int)Math.Ceiling((Math.Min(ay, ay + dy) - r) / step), 0), i1 = Math.Min((int)Math.Floor((Math.Max(ay, ay + dy) + r) / step), N - 1);
            for (int row = i0; row <= i1; row++)
            for (int col = j0; col <= j1; col++)
            {
                float ox = col * step - ax, oy = row * step - ay;
                float f = Math.Min(Math.Max((ox * dx + oy * dy) / l2, 0f), 1f);
                float w = Math.Max(l.Half[i] + (l.Half[i + 1] - l.Half[i]) * f, least);
                float e = Length(ox - f * dx, oy - f * dy) - w;
                int k = row * N + col;
                if (e > Reach || e >= edge[k]) continue;
                edge[k] = e;
                half[k] = w;
                level[k] = l.Level[i] + (l.Level[i + 1] - l.Level[i]) * f;
                depth[k] = l.Depth[i] + (l.Depth[i + 1] - l.Depth[i]) * f;
                slope[k] = l.Slope[i] + (l.Slope[i + 1] - l.Slope[i]) * f;
            }
        }

        // Stones in steep beds: height above the bed (m), 0 where there is none. One at most in every 5 m square.
        private static float Stone(double x, double y, float falls)
        {
            if (falls <= 0f) return 0f;
            long i = (long)Math.Floor(x / 5.0), j = (long)Math.Floor(y / 5.0);
            float top = 0f;
            for (long a = i - 1; a <= i + 1; a++)
            for (long b = j - 1; b <= j + 1; b++)
            {
                if (Hash(a, b, 21) > 0.3f * falls) continue;
                double cx = (a + 0.2 + 0.6 * Hash(a, b, 22)) * 5.0, cy = (b + 0.2 + 0.6 * Hash(a, b, 23)) * 5.0;
                float radius = 1.3f + 1.3f * Hash(a, b, 24), d = Length((float)(x - cx), (float)(y - cy)) / radius;
                if (d < 1f) top = Math.Max(top, (0.5f + 0.7f * Hash(a, b, 25)) * (1f - d * d));
            }
            return top;
        }

        // The unit's own two triangles of a square, split from its south-west to its north-east corner.
        private static float Flat(float[] unit, int samples, int oi, int oj, int sub, int row, int col)
        {
            int i = Math.Min(oi + row / sub, samples - 2), j = Math.Min(oj + col / sub, samples - 2), k = i * samples + j;
            float ti = oi + row / (float)sub - i, tj = oj + col / (float)sub - j;
            return ti + tj < 1f ? unit[k] + (unit[k + 1] - unit[k]) * tj + (unit[k + samples] - unit[k]) * ti
                                : unit[k + samples + 1] + (unit[k + samples] - unit[k + samples + 1]) * (1f - tj) + (unit[k + 1] - unit[k + samples + 1]) * (1f - ti);
        }

        // The smooth surface (Catmull-Rom) through the unit's samples. On its edges only their own samples count, so units meet.
        private static void Smooth(float[] unit, int samples, int oi, int oj, int sub, float[] to)
        {
            int last = samples - 1;
            float[][] w = new float[sub][];
            for (int s = 0; s < sub; s++)
            {
                float t = s / (float)sub, t2 = t * t, t3 = t2 * t;
                w[s] = new[] { 0.5f * (-t3 + 2f * t2 - t), 0.5f * (3f * t3 - 5f * t2 + 2f), 0.5f * (-3f * t3 + 4f * t2 + t), 0.5f * (t3 - t2) };
            }
            int rows = (N - 1) / sub + 4;
            float[] across = Buffers.Rent<float>(rows * N);      // each of the rows needed, at the tile's columns
            for (int a = 0; a < rows; a++)
            {
                int row = Math.Min(Math.Max(oi + a - 1, 0), last) * samples;
                for (int col = 0; col < N; col++)
                {
                    int c = oj + col / sub;
                    float[] q = w[col % sub];
                    across[a * N + col] = q[0] * unit[row + Math.Max(Math.Min(c - 1, last), 0)] + q[1] * unit[row + Math.Min(c, last)] +
                                          q[2] * unit[row + Math.Min(c + 1, last)] + q[3] * unit[row + Math.Min(c + 2, last)];
                }
            }
            for (int row = 0; row < N; row++)
            {
                int a = row / sub * N;
                float[] q = w[row % sub];
                for (int col = 0; col < N; col++)
                    to[row * N + col] = q[0] * across[a + col] + q[1] * across[a + N + col] + q[2] * across[a + 2 * N + col] + (q[3] == 0f ? 0f : q[3] * across[a + 3 * N + col]);
            }
            Buffers.Return(across);
        }

        private static float Bilinear(float[] v, float row, float col, out float range)
        {
            int i = Math.Min((int)row, N - 2), j = Math.Min((int)col, N - 2);
            float a = row - i, b = col - j;
            float p = v[i * N + j], q = v[i * N + j + 1], r = v[(i + 1) * N + j], s = v[(i + 1) * N + j + 1];
            range = Math.Max(Math.Max(p, q), Math.Max(r, s)) - Math.Min(Math.Min(p, q), Math.Min(r, s));
            float top = v[i * N + j] + (v[i * N + j + 1] - v[i * N + j]) * b, low = v[(i + 1) * N + j] + (v[(i + 1) * N + j + 1] - v[(i + 1) * N + j]) * b;
            return top + (low - top) * a;
        }

        private static float Length(float x, float y) => (float)Math.Sqrt(x * x + y * y);

        private static float Bump(float t) => t > -1f && t < 1f ? (1f - t * t) * (1f - t * t) : 0f;

        private static float Smooth(float t)
        {
            t = t < 0f ? 0f : t > 1f ? 1f : t;
            return t * t * (3f - 2f * t);
        }

        private static float Noise(double x, double y, int salt) => Water.RiverCurrent.Noise(x, y, salt);

        private static float Hash(long i, long j, int salt) => Water.RiverCurrent.Hash(i, j, salt);
    }
}
