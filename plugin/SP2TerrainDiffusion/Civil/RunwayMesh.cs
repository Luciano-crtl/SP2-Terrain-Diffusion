using System;
using System.Collections.Generic;
using System.Linq;

namespace SP2TerrainDiffusion.Civil
{
    // A strip of ground made flat across: a runway with its painted marks, or a plain slab. Only numbers (no Unity calls), so it also runs outside
    // the game. x = across (right of someone looking along +z), z = along, both from the middle; metres. The marks are not laid over the surface but
    // cut into it, each its own part of the same mesh: nothing to flicker from afar.
    internal sealed class RunwayMesh
    {
        public float[] Vertices, Uvs;          // xyz and uv of each vertex
        public int[] Surface, Paint, Skirt;    // triangles of the three parts
        public float[] BaseVertices;           // the same shape without marks, for the collider
        public int[] BaseTriangles;

        public struct Mark
        {
            public float X0, X1, Z0, Z1;

            public Mark(float x0, float x1, float z0, float z1)
            {
                X0 = Math.Min(x0, x1);
                X1 = Math.Max(x0, x1);
                Z0 = Math.Min(z0, z1);
                Z1 = Math.Max(z0, z1);
            }
        }

        // The marks of a paved runway, after ICAO annex 14 (5.2): threshold bars by width, numbers, centre line, sides, aiming points.
        // `south` = the number read by who lands along +z, `north` = by who lands along -z.
        public static List<Mark> Marks(float length, float width, int south, int north)
        {
            List<Mark> marks = new List<Mark>();
            float w = width / 2f, l = length / 2f;
            float side = width >= 30f ? 0.9f : 0.45f;
            marks.Add(new Mark(-w + 0.5f, -w + 0.5f + side, -l, l));
            marks.Add(new Mark(w - 0.5f - side, w - 0.5f, -l, l));

            int bars = width >= 45f ? 6 : width >= 30f ? 4 : width >= 23f ? 3 : 2;   // on each side of the middle
            float bar = Math.Min(30f, length / 20f);
            const float digit = 9f, wide = 3f, stroke = 0.8f;
            float after = 6f + bar + 12f;                       // where the number starts
            foreach (int end in new[] { 1, -1 })                // 1: the end at -z, seen by who comes along +z
            {
                Action<float, float, float, float> add = (x0, x1, from, to) => marks.Add(new Mark(end * x0, end * x1, end * (from - l), end * (to - l)));
                for (int k = 0; k < bars; k++)
                {
                    float x = 1.8f + k * 3.6f;
                    if (x + 1.8f > w - 1.5f - side) break;
                    add(x, x + 1.8f, 6f, 6f + bar);
                    add(-x - 1.8f, -x, 6f, 6f + bar);
                }
                int number = end > 0 ? south : north;
                Digit(add, number / 10 % 10, -wide - 0.75f, after, wide, digit, stroke);
                Digit(add, number % 10, 0.75f, after, wide, digit, stroke);
                float aim = length >= 1200f ? 300f : length >= 800f ? 250f : 150f;
                if (length >= 500f)
                {
                    float across = width >= 30f ? 6f : 4f, inner = width >= 30f ? 4.5f : 3f;
                    add(inner, inner + across, aim, aim + 30f);
                    add(-inner - across, -inner, aim, aim + 30f);
                }
            }
            float first = after + digit + 12f, room = length - 2f * first;
            if (room > 30f)
            {
                int dashes = Math.Max(1, (int)Math.Round((room + 20f) / 50f));
                float step = (room + 20f) / dashes, half = width >= 30f ? 0.225f : 0.15f;
                for (int k = 0; k < dashes; k++) marks.Add(new Mark(-half, half, first - l + k * step, first - l + k * step + step * 0.6f));
            }
            return marks;
        }

        // Seven strokes, like a clock's numbers: a grid of rectangles is all the mesh can cut.
        private static readonly int[] Strokes = { 0x77, 0x24, 0x5D, 0x6D, 0x2E, 0x6B, 0x7B, 0x25, 0x7F, 0x6F };

        private static void Digit(Action<float, float, float, float> add, int d, float x, float z, float w, float h, float t)
        {
            int s = Strokes[d];
            float mid = z + (h - t) / 2f;
            if (d == 1) x -= (w - t) / 2f;                       // in the middle of its place
            if ((s & 1) != 0) add(x, x + w, z + h - t, z + h);   // top
            if ((s & 2) != 0) add(x, x + t, mid, z + h);         // upper left
            if ((s & 4) != 0) add(x + w - t, x + w, mid, z + h); // upper right
            if ((s & 8) != 0) add(x, x + w, mid, mid + t);       // middle
            if ((s & 16) != 0) add(x, x + t, z, mid + t);        // lower left
            if ((s & 32) != 0) add(x + w - t, x + w, z, mid + t);// lower right
            if ((s & 64) != 0) add(x, x + w, z, z + t);          // bottom
        }

