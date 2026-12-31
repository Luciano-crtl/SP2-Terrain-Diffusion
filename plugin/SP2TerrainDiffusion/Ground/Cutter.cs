using System;
using System.Collections.Generic;
using SP2TerrainDiffusion.Civil;

namespace SP2TerrainDiffusion.Ground
{
    // Opens the ground where a tunnel passes through its surface. A terrain can only leave out whole quads (30 m wide without TerrainSR), so those the
    // tunnel touches are left out and drawn again as a mesh, the lid: the same two flat triangles each, cut along the tunnel's walls and vault, with the
    // tile's own material. Only numbers; runs in the workers that prepare the tiles.
    internal static class Cutter
    {
        private const int F = 6;                  // numbers per place of a cut
        private const float Smallest = 1.9f;       // m: the edge is straight within a piece that long
        private const float Into = 0.4f;          // m into the walls, half their thickness
        private const float Skin = 0.02f;         // m the quads round about lie under the tile's surface

        // A stretch of tunnel with ground over it, as its road mesh was made.
        public sealed class Cut
        {
            public float Half;                    // of the road
            public bool OpenStart, OpenEnd;       // a portal stands there; else the next stretch goes on
            public double[] P;                    // x, z, height of the road, unit vector along it, m along; F each
            public double MinX, MinZ, MaxX, MaxZ; // of all it may touch

            public int Count => P.Length / F;

            public void Measure()
            {
                double m = Bore.Outer(Half) + 2.0;
                MinX = MinZ = double.MaxValue;
                MaxX = MaxZ = double.MinValue;
                for (int k = 0; k < P.Length; k += F)
                {
                    MinX = Math.Min(MinX, P[k] - m);
                    MaxX = Math.Max(MaxX, P[k] + m);
                    MinZ = Math.Min(MinZ, P[k + 1] - m);
                    MaxZ = Math.Max(MaxZ, P[k + 1] + m);
                }
            }

            public bool Touches(double x, double z, double size) => x < MaxX && x + size > MinX && z < MaxZ && z + size > MinZ;

            public bool Same(Cut o)
            {
                if (o.P.Length != P.Length || o.Half != Half || o.OpenStart != OpenStart || o.OpenEnd != OpenEnd) return false;
                for (int k = 0; k < P.Length; k++)
                    if (Math.Abs(P[k] - o.P[k]) > 0.05) return false;
                return true;
            }

            // Of the nearest place of its middle line between points a and b: m to the right, m along, the road's height; false: more than `reach` m off.
            public bool Nearest(double x, double z, int a, int b, double reach, out double off, out double s, out double y)
            {
                double best = reach * reach;
                bool found = false;
                off = s = y = 0.0;
                for (int k = Math.Max(a, 0); k < Math.Min(b, Count - 1); k++)
                {
                    int i = k * F, j = i + F;
                    double ux = P[j] - P[i], uz = P[j + 1] - P[i + 1], q = Math.Max(ux * ux + uz * uz, 1e-9), t = ((x - P[i]) * ux + (z - P[i + 1]) * uz) / q;
                    // Past its ends it goes on straight.
                    if (k > 0 && t < 0.0) t = 0.0;
                    if (k + 2 < Count && t > 1.0) t = 1.0;
                    double ex = x - P[i] - t * ux, ez = z - P[i + 1] - t * uz, d = ex * ex + ez * ez;
                    if (d >= best) continue;
                    best = d;
                    found = true;
                    off = (ex * uz - ez * ux) / Math.Sqrt(q);
                    s = P[i + 5] + t * (P[j + 5] - P[i + 5]);
                    y = P[i + 2] + t * (P[j + 2] - P[i + 2]);
                }
                return found;
            }

            // How far inside the opening a place of the surface is, in m; negative outside.
            public double Inside(double x, double z, double h, int a, int b)
            {
                double w = Bore.Inner(Half) + Into;
                if (!Nearest(x, z, a, b, w + 60.0, out double off, out double s, out double y)) return -60.0;
                double d = w - Math.Abs(off), up = h - y;
                // From the middle of the portal on; under the road from a little before it.
                double start = s - P[5], end = P[P.Length - 1] - s, before = Math.Min(OpenStart ? start : start + 2.0, OpenEnd ? end : end + 2.0);
                d = Math.Min(d, Math.Max(before - 0.3, Math.Min(before + 1.5, Half + 0.2 - Math.Abs(off))));
                return Math.Min(d, Math.Min(Bore.Roof(Half, (float)Math.Min(Math.Abs(off), w)) - Into - up, up + 1.0));
            }
        }

