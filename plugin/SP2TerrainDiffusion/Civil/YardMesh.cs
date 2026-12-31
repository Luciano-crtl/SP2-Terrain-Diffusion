using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What stands and lies between the houses, in our own shapes: paved lots, parks, pitches, playgrounds, graveyards, markets, piers, piles, water towers,
    // and the gardens of the houses. All of it follows the ground.
    internal sealed partial class HouseMesh
    {
        // Colours of the small things, one dot each in the picture of Part.Paint.
        public enum Tint { White, Red, Blue, Yellow, Green, Orange, Steel, Dark, Wood, Cream, Sand, Water, Coal, Terracotta, Pink, Leaf, Bark, Cut, Foam }

        public const int Tints = (int)Tint.Foam + 1, Dots = Parts + Tints;

        // sRGB, in the order of Tint.
        public static readonly float[] TintColours =
        {
            0.88f, 0.87f, 0.84f, 0.62f, 0.13f, 0.10f, 0.13f, 0.27f, 0.50f, 0.86f, 0.64f, 0.12f, 0.16f, 0.38f, 0.20f, 0.80f, 0.36f, 0.10f, 0.50f, 0.52f, 0.54f, 0.12f, 0.12f, 0.13f, 0.36f, 0.27f, 0.19f,
            0.80f, 0.74f, 0.60f, 0.76f, 0.67f, 0.48f, 0.16f, 0.30f, 0.34f, 0.10f, 0.10f, 0.11f, 0.60f, 0.32f, 0.22f, 0.78f, 0.45f, 0.50f, 0.20f, 0.30f, 0.12f, 0.30f, 0.23f, 0.17f, 0.72f, 0.56f, 0.36f, 0.72f, 0.80f, 0.84f,
        };

        // Where smoke comes out, from the square's middle: x, y, z, how much of it (a cottage's chimney 1).
        public readonly List<float> Vents = new List<float>();

        private float doorA, doorB;      // of the last home: its front door
        private bool hasDoor;
        private float dye;
        private int tint;                // the same as a number
        private bool damp;               // some of the cover lies under water
        private Func<double, double, float> water;

        private static float Fine(bool far) => far ? 0.25f : 0.06f;     // m of a cover over the ground, near enough to be walked on; Houses lifts them with the distance

        // m the ground may fall under them.
        private static float Fall(Villages.What k) => k == Villages.What.Heap ? 5f : k == Villages.What.Tower ? 4f : k == Villages.What.Market || k == Villages.What.Substation ? 4.5f : k == Villages.What.Solar ? 9f : k == Villages.What.Mast ? 6f : 3f;

        // Whatever is no building. Its floor is just over the highest ground under it.
        private void Other(Villages.Place p, float foot)
        {
            switch (house.Kind)
            {
                case Villages.What.Yard: Yard(p, Part.Earth, 5f); break;
                case Villages.What.Paved: Yard(p, Part.Slabs, 9f); break;
                case Villages.What.Park: Park(p); break;
                case Villages.What.Pitch: Pitch(p); break;
                case Villages.What.Play: Play(p); break;
                case Villages.What.Graves: Graves(p); break;
                case Villages.What.Logs: Logs(foot); break;
                case Villages.What.Heap: Heap(p, foot); break;
                case Villages.What.Market: Market(p, foot); break;
                case Villages.What.Tower: Tower(p, foot); break;
                case Villages.What.Bales: Bales(foot); break;
                case Villages.What.Crates: Crates(foot); break;
                case Villages.What.Solar: Solar(foot); break;
                case Villages.What.Slab: Floor(); break;
                case Villages.What.Substation: Substation(foot); break;
                case Villages.What.Mast: Mast(foot); break;
                case Villages.What.Stacks: Stacks(foot); break;
            }
        }

        private Box Whole => new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth);

        // ---- faces of any direction ------------------------------------------------------------------------------------------------------------------------

        private Tint Dye
        {
            set
            {
                tint = (int)value;
                dye = (tint + 0.5f) / Tints;
            }
        }

        private void Flat() => Face(Part.Paint, dye, 0.5f, dye, 0.5f, dye, 0.5f, dye, 0.5f);

        private readonly float[] q = new float[12];

        private void Corners(float a0, float y0, float b0, float a1, float y1, float b1, float a2, float y2, float b2, float a3, float y3, float b3)
        {
            q[0] = a0; q[1] = y0; q[2] = b0;
            q[3] = a1; q[4] = y1; q[5] = b1;
            q[6] = a2; q[7] = y2; q[8] = b2;
            q[9] = a3; q[10] = y3; q[11] = b3;
        }

        // The corners just given, in the order that makes the face look along n.
        private void Towards(float na, float ny, float nb)
        {
            float ea = q[3] - q[0], ey = q[4] - q[1], eb = q[5] - q[2], fa = q[9] - q[0], fy = q[10] - q[1], fb = q[11] - q[2];
            if (ea * ea + ey * ey + eb * eb < 1e-8f)
            {
                ea = q[6] - q[0];
                ey = q[7] - q[1];
                eb = q[8] - q[2];
            }
            bool turn = (fy * eb - fb * ey) * na + (fb * ea - fa * eb) * ny + (fa * ey - fy * ea) * nb < 0f;
            for (int k = 0; k < 4; k++)
            {
                int from = turn ? (4 - k) % 4 : k;
                P(q[3 * from], q[3 * from + 1], q[3 * from + 2], k);
            }
        }

        // A square beam between two places, painted; its ends are open.
        private void Bar(float a0, float y0, float b0, float a1, float y1, float b1, float thick, Tint tint)
        {
            float da = a1 - a0, dy = y1 - y0, db = b1 - b0, l = (float)Math.Sqrt(da * da + dy * dy + db * db);
            if (l < 1e-3f) return;
            Dye = tint;
            da /= l;
            dy /= l;
            db /= l;
            float ua = -db, ub = da, ul = (float)Math.Sqrt(ua * ua + ub * ub);       // level, across it
            if (ul < 0.05f)
            {
                ua = 1f;
                ub = 0f;
            }
            else
            {
                ua /= ul;
                ub /= ul;
            }
            float va = dy * ub, vy = db * ua - da * ub, vb = -dy * ua, h = 0.5f * thick;    // across both
            for (int k = 0; k < 4; k++)
            {
                float sign = k < 2 ? h : -h, na = k % 2 == 0 ? ua : va, ny = k % 2 == 0 ? 0f : vy, nb = k % 2 == 0 ? ub : vb, ta = k % 2 == 0 ? va : ua, ty = k % 2 == 0 ? vy : 0f, tb = k % 2 == 0 ? vb : ub;
                Corners(a0 + sign * na - h * ta, y0 + sign * ny - h * ty, b0 + sign * nb - h * tb, a1 + sign * na - h * ta, y1 + sign * ny - h * ty, b1 + sign * nb - h * tb,
                    a1 + sign * na + h * ta, y1 + sign * ny + h * ty, b1 + sign * nb + h * tb, a0 + sign * na + h * ta, y0 + sign * ny + h * ty, b0 + sign * nb + h * tb);
                Towards(sign * na, sign * ny, sign * nb);
                Flat();
            }
        }

        private void Post(float a, float b, float y0, float y1, float thick, Tint tint) => Bar(a, y0, b, a, y1, b, thick, tint);

        // A box painted in one colour, or in a part's picture (metres: how much of it one tile covers).
        private void Chest(Box box, float y0, float y1, Tint tint)
        {
            Dye = tint;
            for (int side = 0; side < 4; side++)
            {
                At(box, side, 0f, 0f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                float w = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                P(a, y0, b, 0);
                P(a + ta * w, y0, b + tb * w, 1);
                P(a + ta * w, y1, b + tb * w, 2);
                P(a, y1, b, 3);
                Flat();
            }
            Lid(box, y1);
        }

        private void Lid(Box box, float y)
        {
            P(box.A - box.HA, y, box.B - box.HB, 0);
            P(box.A + box.HA, y, box.B - box.HB, 1);
            P(box.A + box.HA, y, box.B + box.HB, 2);
            P(box.A - box.HA, y, box.B + box.HB, 3);
            Flat();
        }

        // A sheet seen from both sides.
        private void Sail(float a0, float y0, float b0, float a1, float y1, float b1, float a2, float y2, float b2, float a3, float y3, float b3, Tint tint)
        {
            Dye = tint;
            P(a0, y0, b0, 0);
            P(a1, y1, b1, 1);
            P(a2, y2, b2, 2);
            P(a3, y3, b3, 3);
            Flat();
            P(a3, y3, b3, 0);
            P(a2, y2, b2, 1);
            P(a1, y1, b1, 2);
            P(a0, y0, b0, 3);
            Flat();
        }

        // ---- on the ground -----------------------------------------------------------------------------------------------------------------------------------

        // The ground there over the floor; where none is known, the floor.
        private float On(float a, float b)
        {
            float h = Local(a, b);
            return Math.Max(float.IsNaN(h) ? -Over : h, flat);
        }

        // A sheet over the ground, `up` m above it everywhere it was looked at: it lies on the vertices of a grid and rises where the ground does between them.
        // `light`: not a sheet of anything, but a lamp's light on what lies there. `culvert`: over water too, else it is left open there.
        private void Sheet(Box box, float cell, float up, Part part, float metres, bool light = false, bool culvert = false)
        {
            if (far) cell = Math.Max(cell * 3f, 10f);
            int na = Math.Max(1, (int)Math.Ceiling(2f * box.HA / cell)), nb = Math.Max(1, (int)Math.Ceiling(2f * box.HB / cell));
            float ca = 2f * box.HA / na, cb = 2f * box.HB / nb, a0 = box.A - box.HA, b0 = box.B - box.HB;
            float[] y = new float[(na + 1) * (nb + 1)], rise = new float[y.Length];
            float Lies(float a, float b) => culvert && damp ? Math.Max(On(a, b), water(house.X + a * cos + b * sin, house.Z - a * sin + b * cos) - floorAt + 0.12f) : On(a, b);
            for (int i = 0; i <= na; i++)
            for (int j = 0; j <= nb; j++) y[i * (nb + 1) + j] = Lies(a0 + i * ca, b0 + j * cb);
            for (int i = 0; i < na; i++)
            for (int j = 0; j < nb; j++)
            {
                int k = i * (nb + 1) + j, r = k + nb + 1;
                float over = Math.Max(Lies(a0 + (i + 0.5f) * ca, b0 + (j + 0.5f) * cb) - Math.Min(0.5f * (y[k] + y[r + 1]), 0.5f * (y[r] + y[k + 1])),
                    Math.Max(Lies(a0 + (i + 0.5f) * ca, b0 + j * cb) - 0.5f * (y[k] + y[r]), Lies(a0 + i * ca, b0 + (j + 0.5f) * cb) - 0.5f * (y[k] + y[k + 1])));
                if (over <= 0f) continue;
                foreach (int at in new[] { k, k + 1, r, r + 1 }) rise[at] = Math.Max(rise[at], over);
            }
            for (int i = 0; i < na; i++)
            for (int j = 0; j < nb; j++)
            {
                float ma = a0 + (i + 0.5f) * ca, mb = b0 + (j + 0.5f) * cb;
                if (damp && !culvert && water(house.X + ma * cos + mb * sin, house.Z - ma * sin + mb * cos) > floorAt + On(ma, mb)) continue;
                int k = i * (nb + 1) + j, r = k + nb + 1;
                float l = a0 + i * ca, m = b0 + j * cb;
                P(l, y[k] + rise[k] + up, m, 0);
                P(l + ca, y[r] + rise[r] + up, m, 1);
                P(l + ca, y[r + 1] + rise[r + 1] + up, m + cb, 2);
                P(l, y[k + 1] + rise[k + 1] + up, m + cb, 3);
                if (light)
                {
                    Quad(AtNight.Ground, 0f, 0f, 1f, 1f, 0f, 0.005f + 0.49f * i / na, (float)j / nb, 0.005f + 0.49f * (i + 1f) / na, (j + 1f) / nb);
                    continue;
                }
                lying = true;
                Face(part, l / metres, m / metres, (l + ca) / metres, (m + cb) / metres);
                lying = false;
            }
        }

        // A strip along the ground from one place to another.
        private void Path(float a0, float b0, float a1, float b1, float width, float up, Part part, float metres, Tint tint = Tint.White)
        {
            float da = a1 - a0, db = b1 - b0, l = (float)Math.Sqrt(da * da + db * db);
            if (l < 0.05f) return;
            int n = Math.Max(1, (int)Math.Ceiling(l / (far ? 12f : 2.5f)));
            float oa = -db / l * 0.5f * width, ob = da / l * 0.5f * width, last = 0f;
            if (part == Part.Paint) Dye = tint;
            for (int k = 0; k <= n; k++)
            {
                float t = (float)k / n, a = a0 + da * t, b = b0 + db * t;
                float y = Math.Max(On(a, b), Math.Max(On(a + oa, b + ob), On(a - oa, b - ob))) + up;
                if (k < n) y = Math.Max(y, On(a + 0.5f * da / n, b + 0.5f * db / n) + up - 0.05f);
                if (k > 0)
                {
                    float s = (float)(k - 1) / n, pa = a0 + da * s, pb = b0 + db * s;
                    Corners(pa - oa, last, pb - ob, a - oa, y, b - ob, a + oa, y, b + ob, pa + oa, last, pb + ob);
                    Towards(0f, 1f, 0f);
                    lying = true;
                    if (part == Part.Paint) Flat();
                    else Face(part, s * l / metres, 0f, t * l / metres, 0f, t * l / metres, width / metres, s * l / metres, width / metres);
                    lying = false;
                }
                last = y;
            }
        }

        private void Ring(float a, float b, float radius, float width, float up, Part part, float metres, Tint tint = Tint.White, float from = 0f, float to = 1f)
        {
            int n = Math.Max(4, (int)((far ? 10 : 24) * (to - from)));
            for (int k = 0; k < n; k++)
            {
                double t0 = 2.0 * Math.PI * (from + (to - from) * k / n), t1 = 2.0 * Math.PI * (from + (to - from) * (k + 1) / n);
                Path(a + radius * (float)Math.Cos(t0), b + radius * (float)Math.Sin(t0), a + radius * (float)Math.Cos(t1), b + radius * (float)Math.Sin(t1), width, up, part, metres, tint);
            }
        }

        private void Disc(float a, float b, float radius, float up, Part part, float metres, Tint tint = Tint.White)
        {
            int n = far ? 10 : 20;
            float y = On(a, b);
            for (int k = 0; k < n; k++) y = Math.Max(y, On(a + radius * (float)Math.Cos(2.0 * Math.PI * k / n), b + radius * (float)Math.Sin(2.0 * Math.PI * k / n)));
            lying = true;
            Round(a, b, radius, y + up, n, part, metres, tint);
            lying = false;
        }

        private void Round(float a, float b, float radius, float y, int n, Part part, float metres, Tint tint)
        {
            if (part == Part.Paint) Dye = tint;
            for (int k = 0; k < n; k += 2)
            {
                float a0 = a + radius * (float)Math.Cos(2.0 * Math.PI * k / n), b0 = b + radius * (float)Math.Sin(2.0 * Math.PI * k / n), a1 = a + radius * (float)Math.Cos(2.0 * Math.PI * (k + 1) / n), b1 = b + radius * (float)Math.Sin(2.0 * Math.PI * (k + 1) / n);
                float a2 = a + radius * (float)Math.Cos(2.0 * Math.PI * (k + 2) / n), b2 = b + radius * (float)Math.Sin(2.0 * Math.PI * (k + 2) / n);
                Corners(a, y, b, a0, y, b0, a1, y, b1, a2, y, b2);
                Towards(0f, 1f, 0f);
                if (part == Part.Paint) Flat();
                else Face(part, 0f, 0f, radius / metres, 0f, 0.7f * radius / metres, 0.7f * radius / metres, 0f, radius / metres);
            }
        }

        // An upright round wall, seen from outside (or from inside).
        private void Tub(float a, float b, float radius, float y0, float y1, int n, Tint tint, bool inside = false, float top = -1f)
        {
            Dye = tint;
            if (top < 0f) top = radius;
            for (int k = 0; k < n; k++)
            {
                float c0 = (float)Math.Cos(2.0 * Math.PI * k / n), s0 = (float)Math.Sin(2.0 * Math.PI * k / n), c1 = (float)Math.Cos(2.0 * Math.PI * (k + 1) / n), s1 = (float)Math.Sin(2.0 * Math.PI * (k + 1) / n), sign = inside ? -1f : 1f;
                Corners(a + radius * c0, y0, b + radius * s0, a + radius * c1, y0, b + radius * s1, a + top * c1, y1, b + top * s1, a + top * c0, y1, b + top * s0);
                Towards(sign * (c0 + c1), 0f, sign * (s0 + s1));
                Flat();
            }
        }

        private void Bench(float a, float b, float da, float db)     // looks along (da, db)
        {
            float y = On(a, b), l = (float)Math.Sqrt(da * da + db * db), ta, tb;
            da /= l;
            db /= l;
            ta = -db;
            tb = da;
            Sail(a - 0.8f * ta - 0.2f * da, y + 0.45f, b - 0.8f * tb - 0.2f * db, a + 0.8f * ta - 0.2f * da, y + 0.45f, b + 0.8f * tb - 0.2f * db,
                a + 0.8f * ta + 0.25f * da, y + 0.45f, b + 0.8f * tb + 0.25f * db, a - 0.8f * ta + 0.25f * da, y + 0.45f, b - 0.8f * tb + 0.25f * db, Tint.Wood);
            Sail(a - 0.8f * ta - 0.22f * da, y + 0.55f, b - 0.8f * tb - 0.22f * db, a + 0.8f * ta - 0.22f * da, y + 0.55f, b + 0.8f * tb - 0.22f * db,
                a + 0.8f * ta - 0.32f * da, y + 0.92f, b + 0.8f * tb - 0.32f * db, a - 0.8f * ta - 0.32f * da, y + 0.92f, b - 0.8f * tb - 0.32f * db, Tint.Wood);
            foreach (float s in new[] { -0.65f, 0.65f })
            {
                Bar(a + s * ta + 0.15f * da, y - 0.1f, b + s * tb + 0.15f * db, a + s * ta + 0.15f * da, y + 0.45f, b + s * tb + 0.15f * db, 0.06f, Tint.Dark);
                Bar(a + s * ta - 0.2f * da, y - 0.1f, b + s * tb - 0.2f * db, a + s * ta - 0.32f * da, y + 0.92f, b + s * tb - 0.32f * db, 0.06f, Tint.Dark);
            }
        }

        // ---- fences ------------------------------------------------------------------------------------------------------------------------------------------

        private enum Kinds { None, Picket, Rails, Boards, Wall, Hedge, Wire }

        // From one place to another over the ground; gap: m along it left open, from..to.
        private void Fence(Kinds kind, float a0, float b0, float a1, float b1, float gapFrom = 1f, float gapTo = 0f, Tint tint = Tint.White)
        {
            float da = a1 - a0, db = b1 - b0, l = (float)Math.Sqrt(da * da + db * db);
            if (kind == Kinds.None || l < 0.6f || far && kind != Kinds.Hedge && kind != Kinds.Wall) return;
            if (gapTo > gapFrom)
            {
                gapFrom = Math.Max(0f, Math.Min(l, gapFrom));
                gapTo = Math.Max(0f, Math.Min(l, gapTo));
                Fence(kind, a0, b0, a0 + da * gapFrom / l, b0 + db * gapFrom / l, 1f, 0f, tint);
                Fence(kind, a0 + da * gapTo / l, b0 + db * gapTo / l, a1, b1, 1f, 0f, tint);
                return;
            }
            da /= l;
            db /= l;
            float pitch = kind == Kinds.Wire ? 3f : kind == Kinds.Rails ? 2.4f : kind == Kinds.Picket || kind == Kinds.Boards ? 2f : 3f;
            int n = Math.Max(1, (int)Math.Round(l / pitch));
            float step = l / n, before = On(a0, b0), oa = -db, ob = da;
            for (int k = 0; k <= n; k++)
            {
                float a = a0 + da * k * step, b = b0 + db * k * step, y = k == 0 ? before : On(a, b), pa = a - da * step, pb = b - db * step;
                if (kind == Kinds.Wire) Post(a, b, y - 0.3f, y + 2f, 0.07f, Tint.Steel);
                else if (kind == Kinds.Rails) Post(a, b, y - 0.3f, y + 1.15f, 0.12f, tint);
                else if (kind == Kinds.Picket) Post(a, b, y - 0.3f, y + 1f, 0.09f, tint);
                else if (kind == Kinds.Boards) Post(a, b, y - 0.3f, y + 1.7f, 0.1f, Tint.Wood);
                if (k > 0)
                {
                    float w = step / 2f;
                    switch (kind)
                    {
                        case Kinds.Wire:
                            foreach (float h in new[] { 0.15f, 0.75f, 1.35f, 1.95f }) Sail(pa, before + h, pb, a, y + h, b, a, y + h + 0.03f, b, pa, before + h + 0.03f, pb, Tint.Steel);
                            break;
                        case Kinds.Rails:
                            foreach (float h in new[] { 0.45f, 0.95f }) Sail(pa, before + h - 0.06f, pb, a, y + h - 0.06f, b, a, y + h + 0.06f, b, pa, before + h + 0.06f, pb, tint);
                            break;
                        case Kinds.Picket:
                            foreach (float h in new[] { 0.3f, 0.72f }) Sail(pa, before + h - 0.04f, pb, a, y + h - 0.04f, b, a, y + h + 0.04f, b, pa, before + h + 0.04f, pb, tint);
                            int pickets = Math.Max(1, (int)(step / 0.22f));
                            for (int e = 0; e < pickets; e++)
                            {
                                float t0 = (e + 0.25f) / pickets, t1 = (e + 0.75f) / pickets, y0 = before + (y - before) * t0;
                                Sail(pa + da * step * t0 + 0.03f * oa, y0 + 0.08f, pb + db * step * t0 + 0.03f * ob, pa + da * step * t1 + 0.03f * oa, y0 + 0.08f, pb + db * step * t1 + 0.03f * ob,
                                    pa + da * step * t1 + 0.03f * oa, y0 + 0.92f, pb + db * step * t1 + 0.03f * ob, pa + da * step * t0 + 0.03f * oa, y0 + 0.92f, pb + db * step * t0 + 0.03f * ob, tint);
                            }
                            break;
                        case Kinds.Boards:
                            for (int s = -1; s <= 1; s += 2)
                            {
                                Corners(pa + 0.03f * s * oa, before + 0.05f, pb + 0.03f * s * ob, a + 0.03f * s * oa, y + 0.05f, b + 0.03f * s * ob, a + 0.03f * s * oa, y + 1.65f, b + 0.03f * s * ob, pa + 0.03f * s * oa, before + 1.65f, pb + 0.03f * s * ob);
                                Towards(s * oa, 0f, s * ob);
                                Face(Part.Planks, 0f, k * w, 0.8f, k * w, 0.8f, (k + 1) * w, 0f, (k + 1) * w);
                            }
                            break;
                        default:
                            bool hedge = kind == Kinds.Hedge;
                            float half = hedge ? 0.4f : 0.17f, high = hedge ? 1.25f : 0.95f, u0 = (k - 1) * step / 2.5f, u1 = k * step / 2.5f;
                            Part p = hedge ? Part.Leaves : tint == Tint.Cream ? Part.Ochre : Part.Base;
                            float[,] c = { { half, -0.4f, half * 0.9f, high }, { -half, -0.4f, -half * 0.9f, high }, { half * 0.9f, high, -half * 0.9f, high } };
                            for (int f = 0; f < 3; f++)
                            {
                                Corners(pa + c[f, 0] * oa, before + c[f, 1], pb + c[f, 0] * ob, a + c[f, 0] * oa, y + c[f, 1], b + c[f, 0] * ob, a + c[f, 2] * oa, y + c[f, 3], b + c[f, 2] * ob, pa + c[f, 2] * oa, before + c[f, 3], pb + c[f, 2] * ob);
                                Towards(f == 0 ? oa : f == 1 ? -oa : 0f, f == 2 ? 1f : 0f, f == 0 ? ob : f == 1 ? -ob : 0f);
                                if (p == Part.Ochre) Face(p, 0.2f, 0.4f, 0.3f, 0.4f, 0.3f, 0.7f, 0.2f, 0.7f);
                                else Face(p, u0, 0f, u1, 0f, u1, f == 2 ? 0.2f : 0.55f, u0, f == 2 ? 0.2f : 0.55f);
                            }
                            if (k == 1) Stop(a0, b0, -da, -db, before, half, high, p);
                            if (k == n) Stop(a, b, da, db, y, half, high, p);
                            break;
                    }
                }
                before = y;
            }
        }

        private void Stop(float a, float b, float da, float db, float y, float half, float high, Part p)
        {
            Corners(a - db * half, y - 0.4f, b + da * half, a + db * half, y - 0.4f, b - da * half, a + db * half * 0.9f, y + high, b - da * half * 0.9f, a - db * half * 0.9f, y + high, b + da * half * 0.9f);
            Towards(da, 0f, db);
            if (p == Part.Ochre) Face(p, 0.2f, 0.4f, 0.3f, 0.4f, 0.3f, 0.7f, 0.2f, 0.7f);
            else Face(p, 0f, 0f, half * 0.8f, 0.55f);
        }

        private void Around(Kinds kind, Box box, float gate, Tint tint = Tint.White)
        {
            for (int side = 0; side < 4; side++)
            {
                At(box, side, 0f, 0f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                float l = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Fence(kind, a, b, a + ta * l, b + tb * l, side == 0 ? 0.5f * (l - gate) : 1f, side == 0 ? 0.5f * (l + gate) : 0f, tint);
            }
        }

        // ---- ground covers -------------------------------------------------------------------------------------------------------------------------------------

        private void Yard(Villages.Place p, Part part, float metres)
        {
            Box box = Whole;
            Sheet(box, 4f, Fine(far), part, metres, culvert: true);        // a brook runs under it in a culvert
            if (far) return;
            bool square = false, works = false;
            foreach (Villages.House h in around)
            {
                float dx = h.X - house.X, dz = h.Z - house.Z, a = dx * cos - dz * sin, b = dx * sin + dz * cos;
                if (Math.Abs(a) > box.HA || Math.Abs(b) > box.HB) continue;
                square |= h.Kind == Villages.What.Market || Things.Named(h.Kind) == "Statue";
                works |= h.Kind == Villages.What.Depot || Things.Named(h.Kind).StartsWith("Works", StringComparison.Ordinal) || Things.Named(h.Kind).StartsWith("Tank", StringComparison.Ordinal) || Things.Named(h.Kind).StartsWith("Building site", StringComparison.Ordinal);
            }
            if (works) Around(Kinds.Wire, new Box(0f, 0f, box.HA - 0.1f, box.HB - 0.1f), 14f);
            if (!square) return;
            // A square of the city: benches and tubs with flowers around it.
            for (int side = 0; side < 4; side++)
            {
                float l = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                int n = (int)(l / 11f);
                for (int k = 0; k < n; k++)
                {
                    At(box, side, (k + 0.5f) * l / n, -2.5f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                    if (Blocked(a, b, 2.2f)) continue;
                    if (k % 2 == 0) Bench(a, b, -na, -nb);
                    else Flowers(a, b, 1.1f);
                }
                foreach (float off in new[] { 1.1f, 17f })
                {
                    float free = l - 2f * off;
                    int m = off < 2f || Math.Min(box.HA, box.HB) > 24f ? (int)(free / 19f) : 0;
                    for (int k = 0; k < m; k++)
                    {
                        At(box, side, off + (k + 0.5f) * free / m, -off, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                        if (!Blocked(a, b, 0.8f)) Lantern(a, b, 4.2f, 9f);
                    }
                }
            }
        }

        // Another building or thing (not a cover) less than `room` m away.
        private bool Blocked(float a, float b, float room)
        {
            float x = house.X + a * cos + b * sin, z = house.Z - a * sin + b * cos;
            foreach (Villages.House h in around)
                if ((h.X != house.X || h.Z != house.Z) && Math.Abs(h.X - x) < 190f && Math.Abs(h.Z - z) < 190f && h.Distance(x, z) < room) return true;
            return false;
        }

        private void Flowers(float a, float b, float radius)
        {
            float y = On(a, b);
            Tub(a, b, radius, y - 0.3f, y + 0.5f, 10, Tint.Cream);
            Round(a, b, radius, y + 0.5f, 10, Part.Leaves, 1.5f, Tint.Leaf);
            for (int k = 0; k < 7; k++)
            {
                double t = k * 2.4;
                float r = radius * (0.25f + 0.09f * k), fa = a + r * (float)Math.Cos(t), fb = b + r * (float)Math.Sin(t), h = y + 0.62f + 0.05f * (k % 3);
                Chest(new Box(fa, fb, 0.12f, 0.12f), y + 0.45f, h, k % 3 == 0 ? Tint.Red : k % 3 == 1 ? Tint.Yellow : Tint.Pink);
            }
        }

        // Lawns between two crossing paths; in the middle a fountain or flowers; the trees are planted by Streets.
        private void Park(Villages.Place p)
        {
            Box box = Whole;
            float up = Fine(far), form = Roll(), edge = Roll(), centre = Roll(), r = Math.Min(box.HA, box.HB) * 0.24f;
            Sheet(box, 4f, up, Part.Lawn, 9f);
            up += far ? 0.15f : 0.035f;
            float w = far ? 3f : 2.4f;
            Part path = p.City ? Part.Slabs : Part.Earth;
            Ring(0f, 0f, r, w, up, path, 5f);
            foreach (float a in new[] { -1f, 1f })
            {
                if (form < 0.6f)
                    foreach (float b in new[] { -1f, 1f })
                    {
                        float la = box.HA - 1f, lb = box.HB - 1f, l = (float)Math.Sqrt(la * la + lb * lb);
                        Path(a * r * la / l, b * r * lb / l, a * la, b * lb, w, up, path, 5f);
                    }
                else
                {
                    Path(a * r, 0f, a * box.HA, 0f, w, up, path, 5f);
                    Path(0f, a * r, 0f, a * box.HB, w, up, path, 5f);
                }
            }
            float y = On(0f, 0f);
            if (centre < 0.55f && (p.City || p.Town))
            {
                float rim = 0.55f * r;
                Tub(0f, 0f, rim, y - 0.4f, y + 0.55f, far ? 8 : 18, Tint.Cream);
                if (far) Round(0f, 0f, rim, y + 0.6f, 8, Part.Paint, 1f, Tint.Water);
                else
                {
                    Tub(0f, 0f, rim - 0.3f, y - 0.1f, y + 0.55f, 18, Tint.Cream, true);
                    Dye = Tint.Cream;
                    for (int k = 0; k < 18; k++)
                    {
                        double t0 = 2.0 * Math.PI * k / 18, t1 = 2.0 * Math.PI * (k + 1) / 18;
                        float c0 = (float)Math.Cos(t0), s0 = (float)Math.Sin(t0), c1 = (float)Math.Cos(t1), s1 = (float)Math.Sin(t1), i = rim - 0.3f;
                        Corners(rim * c0, y + 0.55f, rim * s0, rim * c1, y + 0.55f, rim * s1, i * c1, y + 0.55f, i * s1, i * c0, y + 0.55f, i * s0);
                        Towards(0f, 1f, 0f);
                        Flat();
                    }
                    Round(0f, 0f, rim - 0.3f, y + 0.38f, 18, Part.Paint, 1f, Tint.Water);
                    Tub(0f, 0f, 0.35f, y, y + 1.5f, 8, Tint.Cream);
                    Tub(0f, 0f, 0.4f, y + 1.3f, y + 1.65f, 12, Tint.Cream, false, 1.2f);
                    Round(0f, 0f, 1.2f, y + 1.62f, 12, Part.Paint, 1f, Tint.Water);
                }
            }
            else if (!far)
            {
                Flowers(0f, 0f, 0.4f * r);
                for (int k = 0; k < 4; k++) Flowers(0.62f * r * (float)Math.Cos(k * 1.5708), 0.62f * r * (float)Math.Sin(k * 1.5708), 0.9f);
            }
            if (edge < 0.5f) Around(Kinds.Hedge, new Box(0f, 0f, box.HA - 0.6f, box.HB - 0.6f), 0.4f * box.HA);
            else Around(Kinds.Picket, new Box(0f, 0f, box.HA - 0.3f, box.HB - 0.3f), 0.4f * box.HA, Tint.Green);
            if (far) return;
            for (int k = 0; k < 6; k++)
            {
                double t = 2.0 * Math.PI * (k + 0.5) / 6;
                float ca = (float)Math.Cos(t), cb = (float)Math.Sin(t);
                Bench((r + 2.1f) * ca, (r + 2.1f) * cb, -ca, -cb);
            }
            for (int k = 0; k < 3; k++) Lantern((r + 1.9f) * (float)Math.Cos(k * 2.0944), (r + 1.9f) * (float)Math.Sin(k * 2.0944), 4f, 9f);
            foreach (float a in new[] { -1f, 1f })
                foreach (float b in new[] { -1f, 1f })
                {
                    // Beside the four paths, one every 22 m.
                    float ea = form < 0.6f ? a * (box.HA - 1f) : a == b ? a * box.HA : 0f, eb = form < 0.6f ? b * (box.HB - 1f) : a == b ? 0f : b * box.HB, l = (float)Math.Sqrt(ea * ea + eb * eb), free = l - r - 6f;
                    int n = (int)(free / 22f + 0.5f);
                    for (int k = 0; k < n; k++)
                    {
                        float s = r + 6f + (k + 0.5f) * free / n;
                        Lantern((ea * s - eb * 1.9f) / l, (eb * s + ea * 1.9f) / l, 4f, 9f);
                    }
                }
            if (p.City && centre > 0.7f) Bandstand(-0.55f * box.HA, 0f);
        }

        // Eight posts under a pointed roof.
        private void Bandstand(float a, float b)
        {
            float y = On(a, b) + 0.5f;
            Tub(a, b, 3.2f, y - 1.2f, y, 8, Tint.Cream);
            Round(a, b, 3.2f, y, 8, Part.Planks, 2f, Tint.Wood);
            Dye = Tint.Red;
            for (int k = 0; k < 8; k++)
            {
                float c0 = (float)Math.Cos(Math.PI * k / 4), s0 = (float)Math.Sin(Math.PI * k / 4), c1 = (float)Math.Cos(Math.PI * (k + 1) / 4), s1 = (float)Math.Sin(Math.PI * (k + 1) / 4);
                Post(a + 2.9f * c0, b + 2.9f * s0, y, y + 2.9f, 0.14f, Tint.White);
                Sail(a + 3.5f * c0, y + 2.8f, b + 3.5f * s0, a + 3.5f * c1, y + 2.8f, b + 3.5f * s1, a, y + 4.4f, b, a, y + 4.4f, b, Tint.Red);
                Bar(a + 2.9f * c0, y + 0.9f, b + 2.9f * s0, a + 2.9f * c1, y + 0.9f, b + 2.9f * s1, 0.07f, Tint.White);
            }
        }

        // A football pitch along the lot's longer side.
        private void Pitch(Villages.Place p)
        {
            Box box = Whole;
            float up = Fine(far), look = Roll(), seats = Roll();
            bool turned = box.HB > box.HA;
            float ha = (turned ? box.HB : box.HA) - 4f, hb = (turned ? box.HA : box.HB) - 3.5f;       // half the length and the width between the lines
            void L(float a0, float b0, float a1, float b1, float w)
            {
                if (turned) Path(b0, a0, b1, a1, w, up + (far ? 0.12f : 0.03f), Part.Paint, 1f, Tint.White);
                else Path(a0, b0, a1, b1, w, up + (far ? 0.12f : 0.03f), Part.Paint, 1f, Tint.White);
            }
            bool poor = p.Dry > 1.6f || !p.City && look < 0.3f;        // bare earth
            if (poor) Sheet(box, 4f, up, Part.Earth, 6f);
            else
            {
                int bands = 10;
                for (int k = 0; k < bands; k++)
                {
                    float at = (k + 0.5f) / bands * 2f - 1f;
                    Box band = turned ? new Box(0f, at * box.HB, box.HA, box.HB / bands) : new Box(at * box.HA, 0f, box.HA / bands, box.HB);
                    Sheet(band, 4f, up, k % 2 == 0 ? Part.Lawn : Part.LawnDark, 9f);
                }
            }
            float line = far ? 0.35f : 0.14f;
            L(-ha, -hb, ha, -hb, line);
            L(-ha, hb, ha, hb, line);
            L(-ha, -hb, -ha, hb, line);
            L(ha, -hb, ha, hb, line);
            L(0f, -hb, 0f, hb, line);
            float box1 = Math.Min(0.29f * ha, 16.5f), wide = Math.Min(0.55f * hb, 20f), small = 0.35f * box1, narrow = 0.5f * wide;
            foreach (float e in new[] { -1f, 1f })
            {
                L(e * ha, -wide, e * (ha - box1), -wide, line);
                L(e * ha, wide, e * (ha - box1), wide, line);
                L(e * (ha - box1), -wide, e * (ha - box1), wide, line);
                if (far) continue;
                L(e * ha, -narrow, e * (ha - small), -narrow, line);
                L(e * ha, narrow, e * (ha - small), narrow, line);
                L(e * (ha - small), -narrow, e * (ha - small), narrow, line);
            }
            Ring(0f, 0f, Math.Min(9.15f, 0.36f * hb), line, up + (far ? 0.12f : 0.03f), Part.Paint, 1f);
            if (far) return;
            foreach (float e in new[] { -1f, 1f })
            {
                const float g = 3.66f, h = 2.44f, back = 1.8f;
                float y = Y(e * ha, 0f);
                foreach (float s in new[] { -1f, 1f })
                {
                    B(e * ha, y - 0.2f, s * g, e * ha, y + h, s * g, 0.12f);
                    B(e * ha, y + h, s * g, e * (ha + back), y + 0.02f, s * g, 0.05f);
                    B(e * (ha + back), y + 0.02f, s * g, e * ha, y + 0.02f, s * g, 0.05f);
                }
                B(e * ha, y + h, -g, e * ha, y + h, g, 0.12f);
                B(e * (ha + back), y + 0.02f, -g, e * (ha + back), y + 0.02f, g, 0.05f);
                for (int k = 1; k < 9; k++) B(e * ha, y + h, g * (k / 4.5f - 1f), e * (ha + back), y + 0.02f, g * (k / 4.5f - 1f), 0.02f);       // the net
                for (int k = 1; k < 4; k++) B(e * (ha + back * k / 4f), y + h * (1f - k / 4f), -g, e * (ha + back * k / 4f), y + h * (1f - k / 4f), g, 0.02f);
                foreach (float s in new[] { -1f, 1f }) B(e * ha, Y(e * ha, s * hb), s * hb, e * ha, Y(e * ha, s * hb) + 1.4f, s * hb, 0.04f);
            }
            void B(float a0, float y0, float b0, float a1, float y1, float b1, float t)
            {
                if (turned) Bar(b0, y0, a0, b1, y1, a1, t, Tint.White);
                else Bar(a0, y0, b0, a1, y1, b1, t, Tint.White);
            }
            float Y(float a, float b) => turned ? On(b, a) : On(a, b);
            // Seats along one side, a fence elsewhere.
            if (p.City || seats < 0.45f)
            {
                int rows = p.City ? 5 : 3;
                float half = Math.Min(0.4f * ha, 16f), back = hb + 1.6f;
                float low = Math.Min(Y(-half, back), Y(half, back)) - 0.4f, floor = Math.Max(Y(-half, back), Math.Max(Y(half, back), Y(0f, back)));
                for (int k = 0; k < rows && back + 0.45f * (k + 1) < hb + 3.4f; k++)
                {
                    Box step = turned ? new Box(back + 0.45f * (k + 0.5f), 0f, 0.225f, half) : new Box(0f, back + 0.45f * (k + 0.5f), half, 0.225f);
                    Chest(step, low, floor + 0.4f * (k + 1), k % 2 == 0 ? Tint.Cream : Tint.Steel);
                }
            }
            if (!far && (p.City || p.Town && seats < 0.45f))
            {
                // Four masts, one light: that of several would multiply where they meet.
                foreach (float a in new[] { -1f, 1f })
                    foreach (float b in new[] { -1f, 1f }) Lantern(a * (box.HA - 1f), b * (box.HB - 1f), 13f, 0f);
                Sheet(new Box(0f, 0f, 1.35f * box.HA, 1.35f * box.HB), 5f, up + 0.08f, part: Part.Slabs, metres: 1f, light: true);
            }
            if (p.City) Around(Kinds.Wire, new Box(0f, 0f, box.HA - 0.1f, box.HB - 0.1f), 6f);
            else if (look > 0.6f) Around(Kinds.Rails, new Box(0f, 0f, box.HA - 0.1f, box.HB - 0.1f), 6f);
        }

        private void Play(Villages.Place p)
        {
            Box box = Whole;
            float up = Fine(far), look = Roll();
            Sheet(box, 4f, up, Part.Lawn, 9f);
            Disc(0f, 0f, 0.42f * Math.Min(box.HA, box.HB) * 1.5f, up + (far ? 0.12f : 0.04f), Part.Paint, 1f, Tint.Sand);
            if (far) return;
            Around(Kinds.Picket, new Box(0f, 0f, box.HA - 0.2f, box.HB - 0.2f), 3f, look < 0.5f ? Tint.Yellow : Tint.Blue);
            float y = On(-3f, -2.5f);          // swings
            foreach (float a in new[] { -5f, -1.4f })
                foreach (float b in new[] { -1.1f, 1.1f }) Bar(a, y - 0.2f, -3f + b, a, y + 2.4f, -3f, 0.09f, Tint.Red);
            Bar(-5f, y + 2.4f, -3f, -1.4f, y + 2.4f, -3f, 0.09f, Tint.Red);
            foreach (float a in new[] { -4.1f, -2.3f })
            {
                Bar(a - 0.22f, y + 2.4f, -3f, a - 0.22f, y + 0.5f, -3f, 0.02f, Tint.Steel);
                Bar(a + 0.22f, y + 2.4f, -3f, a + 0.22f, y + 0.5f, -3f, 0.02f, Tint.Steel);
                Sail(a - 0.25f, y + 0.5f, -3.15f, a + 0.25f, y + 0.5f, -3.15f, a + 0.25f, y + 0.5f, -2.85f, a - 0.25f, y + 0.5f, -2.85f, Tint.Dark);
            }
            y = On(3f, -2f);                   // a tower with a roof and a slide
            foreach (float a in new[] { 2.2f, 3.8f })
                foreach (float b in new[] { -3.8f, -2.2f }) Post(a, b, y - 0.2f, y + 2.9f, 0.12f, Tint.Wood);
            Chest(new Box(3f, -3f, 0.85f, 0.85f), y + 1.3f, y + 1.42f, Tint.Yellow);
            Sail(1.9f, y + 2.8f, -4.1f, 4.1f, y + 2.8f, -4.1f, 3f, y + 3.7f, -3f, 3f, y + 3.7f, -3f, Tint.Blue);
            Sail(4.1f, y + 2.8f, -4.1f, 4.1f, y + 2.8f, -1.9f, 3f, y + 3.7f, -3f, 3f, y + 3.7f, -3f, Tint.Blue);
            Sail(4.1f, y + 2.8f, -1.9f, 1.9f, y + 2.8f, -1.9f, 3f, y + 3.7f, -3f, 3f, y + 3.7f, -3f, Tint.Blue);
            Sail(1.9f, y + 2.8f, -1.9f, 1.9f, y + 2.8f, -4.1f, 3f, y + 3.7f, -3f, 3f, y + 3.7f, -3f, Tint.Blue);
            Sail(2.7f, y + 1.4f, -2.2f, 3.3f, y + 1.4f, -2.2f, 3.3f, y + 0.25f, 0.6f, 2.7f, y + 0.25f, 0.6f, Tint.Orange);
            foreach (float a in new[] { 2.7f, 3.3f }) Sail(a, y + 1.4f, -2.2f, a, y + 0.25f, 0.6f, a, y + 0.5f, 0.6f, a, y + 1.65f, -2.2f, Tint.Orange);
            for (int k = 0; k < 5; k++) Bar(2.5f, y + 0.25f * (k + 1), -4f - 0.1f * (5 - k), 3.5f, y + 0.25f * (k + 1), -4f - 0.1f * (5 - k), 0.05f, Tint.Wood);
            y = On(-3f, 3f);                   // a seesaw
            Tub(-3f, 3f, 0.25f, y - 0.1f, y + 0.5f, 6, Tint.Green);
            Bar(-4.6f, y + 0.25f, 3f, -1.4f, y + 0.85f, 3f, 0.14f, Tint.Green);
            y = On(3f, 3.5f);                  // a cube to climb
            for (int i = 0; i <= 2; i++)
            for (int j = 0; j <= 2; j++)
            {
                Post(2f + i, 2.5f + j, y - 0.1f, y + 2f, 0.05f, Tint.Red);
                Bar(2f + i, y + 1f + j * 0.5f, 2.5f, 2f + i, y + 1f + j * 0.5f, 4.5f, 0.05f, Tint.Blue);
                Bar(2f, y + 1f + j * 0.5f, 2.5f + i, 4f, y + 1f + j * 0.5f, 2.5f + i, 0.05f, Tint.Yellow);
            }
            Lantern(0f, 0.9f - box.HB, 4.5f, 11f);
            Bench(-6.5f, 5.5f, 0.7f, -0.7f);
            Bench(6.5f, 6f, -0.7f, -0.7f);
        }

        private void Graves(Villages.Place p)
        {
            Box box = Whole;
            float up = Fine(far), look = Roll();
            Sheet(box, 4f, up, Part.LawnDark, 9f);
            Path(0f, box.HB, 0f, -box.HB + 3f, 2f, up + (far ? 0.12f : 0.035f), Part.Earth, 4f);
            Path(-box.HA + 2f, 0f, box.HA - 2f, 0f, 1.6f, up + (far ? 0.12f : 0.035f), Part.Earth, 4f);
            Around(p.Temp > 17f ? Kinds.Wall : look < 0.6f ? Kinds.Wall : Kinds.Hedge, new Box(0f, 0f, box.HA - 0.4f, box.HB - 0.4f), 3f, p.Dry > 1.7f ? Tint.Cream : Tint.White);
            if (far) return;
            bool crosses = look > 0.35f;
            int na = (int)((box.HA - 2.4f) / 1.7f), nb = (int)((box.HB - 2.4f) / 2.9f);
            for (int i = -na; i <= na; i++)
            for (int j = -nb; j <= nb; j++)
            {
                if (i == 0 || j == 0 || Grain(i, j, 1) < 0.18f) continue;
                float a = i * 1.7f + 0.3f * (Grain(i, j, 2) - 0.5f), b = j * 2.9f + 0.3f * (Grain(i, j, 3) - 0.5f), y = On(a, b), kind = Grain(i, j, 4), high = 0.7f + 0.5f * Grain(i, j, 5);
                Tint stone = kind < 0.4f ? Tint.Cream : kind < 0.75f ? Tint.Steel : Tint.White;
                if (crosses && Grain(i, j, 6) < 0.45f)
                {
                    Bar(a, y - 0.1f, b, a, y + high + 0.15f, b, 0.13f, stone);
                    Bar(a - 0.3f, y + 0.72f * high, b, a + 0.3f, y + 0.72f * high, b, 0.12f, stone);
                }
                else Chest(new Box(a, b, 0.32f, 0.08f), y - 0.1f, y + high, stone);
                if (Grain(i, j, 7) < 0.6f) Chest(new Box(a, b + 1f, 0.4f, 0.85f), y - 0.1f, y + 0.14f, stone);
                if (Grain(i, j, 8) < 0.25f) Chest(new Box(a + 0.1f, b + 0.35f, 0.13f, 0.13f), y, y + 0.32f, Grain(i, j, 9) < 0.5f ? Tint.Red : Tint.Pink);
            }
        }

        // 0..1, by the place in a pattern of this thing's own.
        private float Grain(int i, int j, int salt) => Water.RiverCurrent.Hash(i + 1000 * salt, j, (int)(house.Luck * 1e5f) + salt);

        // ---- piles ----------------------------------------------------------------------------------------------------------------------------------------------

        // Trunks along the pile's depth, each layer one fewer.
        private void Logs(float foot)
        {
            Box box = Whole;
            const float r = 0.36f;
            int n = Math.Max(2, (int)(2f * box.HA / (2f * r)));
            float high = r * (1f + 1.72f * 3f) + r, ground = -Over;
            Solid(box, foot, high + ground);
            if (far)
            {
                for (int side = 0; side < 4; side++) Strip(Part.Bark, box, side, 0f, side % 2 == 0 ? 2f * box.HA : 2f * box.HB, foot, high + ground, 0f, 1f, 0f, 1f, 0f);
                Level(box, high + ground, true, Part.Bark, 2f);
                return;
            }
            for (int layer = 0; layer < 4; layer++)
                for (int k = 0; k < n - layer; k++)
                {
                    float a = (k - 0.5f * (n - layer - 1)) * 2f * r, y = ground + r + layer * 1.72f * r, off = (Grain(k, layer, 1) - 0.5f) * 0.7f, half = box.HB - 0.4f, thick = r * (0.85f + 0.15f * Grain(k, layer, 2));
                    if (layer == 0) y = Math.Min(y, On(a, 0f) + r);
                    Trunk(a, y, off - half, off + half, thick, layer == 0 && k > 0 && k < n - 1);
                }
            foreach (float a in new[] { -box.HA + 0.02f, box.HA - 0.02f })
                foreach (float b in new[] { -0.5f * box.HB, 0.5f * box.HB }) Post(a, b, foot, ground + 1.7f, 0.12f, Tint.Wood);
        }

        private void Trunk(float a, float y, float b0, float b1, float r, bool hidden)
        {
            for (int e = 0; e < 6; e++)
            {
                double t0 = Math.PI * (e / 3.0 - 1.0 / 6), t1 = t0 + Math.PI / 3;
                float ca = (float)Math.Cos(t0) * r, sa = (float)Math.Sin(t0) * r, cb = (float)Math.Cos(t1) * r, sb = (float)Math.Sin(t1) * r;
                if (hidden || sa + sb < -0.4f * r) continue;
                Corners(a + ca, y + sa, b0, a + ca, y + sa, b1, a + cb, y + sb, b1, a + cb, y + sb, b0);
                Towards(ca + cb, sa + sb, 0f);
                Face(Part.Bark, 0f, e / 6f, (b1 - b0) / 4f, e / 6f, (b1 - b0) / 4f, (e + 1) / 6f, 0f, (e + 1) / 6f);
            }
            Dye = Tint.Cut;
            foreach (float b in new[] { b0, b1 })
                for (int half = 0; half < 2; half++)
                {
                    double t = Math.PI * (half - 1.0 / 6);
                    Corners(a + r * (float)Math.Cos(t), y + r * (float)Math.Sin(t), b, a + r * (float)Math.Cos(t + Math.PI / 3), y + r * (float)Math.Sin(t + Math.PI / 3), b,
                        a + r * (float)Math.Cos(t + 2 * Math.PI / 3), y + r * (float)Math.Sin(t + 2 * Math.PI / 3), b, a + r * (float)Math.Cos(t + Math.PI), y + r * (float)Math.Sin(t + Math.PI), b);
                    Towards(0f, 0f, b == b0 ? -1f : 1f);
                    Flat();
                }
        }

        // Coal, ore or gravel.
        private void Heap(Villages.Place p, float foot)
        {
            Box box = Whole;
            int n = far ? 8 : 14, rings = far ? 1 : 3;
            float high = 0.62f * Math.Min(box.HA, box.HB) * (0.8f + 0.3f * house.Luck);
            Part part = p.Function == "mining" || p.Function == "coal" ? Part.Paint : Part.Gravel;
            Dye = Tint.Coal;
            float R(int k, int ring) => (1f - (float)ring / rings) * (0.88f + 0.2f * Grain(k % n, ring, 1));
            float Y(int k, int ring)
            {
                float t = (float)ring / rings;
                return ring == 0 ? foot + 0.3f : -Over + high * (float)Math.Pow(t, 0.85);
            }
            for (int k = 0; k < n; k++)
                for (int ring = 0; ring < rings; ring++)
                {
                    float[] at = new float[12];
                    for (int c = 0; c < 4; c++)
                    {
                        int kk = c == 0 || c == 3 ? k : k + 1, rr = c < 2 ? ring : ring + 1;
                        double t = 2.0 * Math.PI * kk / n;
                        at[3 * c] = box.HA * R(kk, rr) * (float)Math.Cos(t);
                        at[3 * c + 1] = Y(kk, rr);
                        at[3 * c + 2] = box.HB * R(kk, rr) * (float)Math.Sin(t);
                    }
                    double m = 2.0 * Math.PI * (k + 0.5) / n;
                    Corners(at[0], at[1], at[2], at[3], at[4], at[5], at[6], at[7], at[8], at[9], at[10], at[11]);
                    Towards((float)Math.Cos(m), 0.5f, (float)Math.Sin(m));
                    Hard();
                    if (part == Part.Paint) Flat();
                    else Face(part, k / 4f, ring / 2f, (k + 1) / 4f, ring / 2f, (k + 1) / 4f, (ring + 1) / 2f, k / 4f, (ring + 1) / 2f);
                }
        }

        private void Bales(float foot)
        {
            Box box = Whole;
            int na = Math.Max(1, (int)(2f * box.HA / 1.25f)), nb = Math.Max(1, (int)(2f * box.HB / 2.35f));
            float ground = -Over;
            Solid(box, foot, ground + 3f);
            for (int layer = 0; layer < 3; layer++)
                for (int i = layer; i < na - layer; i++)
                    for (int j = 0; j < nb; j++)
                    {
                        if (layer == 2 && Grain(i, j, 1) < 0.3f) continue;
                        Box one = new Box((i + 0.5f - 0.5f * na) * 1.25f, (j + 0.5f - 0.5f * nb) * 2.35f + 0.15f * (Grain(i, layer, 2) - 0.5f), 0.6f, 1.14f);
                        if (far && (i > layer || j > 0)) continue;
                        if (far) one = new Box(0f, 0f, box.HA - 1.25f * layer, box.HB);
                        Block(one, layer == 0 ? foot : ground + layer, ground + layer + 0.98f, Part.Straw, 2.5f, false);
                    }
        }

        // Crates, pallets and barrels.
        private void Crates(float foot)
        {
            Box box = Whole;
            float ground = -Over;
            int n = Math.Max(3, (int)(2f * box.HA / 1.5f));
            for (int k = 0; k < n; k++)
                for (int j = 0; j < 2; j++)
                {
                    float a = (k + 0.5f - 0.5f * n) * 2f * box.HA / n, b = (j - 0.5f) * box.HB * 0.95f, kind = Grain(k, j, 1), y = ground;
                    if (kind < 0.18f) continue;
                    if (kind < 0.62f)
                    {
                        float s = 0.42f + 0.22f * Grain(k, j, 2), h = 0.8f + 0.5f * Grain(k, j, 3);
                        Block(new Box(a, b, s, s), foot, y + h, Part.Planks, 1.6f, true);
                        if (kind < 0.36f && !far) Block(new Box(a + 0.08f, b - 0.05f, 0.75f * s, 0.75f * s), y + h, y + h + 0.7f, Part.Planks, 1.6f, true);
                    }
                    else if (kind < 0.8f)
                    {
                        if (far) continue;
                        for (int t = 0; t < 3 + (int)(4f * Grain(k, j, 4)); t++) Chest(new Box(a, b, 0.6f, 0.5f), y + 0.17f * t - (t == 0 ? 0.2f : 0f), y + 0.17f * t + 0.12f, Tint.Cut);     // pallets
                    }
                    else if (!far)
                    {
                        Tint c = kind < 0.87f ? Tint.Blue : kind < 0.94f ? Tint.Red : Tint.Green;
                        foreach (float d in new[] { -0.33f, 0.33f })
                        {
                            Tub(a + d, b, 0.29f, foot, y + 0.88f, 10, c);
                            Round(a + d, b, 0.29f, y + 0.88f, 10, Part.Paint, 1f, c);
                        }
                    }
                }
        }

        // Stalls side by side, their awnings striped.
        private void Market(Villages.Place p, float foot)
        {
            Box box = Whole;
            int n = Math.Max(1, (int)(2f * box.HA / 3.4f));
            float w = 2f * box.HA / n;
            for (int k = 0; k < n; k++)
            {
                float a = (k + 0.5f - 0.5f * n) * w, luck = Grain(k, 0, 1), h = 0.5f * w - 0.25f;
                if (luck < 0.08f) continue;
                float y = -Over;
                Tint dark = luck < 0.3f ? Tint.Red : luck < 0.5f ? Tint.Blue : luck < 0.7f ? Tint.Green : luck < 0.85f ? Tint.Orange : Tint.Yellow;
                const int stripes = 6;
                for (int s = 0; s < (far ? 1 : stripes); s++)
                {
                    float a0 = a - h + 2f * h * s / (far ? 1 : stripes), a1 = a - h + 2f * h * (s + 1) / (far ? 1 : stripes);
                    Tint t = far || s % 2 == 0 ? dark : Tint.White;
                    Sail(a0, y + 2.25f, box.HB, a1, y + 2.25f, box.HB, a1, y + 2.85f, -box.HB + 0.2f, a0, y + 2.85f, -box.HB + 0.2f, t);
                    if (!far) Sail(a0, y + 1.98f, box.HB, a1, y + 1.98f, box.HB, a1, y + 2.25f, box.HB, a0, y + 2.25f, box.HB, t);
                }
                if (far) continue;
                foreach (float s in new[] { -1f, 1f })
                {
                    Post(a + s * h, box.HB - 0.05f, foot, y + 2.25f, 0.07f, Tint.Wood);
                    Post(a + s * h, -box.HB + 0.25f, foot, y + 2.85f, 0.07f, Tint.Wood);
                }
                Block(new Box(a, 0.45f * box.HB, h - 0.1f, 0.4f), foot, y + 0.85f, Part.Planks, 2f, false);
                for (int c = 0; c < 4; c++)         // what is sold
                {
                    float g = Grain(k, c, 2);
                    Tint t = g < 0.2f ? Tint.Red : g < 0.4f ? Tint.Orange : g < 0.55f ? Tint.Yellow : g < 0.75f ? Tint.Green : g < 0.88f ? Tint.Terracotta : Tint.Cream;
                    float ca = a + (c - 1.5f) * 0.5f * h;
                    Chest(new Box(ca, 0.45f * box.HB, 0.21f * h, 0.33f), y + 0.85f, y + 0.95f + 0.1f * g, t);
                }
                if (luck > 0.5f) Block(new Box(a - 0.4f * h, -0.5f * box.HB, 0.35f, 0.3f), foot, y + 0.55f, Part.Planks, 1.6f, false);
            }
        }

        // A tank on legs, or on one thick column where it is hot.
        private void Tower(Villages.Place p, float foot)
        {
            float tall = 12f + 9f * house.Luck, r = Math.Min(3.2f, 0.42f * house.Width), high = p.City || p.Town ? 4.5f : 3.4f, y = -Over;
            bool column = p.Temp > 16f || p.City;
            Solid(new Box(0f, 0f, 0.7f * r, 0.7f * r), foot, tall + high);
            if (column)
            {
                Tub(0f, 0f, 1.25f, foot, y + tall, far ? 8 : 14, Tint.Cream);
                Tub(0f, 0f, 1.25f, y + tall - 1.4f, y + tall + 0.4f, far ? 8 : 18, Tint.Cream, false, r + 0.3f);
                Tub(0f, 0f, r + 0.3f, y + tall + 0.4f, y + tall + high, far ? 8 : 18, Tint.Cream);
                Tub(0f, 0f, r + 0.35f, y + tall + 1.4f, y + tall + 2.1f, far ? 8 : 18, Tint.Blue);
                Tub(0f, 0f, r + 0.3f, y + tall + high, y + tall + high + 0.6f, far ? 8 : 18, Tint.Cream, false, 0.3f);
                Round(0f, 0f, 0.3f, y + tall + high + 0.6f, 6, Part.Paint, 1f, Tint.Cream);
                return;
            }
            Tint metal = house.Luck < 0.4f ? Tint.Steel : house.Luck < 0.7f ? Tint.Green : Tint.White;
            float spread = Math.Min(0.46f * house.Width, r * 1.15f), top = 0.72f * r;
            for (int k = 0; k < 4; k++)
            {
                float ca = k == 0 || k == 3 ? 1f : -1f, cb = k < 2 ? 1f : -1f, na = k == 0 || k == 1 ? -ca : ca, nb = k == 0 || k == 1 ? cb : -cb;     // this leg and the next
                if (k == 1) { na = -1f; nb = -1f; }
                if (k == 2) { na = 1f; nb = -1f; }
                if (k == 3) { na = 1f; nb = 1f; }
                Bar(ca * spread, foot, cb * spread, ca * top, y + tall, cb * top, 0.26f, metal);
                if (far) continue;
                const int levels = 3;
                for (int l = 0; l < levels; l++)
                {
                    float t0 = (float)l / levels, t1 = (float)(l + 1) / levels, s0 = spread + (top - spread) * t0, s1 = spread + (top - spread) * t1, y0 = y + tall * t0, y1 = y + tall * t1;
                    Bar(ca * s0, y0, cb * s0, na * s1, y1, nb * s1, 0.05f, metal);
                    Bar(na * s0, y0, nb * s0, ca * s1, y1, cb * s1, 0.05f, metal);
                    Bar(ca * s1, y1, cb * s1, na * s1, y1, nb * s1, 0.12f, metal);
                }
            }
            Tub(0f, 0f, 0.3f, y + tall - 0.9f, y + tall, far ? 6 : 16, metal, false, r);
            Tub(0f, 0f, r, y + tall, y + tall + high, far ? 8 : 18, metal);
            Tub(0f, 0f, r + 0.15f, y + tall + high, y + tall + high + 1.2f, far ? 8 : 18, Tint.Terracotta, false, 0.05f);
            if (far) return;
            Tub(0f, 0f, 0.16f, foot, y + tall - 0.5f, 6, metal);
            for (int k = 0; k < 18; k++)
            {
                double t0 = 2.0 * Math.PI * k / 18, t1 = 2.0 * Math.PI * (k + 1) / 18;
                float q0 = r + 0.75f;
                Sail(r * (float)Math.Cos(t0), y + tall, r * (float)Math.Sin(t0), r * (float)Math.Cos(t1), y + tall, r * (float)Math.Sin(t1), q0 * (float)Math.Cos(t1), y + tall, q0 * (float)Math.Sin(t1), q0 * (float)Math.Cos(t0), y + tall, q0 * (float)Math.Sin(t0), Tint.Steel);
                Bar(q0 * (float)Math.Cos(t0), y + tall + 1f, q0 * (float)Math.Sin(t0), q0 * (float)Math.Cos(t1), y + tall + 1f, q0 * (float)Math.Sin(t1), 0.04f, Tint.Steel);
                if (k % 2 == 0) Post(q0 * (float)Math.Cos(t0), q0 * (float)Math.Sin(t0), y + tall, y + tall + 1f, 0.04f, Tint.Steel);
            }
        }

        // ---- piers -----------------------------------------------------------------------------------------------------------------------------------------------

        // A jetty out from the real shore, which is looked for along its line: the plan knows it to some tens of metres only. Null when there is no water.
        private Stood Pier(Villages.House h, Villages.Square square, int k)
        {
            Stood s = new Stood { House = k, Out = "no shore" };
            float shore = float.NaN, level = 0f;
            for (float b = -70f; b <= 60f; b += 2f)
            {
                double x = h.X + b * h.SinH, z = h.Z + b * h.CosH;
                float g = lowest(x, z), w = Math.Max(water(x, z), 0f);
                if (float.IsNaN(g)) return s;
                if (w <= g + 0.05f) shore = float.NaN;
                else if (float.IsNaN(shore))
                {
                    shore = b;
                    level = w;
                }
                if (!float.IsNaN(shore) && b > shore + 24f) break;
            }
            if (float.IsNaN(shore)) return s;
            const float deck = 1.25f;
            Set(h, square, level + deck);
            float land = shore - 1f;         // back to where the ground is as high as the deck
            for (; land > shore - 16f; land -= 1f)
                if (Local(0f, land) > -0.15f) break;
            float end = shore + 32f, half = 0.5f * h.Width;
            s.Out = null;
            s.Floor = floorAt;
            s.Low = level;
            s.High = floorAt;
            s.Eaves = floorAt;
            Deck(new Box(0f, 0.5f * (land + end), half, 0.5f * (end - land)));
            Deck(new Box(0f, end + 1.6f, 3.4f * half, 1.6f));
            float g0 = Local(0f, land - 2.5f);
            if (g0 < -0.05f)                 // down to a low shore
            {
                P(-half, Math.Max(g0, -3f) - 0.1f, land - 4f, 0);
                P(half, Math.Max(g0, -3f) - 0.1f, land - 4f, 1);
                P(half, 0f, land, 2);
                P(-half, 0f, land, 3);
                Hard();
                Face(Part.Planks, 0f, 0f, h.Width / 2f, 2f);
            }
            if (far) return s;
            for (float b = land + 2f; b < end + 3f; b += 4f)
                foreach (float a in new[] { -half + 0.15f, half - 0.15f })
                {
                    float bed = lowest(h.X + a * h.CosH + b * h.SinH, h.Z - a * h.SinH + b * h.CosH) - floorAt;
                    if (float.IsNaN(bed)) bed = -4f;
                    Post(a, b, Math.Max(bed, -9f) - 0.5f, 0.75f, 0.24f, Tint.Wood);
                }
            foreach (float a in new[] { -3.2f * half, 3.2f * half }) Post(a, end + 1.6f, -5f, 0.75f, 0.24f, Tint.Wood);
            for (int i = 0; i < 3; i++) Block(new Box(-2.6f * half + 0.8f * i, end + 2.5f, 0.32f, 0.3f), 0f, 0.55f + 0.2f * (i % 2), Part.Planks, 1.6f, false);
            Tub(2.6f * half, end + 2.4f, 0.29f, 0f, 0.88f, 10, Tint.Blue);
            Round(2.6f * half, end + 2.4f, 0.29f, 0.88f, 10, Part.Paint, 1f, Tint.Blue);
            for (float b = land + 3f; b < end - 2f; b += 7f) Bar(half, 0.1f, b, half, 0.3f, b + 0.6f, 0.12f, Tint.Dark);
            return s;
        }

        private void Deck(Box box)
        {
            Level(box, 0f, true, Part.Planks, 2f);
            Hard();
            if (far) return;
            Level(box, -0.18f, false, Part.Beam, 2f);
            for (int side = 0; side < 4; side++) Strip(Part.Beam, box, side, 0f, side % 2 == 0 ? 2f * box.HA : 2f * box.HB, -0.18f, 0f, 0f, 2f, 0f, 0.1f, 0f);
        }

        // ---- the base under a model of the game -----------------------------------------------------------------------------------------------------------------

        public const float Wider = 1f;        // yards.py, WIDER

        private void Base(float foot)
        {
            Box box = new Box(0f, 0f, 0.5f * house.Width + Wider, 0.5f * house.Depth + Wider);
            for (int side = 0; side < 4; side++)
            {
                float l = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(Part.Slabs, box, side, 0f, l, foot, 0f, 0f, l / 9f, foot / 9f, 0f, 0f);
            }
            Level(box, 0f, true, Part.Slabs, 9f);
            Hard();
            Solid(box, foot, 0f);
        }

        // ---- gardens ----------------------------------------------------------------------------------------------------------------------------------------------

        // Around a home, on its lot: a fence or a hedge, the way from the street, beds, wood, washing.
        private void Garden(Villages.Place p)
        {
            float w = 0.5f * house.LotWidth, front = 0.5f * house.Depth + house.Setback, back = front - house.LotDepth;     // B of the lot's front and back
            uint own = (uint)(int)(p.X * 0.07) * 2654435761u ^ (uint)(int)(p.Z * 0.11);
            float taste = (own >> 9 & 1023) / 1023f, r = Roll(), beds = Roll(), wash = Roll(), wood = Roll(), hut = Roll(), pool = Roll(), way = Roll();
            if (w < 0.5f * house.Width + 0.8f || house.LotDepth < house.Depth + 3f) return;
            if (house.Kind == Villages.What.Block)       // paved from the pavement to the door
            {
                if (house.Setback > 1.5f) Sheet(new Box(0f, front - 0.5f * house.Setback + 0.4f, w, 0.5f * house.Setback + 0.4f), 4f, Fine(far), Part.Slabs, 9f);
                return;
            }
            if (far) return;
            if (hasDoor && house.Setback > 1.5f) Path(doorA, doorB + 1.2f, doorA, front + 0.5f, 1.3f, Fine(false), p.City || way < 0.4f ? Part.Slabs : Part.Earth, 4f);
            // What the place likes, some do without.
            bool cold = p.Temp < 8f, dry = p.Dry > 1.7f && p.Temp > 12f, stone = p.Function == "mining" || p.Function == "quarrying";
            Kinds usual = dry ? Kinds.Wall : stone ? Kinds.Wall : p.Function == "logging" ? Kinds.Rails : cold ? taste < 0.5f ? Kinds.Picket : Kinds.Rails : p.Farm ? Kinds.Rails : taste < 0.35f ? Kinds.Hedge : taste < 0.7f ? Kinds.Picket : Kinds.Boards;
            Kinds kind = r < 0.22f ? Kinds.None : r < 0.74f ? usual : r < 0.84f ? Kinds.Hedge : r < 0.93f ? Kinds.Picket : Kinds.Rails;
            if (kind == Kinds.Hedge && dry) kind = Kinds.Wall;
            Tint tint = kind == Kinds.Wall ? dry ? Tint.Cream : Tint.White : kind == Kinds.Rails ? Tint.Wood : r * 13f % 1f < 0.75f ? Tint.White : r * 13f % 1f < 0.9f ? Tint.Green : Tint.Blue;
            float inset = 0.35f, fa = w - inset, f0 = front - inset, f1 = back + inset;
            if (kind != Kinds.None)
            {
                float gate = hasDoor ? doorA : 0f;
                Fence(kind == Kinds.Boards ? Kinds.Picket : kind, -fa, f0, fa, f0, fa + gate - 0.9f, fa + gate + 0.9f, kind == Kinds.Boards ? Tint.Wood : tint);
                Fence(kind, -fa, f0, -fa, f1, 1f, 0f, tint);
                if (!Blocked(w + 2.5f, 0f, 2f)) Fence(kind, fa, f0, fa, f1, 1f, 0f, tint);       // else the neighbour's
                Fence(kind, -fa, f1, fa, f1, 1f, 0f, tint);
            }
            float yard = -0.5f * house.Depth, room = yard - back;       // the ground behind the house
            if (room > 6f && w > 5f && beds < (p.City ? 0.2f : p.Function == "farming" ? 0.75f : 0.45f))
            {
                int n = Math.Min(4, (int)((room - 3f) / 2f));
                float side = beds * 17f % 1f < 0.5f ? -1f : 1f, len = Math.Min(3.4f, 0.4f * w);
                for (int k = 0; k < n; k++)
                {
                    float b = back + 1.8f + 2f * k, a = side * (w - 1.3f - len);
                    if (Blocked(a, b, len + 0.4f)) continue;
                    float y = Math.Max(On(a - len, b), On(a + len, b));
                    Box bed = new Box(a, b, len, 0.6f);
                    Chest(bed, y - 0.7f, y + 0.2f, Tint.Wood);
                    Level(new Box(a, b, len - 0.06f, 0.54f), y + 0.24f, true, Part.Beds, 6f);
                    for (int c = 0; c < (int)(2.5f * len); c++)
                    {
                        float ca = a - len + 0.3f + c * 0.4f + 0.1f * Grain(c, k, 3), cb = b + 0.5f * (Grain(c, k, 1) - 0.5f), h = 0.18f + 0.45f * Grain(c, k, 2) * (k % 2 == 0 ? 1f : 0.4f);
                        Block(new Box(ca, cb, 0.14f, 0.14f), y + 0.2f, y + 0.24f + h, Part.Leaves, 0.7f, false);
                    }
                }
            }
            if (wood < (cold ? 0.75f : p.Temp < 15f ? 0.35f : 0.1f) && w > 0.5f * house.Width + 2f)       // firewood by the wall
            {
                float a = 0.5f * house.Width + 0.55f, y = On(a, 0f), high = 1.3f + 0.4f * wood;
                if (!Blocked(a, 0f, 1.6f))
                {
                    Block(new Box(a, 0f, 0.42f, 1.6f), y - 0.5f, y + high, Part.Bark, 0.9f, false);
                    Dye = Tint.Cut;
                    for (int i = 0; i < 9; i++)
                    for (int j = 0; j < 4; j++)
                    {
                        float cb = -1.45f + 0.36f * i, cy = y + 0.15f + 0.33f * j;
                        P(a + 0.43f, cy, cb + 0.26f, 0);
                        P(a + 0.43f, cy, cb, 1);
                        P(a + 0.43f, cy + 0.25f, cb, 2);
                        P(a + 0.43f, cy + 0.25f, cb + 0.26f, 3);
                        Flat();
                    }
                }
            }
            if (wash < 0.4f && room > 6f && w > 4.5f)
            {
                float side = wash * 23f % 1f < 0.5f ? 1f : -1f, a = side * (w - 3.4f), b = yard - 2.6f;
                if (!Blocked(a, b, 2.4f) && !Blocked(a - side * 2f, b, 1f))
                {
                    float y0 = On(a - 2.4f, b), y1 = On(a + 2.4f, b);
                    Post(a - 2.4f, b, y0 - 0.2f, y0 + 1.9f, 0.09f, Tint.Steel);
                    Post(a + 2.4f, b, y1 - 0.2f, y1 + 1.9f, 0.09f, Tint.Steel);
                    Bar(a - 2.4f, y0 + 1.85f, b, a + 2.4f, y1 + 1.85f, b, 0.015f, Tint.White);
                    for (int k = 0; k < 6; k++)
                    {
                        float g = Grain(k, 1, 4), t0 = (k + 0.15f) / 6f, t1 = t0 + 0.09f + 0.06f * g, drop = 0.5f + 0.7f * Grain(k, 2, 4);
                        if (g < 0.2f) continue;
                        float ya = y0 + (y1 - y0) * t0 + 1.84f, yb = y0 + (y1 - y0) * t1 + 1.84f, l = a - 2.4f + 4.8f * t0, m = a - 2.4f + 4.8f * t1;
                        Sail(l, ya - drop, b + 0.08f, m, yb - drop, b + 0.08f, m, yb, b, l, ya, b, g < 0.45f ? Tint.White : g < 0.6f ? Tint.Blue : g < 0.72f ? Tint.Red : g < 0.85f ? Tint.Cream : Tint.Pink);
                    }
                }
            }
            if (hut < 0.4f && room > 6.5f && w > 6f)            // a shed in the corner
            {
                float side = hut * 19f % 1f < 0.5f ? 1f : -1f, a = side * (w - 2.3f), b = back + 2f;
                if (beds * 17f % 1f < 0.5f == side < 0f && beds < 0.75f) a = -a;
                if (!Blocked(a, b, 2.2f))
                {
                    float hi = Math.Max(On(a - 1.4f, b), Math.Max(On(a + 1.4f, b), On(a, b + 1.1f))) + 0.05f, lo = Math.Min(On(a - 1.4f, b - 1.1f), On(a + 1.4f, b - 1.1f)) - 0.5f;
                    Box box = new Box(a, b, 1.4f, 1.1f);
                    Walls(box, Part.Planks, lo, hi + 2f);
                    Gable(box, hi + 2f, 0.4f, true, 0.2f, 0.15f, Part.RoofGrey, Part.Planks);
                    Solid(box, lo, hi + 2f);
                    Strip(Part.Beam, box, 0, 0.9f, 1.8f, hi, hi + 1.75f, 0f, 0.5f, 0f, 1f, 0.03f);
                }
            }
            if (pool < (p.City ? 0.16f : 0f) * Math.Max(0f, Math.Min(1f, (p.Temp - 11f) / 6f)) && room > 8f && w > 6f && beds > 0.2f)
            {
                float a = 0f, b = back + 0.5f * room - 0.5f;
                if (!Blocked(a, b, 3.6f))
                {
                    float y = Math.Max(On(a - 3f, b - 1.5f), Math.Max(On(a + 3f, b + 1.5f), Math.Max(On(a - 3f, b + 1.5f), On(a + 3f, b - 1.5f)))) + 0.1f;
                    Chest(new Box(a, b, 3.6f, 2.1f), y - 0.8f, y, Tint.Cream);
                    Dye = Tint.Blue;
                    Lid(new Box(a, b, 2.9f, 1.4f), y + 0.02f);
                }
            }
        }

        // Cloth over the shop windows, not over the door at `door`.
        private void Awnings(Box box, float length, float street, float door = -9f)
        {
            if (far) return;
            int n = Math.Max(1, (int)(length / 4.4f)), luck = (int)(house.Luck * 1000f);
            float w = length / n;
            for (int k = 0; k < n; k++)
            {
                float g = Grain(k, luck, 11), at = (k + 0.5f) * w, h = 0.5f * w - 0.35f;
                if (g > 0.4f || Math.Abs(at - door) < h + 1.2f) continue;
                At(box, 0, at - h, 0.03f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                Tint t = g < 0.08f ? Tint.Red : g < 0.16f ? Tint.Green : g < 0.24f ? Tint.Blue : g < 0.32f ? Tint.Orange : Tint.Cream;
                float a1 = a + ta * 2f * h, top = Math.Min(street - 0.35f, 3.35f);
                Sail(a, top - 0.7f, b + 1.3f, a1, top - 0.7f, b + 1.3f, a1, top, b, a, top, b, t);
                Sail(a, top - 0.95f, b + 1.3f, a1, top - 0.95f, b + 1.3f, a1, top - 0.7f, b + 1.3f, a, top - 0.7f, b + 1.3f, t);
            }
        }

        // A tank for water on the roof, as in hot countries.
        private void RoofTank(float a, float b, float y, float luck)
        {
            if (far) return;
            Tint t = luck < 0.65f ? Tint.Blue : luck < 0.85f ? Tint.Dark : Tint.Cream;
            Tub(a, b, 0.5f, y, y + 0.95f, 12, t, false, 0.62f);
            Tub(a, b, 0.66f, y + 0.95f, y + 1.12f, 12, t, false, 0.2f);
            Round(a, b, 0.2f, y + 1.12f, 6, Part.Paint, 1f, t);
        }

        // Smoke comes out there (heights over the floor).
        private void Vent(float a, float y, float b, float size)
        {
            Vents.Add(ox + a * cos + b * sin);
            Vents.Add(oy + y);
            Vents.Add(oz - a * sin + b * cos);
            Vents.Add(size);
        }
    }
}
