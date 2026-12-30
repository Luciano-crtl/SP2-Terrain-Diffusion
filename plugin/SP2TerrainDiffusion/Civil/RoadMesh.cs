using System;
using System.Collections.Generic;
using System.Linq;

namespace SP2TerrainDiffusion.Civil
{
    // A stretch of road as a mesh around its middle, and a plainer one for the wheels. Only numbers. The surface follows the planned heights, and goes
    // over the ground where that stands higher (beside rivers, whose banks the road must not cut); where the ground falls away under it, it is a deck.
    internal sealed class RoadMesh
    {
        public const int Dark = 0, White = 1, Yellow = 2, Dirt = 3, Concrete = 4, Parts = 5;
        public const float Over = 0.12f, OverWater = 2.5f;   // m over the ground and over water at least
        private const float Bin = 5f, Beside = 240f, Climb = 0.08f;   // the ground is looked at every Bin m, so far past the ends that neighbours agree
        private const float Ramp = 0.9f, Drop = 0.4f, Deck = 2.5f, Thick = 1.1f;

        public readonly List<float> Vertices = new List<float>(), Uvs = new List<float>();
        public readonly List<int>[] Triangles = Enumerable.Range(0, Parts).Select(k => new List<int>()).ToArray();
        public readonly List<float> WheelVertices = new List<float>();
        public readonly List<int> WheelTriangles = new List<int>();
        public float HighestLift, DeckLength;
        public bool Incomplete;                    // ground near its ends was not in memory

        private RoadNet.Way way;
        private RoadNet.Chunk chunk;
        private float[] lift, low;                 // per bin: how much over the plan; the lowest ground at its edges
        private float first;                       // m along the way of bin 0

        // water: its level, -infinity where there is none. lowest, highest: of the grounds in memory there (30 m, 7.5 m), NaN where it is not in memory. Null when ground under the stretch is not there, or not levelled for it yet.
        public static RoadMesh Build(RoadNet net, RoadNet.Chunk c, Func<double, double, float> lowest, Func<double, double, float> highest, Func<double, double, float> water)
        {
            RoadMesh m = new RoadMesh { way = net.Ways[c.Way], chunk = c };
            if (!m.Look(lowest, highest, water)) return null;
            m.Surface();
            return m;
        }

        private bool Look(Func<double, double, float> lowest, Func<double, double, float> highest, Func<double, double, float> water)
        {
            first = Math.Max(0f, chunk.From - Beside);
            float last = Math.Min(way.Length, chunk.To + Beside);
            int n = (int)Math.Ceiling((last - first) / Bin) + 1, inside = 0, high = 0;
            lift = new float[n];
            low = new float[n];
            for (int k = 0; k < n; k++)
            {
                float s = Math.Min(first + k * Bin, last);
                bool here = s >= chunk.From - Bin && s <= chunk.To + Bin;
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float top = float.NegativeInfinity, bottom = float.PositiveInfinity;
                for (int side = -2; side <= 2; side++)
                {
                    float off = side * 0.5f * (way.Half + 0.4f);
                    float g = highest(x + off * dz, z - off * dx);
                    if (float.IsNaN(g))
                    {
                        if (here) return false;
                        Incomplete = true;
                        continue;
                    }
                    float w = water(x + off * dz, z - off * dx);
                    top = Math.Max(top, w > g - 0.05f ? w + OverWater - Over : g);
                    bottom = Math.Min(bottom, lowest(x + off * dz, z - off * dx));
                }
                lift[k] = Math.Max(0f, top + Over - y);
                low[k] = float.IsInfinity(bottom) ? y : bottom;
                if (!here) continue;
                inside++;
                if (lift[k] > 4f) high++;
            }
            if (high > inside * 2 / 3) return false;
            // Over the highest places, sloping away from them, rounded without coming lower than it must (nor between two rows).
            for (int k = 1; k < n; k++) lift[k] = Math.Max(lift[k], lift[k - 1] - Climb * Bin);
            for (int k = n - 2; k >= 0; k--) lift[k] = Math.Max(lift[k], lift[k + 1] - Climb * Bin);
            float[] wide = new float[n];
            for (int k = 0; k < n; k++)
                for (int j = Math.Max(0, k - 5); j <= Math.Min(n - 1, k + 5); j++) wide[k] = Math.Max(wide[k], lift[j]);
            for (int k = 0; k < n; k++)
            {
                float sum = 0f;
                for (int j = k - 3; j <= k + 3; j++) sum += wide[Math.Max(0, Math.Min(n - 1, j))];
                lift[k] = sum / 7f;
            }
            return true;
        }