        public sealed class Lid
        {
            public bool[,] Solid;                 // for TerrainData.SetHoles: south to north, west to east
            public int Quads;                     // left out of the terrain
            public float[] Vertices, Normals, Uvs;     // from the tile's corner, at its base height
            public int[] Triangles;
            public int Own;                       // of Triangles: what replaces quads; after them the ring that hides thin gaps

            public bool Border;                   // it reaches the tile's edge
        }

        private sealed class Maker
        {
            public float[,] H;
            public int N;
            public double X, Z, Cell, High;
            public readonly List<float> V = new List<float>(), Nv = new List<float>(), Uv = new List<float>();
            public readonly List<int> T = new List<int>();
            public readonly Dictionary<long, int> Known = new Dictionary<long, int>();
            public Cut[] Cuts;
            public int[] From, To;                // of each cut: its points near the quad
            public double Steep;                  // how fast Inside may change on the triangle being cut, m a metre

            // Height over the tile's base at (c, r), quads from its south-west corner; the diagonal goes south-west to north-east.
            public double Height(double c, double r)
            {
                int j = Math.Max(0, Math.Min(N - 2, (int)c)), i = Math.Max(0, Math.Min(N - 2, (int)r));
                double u = c - j, v = r - i, a = H[i, j], d = H[i + 1, j + 1];
                return High * (u >= v ? a + (H[i, j + 1] - a) * u + (d - H[i, j + 1]) * v : a + (H[i + 1, j] - a) * v + (d - H[i + 1, j]) * u);
            }

            public double Inside(double c, double r, double baseY)
            {
                double x = X + c * Cell, z = Z + r * Cell, h = baseY + Height(c, r), best = -60.0;
                for (int k = 0; k < Cuts.Length; k++)
                    if (To[k] > From[k]) best = Math.Max(best, Cuts[k].Inside(x, z, h, From[k], To[k]));
                return best;
            }

            public void Tilt(int i, int j, bool east)
            {
                double a = H[i, j], d = H[i + 1, j + 1], b = east ? H[i, j + 1] : H[i + 1, j], u = east ? b - a : d - b, v = east ? d - b : b - a;
                Steep = 1.05 * Math.Max(1.0, 0.6 + Math.Sqrt(u * u + v * v) * High / Cell);
            }

            // As Unity makes the terrain's normals.
            private void Normal(int i, int j, out double x, out double y, out double z)
            {
                double At(int a, int b) => H[Math.Max(0, Math.Min(N - 1, a)), Math.Max(0, Math.Min(N - 1, b))];
                double dx = At(i - 1, j + 1) - At(i - 1, j - 1) + 2.0 * (At(i, j + 1) - At(i, j - 1)) + At(i + 1, j + 1) - At(i + 1, j - 1);
                double dz = At(i + 1, j - 1) - At(i - 1, j - 1) + 2.0 * (At(i + 1, j) - At(i - 1, j)) + At(i + 1, j + 1) - At(i - 1, j + 1);
                x = -dx * High / Cell;
                z = -dz * High / Cell;
                y = 8.0;
                double l = Math.Sqrt(x * x + y * y + z * z);
                x /= l;
                y /= l;
                z /= l;
            }

            public int Vertex(double c, double r, double down)
            {
                long key = ((long)Math.Round(c * 65536.0) << 33) ^ ((long)Math.Round(r * 65536.0) << 1) ^ (down > 0.0 ? 1L : 0L);
                if (Known.TryGetValue(key, out int at)) return at;
                at = V.Count / 3;
                Known[key] = at;
                V.Add((float)(c * Cell));
                V.Add((float)(Height(c, r) - down));
                V.Add((float)(r * Cell));
                int j = Math.Max(0, Math.Min(N - 2, (int)c)), i = Math.Max(0, Math.Min(N - 2, (int)r));
                double u = c - j, v = r - i, nx = 0.0, ny = 0.0, nz = 0.0;
                for (int e = 0; e < 4; e++)
                {
                    double w = (e % 2 == 0 ? 1.0 - u : u) * (e < 2 ? 1.0 - v : v);
                    if (w <= 0.0) continue;
                    Normal(i + e / 2, j + e % 2, out double x, out double y, out double z);
                    nx += w * x;
                    ny += w * y;
                    nz += w * z;
                }
                double l = Math.Max(Math.Sqrt(nx * nx + ny * ny + nz * nz), 1e-9);
                Nv.Add((float)(nx / l));
                Nv.Add((float)(ny / l));
                Nv.Add((float)(nz / l));
                Uv.Add((float)(c / (N - 1)));
                Uv.Add((float)(r / (N - 1)));
                return at;
            }

