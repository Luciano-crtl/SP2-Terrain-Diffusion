using System;
using System.Collections.Generic;
using System.Linq;

namespace SP2TerrainDiffusion.Civil
{
    // The slabs of an airfield as one mesh on its plane, and a plainer one for the wheels. Only numbers. The paint is cut into the surface, not laid
    // over it. The outer edges run down into the ground as ramps: nothing to trip a wheel, nothing open to look under.
    internal sealed class PavementMesh
    {
        public const float Top = 0.08f;          // m over the levelled ground (which is within 4 cm of its plane)
        private const float Ramp = 1f, Under = 0.12f, Tile = 9f, Largest = 100f;
        public const int Surfaces = 4, WhitePart = 4, YellowPart = 5, Parts = 6;   // the first four: AirportPlan.Surface

        public readonly List<float> Vertices = new List<float>(), Uvs = new List<float>();
        public readonly List<int>[] Triangles = Enumerable.Range(0, Parts).Select(k => new List<int>()).ToArray();
        public readonly List<float> ColliderVertices = new List<float>();
        public readonly List<int>[] ColliderTriangles = { new List<int>(), new List<int>() };   // paved, dirt

        private readonly float grade;

        private PavementMesh(float grade)
        {
            this.grade = grade;
        }

        // x to the right of the runway, z along it, y = grade * z + Top.
        public static PavementMesh Build(AirportPlan plan, float grade)
        {
            PavementMesh m = new PavementMesh(grade);
            foreach (AirportPlan.Slab s in plan.Slabs) m.Surface(s);
            m.Edges(plan.Slabs);
            foreach (RunwayMesh.Mark b in plan.Boards) m.Board(b);
            return m;
        }

        private void Surface(AirportPlan.Slab s)
        {
            RunwayMesh.Mark a = s.Area;
            float[] x = Lines(a.X0, a.X1, s.White.Concat(s.Yellow).SelectMany(k => new[] { k.X0, k.X1 }));
            float[] z = Lines(a.Z0, a.Z1, s.White.Concat(s.Yellow).SelectMany(k => new[] { k.Z0, k.Z1 }));
            int nx = x.Length - 1, nz = z.Length - 1, first = Vertices.Count / 3;
            int[] part = Enumerable.Repeat((int)s.Surface, nx * nz).ToArray();
            foreach (KeyValuePair<int, List<RunwayMesh.Mark>> paint in new[] { new KeyValuePair<int, List<RunwayMesh.Mark>>(WhitePart, s.White), new KeyValuePair<int, List<RunwayMesh.Mark>>(YellowPart, s.Yellow) })
                foreach (RunwayMesh.Mark k in paint.Value)
                {
                    int i0 = Nearest(x, k.X0), i1 = Nearest(x, k.X1), j0 = Nearest(z, k.Z0), j1 = Nearest(z, k.Z1);
                    for (int j = j0; j < j1; j++)
                    for (int i = i0; i < i1; i++) part[j * nx + i] = paint.Key;
                }
            foreach (float v in z)
                foreach (float u in x) Point(Vertices, u, v, Top);
            for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++) Quad(Triangles[part[j * nx + i]], first + j * (nx + 1) + i, first + (j + 1) * (nx + 1) + i, first + (j + 1) * (nx + 1) + i + 1, first + j * (nx + 1) + i + 1);

            x = Lines(a.X0, a.X1, new float[0]);
            z = Lines(a.Z0, a.Z1, new float[0]);
            first = ColliderVertices.Count / 3;
            foreach (float v in z)
                foreach (float u in x) Point(ColliderVertices, u, v, Top);
            List<int> to = ColliderTriangles[s.Surface == AirportPlan.Surface.Dirt ? 1 : 0];
            for (int j = 0; j < z.Length - 1; j++)
            for (int i = 0; i < x.Length - 1; i++)
                Quad(to, first + j * x.Length + i, first + (j + 1) * x.Length + i, first + (j + 1) * x.Length + i + 1, first + j * x.Length + i + 1);
        }

        // Ramps along every edge that has no slab on its other side.
        private void Edges(List<AirportPlan.Slab> slabs)
        {
            float[] x = slabs.SelectMany(s => new[] { s.Area.X0, s.Area.X1 }).Distinct().OrderBy(v => v).ToArray();
            float[] z = slabs.SelectMany(s => new[] { s.Area.Z0, s.Area.Z1 }).Distinct().OrderBy(v => v).ToArray();
            int nx = x.Length - 1, nz = z.Length - 1;
            int[,] on = new int[nx + 2, nz + 2];       // 1 + the surface; a rim of nothing around
            for (int i = 0; i < nx; i++)
            for (int j = 0; j < nz; j++)
            {
                float u = (x[i] + x[i + 1]) / 2f, v = (z[j] + z[j + 1]) / 2f;
                foreach (AirportPlan.Slab s in slabs)
                    if (u > s.Area.X0 && u < s.Area.X1 && v > s.Area.Z0 && v < s.Area.Z1) on[i + 1, j + 1] = 1 + (int)s.Surface;
            }
            for (int i = 1; i <= nx; i++)
            for (int j = 1; j <= nz; j++)
            {
                if (on[i, j] == 0) continue;
                int surface = on[i, j] - 1;
                float x0 = x[i - 1], x1 = x[i], z0 = z[j - 1], z1 = z[j];
                foreach (int s in new[] { -1, 1 })
                {
                    float ex = s < 0 ? x0 : x1, ez = s < 0 ? z0 : z1;
                    if (on[i + s, j] == 0) Band(surface, ex, z0, ex, z1, s * Ramp, 0f);
                    if (on[i, j + s] == 0) Band(surface, x0, ez, x1, ez, 0f, s * Ramp);
                    foreach (int t in new[] { -1, 1 })
                        if (on[i + s, j] == 0 && on[i, j + t] == 0 && on[i + s, j + t] == 0) Corner(surface, ex, t < 0 ? z0 : z1, s * Ramp, t * Ramp);
                }
            }
        }