        private static float Read(float[] bins, float at)
        {
            int k = Math.Max(0, Math.Min(bins.Length - 2, (int)at));
            float t = Math.Max(0f, Math.Min(1f, at - k));
            return bins[k] + (bins[Math.Min(k + 1, bins.Length - 1)] - bins[k]) * t;
        }

        private void Surface()
        {
            // Rows every 10 m and where the dashes of the middle line end.
            List<float> rows = new List<float>();
            for (float s = chunk.From; s < chunk.To - 0.5f; s += 10f)
            {
                rows.Add(s);
                if (way.Main && s + 4f < chunk.To - 0.5f) rows.Add(s + 4f);
            }
            rows.Add(chunk.To);
            float h = way.Half;
            float[] across = way.Main ? new[] { -h, -h + 0.25f, -h + 0.4f, -0.08f, 0.08f, h - 0.4f, h - 0.25f, h } : new[] { -h, 0f, h };
            int columns = across.Length, n = rows.Count, main = way.Main ? Dark : Dirt;
            float[] y = new float[n], under = new float[n], cx = new float[n], cz = new float[n], dx = new float[n], dz = new float[n];
            bool[] deck = new bool[n];
            for (int r = 0; r < n; r++)
            {
                way.At(rows[r], out double x, out double z, out float plan, out dx[r], out dz[r]);
                float bin = (rows[r] - first) / Bin, up = Read(lift, bin);
                HighestLift = Math.Max(HighestLift, up);
                cx[r] = (float)(x - chunk.X);
                cz[r] = (float)(z - chunk.Z);
                y[r] = plan + up - chunk.Y - (way.Main ? 0f : 0.03f);   // under the main road it joins
                float gap = plan + up - Read(low, bin);
                deck[r] = gap > Deck;
                under[r] = y[r] - (deck[r] ? Thick : gap + 0.6f);
                foreach (float a in across) Point(cx[r] + a * dz[r], y[r], cz[r] - a * dx[r], a, rows[r]);
            }
            for (int r = 0; r + 1 < n; r++)
            {
                bool dash = way.Main && Math.Abs(rows[r + 1] - rows[r] - 4f) < 0.01f;
                for (int c = 0; c + 1 < columns; c++)
                {
                    int part = !way.Main ? Dirt : c == 1 || c == 5 ? White : c == 3 && dash ? Yellow : Dark, k = r * columns + c;
                    Quad(Triangles[part], k, k + columns, k + columns + 1, k + 1);
                }
                bool open = deck[r] || deck[r + 1];
                if (open) DeckLength += rows[r + 1] - rows[r];
                foreach (int side in new[] { -1, 1 })
                {
                    // Out and down into the bed, or the side of a deck; then straight down.
                    float a0 = side * h, a1 = side * (h + (open ? 0.3f : Ramp)), d = open ? 0f : Drop;
                    Strip(open ? Concrete : main, r, side, a0, 0f, a1, d);
                    Wall(open ? Concrete : main, r, side, a1, d);
                }
                if (open) Below(r, h + 0.3f);
            }
            for (int r = 0; r < n; r++)
                foreach (float a in new[] { -h - Ramp, -h, h, h + Ramp })
                {
                    WheelVertices.Add(cx[r] + a * dz[r]);
                    WheelVertices.Add(y[r] - (Math.Abs(a) > h ? Drop : 0f));
                    WheelVertices.Add(cz[r] - a * dx[r]);
                }
            for (int r = 0; r + 1 < n; r++)
                for (int c = 0; c < 3; c++) Quad(WheelTriangles, 4 * r + c, 4 * r + c + 4, 4 * r + c + 5, 4 * r + c + 1);

            void Strip(int part, int r, int side, float a0, float d0, float a1, float d1)
            {
                int k = Vertices.Count / 3;
                for (int e = r; e <= r + 1; e++)
                {
                    Point(cx[e] + a0 * dz[e], y[e] - d0, cz[e] - a0 * dx[e], a0, rows[e]);
                    Point(cx[e] + a1 * dz[e], y[e] - d1, cz[e] - a1 * dx[e], a1, rows[e]);
                }
                if (side > 0) Quad(Triangles[part], k, k + 2, k + 3, k + 1);
                else Quad(Triangles[part], k + 1, k + 3, k + 2, k);
            }

            void Wall(int part, int r, int side, float a, float d)
            {
                int k = Vertices.Count / 3;
                for (int e = r; e <= r + 1; e++)
                {
                    Point(cx[e] + a * dz[e], y[e] - d, cz[e] - a * dx[e], 0f, rows[e]);
                    Point(cx[e] + a * dz[e], Math.Min(under[e], y[e] - d - 0.1f), cz[e] - a * dx[e], y[e] - under[e], rows[e]);
                }
                if (side > 0) Quad(Triangles[part], k, k + 2, k + 3, k + 1);
                else Quad(Triangles[part], k + 1, k + 3, k + 2, k);
            }

            void Below(int r, float a)
            {
                int k = Vertices.Count / 3;
                for (int e = r; e <= r + 1; e++)
                {
                    Point(cx[e] - a * dz[e], under[e], cz[e] + a * dx[e], -a, rows[e]);
                    Point(cx[e] + a * dz[e], under[e], cz[e] - a * dx[e], a, rows[e]);
                }
                Quad(Triangles[Concrete], k + 1, k + 3, k + 2, k);
            }
        }