            public void Triangle(double[] a, double[] b, double[] c, double down = 0.0)
            {
                int i = Vertex(a[0], a[1], down), j = Vertex(b[0], b[1], down), k = Vertex(c[0], c[1], down);
                if (i == j || j == k || i == k) return;
                T.Add(i);
                T.Add(j);
                T.Add(k);
            }
        }

        // The lid of a tile, null when no cut opens its surface. h: heights 0..1, south to north, of `high` m from `baseY` on.
        public static Lid Make(float[,] h, double x0, double z0, double size, double baseY, double high, IList<Cut> all)
        {
            List<Cut> near = null;
            foreach (Cut c in all)
                if (c.Touches(x0, z0, size)) (near ?? (near = new List<Cut>())).Add(c);
            if (near == null) return null;
            int n = h.GetLength(0);
            double cell = size / (n - 1);
            Maker m = new Maker { H = h, N = n, X = x0, Z = z0, Cell = cell, High = high, Cuts = near.ToArray(), From = new int[near.Count], To = new int[near.Count] };
            // The quads within reach of each cut's points, and which points those are.
            Dictionary<int, int[]> quads = new Dictionary<int, int[]>();
            for (int k = 0; k < near.Count; k++)
            {
                Cut c = near[k];
                double reach = Bore.Inner(c.Half) + 2.0;
                for (int p = 0; p + 1 < c.Count; p++)
                {
                    int i = p * F, j = i + F;
                    int j0 = Of((Math.Min(c.P[i], c.P[j]) - reach - x0) / cell), j1 = Of((Math.Max(c.P[i], c.P[j]) + reach - x0) / cell);
                    int i0 = Of((Math.Min(c.P[i + 1], c.P[j + 1]) - reach - z0) / cell), i1 = Of((Math.Max(c.P[i + 1], c.P[j + 1]) + reach - z0) / cell);
                    double y = Math.Max(c.P[i + 2], c.P[j + 2]) + Bore.Crown(c.Half) + Bore.Wall;
                    for (int r = Math.Max(i0, 0); r <= Math.Min(i1, n - 2); r++)
                    for (int q = Math.Max(j0, 0); q <= Math.Min(j1, n - 2); q++)
                    {
                        // Wholly over the vault: most of a tunnel.
                        if (baseY + high * Math.Min(Math.Min(h[r, q], h[r, q + 1]), Math.Min(h[r + 1, q], h[r + 1, q + 1])) > y && !quads.ContainsKey(r * n + q)) continue;
                        if (!quads.TryGetValue(r * n + q, out int[] span))
                        {
                            quads[r * n + q] = span = new int[2 * near.Count];
                            for (int e = 0; e < near.Count; e++) span[2 * e] = int.MaxValue;
                        }
                        span[2 * k] = Math.Min(span[2 * k], p - 1);
                        span[2 * k + 1] = Math.Max(span[2 * k + 1], p + 2);
                    }
                }
            }
            Lid lid = new Lid();
            bool[,] open = null;
            foreach (KeyValuePair<int, int[]> kv in quads)
            {
                int r = kv.Key / n, q = kv.Key % n;
                for (int k = 0; k < near.Count; k++)
                {
                    m.From[k] = kv.Value[2 * k] == int.MaxValue ? 0 : kv.Value[2 * k];
                    m.To[k] = kv.Value[2 * k] == int.MaxValue ? 0 : kv.Value[2 * k + 1];
                }
                int before = m.T.Count;
                double[] a = { q, r }, b = { q + 1, r }, c = { q, r + 1 }, d = { q + 1, r + 1 };
                m.Tilt(r, q, false);
                bool cut = Piece(m, baseY, a, c, d, cell);
                m.Tilt(r, q, true);
                cut |= Piece(m, baseY, a, d, b, cell);
                if (!cut)
                {
                    m.T.RemoveRange(before, m.T.Count - before);
                    continue;
                }
                (open ?? (open = new bool[n - 1, n - 1]))[r, q] = true;
                lid.Quads++;
                lid.Border |= r == 0 || q == 0 || r == n - 2 || q == n - 2;
            }
            if (open == null) return null;
            lid.Own = m.T.Count;
            lid.Solid = new bool[n - 1, n - 1];
            for (int r = 0; r < n - 1; r++)
                for (int q = 0; q < n - 1; q++)
                {
                    lid.Solid[r, q] = !open[r, q];
                    if (open[r, q]) continue;
                    bool beside = false;
                    for (int e = Math.Max(r - 1, 0); e <= Math.Min(r + 1, n - 2); e++)
                        for (int f = Math.Max(q - 1, 0); f <= Math.Min(q + 1, n - 2); f++) beside |= open[e, f];
                    if (!beside) continue;
                    double[] a = { q, r }, b = { q + 1, r }, c = { q, r + 1 }, d = { q + 1, r + 1 };
                    m.Triangle(a, c, d, Skin);
                    m.Triangle(a, d, b, Skin);
                }
            lid.Vertices = m.V.ToArray();
            lid.Normals = m.Nv.ToArray();
            lid.Uvs = m.Uv.ToArray();
            lid.Triangles = m.T.ToArray();
            return lid;
        }