        // height(z) = the surface along the strip; a vertical band `skirt` deep closes its sides. `tile` = metres for one repeat of the picture.
        public static RunwayMesh Build(float length, float width, Func<float, float> height, IList<Mark> marks, float tile, float skirt, float step = 10f)
        {
            float w = width / 2f, l = length / 2f;
            List<float> xs = new List<float> { -w, w }, zs = new List<float> { -l, l };
            int n = Math.Max(1, (int)Math.Ceiling(length / step));
            float[] rows = new float[n + 1];
            for (int k = 0; k <= n; k++) rows[k] = k == n ? l : -l + length * k / n;
            zs.AddRange(rows);
            int m0 = Math.Max(1, (int)Math.Ceiling(width / 100f));   // no triangle too large for the physics
            float[] columns = Enumerable.Range(0, m0 + 1).Select(k => k == m0 ? w : -w + width * k / m0).ToArray();
            xs.AddRange(columns);
            foreach (Mark m in marks)
            {
                xs.Add(m.X0);
                xs.Add(m.X1);
                zs.Add(m.Z0);
                zs.Add(m.Z1);
            }
            float[] x = Lines(xs, -w, w), z = Lines(zs, -l, l);
            int nx = x.Length, nz = z.Length;
            // Between two rows of the plain shape the surface is a straight line, for the marks and the collider alike.
            float[] at = rows.Select(height).ToArray();
            Func<float, float> y = v =>
            {
                float t = Math.Max(0f, Math.Min(n, (v + l) / length * n));
                int k = Math.Min(n - 1, (int)t);
                return at[k] + (at[k + 1] - at[k]) * (t - k);
            };

            bool[] painted = new bool[(nx - 1) * (nz - 1)];
            foreach (Mark m in marks)
            {
                int i0 = Nearest(x, m.X0), i1 = Nearest(x, m.X1), j0 = Nearest(z, m.Z0), j1 = Nearest(z, m.Z1);
                for (int j = j0; j < j1; j++)
                for (int i = i0; i < i1; i++) painted[j * (nx - 1) + i] = true;
            }

            RunwayMesh mesh = new RunwayMesh();
            List<float> v3 = new List<float>(), v2 = new List<float>();
            for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++)
            {
                v3.Add(x[i]);
                v3.Add(y(z[j]));
                v3.Add(z[j]);
                v2.Add(x[i] / tile);
                v2.Add(z[j] / tile);
            }
            List<int> surface = new List<int>(), paint = new List<int>(), band = new List<int>();
            for (int j = 0; j < nz - 1; j++)
            for (int i = 0; i < nx - 1; i++) Quad(painted[j * (nx - 1) + i] ? paint : surface, j * nx + i, (j + 1) * nx + i, (j + 1) * nx + i + 1, j * nx + i + 1);

            // The sides, with vertices of their own (their normals differ).
            Action<float, float, float, float> wall = (ax, az, bx, bz) =>
            {
                int k = v3.Count / 3;
                float u = (float)Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az)) / tile;
                v3.AddRange(new[] { ax, y(az) - skirt, az, ax, y(az), az, bx, y(bz), bz, bx, y(bz) - skirt, bz });
                v2.AddRange(new[] { 0f, 0f, 0f, skirt / tile, u, skirt / tile, u, 0f });
                Quad(band, k, k + 1, k + 2, k + 3);
            };
            if (skirt > 0f)
            {
                for (int k = 0; k < n; k++)
                {
                    wall(-w, rows[k + 1], -w, rows[k]);
                    wall(w, rows[k], w, rows[k + 1]);
                }
                wall(-w, -l, w, -l);
                wall(w, l, -w, l);
            }

            List<float> b3 = new List<float>();
            List<int> b = new List<int>();
            for (int k = 0; k <= n; k++)
                foreach (float c in columns) b3.AddRange(new[] { c, at[k], rows[k] });
            int row = m0 + 1;
            for (int k = 0; k < n; k++)
            for (int i = 0; i < m0; i++) Quad(b, row * k + i, row * (k + 1) + i, row * (k + 1) + i + 1, row * k + i + 1);

            mesh.Vertices = v3.ToArray();
            mesh.Uvs = v2.ToArray();
            mesh.Surface = surface.ToArray();
            mesh.Paint = paint.ToArray();
            mesh.Skirt = band.ToArray();
            mesh.BaseVertices = b3.ToArray();
            mesh.BaseTriangles = b.ToArray();
            return mesh;
        }

        private static void Quad(List<int> to, int a, int b, int c, int d)
        {
            to.AddRange(new[] { a, b, c, a, c, d });
        }

        private static float[] Lines(List<float> of, float from, float to)
        {
            List<float> kept = new List<float> { from };
            foreach (float v in of.OrderBy(v => v))
                if (v > kept[kept.Count - 1] + 0.005f && v < to - 0.005f) kept.Add(v);
            kept.Add(to);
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
