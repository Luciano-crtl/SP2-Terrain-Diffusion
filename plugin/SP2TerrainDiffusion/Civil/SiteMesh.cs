using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What stands outside the villages in our own shapes (server/sp2td/civ/sites.py says where): solar fields, the towers of the power lines and their
    // wires, dams, quays, the floors and fences of the plants, substations, radio masts. The large models beside them are the game's (Things.cs).
    internal sealed partial class HouseMesh
    {
        private float flat = float.NegativeInfinity;       // m over the floor: a deck of ours over the ground, for On()

        // Those that go by the plan's own height or look for the ground themselves. False: another kind.
        private bool Outside(Villages.House h, Villages.Square square, int k)
        {
            switch (h.Kind)
            {
                case Villages.What.Pier: Stands.Add(Pier(h, square, k)); return true;
                case Villages.What.Pylon: Stands.Add(Pylon(h, square, k)); return true;
                case Villages.What.Dam: Stands.Add(Dam(h, square, k)); return true;
                case Villages.What.Quay: Stands.Add(Quay(h, square, k)); return true;
                case Villages.What.Fence:
                    Set(h, square, h.Floor);
                    Wired(Whole);
                    break;
                case Villages.What.Pit: break;          // only ground: the blocks have its steps, Splat paints them
                default: return false;
            }
            Stands.Add(new Stood { House = k, Floor = h.Floor, Low = h.Low, High = h.Floor, Eaves = h.Floor });
            return true;
        }

        // ---- shapes ------------------------------------------------------------------------------------------------------------------------------------------

        // A flat bar seen from both sides, lying in the plane whose normal is n.
        private void Lath(float a0, float y0, float b0, float a1, float y1, float b1, float wide, float na, float ny, float nb, Tint tint)
        {
            float da = a1 - a0, dy = y1 - y0, db = b1 - b0, oa = dy * nb - db * ny, oy = db * na - da * nb, ob = da * ny - dy * na, l = (float)Math.Sqrt(oa * oa + oy * oy + ob * ob);
            if (l < 1e-5f) return;
            l = 0.5f * wide / l;
            oa *= l;
            oy *= l;
            ob *= l;
            Sail(a0 - oa, y0 - oy, b0 - ob, a1 - oa, y1 - oy, b1 - ob, a1 + oa, y1 + oy, b1 + ob, a0 + oa, y0 + oy, b0 + ob, tint);
        }

        // A round tube between two places; `ends`: closed.
        private void Tube(float a0, float y0, float b0, float a1, float y1, float b1, float r, int n, Tint tint, bool ends = false)
        {
            float da = a1 - a0, dy = y1 - y0, db = b1 - b0, l = (float)Math.Sqrt(da * da + dy * dy + db * db);
            if (l < 1e-3f) return;
            da /= l;
            dy /= l;
            db /= l;
            float ua = -db, ub = da, ul = (float)Math.Sqrt(ua * ua + ub * ub);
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
            float va = dy * ub, vy = db * ua - da * ub, vb = -dy * ua;
            Dye = tint;
            for (int k = 0; k < n; k++)
            {
                double t0 = 2.0 * Math.PI * k / n, t1 = 2.0 * Math.PI * (k + 1) / n;
                float c0 = r * (float)Math.Cos(t0), s0 = r * (float)Math.Sin(t0), c1 = r * (float)Math.Cos(t1), s1 = r * (float)Math.Sin(t1);
                float pa = c0 * ua + s0 * va, py = s0 * vy, pb = c0 * ub + s0 * vb, qa = c1 * ua + s1 * va, qy = s1 * vy, qb = c1 * ub + s1 * vb;
                Corners(a0 + pa, y0 + py, b0 + pb, a1 + pa, y1 + py, b1 + pb, a1 + qa, y1 + qy, b1 + qb, a0 + qa, y0 + qy, b0 + qb);
                Towards(pa + qa, py + qy, pb + qb);
                Flat();
                if (!ends) continue;
                for (int e = 0; e < 2; e++)
                {
                    float ea = e == 0 ? a0 : a1, ey = e == 0 ? y0 : y1, eb = e == 0 ? b0 : b1, s = e == 0 ? -1f : 1f;
                    Corners(ea, ey, eb, ea + pa, ey + py, eb + pb, ea + qa, ey + qy, eb + qb, ea, ey, eb);
                    Towards(s * da, s * dy, s * db);
                    Flat();
                }
            }
        }

        // A post with lamps that light the ground `radius` m around it.
        private void Flood(float a, float b, float high, float radius)
        {
            if (far) return;
            float y = On(a, b);
            Post(a, b, y - 0.4f, y + high, 0.24f, Tint.Steel);
            Bar(a - 1.5f, y + high, b, a + 1.5f, y + high, b, 0.16f, Tint.Steel);
            foreach (float s in new[] { -1.25f, 0f, 1.25f }) Chest(new Box(a + s, b, 0.32f, 0.22f), y + high + 0.08f, y + high + 0.42f, Tint.Cream);
            Glow(AtNight.Lamps, a, y + high + 0.25f, b);
            Sheet(new Box(a, b, radius, radius), 6f, Fine(false) + 0.08f, Part.Slabs, 1f, true);
        }

        private void Glow(List<float> to, float a, float y, float b)
        {
            P(a, y, b, 0);
            for (int k = 0; k < 3; k++) to.Add(c[k]);
        }

        // A stretch of level ground or deck in one picture, in pieces that keep their numbers small.
        private void Deck(Box box, float y, Part part, float metres)
        {
            int na = Math.Max(1, (int)(2f * box.HA / 60f)), nb = Math.Max(1, (int)(2f * box.HB / 60f));
            for (int i = 0; i < na; i++)
            for (int j = 0; j < nb; j++)
                Level(new Box(box.A + box.HA * ((2f * i + 1f) / na - 1f), box.B + box.HB * ((2f * j + 1f) / nb - 1f), box.HA / na, box.HB / nb), y, true, part, metres);
        }

        // ---- plants -------------------------------------------------------------------------------------------------------------------------------------------

        // The floor of a plant: concrete, or gravel, and a lamp over it.
        private void Floor()
        {
            Box box = Whole;
            bool gravel = house.Floors == 1;
            Sheet(box, 10f, Fine(far), gravel ? Part.Gravel : Part.Slabs, gravel ? 4f : 9f);
            if (far || Math.Min(box.HA, box.HB) < 14f) return;
            float least = Math.Min(box.HA, box.HB), radius = Math.Min(24f, 0.92f * least);
            if (least > 42f)
            {
                // A large one has up to four, on two of its sides and in the middle: so far apart that their pools of light, and those of the squares beside it, do not meet.
                radius = Math.Min(24f, 0.5f * (least - 3f));
                bool lit = false;
                for (int k = 0; k < 4; k++)
                {
                    float a = k == 0 || k == 2 ? box.HA - 3f : 0f, b = k == 0 || k == 3 ? box.HB - 3f : 0f;
                    if (Blocked(a, b, 2.5f)) continue;
                    Flood(a, b, 13f, radius);
                    lit = true;
                }
                if (lit) return;
            }
            for (int k = 0; k < 9; k++)          // the first free one of its corners, sides and middle
            {
                float a = (k < 4 ? k == 0 || k == 3 ? 1f : -1f : k == 4 ? 1f : k == 5 ? -1f : 0f) * (box.HA - 3f), b = (k < 4 ? k < 2 ? 1f : -1f : k == 6 ? 1f : k == 7 ? -1f : 0f) * (box.HB - 3f);
                if (Blocked(a, b, 2.5f)) continue;
                Flood(a, b, 13f, radius);
                break;
            }
        }

        // Wire around a plant, its gate in the middle of the front.
        private void Wired(Box box)
        {
            if (far) return;
            float gate = Math.Min(11f, box.HA);
            Around(Kinds.Wire, new Box(box.A, box.B, box.HA - 0.1f, box.HB - 0.1f), gate);
            foreach (float s in new[] { -0.5f, 0.5f })
            {
                float a = box.A + s * gate, b = box.B + box.HB - 0.1f, y = On(a, b);
                Post(a, b, y - 0.4f, y + 2.6f, 0.26f, Tint.Yellow);
                // The wings of the gate stand open.
                foreach (float h in new[] { 0.35f, 1.15f, 1.95f }) Bar(a, y + h, b, a, y + h, b - 0.46f * gate, 0.06f, Tint.Steel);
                for (int k = 1; k < 5; k++) Post(a, b - 0.115f * gate * k, y + 0.35f, y + 1.95f, 0.05f, Tint.Steel);
            }
        }

        // Tables of panels in rows from west to east that look south (the field's front), one behind the other.
        private void Solar(float foot)
        {
            const float Rows = 5f, Deep = 4.2f, Sine = 0.4226f, Cosine = 0.9063f;
            Box box = Whole;
            int n = far ? 2 : 6;
            float pitch = 2f * box.HB / Rows, run = 0.5f * Deep * Cosine, rise = Deep * Sine, wide = 2f * box.HA / n, gap = far ? 0f : 0.07f;
            for (int r = 0; r < Rows; r++)
            {
                float b = -box.HB + (r + 0.5f) * pitch, low = b + run, high = b - run;
                float[] y = new float[n + 1];
                for (int k = 0; k <= n; k++)
                {
                    float a = -box.HA + k * wide;
                    y[k] = Math.Max(On(a, low), On(a, high) - 0.6f * rise) + 0.75f;
                }
                for (int k = 0; k < n; k++)
                {
                    float a0 = -box.HA + k * wide + gap, a1 = a0 + wide - 2f * gap, u = far ? wide / Deep : (float)Math.Round(4f * (wide - 2f * gap) / Deep) / 4f;
                    P(a1, y[k + 1], low, 0);
                    P(a0, y[k], low, 1);
                    P(a0, y[k] + rise, high, 2);
                    P(a1, y[k + 1] + rise, high, 3);
                    Hard();
                    Face(Part.Panels, 0f, 0f, u, 1f);
                    P(a0, y[k], low, 0);
                    P(a1, y[k + 1], low, 1);
                    P(a1, y[k + 1] + rise, high, 2);
                    P(a0, y[k] + rise, high, 3);
                    Dye = Tint.Steel;
                    Flat();
                    if (far) continue;
                    float middle = 0.5f * (a0 + a1), at = 0.5f * (y[k] + y[k + 1]);
                    foreach (float s in new[] { -0.27f, 0.27f }) Post(middle + s * wide, b, Math.Min(On(middle + s * wide, b), at) - 0.4f, at + 0.5f * rise - 0.06f, 0.13f, Tint.Steel);
                }
            }
        }

        private static readonly Part[] Boxes = { Part.RoofRed, Part.RoofRed, Part.SheetBlue, Part.SheetBlue, Part.RoofGreen, Part.SheetWhite, Part.SheetGrey };

        // Shipping containers side by side, up to house.Floors on top of each other; those of a ship's load are as high as their neighbours, but for some.
        private void Stacks(float foot)
        {
            const float Long = 12.19f, Wide = 2.44f, High = 2.6f, Between = 0.45f;
            Box all = Whole;
            int na = Math.Max(1, (int)((2f * all.HA + Between) / (Long + Between))), nb = Math.Max(1, (int)(2f * all.HB / (Wide + 0.12f))), most = Math.Max(1, house.Floors);
            float ground = -Over;
            for (int i = 0; i < na; i++)
            {
                float a = (i + 0.5f - 0.5f * na) * (Long + Between), share = Grain(i, 0, 1);
                int usual = share < 0.08f ? 0 : Math.Min(most, 1 + (int)(most * (0.35f + 0.65f * Grain(i, 0, 2))));
                for (int j = 0; j < nb; j++)
                {
                    float luck = Grain(i, j, 3);
                    int n = Math.Max(0, Math.Min(most, usual - (luck < 0.2f ? 1 : luck < 0.28f ? 2 : 0)));
                    if (n == 0) continue;
                    Box one = new Box(a, (j + 0.5f - 0.5f * nb) * (Wide + 0.12f), 0.5f * Long, 0.5f * Wide);
                    Solid(one, foot, ground + n * High);
                    for (int t = 0; t < n; t++)
                    {
                        Part part = Boxes[(int)(Grain(i, j, 4 + t) * 0.999f * Boxes.Length)];
                        float y = ground + t * High;
                        Walls(one, part, t == 0 ? foot : y, y + High - (far ? 0f : 0.07f));
                        // From above one sees the highest, and through the gaps to those beside it.
                        if (t == n - 1 || !far) Level(one, y + High - (far ? 0f : 0.07f), true, part, 4f);
                    }
                }
            }
        }

        // Portals, bars, transformers and a house for whoever watches them.
        private void Substation(float foot)
        {
            Box box = Whole;
            float ha = box.HA - 1.5f, hb = box.HB - 1.5f, ground = -Over, high = ground + (box.HA > 30f ? 13f : 9.5f);
            int bays = Math.Max(2, (int)(2f * ha / 12.5f));
            float bay = 2f * ha / bays, front = hb - 1f, back = 0.08f * hb;
            foreach (float b in new[] { front, back })
            {
                for (int k = 0; k <= bays; k++)
                    foreach (float s in far ? new[] { 0f } : new[] { -1.1f, 1.1f }) Bar(-ha + k * bay, foot, b + s, -ha + k * bay, high, b, 0.26f, Tint.Steel);
                Bar(-ha, high, b, ha, high, b, 0.42f, Tint.Steel);
            }
            float bars = ground + 5.4f;
            for (int i = 0; i < 3; i++)            // busbars
            {
                float b = back + (front - back) * (0.3f + 0.2f * i);
                Bar(-ha + 1f, bars, b, ha - 1f, bars, b, 0.13f, Tint.Steel);
                if (far) continue;
                for (int k = 0; k < bays; k++)
                {
                    float a = -ha + (k + 0.5f) * bay;
                    Post(a, b, foot, bars - 1.5f, 0.16f, Tint.Steel);
                    Post(a, b, bars - 1.5f, bars, 0.24f, Tint.Terracotta);
                    float w = a + (i - 1) * 0.27f * bay;                        // the wires from portal to portal, over them
                    Lath(w, high - 1.3f, back, w, high - 1.8f, 0.5f * (front + back), 0.05f, 0.7f, 0.7f, 0f, Tint.Dark);
                    Lath(w, high - 1.8f, 0.5f * (front + back), w, high - 1.3f, front, 0.05f, 0.7f, 0.7f, 0f, Tint.Dark);
                    foreach (float e in new[] { front, back }) Post(w, e, high - 1.3f, high, 0.2f, Tint.Terracotta);
                    Bar(w, high - 1.5f, back + 0.25f * (front - back), w, bars, b, 0.05f, Tint.Dark);
                }
            }
            int count = box.HA > 30f ? 4 : 2;
            float row = -0.48f * hb, left = -ha + 13f, step = (2f * ha - 13f) / count;
            for (int k = 0; k < count; k++)
            {
                float a = left + (k + 0.5f) * step;
                Box tank = new Box(a, row, 2.3f, 1.5f);
                Solid(new Box(a, row, 3.4f, 1.7f), foot, ground + 3.7f);
                Chest(new Box(a, row, 3.9f, 2.5f), foot, ground + 0.35f, Tint.Cream);
                Chest(tank, ground + 0.35f, ground + 3.6f, Tint.Steel);
                if (far) continue;
                foreach (float s in new[] { -1f, 1f })
                    for (int f = 0; f < 5; f++) Chest(new Box(a + s * 2.85f, row - 1.1f + 0.55f * f, 0.5f, 0.12f), ground + 0.8f, ground + 3.2f, Tint.Steel);
                Tube(a - 1.7f, ground + 4.3f, row - 1f, a + 1.7f, ground + 4.3f, row - 1f, 0.42f, 10, Tint.Steel, true);
                for (int i = -1; i <= 1; i++)
                {
                    Bar(a + 1.3f * i, ground + 3.6f, row + 0.6f, a + 1.5f * i, ground + 5.3f, row + 1f, 0.24f, Tint.Terracotta);
                    Bar(a + 1.5f * i, ground + 5.3f, row + 1f, a + 1.5f * i, bars + 1.6f, back, 0.05f, Tint.Dark);
                }
                if (k > 0) Block(new Box(a - 0.5f * step, row, 0.2f, 3f), foot, ground + 5f, Part.Rim, 4f, true);
            }
            Box hut = new Box(-ha + 5f, row, 4.5f, 3f);
            Ground(hut, foot);
            Solid(hut, foot, 3.4f);
            Walls(hut, Part.SheetWhite, 0f, 3.4f);
            Terrace(hut, 3.4f, 0.3f);
            if (far) return;
            Strip(Part.Gate, hut, 0, 1.2f, 2.4f, 0f, 2.3f, 0f, 0.4f, 0f, 0.7f, 0.04f);
            Window(hut, 0, 5.5f, 1f, 1.6f, 1.2f, true);
            Lantern(hut.A + 5.6f, row + 4f, 4.5f, 9f);
            if (box.HA > 30f) Lantern(0.5f * ha, row + 4.5f, 5f, 9f);
        }

        // ---- lines and masts -----------------------------------------------------------------------------------------------------------------------------------

        // sites.py: the height of a tower, of its lowest wires over its foot, m from one to the next at most.
        public const float PylonHigh = 38f, WiresFrom = 21f, SpanMost = 330f;
        private static readonly float[] ArmAt = { 23f, 29f, 35f }, ArmLong = { 6f, 7.5f, 5.5f };

        // m a wire hangs through between two towers.
        public static float Sag(float length) => 8f * (length / SpanMost) * (length / SpanMost);

        private Stood Pylon(Villages.House h, Villages.Square square, int k)
        {
            Stood s = new Stood { House = k, Floor = h.Floor, Eaves = h.Floor + PylonHigh, Low = h.Low, High = h.Floor };
            Set(h, square, h.Floor);
            float W(float y) => y >= 24f ? 0.95f - 0.0125f * (y - 24f) : 0.95f + 0.118f * (24f - Math.Max(y, -4f));       // half its width there
            float[] foot = new float[4];
            float top = -99f;
            for (int i = 0; i < 4; i++)
            {
                float a = (i == 0 || i == 3 ? 1f : -1f) * W(0f), b = (i < 2 ? 1f : -1f) * W(0f), low = lowest(h.X + a * cos + b * sin, h.Z - a * sin + b * cos) - floorAt, up = Local(a, b);
                foot[i] = float.IsNaN(low) ? -3f : Math.Max(low, -30f);
                if (!float.IsNaN(up)) top = Math.Max(top, up);
            }
            s.High = floorAt + top;
            if (top > 19f)             // the real ground is far above the plan's: its wires would lie on it
            {
                s.Out = "steep";
                return s;
            }
            s.Low = floorAt + Math.Min(Math.Min(foot[0], foot[1]), Math.Min(foot[2], foot[3]));
            for (int i = 0; i < 4; i++)
            {
                float ca = i == 0 || i == 3 ? 1f : -1f, cb = i < 2 ? 1f : -1f, w = W(foot[i]);
                if (far)
                {
                    Bar(ca * w, foot[i] - 0.5f, cb * w, 0.5f * ca, PylonHigh - 1f, 0.5f * cb, 0.3f, Tint.Steel);
                    continue;
                }
                Bar(ca * w, foot[i] - 0.5f, cb * w, ca * W(24f), 24f, cb * W(24f), 0.24f, Tint.Steel);
                Bar(ca * W(24f), 24f, cb * W(24f), ca * W(36f), 36f, cb * W(36f), 0.18f, Tint.Steel);
                Bar(ca * W(36f), 36f, cb * W(36f), 0f, PylonHigh, 0f, 0.12f, Tint.Steel);
                Chest(new Box(ca * w, cb * w, 0.42f, 0.42f), foot[i] - 1f, foot[i] + 0.35f, Tint.Cream);
            }
            for (int l = 0; l < 3; l++)
                if (far) Bar(-ArmLong[l], ArmAt[l], 0f, ArmLong[l], ArmAt[l], 0f, 0.34f, Tint.Steel);
            if (far) return s;

            float[] levels = { Math.Max(top, 0f) + 0.6f, 7f, 12.5f, 17f, 20.5f, 24f, 27f, 30f, 33f, 36f };
            for (int l = 0; l + 1 < levels.Length; l++)
            {
                float y0 = levels[l], y1 = levels[l + 1];
                if (y1 < levels[0] + 1.5f) continue;
                y0 = Math.Max(y0, levels[0]);
                float w0 = W(y0), w1 = W(y1);
                for (int side = 0; side < 4; side++)
                {
                    float na = side == 1 ? -1f : side == 3 ? 1f : 0f, nb = side == 0 ? 1f : side == 2 ? -1f : 0f, ta = -nb, tb = na;     // side 0 looks along the line
                    void Between(float s0, float ya, float wa, float s1, float yb, float wb, float wide) => Lath(na * wa + ta * s0 * wa, ya, nb * wa + tb * s0 * wa, na * wb + ta * s1 * wb, yb, nb * wb + tb * s1 * wb, wide, na, 0f, nb, Tint.Steel);
                    if (y1 <= 24f || l % 2 == 0) Between(-1f, y0, w0, 1f, y1, w1, 0.11f);
                    if (y1 <= 24f || l % 2 == 1) Between(1f, y0, w0, -1f, y1, w1, 0.11f);
                    Between(-1f, y1, w1, 1f, y1, w1, 0.12f);
                }
            }
            for (int l = 0; l < 3; l++)
                foreach (float e in new[] { -1f, 1f })
                {
                    float y = ArmAt[l], w = W(y), tip = e * ArmLong[l], m = 0.5f * (e * w + tip);
                    Bar(e * w, y, w, tip, y, 0f, 0.13f, Tint.Steel);
                    Bar(e * w, y, -w, tip, y, 0f, 0.13f, Tint.Steel);
                    Bar(e * w, y + 2f, 0f, tip, y, 0f, 0.12f, Tint.Steel);
                    Lath(m, y, 0.5f * w, m, y, -0.5f * w, 0.1f, 0f, 1f, 0f, Tint.Steel);
                    Lath(m, y, 0f, m, y + 1f, 0f, 0.1f, 0f, 0f, 1f, Tint.Steel);
                    Lath(m, y, 0f, e * w, y + 2f, 0f, 0.08f, 0f, 0f, 1f, Tint.Steel);
                    Bar(tip, y, 0f, tip, y - 2f, 0f, 0.2f, Tint.Terracotta);
                }
            Solid(new Box(0f, 0f, 2.6f, 2.6f), s.Low - floorAt, 12f);
            Solid(new Box(0f, 0f, 1.3f, 1.3f), 12f, PylonHigh);
            for (int l = 0; l < 3; l++) Solid(new Box(0f, 0f, ArmLong[l], 0.5f), ArmAt[l] - 1f, ArmAt[l] + 0.8f);

            // The wires to the next one, whose arms look another way where the line bends.
            float dx = h.LotWidth, dz = h.LotDepth, length = (float)Math.Sqrt(dx * dx + dz * dz);
            if (length < 1f) return s;
            float ea = dx * cos - dz * sin, eb = dx * sin + dz * cos, ey = h.Setback - floorAt, sn = (float)Math.Sin(h.Next), cn = (float)Math.Cos(h.Next), xa = cn * cos + sn * sin, xb = cn * sin - sn * cos, sag = Sag(length);
            if (xa < 0f)
            {
                xa = -xa;
                xb = -xb;
            }
            int n = Math.Max(3, (int)(length / 26f));
            for (int l = 0; l < 4; l++)
                foreach (float e in l < 3 ? new[] { -1f, 1f } : new[] { 0f })
                {
                    float r = l < 3 ? e * ArmLong[l] : 0f, y = l < 3 ? ArmAt[l] - 2f : PylonHigh, drop = l < 3 ? sag : 0.7f * sag, pa = r, py = y, pb = 0f;
                    for (int t = 1; t <= n; t++)
                    {
                        float q = (float)t / n, wa = r + (ea + r * xa - r) * q, wb = (eb + r * xb) * q, wy = y + ey * q - 4f * drop * q * (1f - q);
                        Lath(pa, py, pb, wa, wy, wb, l < 3 ? 0.1f : 0.07f, 0.7071f, 0.7071f, 0f, Tint.Dark);      // leaning: seen from above and from the side
                        pa = wa;
                        py = wy;
                        pb = wb;
                    }
                }
            return s;
        }

        // A radio mast, red and white, held by wires.
        private void Mast(float foot)
        {
            const float High = 71f, Section = 71f / 6f;
            float ground = -Over;
            for (int k = 0; k < 6; k++)
            {
                float y0 = k == 0 ? foot : ground + k * Section, y1 = ground + (k + 1) * Section;
                Tint t = k % 2 == 0 ? Tint.Red : Tint.White;
                if (far)
                {
                    Bar(0f, y0, 0f, 0f, y1, 0f, 0.9f, t);
                    continue;
                }
                const float w = 0.6f;
                for (int i = 0; i < 4; i++) Bar((i == 0 || i == 3 ? w : -w), y0, i < 2 ? w : -w, i == 0 || i == 3 ? w : -w, y1, i < 2 ? w : -w, 0.13f, t);
                const int steps = 6;
                for (int j = 0; j < steps; j++)
                    for (int side = 0; side < 4; side++)
                    {
                        float na = side == 1 ? -1f : side == 3 ? 1f : 0f, nb = side == 0 ? 1f : side == 2 ? -1f : 0f, ta = -nb, tb = na, z = (j + side) % 2 == 0 ? 1f : -1f;
                        float ya = ground + (k + (float)j / steps) * Section, yb = ya + Section / steps;
                        Lath((na - z * ta) * w, ya, (nb - z * tb) * w, (na + z * ta) * w, yb, (nb + z * tb) * w, 0.08f, na, 0f, nb, t);
                    }
            }
            Bar(0f, ground + High, 0f, 0f, ground + High + 3f, 0f, far ? 0.4f : 0.1f, Tint.White);
            foreach (float y in new[] { High + 3f, 0.62f * High, 0.31f * High }) Glow(AtNight.Reds, 0f, ground + y, y > High ? 0f : 0.7f);
            if (far) return;
            Solid(new Box(0f, 0f, 0.9f, 0.9f), foot, ground + High);
            for (int k = 0; k < 3; k++)
            {
                double t = 2.0 * Math.PI * (k + 0.25) / 3;
                float ca = (float)Math.Cos(t), cb = (float)Math.Sin(t), a = 27f * ca, b = 27f * cb, y = On(a, b);
                Chest(new Box(a, b, 0.7f, 0.7f), y - 0.8f, y + 0.5f, Tint.Cream);
                foreach (float h in new[] { 0.33f, 0.64f, 0.95f }) Lath(0.6f * ca, ground + h * High, 0.6f * cb, a, y + 0.5f, b, 0.045f, -cb * 0.7071f, 0.7071f, ca * 0.7071f, Tint.Dark);
            }
            for (int k = 0; k < 5; k++)          // dishes and drums
            {
                double t = 6.2832 * Grain(k, 1, 3);
                float ca = (float)Math.Cos(t), cb = (float)Math.Sin(t), y = ground + High * (0.42f + 0.11f * k), r = 0.45f + 0.55f * Grain(k, 2, 3);
                Tube(0.75f * ca, y, 0.75f * cb, (0.95f + 0.5f * r) * ca, y, (0.95f + 0.5f * r) * cb, r, 10, Tint.White, true);
            }
            Block(new Box(2.7f, -2.3f, 1.2f, 1.4f), foot, 2.5f, Part.SheetWhite, 4f, true);
            Around(Kinds.Wire, new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth), 1.6f);
        }

        // ---- ports -----------------------------------------------------------------------------------------------------------------------------------------------

        // A deck level with the land behind it, its front (and most of its sides) walls in the sea.
        private Stood Quay(Villages.House h, Villages.Square square, int k)
        {
            Set(h, square, h.Floor);
            Box box = Whole;
            const float Down = -17f;
            flat = 0f;
            lying = true;
            Deck(box, 0f, Part.Slabs, 9f);
            lying = false;
            P(-box.HA, 0f, -box.HB, 0);
            P(box.HA, 0f, -box.HB, 1);
            P(box.HA, 0f, box.HB, 2);
            P(-box.HA, 0f, box.HB, 3);
            Hard();
            Solid(box, Down, 0f);
            foreach (int side in new[] { 0, 1, 3 })
            {
                float l = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(Part.Slabs, box, side, 0f, l, Down, 0f, 0f, l / 9f, Down / 9f, 0f, 0f);
            }
            Chest(new Box(0f, box.HB - 0.3f, box.HA, 0.3f), -0.8f, 0.3f, Tint.Yellow);
            if (!far)
            {
                foreach (float b in new[] { box.HB - 4.5f, box.HB - 34f }) Chest(new Box(0f, b, box.HA - 2f, 0.07f), -0.1f, 0.1f, Tint.Dark);       // the cranes' rails
                Dye = Tint.Yellow;
                lying = true;
                foreach (float b in new[] { box.HB - 6.5f, box.HB - 36f }) Lid(new Box(0f, b, box.HA - 2f, 0.11f), 0.05f);
                lying = false;
                int n = (int)(2f * box.HA / 12f);
                for (int i = 0; i < n; i++)
                {
                    float a = -box.HA + (i + 0.5f) * 2f * box.HA / n;
                    Chest(new Box(a, box.HB + 0.3f, 0.7f, 0.3f), -3.4f, -0.2f, Tint.Dark);
                    if (i % 2 == 0) continue;
                    Tub(a, box.HB - 1.4f, 0.28f, 0f, 0.5f, 8, Tint.Dark);
                    Tub(a, box.HB - 1.4f, 0.28f, 0.5f, 0.68f, 8, Tint.Dark, false, 0.46f);
                    Round(a, box.HB - 1.4f, 0.46f, 0.68f, 8, Part.Paint, 1f, Tint.Dark);
                }
                int lamps = Math.Max(2, (int)(2f * box.HA / 62f));
                for (int i = 0; i < lamps; i++)
                    foreach (float b in new[] { box.HB - 44f, -box.HB + 40f })
                    {
                        float a = -box.HA + (i + 0.5f) * 2f * box.HA / lamps;
                        for (int t = 0; t < 5; t++)          // in one of the ways between the stacks
                            if (!Blocked(a, b - 2f * t, 1.5f))
                            {
                                Flood(a, b - 2f * t, 21f, 27f);
                                break;
                            }
                    }
            }
            flat = float.NegativeInfinity;
            return new Stood { House = k, Floor = h.Floor, Low = h.Low, High = h.Floor, Eaves = h.Floor };
        }

        // ---- dams -----------------------------------------------------------------------------------------------------------------------------------------------

        private const float Crest = 14f, Stone = 6f;         // m of the dam's top from the lake's side to the other (dams.THICK); of one picture of its stones

        // A wall across the valley, its floor the road on its crest: upright on the lake's side (the back), falling 1 in 1 on the other. It goes 3 m into the
        // river's bed; what of it lies in the banks the ground hides. Seen from so far that there may be no ground in memory.
        private Stood Dam(Villages.House h, Villages.Square square, int k)
        {
            Set(h, square, h.Floor);
            float half = 0.5f * h.Width, deep = h.Depth - Crest, lake = -0.5f * h.Depth, edge = lake + Crest, toe = 0.5f * h.Depth, own = 0.5f * Math.Min(h.LotWidth, h.Width);
            float spill = 0.5f * Math.Max(9f, Math.Min(27f, 5f + 2.3f * (float)Math.Sqrt(Math.Max(h.LotDepth, 0f)))), slope = deep * 1.4142f;
            // The water runs down where the river is (m along the crest from its middle), the power house on the side with more room.
            float room = Math.Max(0f, own - spill - 30f), river = Math.Max(-room, Math.Min(room, h.Setback));
            int bays = Math.Max(2, (int)Math.Round(2f * half / 30f));
            float bay = 2f * half / bays;
            for (int i = 0; i < bays; i++)
            {
                float a0 = -half + i * bay, a1 = a0 + bay, u0 = a0 / Stone, u1 = a1 / Stone;
                P(a0, -deep, lake, 0);
                P(a1, -deep, lake, 1);
                P(a1, 0f, lake, 2);
                P(a0, 0f, lake, 3);
                Hard();
                Face(Part.Base, u0, -deep / Stone, u1, 0f);
                P(a0, 0f, lake, 0);
                P(a1, 0f, lake, 1);
                P(a1, 0f, edge, 2);
                P(a0, 0f, edge, 3);
                Hard();
                Face(Part.Slabs, a0 / 9f, 0f, a1 / 9f, Crest / 9f);
                P(a1, -deep, toe, 0);
                P(a0, -deep, toe, 1);
                P(a0, 0f, edge, 2);
                P(a1, 0f, edge, 3);
                Hard();
                Face(Part.Base, -u1, -slope / Stone, -u0, 0f);
            }
            foreach (float s in new[] { -1f, 1f })
            {
                Corners(s * half, -deep, lake, s * half, -deep, toe, s * half, 0f, edge, s * half, 0f, lake);
                Towards(s, 0f, 0f);
                Face(Part.Base, lake / Stone, -deep / Stone, toe / Stone, -deep / Stone, edge / Stone, 0f, lake / Stone, 0f);
            }
            for (int i = 1; i < bays; i++)
            {
                float a = -half + i * bay;
                if (Math.Abs(a - river) > spill + 4f) Rib(a, 1.3f, 1.5f, edge, deep);
            }
            foreach (float s in new[] { -1f, 1f }) Rib(river + s * (spill + 1.4f), 1.4f, 3f, edge, deep);
            ox += river * cos;
            oz -= river * sin;
            Spillway(spill, edge, deep);
            ox -= river * cos;
            oz += river * sin;

            foreach (float b in new[] { lake + 0.55f, edge - 0.55f })
            {
                Box wall = new Box(0f, b, half, 0.55f);
                Block(wall, -0.2f, 1.25f, Part.Base, 3f, true);
                if (far) continue;
                int n = (int)(2f * own / 3.4f);
                for (int i = 0; i < n; i++) Block(new Box(-own + (i + 0.5f) * 2f * own / n, b, 0.9f, 0.55f), 1.25f, 2.15f, Part.Base, 3f, false);
            }
            // Towers on the lake's side: at both ends and where the water is taken in.
            float side = river > 1f ? -1f : river < -1f ? 1f : h.Luck < 0.5f ? 1f : -1f, intake = river + side * (spill + 20f);
            foreach (float s in new[] { -1f, 1f }) Keep(new Box(s * (own - 7f), lake - 1f, 4.6f, 4.6f), -Math.Min(deep, 26f), 12f, true);
            Keep(new Box(intake, lake - 2.5f, 5.2f, 4.2f), -deep, 7f, false);
            ox += river * cos;
            oz -= river * sin;
            Works(side, spill, edge, toe, deep);
            ox -= river * cos;
            oz += river * sin;
            if (!far)
            {
                flat = 0f;
                int n = Math.Max(2, (int)(2f * own / 30f));
                for (int i = 0; i < n; i++)
                {
                    float a = -own + (i + 0.5f) * 2f * own / n;
                    Lantern(a, edge - 1.5f, 4.6f, 0f);
                    Sheet(new Box(a, lake + 0.5f * Crest, 6.6f, 6.6f), 20f, Fine(false) + 0.06f, Part.Slabs, 1f, true);
                }
                flat = float.NegativeInfinity;
            }
            return new Stood { House = k, Floor = h.Floor, Low = h.Low, High = h.Floor, Eaves = h.Floor + 2f };
        }

        // A beam of stone up the outer face, `proud` m out of it.
        private void Rib(float a, float half, float proud, float edge, float deep)
        {
            float up = 0.7071f * proud, l = deep * 1.4142f, top = Math.Min(0f, -0.4f);
            float b0 = edge - top, y1 = -deep, b1 = edge + deep;         // on the face: b = edge - y
            P(a + half, y1 + up, b1 + up, 0);
            P(a - half, y1 + up, b1 + up, 1);
            P(a - half, top + up, b0 + up, 2);
            P(a + half, top + up, b0 + up, 3);
            Hard();
            Face(Part.Base, 0f, -l / Stone, 2f * half / Stone, 0f);
            foreach (float s in new[] { -1f, 1f })
            {
                Corners(a + s * half, y1, b1, a + s * half, y1 + up, b1 + up, a + s * half, top + up, b0 + up, a + s * half, top, b0);
                Towards(s, 0f, 0f);
                Face(Part.Base, 0f, 0f, proud / Stone, 0f, proud / Stone, l / Stone, 0f, l / Stone);
            }
            P(a - half, top, b0, 0);
            P(a - half, top + up, b0 + up, 1);
            P(a + half, top + up, b0 + up, 2);
            P(a + half, top, b0, 3);
            Corners(a - half, top, b0, a + half, top, b0, a + half, top + up, b0 + up, a - half, top + up, b0 + up);
            Towards(0f, 1f, -1f);
            Face(Part.Base, 0f, 0f, 2f * half / Stone, proud / Stone);
        }

        // Three openings under the crest and the water that runs down from them.
        private void Spillway(float half, float edge, float deep)
        {
            const float Sill = -5.2f;
            int gates = Math.Max(2, (int)Math.Round(2f * half / 5f));
            float wide = 2f * half / gates;
            // A box in front of the face for the openings: its front stands upright from the sill to the crest.
            float front = edge - Sill;
            P(half, Sill, front, 0);
            P(-half, Sill, front, 1);
            P(-half, 0f, front, 2);
            P(half, 0f, front, 3);
            Hard();
            Face(Part.Base, 0f, 0f, 2f * half / Stone, -Sill / Stone);
            P(-half, 0f, edge, 0);
            P(half, 0f, edge, 1);
            P(half, 0f, front, 2);
            P(-half, 0f, front, 3);
            Hard();
            Face(Part.Slabs, 0f, 0f, 2f * half / 9f, -Sill / 9f);
            foreach (float s in new[] { -1f, 1f })
            {
                Corners(s * half, Sill, front, s * half, 0f, edge, s * half, 0f, front, s * half, 0f, front);
                Towards(s, 0f, 0f);
                Face(Part.Base, 0f, 0f, 0.8f, 0.8f);
            }
            for (int i = 0; i < gates; i++)
            {
                float a = -half + (i + 0.5f) * wide, w = 0.5f * wide - 0.55f;
                Dye = Tint.Dark;
                P(a + w, Sill + 0.1f, front + 0.05f, 0);
                P(a - w, Sill + 0.1f, front + 0.05f, 1);
                P(a - w, -1.5f, front + 0.05f, 2);
                P(a + w, -1.5f, front + 0.05f, 3);
                Flat();
                const int strips = 3;
                for (int t = 0; t < (far ? 1 : strips); t++)      // the water in strips, some whiter than others
                {
                    float a0 = a - (far ? 0.5f * wide : w) + 2f * (far ? 0.5f * wide : w) * t / (far ? 1 : strips), a1 = a0 + 2f * (far ? 0.5f * wide : w) / (far ? 1 : strips);
                    Dye = far || (t + i) % 3 != 1 ? Tint.Foam : Tint.White;
                    float up = 0.3f + 0.12f * ((t + i) % 2), y0 = -deep, y1 = Sill + 0.2f;
                    P(a1, y0 + up, edge - y0 + up, 0);
                    P(a0, y0 + up, edge - y0 + up, 1);
                    P(a0, y1 + up, edge - y1 + up, 2);
                    P(a1, y1 + up, edge - y1 + up, 3);
                    Flat();
                }
            }
            if (far) return;
            foreach (float s in new[] { -0.5f, 0.5f }) Vent(s * half, -deep + 1.5f, edge + deep + 3f, Smoke.Spray + 5f);
            foreach (float b in new[] { front - 0.3f }) Block(new Box(0f, b, half, 0.3f), 0f, 1.1f, Part.Base, 3f, true);
        }

        // A square tower with a parapet, or a roof.
        private void Keep(Box box, float y0, float y1, bool roof)
        {
            for (int side = 0; side < 4; side++)
            {
                float l = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(Part.Base, box, side, 0f, l, y0, y1, 0f, l / Stone, y0 / Stone, y1 / Stone, 0f);
            }
            Solid(box, y0, y1 + 1.2f);
            Box top = new Box(box.A, box.B, box.HA + 0.55f, box.HB + 0.55f);
            Block(top, y1 - 1.1f, y1, Part.Base, 3f, true);
            Level(top, y1 - 1.1f, false, Part.Base, 3f);
            if (roof) Hip(new Box(box.A, box.B, box.HA - 0.1f, box.HB - 0.1f), y1 + 0.2f, 1.05f, 0.5f, 99f, Part.Tiles, Part.Tiles);
            if (far) return;
            for (int side = 0; side < 4; side++)
            {
                float l = side % 2 == 0 ? 2f * top.HA : 2f * top.HB;
                int n = Math.Max(2, (int)(l / 2.2f));
                for (int k = 0; k < n; k++)
                {
                    At(top, side, (k + 0.5f) * l / n, -0.3f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                    if (!roof) Block(new Box(a, b, side % 2 == 0 ? 0.55f : 0.3f, side % 2 == 0 ? 0.3f : 0.55f), y1, y1 + 1f, Part.Base, 3f, false);
                }
                At(box, side, 0f, 0f, out float pa, out float pb, out float qa, out float qb, out float ra, out float rb);
                float middle = side % 2 == 0 ? box.HA : box.HB;
                Window(box, side, middle, y1 - 4.4f, 0.9f, 1.9f, false);
                if (y1 > 9f) Window(box, side, middle, y1 - 8.8f, 0.9f, 1.9f, false);
            }
        }

        // The house of the turbines at the foot, on the side where the bank leaves room, and the tubes that feed them.
        private void Works(float side, float spill, float edge, float toe, float deep)
        {
            const float HA = 17f, HB = 7f;
            float floor = 0f, a = 0f, b = 0f, best = float.MaxValue;
            foreach (float s in new[] { side, -side })
            {
                float at = s * (spill + 4f + HA), y = -deep + 6f, bed = float.MinValue;
                for (int i = -1; i <= 1; i++)
                for (int j = 0; j <= 2; j++)
                {
                    float g = Local(at + i * HA, toe - 6f + j * HB);
                    if (!float.IsNaN(g)) bed = Math.Max(bed, g);
                }
                y = Math.Max(y, bed + 0.3f);
                if (y >= best) continue;
                best = floor = y;
                a = at;
            }
            if (floor > -0.45f * deep - 6f) return;      // the banks are too near
            b = edge - floor + HB - 3f;                   // its back in the dam
            Box box = new Box(a, b, HA, HB);
            float foot = Math.Max(floor - 14f, -deep - 1f), top = floor + 10.5f;
            for (int k = 0; k < 4; k++)
            {
                float l = k % 2 == 0 ? 2f * HA : 2f * HB;
                Strip(Part.Base, box, k, 0f, l, foot, top, 0f, l / 3f, foot / 3f, top / 3f, 0f);
            }
            Solid(box, foot, top);
            Gable(box, top, 0.45f, true, 0.6f, 0.4f, Part.Tiles, Part.Base);
            foreach (float s in new[] { -0.5f, 0.5f })
            {
                float at = a + s * HA, y0 = -0.34f * deep, y1 = floor + 6f, r = 1.5f, up = 1.1f;
                if (y1 < y0 - 4f) Tube(at, y0 + up, edge - y0 + up, at, y1 + up, edge - y1 + up, r, far ? 6 : 12, Tint.Steel);
                if (!far && y1 < y0 - 4f) Block(new Box(at, edge - y0 + 0.6f, 2.2f, 2f), y0 - 2f, y0 + 3.4f, Part.Base, 3f, true);
            }
            if (far) return;
            for (int k = 0; k < 5; k++) Window(box, 0, (k + 0.5f) * 2f * HA / 5f, floor + 2.6f, 2f, 5f, false);
            for (int k = 1; k < 4; k += 2) Window(box, k, HB, floor + 2.6f, 2f, 5f, false);
            flat = floor;
            Lantern(a - HA - 1.5f, b + HB + 1f, 4f, 0f);
            Lantern(a + HA + 1.5f, b + HB + 1f, 4f, 0f);
            flat = float.NegativeInfinity;
        }
    }
}