        private void Band(int surface, float ax, float az, float bx, float bz, float dx, float dz)
        {
            int n = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(bx - ax), Math.Abs(bz - az)) / Largest));
            for (int k = 0; k < n; k++)
            {
                float s = (float)k / n, t = (k + 1f) / n;
                float px = ax + (bx - ax) * s, pz = az + (bz - az) * s, qx = ax + (bx - ax) * t, qz = az + (bz - az) * t;
                Slope(surface, new[] { px, pz, Top, qx, qz, Top, qx + dx, qz + dz, -Under, px + dx, pz + dz, -Under });
            }
        }

        private void Corner(int surface, float x, float z, float dx, float dz)
        {
            Slope(surface, new[] { x, z, Top, x + dx, z, -Under, x + dx, z + dz, -Under, x, z + dz, -Under });
        }

        // Four corners (x, z, height over the plane), turned so that they look up, for the eye and the wheels.
        private void Slope(int surface, float[] c)
        {
            float cross = (c[3] - c[0]) * (c[7] - c[1]) - (c[4] - c[1]) * (c[6] - c[0]);   // of the first triangle, seen from above
            foreach (bool wheels in new[] { false, true })
            {
                List<float> v = wheels ? ColliderVertices : Vertices;
                int k = v.Count / 3;
                for (int p = 0; p < 4; p++) Point(v, c[3 * p], c[3 * p + 1], c[3 * p + 2], !wheels);
                List<int> to = wheels ? ColliderTriangles[surface == (int)AirportPlan.Surface.Dirt ? 1 : 0] : Triangles[surface];
                if (cross < 0f) Quad(to, k, k + 1, k + 2, k + 3);
                else Quad(to, k + 3, k + 2, k + 1, k);
            }
        }

        // A board 40 cm high, seen from all sides, without collision.
        private void Board(RunwayMesh.Mark b)
        {
            const float high = 0.45f;
            List<int> to = Triangles[WhitePart];
            Action<float, float, float, float> side = (ax, az, bx, bz) =>
            {
                int k = Vertices.Count / 3;
                Point(Vertices, ax, az, -Under);
                Point(Vertices, ax, az, high);
                Point(Vertices, bx, bz, high);
                Point(Vertices, bx, bz, -Under);
                Quad(to, k, k + 1, k + 2, k + 3);
            };
            side(b.X0, b.Z0, b.X1, b.Z0);
            side(b.X1, b.Z0, b.X1, b.Z1);
            side(b.X1, b.Z1, b.X0, b.Z1);
            side(b.X0, b.Z1, b.X0, b.Z0);
            int n = Vertices.Count / 3;
            Point(Vertices, b.X0, b.Z0, high);
            Point(Vertices, b.X0, b.Z1, high);
            Point(Vertices, b.X1, b.Z1, high);
            Point(Vertices, b.X1, b.Z0, high);
            Quad(to, n, n + 1, n + 2, n + 3);
        }

        private void Point(List<float> to, float x, float z, float over, bool uv = true)
        {
            to.Add(x);
            to.Add(grade * z + over);
            to.Add(z);
            if (to != Vertices || !uv) return;
            Uvs.Add(x / Tile);
            Uvs.Add(z / Tile);
        }

        private static void Quad(List<int> to, int a, int b, int c, int d)
        {
            to.AddRange(new[] { a, b, c, a, c, d });
        }

        // The cuts from a to b, no two further apart than Largest.
        private static float[] Lines(float a, float b, IEnumerable<float> cuts)
        {
            List<float> kept = new List<float> { a };
            foreach (float v in cuts.Where(v => v > a + 0.005f && v < b - 0.005f).OrderBy(v => v).Concat(new[] { b }))
            {
                float last = kept[kept.Count - 1];
                if (v <= last + 0.005f) continue;
                int n = (int)Math.Ceiling((v - last) / Largest);
                for (int k = 1; k < n; k++) kept.Add(last + (v - last) * k / n);
                kept.Add(v);
            }
            return kept.ToArray();
        }

        private static int Nearest(float[] lines, float v)
        {
            int best = 0;
            for (int k = 1; k < lines.Length; k++)
                if (Math.Abs(lines[k] - v) < Math.Abs(lines[best] - v)) best = k;
            return best;
        }
    }
}
