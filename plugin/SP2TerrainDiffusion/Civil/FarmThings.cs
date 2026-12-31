using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // Small meshes of the farmland, made in code: cattle, round bales, troughs. Only numbers; they are painted with CropArt.Animals.
    internal static class FarmThings
    {
        public const int Hides = 4, Poses = 2;     // black and white, brown, cream, grey; standing, grazing

        public sealed class Shape
        {
            public readonly List<float> Data = new List<float>();      // place 3 (z ahead), normal 3, picture 2
            public readonly List<int> Indices = new List<int>();
            public int Points => Data.Count / 8;
        }

        private const int Muzzle = 4, Horn = 5, Hoof = 6, Udder = 7, Side = 8, End = 9, Metal = 10, Water = 11;

        // One ring of a tube: its middle, half its width and height, and how far it leans back.
        private struct Ring
        {
            public float X, Y, Z, W, H, Lean;

            public Ring(float x, float y, float z, float w, float h, float lean = 0f)
            {
                X = x;
                Y = y;
                Z = z;
                W = w;
                H = h;
                Lean = lean;
            }
        }

        public static Shape Cow(int hide, int pose)
        {
            Shape s = new Shape();
            bool grazing = pose == 1;
            // The body from the rump to the chest.
            Tube(s, hide, 8, true, new Ring(0f, 1.12f, -1.08f, 0.13f, 0.16f), new Ring(0f, 1.05f, -0.98f, 0.27f, 0.33f), new Ring(0f, 1.02f, -0.6f, 0.32f, 0.38f), new Ring(0f, 0.96f, 0f, 0.37f, 0.42f),
                 new Ring(0f, 0.99f, 0.5f, 0.32f, 0.41f), new Ring(0f, 1.02f, 0.86f, 0.23f, 0.33f), new Ring(0f, 1.05f, 1f, 0.12f, 0.2f));
            // The neck and the head, up or down at the grass.
            if (grazing)
            {
                Tube(s, hide, 6, false, new Ring(0f, 1.08f, 0.8f, 0.17f, 0.27f, 0.5f), new Ring(0f, 0.78f, 1.17f, 0.12f, 0.18f, 0.8f), new Ring(0f, 0.55f, 1.32f, 0.12f, 0.15f, 1f));
                Tube(s, hide, 6, true, new Ring(0f, 0.6f, 1.3f, 0.09f, 0.08f, 1.1f), new Ring(0f, 0.48f, 1.37f, 0.13f, 0.14f, 1.1f), new Ring(0f, 0.28f, 1.46f, 0.1f, 0.11f, 1.1f), new Ring(0f, 0.13f, 1.52f, 0.085f, 0.08f, 1.1f));
                Tube(s, Muzzle, 6, true, new Ring(0f, 0.15f, 1.51f, 0.088f, 0.083f, 1.1f), new Ring(0f, 0.06f, 1.55f, 0.075f, 0.065f, 1.1f));
                Ears(s, hide, 0.58f, 1.36f);
            }
            else
            {
                Tube(s, hide, 6, false, new Ring(0f, 1.12f, 0.8f, 0.17f, 0.28f, -0.4f), new Ring(0f, 1.32f, 1.14f, 0.12f, 0.19f, -0.5f), new Ring(0f, 1.42f, 1.3f, 0.12f, 0.15f, -0.2f));
                Tube(s, hide, 6, true, new Ring(0f, 1.5f, 1.22f, 0.09f, 0.08f), new Ring(0f, 1.46f, 1.34f, 0.13f, 0.14f, 0.2f), new Ring(0f, 1.36f, 1.56f, 0.1f, 0.11f, 0.3f), new Ring(0f, 1.3f, 1.7f, 0.085f, 0.08f, 0.3f));
                Tube(s, Muzzle, 6, true, new Ring(0f, 1.305f, 1.69f, 0.088f, 0.083f, 0.3f), new Ring(0f, 1.27f, 1.78f, 0.075f, 0.065f, 0.3f));
                Ears(s, hide, 1.54f, 1.27f);
            }
            // Legs with hooves.
            foreach (float z in new[] { -0.82f, 0.72f })
                foreach (float x in new[] { -0.19f, 0.19f })
                {
                    float step = (x > 0f) == (z > 0f) ? 0.07f : -0.05f;
                    Leg(s, hide, x, z, step);
                }
            Tube(s, Udder, 6, true, new Ring(0f, 0.6f, -0.62f, 0.1f, 0.06f), new Ring(0f, 0.55f, -0.5f, 0.16f, 0.12f), new Ring(0f, 0.6f, -0.32f, 0.1f, 0.06f));
            // The tail: a flat strip with its tuft.
            Box(s, hide, -0.02f, 0.55f, -1.14f, 0.02f, 1.2f, -1.09f);
            Box(s, Hoof, -0.035f, 0.38f, -1.15f, 0.035f, 0.57f, -1.08f);
            return s;
        }

        private static void Leg(Shape s, int hide, float x, float z, float step)
        {
            Column(s, hide, 5, x, z, 0.72f, 0.1f, x, z + 0.5f * step, 0.36f, 0.055f);
            Column(s, hide, 5, x, z + 0.5f * step, 0.36f, 0.055f, x, z + step, 0.08f, 0.045f);
            Column(s, Hoof, 5, x, z + step, 0.09f, 0.055f, x, z + step, 0f, 0.065f);
        }

        private static void Ears(Shape s, int hide, float y, float z)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                Box(s, hide, Math.Min(side * 0.1f, side * 0.27f), y - 0.05f, z - 0.015f, Math.Max(side * 0.1f, side * 0.27f), y + 0.03f, z + 0.015f);
                Box(s, Horn, Math.Min(side * 0.09f, side * 0.13f), y + 0.02f, z - 0.02f, Math.Max(side * 0.09f, side * 0.13f), y + 0.17f, z + 0.02f);
            }
        }

        // A round bale on its side, 1.5 m across and 1.25 m wide.
        public static Shape Bale()
        {
            Shape s = new Shape();
            const int n = 14;
            const float r = 0.75f, half = 0.62f;
            for (int k = 0; k <= n; k++)
            {
                double a = 2.0 * Math.PI * k / n;
                float y = (float)Math.Cos(a), z = (float)Math.Sin(a);
                for (int e = -1; e <= 1; e += 2) Vertex(s, e * half, 0.72f + r * y, r * z, 0f, y, z, Side, 0.5f + 0.5f * e, k % 2);
            }
            for (int k = 0; k < n; k++)
            {
                int a = 2 * k;
                s.Indices.AddRange(new[] { a, a + 2, a + 1, a + 1, a + 2, a + 3 });
            }
            for (int e = -1; e <= 1; e += 2)
            {
                int middle = Vertex(s, e * half, 0.72f, 0f, e, 0f, 0f, End, 0.5f, 0.5f);
                for (int k = 0; k <= n; k++)
                {
                    double a = 2.0 * Math.PI * k / n;
                    float y = (float)Math.Cos(a), z = (float)Math.Sin(a);
                    Vertex(s, e * half, 0.72f + r * y, r * z, e, 0f, 0f, End, 0.5f + 0.48f * z, 0.5f + 0.48f * y);
                }
                for (int k = 1; k <= n; k++) s.Indices.AddRange(e > 0 ? new[] { middle, middle + k, middle + k + 1 } : new[] { middle, middle + k + 1, middle + k });
            }
            return s;
        }

        // A water trough of sheet metal, 3 m long.
        public static Shape Trough()
        {
            Shape s = new Shape();
            foreach (float side in new[] { -1f, 1f })
            {
                Box(s, Metal, side > 0f ? 0.4f : -0.45f, 0f, -1.5f, side > 0f ? 0.45f : -0.4f, 0.65f, 1.5f);
                Box(s, Metal, -0.45f, 0f, side > 0f ? 1.45f : -1.5f, 0.45f, 0.65f, side > 0f ? 1.5f : -1.45f);
            }
            Box(s, Water, -0.42f, 0.1f, -1.47f, 0.42f, 0.55f, 1.47f);
            return s;
        }

        // ---- pieces ---------------------------------------------------------------------------------------------------------------------------------

        private static int Vertex(Shape s, float x, float y, float z, float nx, float ny, float nz, int patch, float u, float v)
        {
            float l = 1f / Math.Max(1e-6f, (float)Math.Sqrt(nx * nx + ny * ny + nz * nz)), one = 1f / CropArt.Patches;
            s.Data.Add(x);
            s.Data.Add(y);
            s.Data.Add(z);
            s.Data.Add(nx * l);
            s.Data.Add(ny * l);
            s.Data.Add(nz * l);
            s.Data.Add((patch % CropArt.Patches + 0.08f + 0.84f * u) * one);      // away from the neighbours' colours in the small copies
            s.Data.Add((patch / CropArt.Patches + 0.08f + 0.84f * v) * one);
            return s.Points - 1;
        }

        // A tube along z through rings of n points; ends: closed.
        private static void Tube(Shape s, int patch, int n, bool ends, params Ring[] rings)
        {
            int first = s.Points;
            for (int r = 0; r < rings.Length; r++)
            {
                Ring q = rings[r], a = rings[Math.Max(r - 1, 0)], b = rings[Math.Min(r + 1, rings.Length - 1)];
                float dy = b.Y - a.Y, dz = b.Z - a.Z, l = (float)Math.Sqrt(dy * dy + dz * dz), grow = l > 0f ? ((b.W + b.H) - (a.W + a.H)) / (2f * l) : 0f;
                float cos = (float)Math.Cos(q.Lean), sin = (float)Math.Sin(q.Lean);
                for (int k = 0; k <= n; k++)
                {
                    double t = 2.0 * Math.PI * (k + 0.5) / n;
                    float cx = (float)Math.Cos(t), cy = (float)Math.Sin(t);
                    // The ring's own up leans forward (Lean > 0) or back.
                    Vertex(s, q.X + q.W * cx, q.Y + q.H * cy * cos, q.Z + q.H * cy * sin, cx / q.W, cy * cos / q.H - grow * dy / Math.Max(l, 1e-6f) / q.H, cy * sin / q.H - grow * dz / Math.Max(l, 1e-6f) / q.H, patch, k / (float)n,
                           rings.Length > 1 ? r / (float)(rings.Length - 1) : 0f);
                }
            }
            for (int r = 0; r + 1 < rings.Length; r++)
                for (int k = 0; k < n; k++)
                {
                    int a = first + r * (n + 1) + k, b = a + n + 1;
                    s.Indices.AddRange(new[] { a, a + 1, b, a + 1, b + 1, b });
                }
            if (!ends) return;
            for (int e = 0; e < 2; e++)
            {
                int ring = first + (e == 0 ? 0 : rings.Length - 1) * (n + 1);
                Ring q = rings[e == 0 ? 0 : rings.Length - 1], o = rings[e == 0 ? 1 : rings.Length - 2];
                int middle = Vertex(s, q.X, q.Y, q.Z, 0f, q.Y - o.Y, q.Z - o.Z, patch, 0.5f, e);
                for (int k = 0; k < n; k++) s.Indices.AddRange(e == 0 ? new[] { middle, ring + k + 1, ring + k } : new[] { middle, ring + k, ring + k + 1 });
            }
        }

        // An upright piece of a leg.
        private static void Column(Shape s, int patch, int n, float x0, float z0, float y0, float r0, float x1, float z1, float y1, float r1)
        {
            int first = s.Points;
            for (int e = 0; e < 2; e++)
                for (int k = 0; k <= n; k++)
                {
                    double t = 2.0 * Math.PI * k / n;
                    float cx = (float)Math.Cos(t), cz = (float)Math.Sin(t), r = e == 0 ? r0 : r1;
                    Vertex(s, (e == 0 ? x0 : x1) + r * cx, e == 0 ? y0 : y1, (e == 0 ? z0 : z1) + r * cz, cx, 0f, cz, patch, k / (float)n, 0.5f * e);
                }
            for (int k = 0; k < n; k++)
            {
                int a = first + k, b = a + n + 1;
                s.Indices.AddRange(new[] { a, a + 1, b, a + 1, b + 1, b });
            }
        }

        private static void Box(Shape s, int patch, float x0, float y0, float z0, float x1, float y1, float z1)
        {
            for (int f = 0; f < 6; f++)
            {
                int axis = f / 2;
                float side = f % 2 == 0 ? -1f : 1f;
                int first = s.Points;
                for (int k = 0; k < 4; k++)
                {
                    float a = k == 1 || k == 2 ? 1f : 0f, b = k >= 2 ? 1f : 0f;
                    float px = axis == 0 ? (side > 0f ? 1f : 0f) : a, py = axis == 1 ? (side > 0f ? 1f : 0f) : axis == 0 ? a : b, pz = axis == 2 ? (side > 0f ? 1f : 0f) : b;
                    Vertex(s, x0 + (x1 - x0) * px, y0 + (y1 - y0) * py, z0 + (z1 - z0) * pz, axis == 0 ? side : 0f, axis == 1 ? side : 0f, axis == 2 ? side : 0f, patch, a, b);
                }
                bool flip = (axis == 1) == (side > 0f);
                s.Indices.AddRange(flip ? new[] { first, first + 2, first + 1, first, first + 3, first + 2 } : new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
            }
        }
    }
}