        private static int Of(double v) => (int)Math.Floor(Math.Max(-1.0, Math.Min(1e6, v)));

        // Adds what stays of a triangle (clockwise from above, its long side first to last); true when something of it goes.
        private static bool Piece(Maker m, double baseY, double[] a, double[] b, double[] c, double size)
        {
            double ia = m.Inside(a[0], a[1], baseY), ib = m.Inside(b[0], b[1], baseY), ic = m.Inside(c[0], c[1], baseY);
            bool gone = ia > 0.0 && ib > 0.0 && ic > 0.0, stays = ia <= 0.0 && ib <= 0.0 && ic <= 0.0;
            // No place of it is farther than that from a corner.
            double far = 0.72 * size * m.Steep;
            if (gone && Math.Min(ia, Math.Min(ib, ic)) > far) return true;
            if (stays && Math.Max(ia, Math.Max(ib, ic)) < -far)
            {
                m.Triangle(a, b, c);
                return false;
            }
            if (size > Smallest)
            {
                double[] ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                return Piece(m, baseY, a, ab, ca, 0.5 * size) | Piece(m, baseY, ab, b, bc, 0.5 * size) | Piece(m, baseY, ca, bc, c, 0.5 * size) | Piece(m, baseY, bc, ca, ab, 0.5 * size);
            }
            if (gone) return true;
            if (stays)
            {
                m.Triangle(a, b, c);
                return false;
            }
            double[][] p = { a, b, c };
            double[] f = { ia, ib, ic };
            List<double[]> keep = new List<double[]>(4);
            for (int k = 0; k < 3; k++)
            {
                int o = (k + 1) % 3;
                if (f[k] <= 0.0) keep.Add(p[k]);
                if (f[k] <= 0.0 == f[o] <= 0.0) continue;
                double t = f[k] / (f[k] - f[o]);
                keep.Add(new[] { p[k][0] + t * (p[o][0] - p[k][0]), p[k][1] + t * (p[o][1] - p[k][1]) });
            }
            for (int k = 1; k + 1 < keep.Count; k++) m.Triangle(keep[0], keep[k], keep[k + 1]);
            return true;
        }

        private static double[] Mid(double[] a, double[] b) => new[] { 0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1]) };

        // How deep the strip at a tile's edge may hang at each of its places without hanging into a tunnel. x, z, h: of the ground there, `step` m apart.
        public static void Depths(float[] x, float[] z, float[] h, float step, IList<Cut> all, float[] deep)
        {
            bool before = false;
            for (int k = 0; k < deep.Length; k++)
            {
                deep[k] = (float)Depth(x[k], z[k], h[k], deep[k], step, all);
                // Beside a place where the ground itself is in the tunnel's way there is nothing either: between the two it would hang into it.
                bool none = deep[k] <= 0f;
                if (none && k > 0) deep[k - 1] = 0f;
                if (before) deep[k] = 0f;
                before = none;
            }
        }

        // The same at (x, z), h high; `wide`: m to both sides that count.
        private static double Depth(double x, double z, double h, double deep, double wide, IList<Cut> all)
        {
            foreach (Cut c in all)
            {
                if (x < c.MinX - wide || x > c.MaxX + wide || z < c.MinZ - wide || z > c.MaxZ + wide) continue;
                if (!c.Nearest(x, z, 0, c.Count, Bore.Outer(c.Half) + wide, out double off, out double s, out double y)) continue;
                if (s < c.P[5] - wide || s > c.P[c.P.Length - 1] + wide) continue;
                deep = Math.Min(deep, Math.Max(0.0, h - y - Bore.Crown(c.Half) - 0.5 * Bore.Wall));
            }
            return deep;
        }
    }
}
