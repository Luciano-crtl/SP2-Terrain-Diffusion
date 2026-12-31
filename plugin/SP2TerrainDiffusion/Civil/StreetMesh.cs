using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What stands beside a stretch of road where people live (Streets): pavements with their kerb, zebra crossings, lamp posts, poles with wires, and the
    // light the lamps throw on the ground at night.
    internal sealed partial class RoadMesh
    {
        public const int Metal = 0, Wood = 1, StreetParts = 2;

        // Posts and wires, seen from nearby only.
        public readonly List<float> PostVertices = new List<float>();
        public readonly List<int>[] PostTriangles = { new List<int>(), new List<int>() };
        // Pools of light: places and uv (0..1 across each).
        public readonly List<float> PoolVertices = new List<float>(), PoolUvs = new List<float>();
        public readonly List<int> PoolTriangles = new List<int>();
        // The lamps: x, y, z from the stretch's middle, and which post of the road.
        public readonly List<float> Lamps = new List<float>();
        public float WalkLength;

        private void Street(Row[] rows, bool[] open)
        {
            if (way.Walks.Count > 0)
            {
                foreach (int side in new[] { -1, 1 }) Pavement(rows, open, side);
                Crossings();
            }
            if (way.Main) Stops();
            for (int k = 0; k < way.Posts.Count; k++)
            {
                Streets.Post p = way.Posts[k];
                if (p.S < chunk.From || p.S >= chunk.To || line.OpenAt(p.S)) continue;
                if (p.Wood) Pole(p);
                else LampPost(p);
            }
        }

        // ---- pavements ---------------------------------------------------------------------------------------------------------------------------------------

        private bool Walked(float s, int side)
        {
            foreach (Streets.Walk w in way.Walks)
                if (w.Side == side && s > w.From && s < w.To) return true;
            return false;
        }

        // Between two rows.
        private bool Paved(Row a, Row b, bool open, int side)
        {
            if (open || !Walked(0.5f * (a.S + b.S), side) || AtMouth(a, b, side)) return false;
            foreach (Meeting m in meets)
                if (FromEnd(m, 0.5f * (a.S + b.S), way.Length) < 0f) return false;
            return true;
        }

        private void Pavement(Row[] rows, bool[] open, int side)
        {
            bool before = false;
            for (int r = 0; r + 1 < rows.Length; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                bool now = Paved(a, b, open[r], side);
                if (!now)
                {
                    before = false;
                    continue;
                }
                int n = Math.Max(1, (int)Math.Ceiling((b.S - a.S) / 5f));
                float[] last = Across(a, b, 0f, side);
                if (last == null) continue;
                if (!before && a.S > chunk.From + 0.01f) End(last, side, false);
                for (int k = 1; k <= n; k++)
                {
                    float[] next = Across(a, b, (float)k / n, side);
                    if (next == null) break;
                    // The ground between may be higher.
                    float mx = 0.25f * (last[0] + last[3] + next[0] + next[3]), mz = 0.25f * (last[2] + last[5] + next[2] + next[5]);
                    float s0 = a.S + (b.S - a.S) * (k - 1) / n, s1 = a.S + (b.S - a.S) * k / n;
                    Slab(last, next, s0, s1, side);
                    WalkLength += s1 - s0;
                    last = next;
                }
                before = true;
                bool goes = r + 2 < rows.Length ? Paved(rows[r + 1], rows[r + 2], open[r + 1], side) : b.S > chunk.To - 0.01f && b.S < way.Length - 0.01f;
                if (!goes) End(last, side, true);
            }
        }

        // The kerb and the outer edge of the pavement there: 2 places (the kerb's top, the outer edge), then the road's height and the ground's outside.
        private float[] Across(Row a, Row b, float t, int side)
        {
            int ka = side < 0 ? 0 : a.P.Length - 4, kb = side < 0 ? 0 : b.P.Length - 4;
            float x = a.P[ka] + (b.P[kb] - a.P[ka]) * t, y = a.P[ka + 1] + (b.P[kb + 1] - a.P[ka + 1]) * t, z = a.P[ka + 2] + (b.P[kb + 2] - a.P[ka + 2]) * t, s = a.S + (b.S - a.S) * t;
            float dx = a.Dx + (b.Dx - a.Dx) * t, dz = a.Dz + (b.Dz - a.Dz) * t, ox = x + side * Streets.Wide * dz, oz = z - side * Streets.Wide * dx;
            // Round the corner into the other street.
            foreach (Meeting m in meets)
            {
                float f = m.Joint.Flare, d = m.Joint.Corner - Math.Max(m.Start ? s : way.Length - s, m.Joint.Least);
                if (m.On == null || m.GoesOn || d <= 0f) continue;
                float shrink = (f - Streets.Wide) / f, across = way.Half + f - shrink * (float)Math.Sqrt(Math.Max(f * f - d * d, 0f)), along = m.Joint.Corner - shrink * d;
                way.At(m.Start ? along : way.Length - along, out double cx, out double cz, out float plan, out float tx, out float tz);
                ox = (float)(cx + side * across * tz - chunk.X);
                oz = (float)(cz - side * across * tx - chunk.Z);
            }
            float high = ground.Highest(chunk.X + ox, chunk.Z + oz), low = ground.Lowest(chunk.X + ox, chunk.Z + oz), half = ground.Highest(chunk.X + 0.5 * (x + ox), chunk.Z + 0.5 * (z + oz));
            if (float.IsNaN(high)) return null;
            high -= chunk.Y;
            low -= chunk.Y;
            float top = y + Streets.Curb, outer = Math.Max(top + 0.02f, high + 0.05f);
            if (!float.IsNaN(half)) outer = Math.Max(outer, 2f * (half - chunk.Y + 0.05f) - top);
            outer = Math.Min(outer, top + 1.1f);
            return new[] { x, top, z, ox, outer, oz, y, low };
        }

        private void Slab(float[] a, float[] b, float s0, float s1, int side)
        {
            float u = (float)Math.Sqrt((a[3] - a[0]) * (a[3] - a[0]) + (a[5] - a[2]) * (a[5] - a[2]));
            bool turned = side > 0;
            Four(Concrete, new[] { a[0], a[6] - 0.05f, a[2], a[0], a[1], a[2], b[0], b[6] - 0.05f, b[2], b[0], b[1], b[2] }, s0, s1, 0f, turned);        // the kerb
            Four(Concrete, new[] { a[0], a[1], a[2], a[3], a[4], a[5], b[0], b[1], b[2], b[3], b[4], b[5] }, s0, s1, 0.2f, turned);
            float da = Math.Min(a[7] - 0.4f, a[4] - 0.3f), db = Math.Min(b[7] - 0.4f, b[4] - 0.3f);
            Four(Concrete, new[] { a[3], a[4], a[5], a[3], da, a[5], b[3], b[4], b[5], b[3], db, b[5] }, s0, s1, 0.2f + u, turned);
            // For the wheels the kerb is a short slope.
            const float r = 0.2f;
            float[] ia = { a[0] + r * (a[3] - a[0]), a[1] + r * (a[4] - a[1]), a[2] + r * (a[5] - a[2]) }, ib = { b[0] + r * (b[3] - b[0]), b[1] + r * (b[4] - b[1]), b[2] + r * (b[5] - b[2]) };
            Four(-1, new[] { a[0], a[6], a[2], ia[0], ia[1], ia[2], b[0], b[6], b[2], ib[0], ib[1], ib[2] }, 0f, 0f, 0f, turned);
            Four(-1, new[] { ia[0], ia[1], ia[2], a[3], a[4], a[5], ib[0], ib[1], ib[2], b[3], b[4], b[5] }, 0f, 0f, 0f, turned);
        }

        private void End(float[] a, int side, bool far)
        {
            Four(Concrete, new[] { a[0], a[6] - 0.05f, a[2], a[0], a[1], a[2], a[3], Math.Min(a[7], a[4]) - 0.3f, a[5], a[3], a[4], a[5] }, 0f, Streets.Wide, 0f, side > 0 == far);
        }

        // ---- lines across the road --------------------------------------------------------------------------------------------------------------------------------

        private const float StopAt = 6f;      // m from the middle of the rails

        // Before a level crossing: the line where one stops, over the half of the road that drives to the rails.
        private void Stops()
        {
            foreach (Meeting m in meets)
            {
                if (m.On == null || !m.Joint.Through.Rail || m.Joint.Merge) continue;
                float at = m.Start ? StopAt : way.Length - StopAt;
                if (at - 0.25f < chunk.From || at + 0.25f >= chunk.To) continue;
                float mid = 0.5f * way.Half, side = m.Start ? -mid : mid;      // off: to the right of the way from its start; one drives on the right
                Bar(at - 0.2f, at + 0.2f, side, mid - 0.3f);
            }
        }

        private void Crossings()
        {
            if (!way.Main) return;
            // Across the end of a street that joins another.
            foreach (Meeting m in meets)
            {
                float at = m.Start ? m.Joint.Edge + 2.3f : way.Length - m.Joint.Edge - 2.3f;
                if (m.On == null || at < chunk.From || at >= chunk.To || !Walked(at, -1) || !Walked(at, 1)) continue;
                Zebra(at - 1.25f, at + 1.25f, way.Half + 0.7f);
            }
            // Across the street itself, beside some of those that run in.
            foreach (RoadNet.Mouth m in way.Mouths)
            {
                float at = m.From - 2.2f;
                if (at - 2f < chunk.From || at + 2f > chunk.To || line.OpenAt(at) || !Walked(at, -1) || !Walked(at, 1) || Water.RiverCurrent.Hash((int)m.From, (int)way.X[0], 431) > 0.65f) continue;
                bool other = false;
                foreach (RoadNet.Mouth o in way.Mouths) other |= at > o.From - 2f && at < o.To + 2f;
                if (!other) Zebra(at - 1.4f, at + 1.4f, way.Half - 0.3f);
            }
        }

        private void Zebra(float s0, float s1, float half)
        {
            int n = (int)(half * 2f / 1.05f);
            for (int k = 0; k < n; k++)
            {
                Bar(s0, s1, (k + 0.5f - 0.5f * n) * 1.05f, 0.27f);
            }
        }

        // A white bar on the road, `half` m to both sides of `mid` m right of its middle.
        private void Bar(float s0, float s1, float mid, float half)
        {
            float[] v = new float[12];
            for (int c = 0; c < 4; c++)
            {
                float s = c < 2 ? s0 : s1, off = mid + (c % 2 == 0 ? -half : half);
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                x += off * dz;
                z -= off * dx;
                v[3 * c] = (float)(x - chunk.X);
                v[3 * c + 1] = Height(line, meets, x, z, s) - chunk.Y + 0.03f;
                v[3 * c + 2] = (float)(z - chunk.Z);
            }
            Four(White, v, s0, s1, mid, true);
        }

        // ---- posts ------------------------------------------------------------------------------------------------------------------------------------------------

        // Height of what one stands on `off` m to the right of the road's middle.
        private float Floor(float s, float off, double x, double z)
        {
            float half = way.Half, road = Height(line, meets, x, z, s);
            if (Math.Abs(off) <= half) return road;
            float g = ground.Highest(x, z);
            if (float.IsNaN(g)) return road;
            if (Math.Abs(off) < half + Streets.Wide && Walked(s, off < 0f ? -1 : 1)) return Math.Max(road + Streets.Curb, g + 0.05f);
            return Math.Abs(off) < half + Ramp ? Math.Max(g, road - Drop) : g;
        }

        private void LampPost(Streets.Post p)
        {
            Streets.Foot(way, p, out double x, out double z, out float plan, out float dx, out float dz);
            float y = Floor(p.S, p.Side * (way.Half + Streets.LampOff), x, z) - chunk.Y, px = (float)(x - chunk.X), pz = (float)(z - chunk.Z), tx = -p.Side * dz, tz = p.Side * dx;     // t: to the road
            float arm = p.High ? Streets.MastArm : Streets.LampArm, top = y + (p.High ? Streets.MastHigh : Streets.LampHigh), hx = px + arm * tx, hz = pz + arm * tz;
            Beam(px, y - 0.2f, pz, px, y + 0.7f, pz, p.High ? 0.28f : 0.2f, Metal);
            Beam(px, y + 0.7f, pz, px, top - 0.5f, pz, p.High ? 0.17f : 0.11f, Metal);
            Beam(px, top - 0.5f, pz, hx - 0.4f * tx, top, hz - 0.4f * tz, 0.08f, Metal);
            Beam(hx - 0.45f * tx, top, hz - 0.45f * tz, hx + 0.3f * tx, top + 0.04f, hz + 0.3f * tz, 0.17f, Metal);
            Lamps.AddRange(new[] { hx, top - 0.26f, hz, way.Posts.IndexOf(p) });
            Pool(p.S, p.Side * (way.Half + Streets.LampOff - arm), p.High ? 18f : 13f);
        }

        // A wooden pole, its lamp over the road, its wires to the next.
        private void Pole(Streets.Post p)
        {
            Streets.Foot(way, p, out double x, out double z, out float plan, out float dx, out float dz);
            float y = Floor(p.S, p.Side * (way.Half + Streets.PoleOff), x, z) - chunk.Y, px = (float)(x - chunk.X), pz = (float)(z - chunk.Z), tx = -p.Side * dz, tz = p.Side * dx, top = y + Streets.PoleHigh;
            Beam(px, y - 0.6f, pz, px, top, pz, 0.2f, Wood);
            Beam(px - 0.85f * tx, top - 0.35f, pz - 0.85f * tz, px + 0.85f * tx, top - 0.35f, pz + 0.85f * tz, 0.11f, Wood);
            float hx = px + Streets.PoleArm * tx, hz = pz + Streets.PoleArm * tz, lamp = y + Streets.PoleLamp;
            Beam(px, lamp - 0.35f, pz, hx, lamp, hz, 0.05f, Metal);
            Beam(hx - 0.12f * tx, lamp, hz - 0.12f * tz, hx + 0.28f * tx, lamp, hz + 0.28f * tz, 0.16f, Metal);
            Lamps.AddRange(new[] { hx, lamp - 0.24f, hz, way.Posts.IndexOf(p) });
            Pool(p.S, p.Side * (way.Half + Streets.PoleOff - Streets.PoleArm), 11f);
            if (float.IsNaN(p.Next)) return;
            Streets.Post q = new Streets.Post { S = p.Next, Side = p.Side, Wood = true };
            Streets.Foot(way, q, out double nx, out double nz, out plan, out float ex, out float ez);
            float to = Floor(p.Next, q.Side * (way.Half + Streets.PoleOff), nx, nz) - chunk.Y + Streets.PoleHigh, qx = (float)(nx - chunk.X), qz = (float)(nz - chunk.Z), ux = -q.Side * ez, uz = q.Side * ex;
            foreach (float w in new[] { -0.75f, 0f, 0.75f })
            {
                const int parts = 6;
                float lx = px + w * tx, ly = top - 0.25f, lz = pz + w * tz;
                for (int k = 1; k <= parts; k++)
                {
                    float t = (float)k / parts, sag = 0.8f * 4f * t * (1f - t);
                    float mx = px + w * tx + (qx + w * ux - px - w * tx) * t, my = top - 0.25f + (to - top) * t - sag, mz = pz + w * tz + (qz + w * uz - pz - w * tz) * t;
                    Wire(lx, ly, lz, mx, my, mz);
                    lx = mx;
                    ly = my;
                    lz = mz;
                }
            }
        }

        private void Corner(float x, float y, float z)
        {
            PostVertices.Add(x);
            PostVertices.Add(y);
            PostVertices.Add(z);
        }

        // A square beam; its ends are open.
        private void Beam(float x0, float y0, float z0, float x1, float y1, float z1, float thick, int part)
        {
            float dx = x1 - x0, dy = y1 - y0, dz = z1 - z0, l = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (l < 1e-3f) return;
            dx /= l;
            dy /= l;
            dz /= l;
            float ux = dz, uz = -dx, h = 0.5f * thick, ul = (float)Math.Sqrt(ux * ux + uz * uz);
            if (ul < 0.05f)
            {
                ux = 1f;
                uz = 0f;
                ul = 1f;
            }
            ux /= ul;
            uz /= ul;
            float vx = dy * uz, vy = dz * ux - dx * uz, vz = -dy * ux;       // d x u
            for (int k = 0; k < 4; k++)
            {
                float a = k == 0 || k == 3 ? h : -h, b = k < 2 ? h : -h, c = k < 2 ? -h : h, d = k == 0 || k == 3 ? h : -h;   // this corner and the next, round the beam
                float ax = a * ux + b * vx, ay = b * vy, az = a * uz + b * vz, bx = c * ux + d * vx, by = d * vy, bz = c * uz + d * vz;
                int n = PostVertices.Count / 3;
                Corner(x0 + ax, y0 + ay, z0 + az);
                Corner(x1 + ax, y1 + ay, z1 + az);
                Corner(x1 + bx, y1 + by, z1 + bz);
                Corner(x0 + bx, y0 + by, z0 + bz);
                // Turned outwards.
                float ex = x1 - x0, ey = y1 - y0, ez = z1 - z0, fx = bx - ax, fy = by - ay, fz = bz - az;
                float nx = ey * fz - ez * fy, ny = ez * fx - ex * fz, nz = ex * fy - ey * fx;
                if (nx * (ax + bx) + ny * (ay + by) + nz * (az + bz) > 0f) Quad(PostTriangles[part], n, n + 1, n + 2, n + 3);
                else Quad(PostTriangles[part], n + 3, n + 2, n + 1, n);
            }
        }

        // Two crossed ribbons would be too much: one, seen from both sides.
        private void Wire(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            const float h = 0.02f;
            for (int turn = 0; turn < 2; turn++)
            {
                int n = PostVertices.Count / 3;
                Corner(x0, y0 - h, z0);
                Corner(x0, y0 + h, z0);
                Corner(x1, y1 + h, z1);
                Corner(x1, y1 - h, z1);
                if (turn == 0) Quad(PostTriangles[Metal], n, n + 1, n + 2, n + 3);
                else Quad(PostTriangles[Metal], n + 3, n + 2, n + 1, n);
            }
        }

        // The light on the ground under a lamp.
        private void Pool(float s, float off, float radius)
        {
            const int cells = 10;
            int n = PoolVertices.Count / 3;
            for (int i = 0; i <= cells; i++)
            for (int j = 0; j <= cells; j++)
            {
                float u = (float)i / cells, v = (float)j / cells, at = Math.Max(0f, Math.Min(way.Length, s + (2f * v - 1f) * radius)), o = off + (2f * u - 1f) * radius;
                way.At(at, out double x, out double z, out float plan, out float dx, out float dz);
                x += o * dz;
                z -= o * dx;
                PoolVertices.Add((float)(x - chunk.X));
                PoolVertices.Add(Floor(at, o, x, z) - chunk.Y + 0.07f);
                PoolVertices.Add((float)(z - chunk.Z));
                PoolUvs.Add(0.005f + 0.49f * u);       // the left half of the picture
                PoolUvs.Add(v);
            }
            for (int i = 0; i < cells; i++)
            for (int j = 0; j < cells; j++)
            {
                int k = n + i * (cells + 1) + j;
                Quad(PoolTriangles, k, k + 1, k + cells + 2, k + cells + 1);
            }
        }
    }
}