        private void Point(float x, float y, float z, float u, float v)
        {
            Vertices.Add(x);
            Vertices.Add(y);
            Vertices.Add(z);
            float tile = way.Main ? 9f : 3f;   // m the picture covers; smaller, the stones of the country roads are gravel
            Uvs.Add(u / tile);
            Uvs.Add((v - chunk.From) / tile);
        }

        private static void Quad(List<int> to, int a, int b, int c, int d)
        {
            to.Add(a);
            to.Add(b);
            to.Add(c);
            to.Add(a);
            to.Add(c);
            to.Add(d);
        }

        // Height of the drawn surface over (x, z), measured from the stretch's middle; NaN beside it. For checks.
        public float HeightAt(float x, float z)
        {
            for (int k = 0; k < WheelTriangles.Count; k += 3)
            {
                int a = 3 * WheelTriangles[k], b = 3 * WheelTriangles[k + 1], c = 3 * WheelTriangles[k + 2];
                float x0 = WheelVertices[a], z0 = WheelVertices[a + 2], ux = WheelVertices[b] - x0, uz = WheelVertices[b + 2] - z0, vx = WheelVertices[c] - x0, vz = WheelVertices[c + 2] - z0;
                float det = ux * vz - uz * vx;
                if (Math.Abs(det) < 1e-9f) continue;
                float s = ((x - x0) * vz - (z - z0) * vx) / det, t = (ux * (z - z0) - uz * (x - x0)) / det;
                if (s < -1e-4f || t < -1e-4f || s + t > 1.0001f) continue;
                return WheelVertices[a + 1] + s * (WheelVertices[b + 1] - WheelVertices[a + 1]) + t * (WheelVertices[c + 1] - WheelVertices[a + 1]);
            }
            return float.NaN;
        }
    }
}
