using System;
using System.Collections.Generic;
using System.Linq;

namespace SP2TerrainDiffusion.Civil
{
    // A stretch of road as a mesh around its middle, and a plainer one for the wheels. Only numbers. The surface follows the planned heights, and goes
    // over the ground where that stands higher (beside rivers, whose banks the road must not cut); where the ground falls away under it, it is a bridge
    // with parapets and pillars. Where roads meet, both come to one height: the ending road widens into the side of the other, ends share a round place.
    internal sealed partial class RoadMesh
    {
        public const int Dark = 0, White = 1, Yellow = 2, Dirt = 3, Concrete = 4, Parts = 5;
        public const float Over = 0.12f, OverWater = 2.5f;   // m over the ground and over water at least
        private const float Bin = 5f, Beside = 480f, Climb = 0.08f;   // the ground is looked at every Bin m, so far past the ends that neighbours agree
        private const float Ramp = 0.9f, Drop = 0.4f, Deck = 2.5f;
        private const float Around = 16f, Blend = 24f;       // m around a meeting place whose ground counts for all; m over which a road comes to its height
        private const float Parapet = 0.8f, Edge = 0.35f, Pillars = 30f, High = 35f;   // m between the pillars, twice as many where they are higher than High

        public readonly List<float> Vertices = new List<float>(), Uvs = new List<float>();
        public readonly List<int>[] Triangles = Enumerable.Range(0, Parts).Select(k => new List<int>()).ToArray();
        public readonly List<float> WheelVertices = new List<float>();
        public readonly List<int> WheelTriangles = new List<int>();
        public float HighestLift, DeckLength;
        public int PillarCount;
        public bool Incomplete;                    // ground near its ends was not in memory

        private sealed class Ground
        {
            public Func<double, double, float> Lowest, Highest, Water;
        }

        // The heights of a road along a part of it.
        private sealed class Line
        {
            public RoadNet.Way Way;
            public float[] Lift, Low;              // per bin: how much over the plan; the lowest ground at its edges
            public float[] Foot;                   // the lowest ground where its sides go down
            public bool[] Open;                    // a bridge
            public float First;                    // m along the way of bin 0
            public bool Incomplete;

            public float Plain(float s)
            {
                Way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                return y + Read(Lift, (s - First) / Bin);
            }

            public float LowAt(float s) => Read(Low, (s - First) / Bin);

            public bool OpenAt(float s)
            {
                float at = (s - First) / Bin;
                return Open[Clamp((int)Math.Floor(at + 0.01f), Open.Length)] && Open[Clamp((int)Math.Ceiling(at - 0.01f), Open.Length)];
            }

            private static int Clamp(int k, int n) => Math.Max(0, Math.Min(n - 1, k));
        }

        // A meeting place as the stretch sees it: which end, the other road's heights or the common one.
        private sealed class Meeting
        {
            public RoadNet.Joint Joint;
            public bool Start;
            public Line On;                        // the road that goes on
            public Meeting[] OnMeets;
            public float Y;                        // of the round place
        }

        private RoadNet.Way way;
        private RoadNet.Chunk chunk;
        private Ground ground;
        private Line line;
        private Meeting[] meets;

        // water: its level, -infinity where there is none. lowest, highest: of the grounds in memory there (30 m and finer), NaN where it is not in
        // memory. Null when ground under the stretch is not there, or not levelled
        // for it yet (settled: it won't be; beside some rivers it stays far over the plan).
        public static RoadMesh Build(RoadNet net, RoadNet.Chunk c, Func<double, double, float> lowest, Func<double, double, float> highest, Func<double, double, float> water, bool settled = false)
        {
            RoadMesh m = new RoadMesh { way = net.Ways[c.Way], chunk = c, ground = new Ground { Lowest = lowest, Highest = highest, Water = water } };
            m.line = m.Look(m.way, c.From, c.To, true, !settled);
            if (m.line == null) return null;
            m.Incomplete = m.line.Incomplete;
            m.meets = m.Meetings(m.way, c.From, c.To, 0);
            m.Surface();
            return m;
        }

        // ---- heights -------------------------------------------------------------------------------------------------------------------------

        // must: the ground between the two has to be there (else null). levelled: null too when it stands far over the road nearly everywhere.
        private Line Look(RoadNet.Way way, float from, float to, bool must, bool levelled = false)
        {
            float first = Math.Max(0f, (float)Math.Floor((from - Beside) / Bin) * Bin), last = Math.Min(way.Length, to + Beside);
            int n = (int)Math.Ceiling((last - first) / Bin) + 1, inside = 0, high = 0;
            Line l = new Line { Way = way, First = first, Lift = new float[n], Low = new float[n], Foot = new float[n], Open = new bool[n] };
            float[] lift = l.Lift;
            for (int k = 0; k < n; k++)
            {
                float s = Math.Min(first + k * Bin, last);
                bool here = s >= from - Bin && s <= to + Bin;
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float top = float.NegativeInfinity, bottom = float.PositiveInfinity;
                for (int side = -2; side <= 2; side++)
                {
                    float off = side * 0.5f * (way.Half + 0.4f);
                    if (!Need(x + off * dz, z - off * dx, ref top, ref bottom))
                    {
                        if (here && must) return null;
                        l.Incomplete = true;
                    }
                }
                lift[k] = Math.Max(0f, top + Over - y);
                l.Low[k] = float.IsInfinity(bottom) ? y : bottom;
                foreach (int side in new[] { -1, 1 }) Need(x + side * (way.Half + Ramp + 0.3f) * dz, z - side * (way.Half + Ramp + 0.3f) * dx, ref top, ref bottom);
                l.Foot[k] = float.IsInfinity(bottom) ? y : bottom;
                if (!here) continue;
                inside++;
                if (lift[k] > 4f) high++;
            }
            if (levelled && high > inside * 2 / 3) return null;
            float[] foot = (float[])l.Foot.Clone();
            for (int k = 0; k < n; k++) l.Foot[k] = Math.Min(foot[k], Math.Min(foot[Math.Max(k - 1, 0)], foot[Math.Min(k + 1, n - 1)]));
            // At a meeting place the ground around it counts for every road there.
            Action<RoadNet.Joint, float> meet = (j, s) =>
            {
                if (j == null || s < first - 1f || s > last + 1f) return;
                float top = float.NegativeInfinity, bottom = 0f;
                for (int a = -2; a <= 2; a++)
                    for (int b = -2; b <= 2; b++)
                        if (a * a + b * b < 7) Need(j.X + a * 0.5 * Around, j.Z + b * 0.5 * Around, ref top, ref bottom);
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                int k = Math.Max(0, Math.Min(n - 1, (int)Math.Round((s - first) / Bin)));
                lift[k] = Math.Max(lift[k], top + Over - y);
            };
            meet(way.Start, 0f);
            meet(way.End, way.Length);
            foreach (RoadNet.Mouth m in way.Mouths) meet(m.Joint, m.Joint.At);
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
            // Bridges: where the ground is far under it, and over the short rises between.
            int since = -1000;
            for (int k = 0; k < n; k++)
            {
                float s = Math.Min(first + k * Bin, last);
                if (!(l.Plain(s) - l.Low[k] > Deck)) continue;
                if (k - since <= 5)
                    for (int j = since + 1; j < k; j++) l.Open[j] = true;
                l.Open[k] = true;
                since = k;
            }
            return l;
        }

        private bool Need(double x, double z, ref float top, ref float bottom)
        {
            float g = ground.Highest(x, z);
            if (float.IsNaN(g)) return false;
            float w = ground.Water(x, z);
            top = Math.Max(top, w > g - 0.05f ? w + OverWater - Over : g);
            bottom = Math.Min(bottom, ground.Lowest(x, z));
            return true;
        }

        private Meeting[] Meetings(RoadNet.Way of, float from, float to, int depth)
        {
            List<Meeting> all = new List<Meeting>();
            foreach (bool start in new[] { true, false })
            {
                RoadNet.Joint j = start ? of.Start : of.End;
                if (j == null || (start ? from : of.Length - to) > 60f) continue;
                Meeting m = new Meeting { Joint = j, Start = start };
                if (j.Through != null)
                {
                    m.On = Look(j.Through, j.At - 20f, j.At + 20f, false);
                    m.OnMeets = depth < 2 ? Meetings(j.Through, j.At - 20f, j.At + 20f, depth + 1) : new Meeting[0];
                }
                else
                {
                    m.Y = float.NegativeInfinity;
                    foreach (KeyValuePair<RoadNet.Way, bool> arm in j.Arms)
                    {
                        float s = arm.Value ? 0f : arm.Key.Length;
                        m.Y = Math.Max(m.Y, Look(arm.Key, s, s, false).Plain(s));
                    }
                }
                all.Add(m);
            }
            return all.ToArray();
        }

        // Height of the surface of a road at a place on it, s m along.
        private static float Height(Line l, Meeting[] meets, double x, double z, float s)
        {
            float y = l.Plain(s) - (l.Way.Main ? 0f : 0.03f);   // under the main road it joins
            foreach (Meeting m in meets)
            {
                if ((m.Start ? s : l.Way.Length - s) > 60f) continue;
                float off, to;
                if (m.On != null)
                {
                    m.Joint.Through.Project(x, z, m.Joint.At, 60f, out float at, out float right);
                    off = Math.Abs(right) - m.Joint.Through.Half;
                    if (off > 1f + Blend) continue;
                    to = Height(m.On, m.OnMeets, x, z, at);
                }
                else
                {
                    off = (float)Math.Sqrt((x - m.Joint.X) * (x - m.Joint.X) + (z - m.Joint.Z) * (z - m.Joint.Z)) - m.Joint.Radius;
                    to = m.Y;
                }
                float w = Math.Max(0f, Math.Min(1f, 1f - (off - 1f) / Blend));
                w = w * w * (3f - 2f * w);
                y += (to - (l.Way.Main ? 0.02f : 0.04f) - y) * w;
            }
            return y;
        }

        private static float Read(float[] bins, float at)
        {
            if (bins.Length == 1) return bins[0];
            int k = Math.Max(0, Math.Min(bins.Length - 2, (int)at));
            float t = Math.Max(0f, Math.Min(1f, at - k));
            return bins[k] + (bins[k + 1] - bins[k]) * t;
        }

        // ---- the mesh ------------------------------------------------------------------------------------------------------------------------

        private sealed class Row
        {
            public float S, Half, Low;
            public double X, Z;                    // of its middle
            public float Dx, Dz;
            public float[] P;                      // the columns: x, y, z, m across
            public bool Free;                      // no parapets: another road is here
        }

        // m from the end that the road still lies on the other (negative there), or on the round place.
        private static float FromEnd(Meeting m, float s, float length) => (m.Start ? s : length - s) - (m.On != null ? m.Joint.Edge : m.Joint.Radius);

        private float[] Rows()
        {
            // Every 10 m and where the dashes of the middle line end; closer where roads meet.
            SortedSet<float> special = new SortedSet<float> { chunk.From, chunk.To };
            Action<float> add = s =>
            {
                if (s > chunk.From + 0.4f && s < chunk.To - 0.4f) special.Add(s);
            };
            foreach (Meeting m in meets)
                foreach (float d in new[] { -0.6f, 0f, 1f, 2f, 3.5f, 5f, 7f, 10f, 14f, 18f, 22f, 26f })
                {
                    float s = d + (m.On != null ? m.Joint.Edge : m.Joint.Radius);
                    add(m.Start ? s : way.Length - s);
                }
            foreach (RoadNet.Mouth m in way.Mouths)
            {
                add(m.From);
                add(m.To);
            }
            List<float> all = special.ToList();
            for (float s = chunk.From; s < chunk.To - 0.5f; s += 10f)
                foreach (float t in new[] { s, s + 4f })
                    if ((way.Main || t == s) && t < chunk.To - 0.4f && !special.GetViewBetween(t - 0.4f, t + 0.4f).Any()) all.Add(t);
            all.Sort();
            List<float> rows = new List<float>();
            foreach (float s in all)
                if (rows.Count == 0 || s - rows[rows.Count - 1] > 0.05f) rows.Add(s);
                else if (s == chunk.To) rows[rows.Count - 1] = s;
            return rows.ToArray();
        }

        private Row Make(float s)
        {
            Row r = new Row { S = s, Half = way.Half, Low = Read(line.Foot, (s - line.First) / Bin) };
            way.At(s, out r.X, out r.Z, out float plan, out r.Dx, out r.Dz);
            HighestLift = Math.Max(HighestLift, Read(line.Lift, (s - line.First) / Bin));
            Meeting on = null;
            foreach (Meeting m in meets)
            {
                float d = FromEnd(m, s, way.Length), f = m.Joint.Flare;
                if (d < f + 1f) r.Free = true;
                if (m.On == null || d >= f) continue;
                on = m;
                d = f - Math.Max(d, 0f);
                r.Half = way.Half + f - (float)Math.Sqrt(Math.Max(f * f - d * d, 0f));
            }
            float h = r.Half;
            float[] across = way.Main ? new[] { -h, -h + 0.25f, -h + 0.4f, -0.08f, 0.08f, h - 0.4f, h - 0.25f, h } : new[] { -h, 0f, h };
            r.P = new float[4 * across.Length];
            for (int c = 0; c < across.Length; c++)
            {
                double x = r.X + across[c] * r.Dz, z = r.Z - across[c] * r.Dx;
                if (on != null)                    // not beyond the middle of the other road
                {
                    on.Joint.Through.Project(x, z, on.Joint.At, 60f, out float at, out float right);
                    if (right * on.Joint.Side < 0f)
                    {
                        on.Joint.Through.At(at, out x, out z, out plan, out float tx, out float tz);
                    }
                }
                r.P[4 * c] = (float)(x - chunk.X);
                r.P[4 * c + 1] = Height(line, meets, x, z, s) - chunk.Y;
                r.P[4 * c + 2] = (float)(z - chunk.Z);
                r.P[4 * c + 3] = across[c];
            }
            if (r.Half > way.Half || r.Free)       // wider than looked at
                foreach (int side in new[] { -1, 1 })
                    foreach (float a in new[] { -3f, 0f, 3f })
                    {
                        float top = 0f, o = side * (r.Half + Ramp);
                        Need(r.X + o * r.Dz + a * r.Dx, r.Z - o * r.Dx + a * r.Dz, ref top, ref r.Low);
                    }
            return r;
        }

        private void Surface()
        {
            Row[] rows = Rows().Select(Make).ToArray();
            int n = rows.Length, columns = rows[0].P.Length / 4, main = way.Main ? Dark : Dirt;
            foreach (Row r in rows)
                for (int c = 0; c < columns; c++) Point(r.P[4 * c], r.P[4 * c + 1], r.P[4 * c + 2], r.P[4 * c + 3], r.S);
            bool[] open = new bool[n];             // of the piece from row r on
            for (int r = 0; r + 1 < n; r++) open[r] = line.OpenAt(0.5f * (rows[r].S + rows[r + 1].S));
            for (int r = 0; r + 1 < n; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                float s = 0.5f * (a.S + b.S), nearest = 1000f;
                foreach (Meeting m in meets) nearest = Math.Min(nearest, FromEnd(m, s, way.Length));
                bool dash = way.Main && nearest > 3f && (s - chunk.From) % 10f < 4f, left = false, right = false;
                foreach (RoadNet.Mouth m in way.Mouths)
                {
                    if (s < m.From || s > m.To) continue;
                    left |= m.Side < 0f;
                    right |= m.Side > 0f;
                }
                for (int c = 0; c + 1 < columns; c++)
                {
                    bool line = c == 1 && !left || c == 5 && !right;
                    int part = !way.Main ? Dirt : line && nearest > 0f ? White : c == 3 && dash ? Yellow : Dark, k = r * columns + c;
                    Quad(Triangles[part], k, k + columns, k + columns + 1, k + 1);
                }
                Wheels(a, b, 0, columns - 1);
                if (open[r]) DeckLength += b.S - a.S;
                if (nearest < -0.5f) continue;     // on the other road: its sides are not seen
                foreach (int side in new[] { -1, 1 })
                {
                    bool rail = open[r] && !a.Free && !b.Free && !(side < 0 ? left : right);
                    bool first = rail && (r == 0 ? a.S < 0.01f : !open[r - 1] || rows[r - 1].Free || AtMouth(rows[r - 1], a, side));
                    bool last = rail && (r + 2 >= n ? b.S > way.Length - 0.01f : !open[r + 1] || rows[r + 2].Free || AtMouth(b, rows[r + 2], side));
                    if (!Paved(a, b, open[r], side)) Side(a, b, side, open[r], rail, first, last, main);
                }
                if (!open[r]) continue;
                Below(a, b);
                if (r == 0 ? a.S < 0.01f : !open[r - 1]) Abutment(a, false);
                if (r + 2 >= n ? b.S > way.Length - 0.01f : !open[r + 1]) Abutment(b, true);
            }
            if (chunk.From <= 0f && way.Start == null) End(rows[0], -1f, main);
            if (chunk.To >= way.Length && way.End == null) End(rows[n - 1], 1f, main);
            foreach (Meeting m in meets)
                if (m.On == null && m.Joint.Arms[0].Key == way && m.Joint.Arms[0].Value == m.Start && (m.Start ? chunk.From <= 0f : chunk.To >= way.Length)) Round(m);
            for (int k = (int)Math.Floor(chunk.From / Pillars) + 1; k * Pillars <= chunk.To; k++) Pillar(k);
            Street(rows, open);
        }

        private bool AtMouth(Row a, Row b, int side)
        {
            float s = 0.5f * (a.S + b.S);
            foreach (RoadNet.Mouth m in way.Mouths)
                if (m.Side * side > 0f && s >= m.From && s <= m.To) return true;
            return false;
        }

        private float Thick => way.Main ? 1.4f : 1f;

        // A place `out` m beyond the road's edge.
        private static void Beyond(Row r, int side, float further, out float x, out float y, out float z)
        {
            int k = side < 0 ? 0 : r.P.Length - 4;
            x = r.P[k] + side * further * r.Dz;
            y = r.P[k + 1];
            z = r.P[k + 2] - side * further * r.Dx;
        }

        // Beside the surface: out and down into the bed; or a bridge's side with its parapet.
        private void Side(Row a, Row b, int side, bool open, bool rail, bool first, bool last, int main)
        {
            if (!open)
            {
                bool wall = Math.Max(a.P[1] + chunk.Y - a.Low, b.P[1] + chunk.Y - b.Low) > 1f;
                Band(main, a, b, side, 0f, 0f, Ramp, -Drop, -Drop);
                Band(wall ? Concrete : main, a, b, side, Ramp, -Drop, Ramp, float.NaN, float.NaN);
                Band(-1, a, b, side, 0f, 0f, Ramp, -Drop, -Drop);
                return;
            }
            if (!rail)
            {
                Band(Concrete, a, b, side, 0f, 0f, Edge, 0f, 0f);
                Band(Concrete, a, b, side, Edge, 0f, Edge, -Thick, -Thick);
                Band(-1, a, b, side, 0f, 0f, Edge, 0f, 0f);
                return;
            }
            foreach (int part in new[] { Concrete, -1 })
            {
                Band(part, a, b, side, 0f, 0f, 0.06f, Parapet, Parapet);
                Band(part, a, b, side, 0.06f, Parapet, Edge, Parapet, Parapet);
                Band(part, a, b, side, Edge, Parapet, Edge, -Thick, -Thick);
            }
            if (first) Cap(a, side, false);
            if (last) Cap(b, side, true);
        }

        // A strip along the edge, from (out0, up0) to (out1, up1 at a, up2 at b); NaN: down into the ground. Turned up, or outwards where it goes down.
        private void Band(int part, Row a, Row b, int side, float out0, float up0, float out1, float up1, float up2)
        {
            float[] v = new float[12];
            for (int e = 0; e < 2; e++)
            {
                Row r = e == 0 ? a : b;
                Beyond(r, side, out0, out v[6 * e], out float y, out v[6 * e + 2]);
                v[6 * e + 1] = y + up0;
                Beyond(r, side, out1, out v[6 * e + 3], out y, out v[6 * e + 5]);
                float to = e == 0 ? up1 : up2;
                v[6 * e + 4] = float.IsNaN(to) ? Math.Min(y + up0 - 0.1f, r.Low - chunk.Y - 0.6f) : y + to;
            }
            Four(part, v, a.S, b.S, Math.Abs(up0) + Math.Abs(out0), side > 0);
        }

        // Corners: a's first and second, b's first and second.
        private void Four(int part, float[] v, float s0, float s1, float u, bool turned)
        {
            List<float> to = part < 0 ? WheelVertices : Vertices;
            int k = to.Count / 3;
            for (int c = 0; c < 4; c++)
            {
                float dx = v[3 * c] - v[6 * (c / 2)], dy = v[3 * c + 1] - v[6 * (c / 2) + 1], dz = v[3 * c + 2] - v[6 * (c / 2) + 2];
                if (part < 0)
                {
                    to.Add(v[3 * c]);
                    to.Add(v[3 * c + 1]);
                    to.Add(v[3 * c + 2]);
                }
                else Point(v[3 * c], v[3 * c + 1], v[3 * c + 2], u + (float)Math.Sqrt(dx * dx + dy * dy + dz * dz), c < 2 ? s0 : s1, part == Concrete);
            }
            List<int> into = part < 0 ? WheelTriangles : Triangles[part];
            if (turned) Quad(into, k, k + 2, k + 3, k + 1);
            else Quad(into, k + 1, k + 3, k + 2, k);
        }

        // The end of a parapet.
        private void Cap(Row r, int side, bool far)
        {
            Beyond(r, side, 0f, out float x0, out float y, out float z0);
            Beyond(r, side, Edge, out float x1, out y, out float z1);
            float[] v = { x0, y, z0, x0, y + Parapet, z0, x1, y, z1, x1, y + Parapet, z1 };
            foreach (int part in new[] { Concrete, -1 }) Four(part, v, 0f, Edge, 0f, side > 0 == far);
        }

        private void Below(Row a, Row b)
        {
            float[] v = new float[12];
            for (int e = 0; e < 2; e++)
                for (int side = 0; side < 2; side++)
                {
                    Beyond(e == 0 ? a : b, side == 0 ? -1 : 1, Edge, out v[6 * e + 3 * side], out float y, out v[6 * e + 3 * side + 2]);
                    v[6 * e + 3 * side + 1] = y - Thick;
                }
            Four(Concrete, v, a.S, b.S, 0f, false);
        }

        // The wall under a bridge's end, down into the ground; far: the bridge ends there, else it begins.
        private void Abutment(Row r, bool far)
        {
            Beyond(r, -1, Ramp, out float x0, out float y0, out float z0);
            Beyond(r, 1, Ramp, out float x1, out float y1, out float z1);
            float low = Math.Min(r.Low - chunk.Y - 0.6f, Math.Min(y0, y1) - Thick);
            float[] v = { x0, y0 - Drop, z0, x0, low, z0, x1, y1 - Drop, z1, x1, low, z1 };
            Four(Concrete, v, 0f, 2f * r.Half, 0f, far);
        }

        // Where nothing follows: down into the ground.
        private void End(Row r, float way, int main)
        {
            Beyond(r, -1, 0f, out float x0, out float y0, out float z0);
            Beyond(r, 1, 0f, out float x1, out float y1, out float z1);
            const float gentle = 3f;               // at airports it goes on inside the pavement
            float ox = way * gentle * r.Dx, oz = way * gentle * r.Dz, low = Math.Min(Math.Min(y0, y1) - Drop - 0.1f, r.Low - chunk.Y - 0.6f);
            float[] v = { x0, y0, z0, x0 + ox, y0 - Drop, z0 + oz, x1, y1, z1, x1 + ox, y1 - Drop, z1 + oz };
            Four(main, v, 0f, 2f * r.Half, 0f, way < 0f);
            Four(-1, v, 0f, 2f * r.Half, 0f, way < 0f);
            float[] w = { x0 + ox, y0 - Drop, z0 + oz, x0 + ox, low, z0 + oz, x1 + ox, y1 - Drop, z1 + oz, x1 + ox, low, z1 + oz };
            Four(main, w, 0f, 2f * r.Half, 0f, way < 0f);
        }

        // The round place where ends meet.
        private void Round(Meeting m)
        {
            const int sides = 24;
            float x = (float)(m.Joint.X - chunk.X), y = m.Y - chunk.Y, z = (float)(m.Joint.Z - chunk.Z);
            float low = Math.Min(y - Drop - 0.1f, line.LowAt(m.Start ? 0f : way.Length) - chunk.Y - 0.6f);
            int part = m.Joint.Main ? Dark : Dirt;
            foreach (int p in new[] { part, -1 })
            {
                List<float> to = p < 0 ? WheelVertices : Vertices;
                List<int> into = p < 0 ? WheelTriangles : Triangles[p];
                int k = to.Count / 3, rings = p < 0 ? 2 : 3;
                Put(0f, 0f, y);
                for (int ring = 0; ring < rings; ring++)
                    for (int a = 0; a < sides; a++)
                    {
                        double t = a * 2.0 * Math.PI / sides;
                        float r = m.Joint.Radius + (ring > 0 ? Ramp : 0f);
                        Put(r * (float)Math.Sin(t), r * (float)Math.Cos(t), ring == 0 ? y : ring == 1 ? y - Drop : low);
                    }
                for (int a = 0; a < sides; a++)
                {
                    int b = (a + 1) % sides;
                    into.Add(k);
                    into.Add(k + 1 + a);
                    into.Add(k + 1 + b);
                    for (int ring = 1; ring < rings; ring++) Quad(into, k + 1 + (ring - 1) * sides + a, k + 1 + ring * sides + a, k + 1 + ring * sides + b, k + 1 + (ring - 1) * sides + b);
                }

                void Put(float dx, float dz, float h)
                {
                    if (p >= 0) Point(x + dx, h, z + dz, dx, chunk.From + dz);
                    else
                    {
                        to.Add(x + dx);
                        to.Add(h);
                        to.Add(z + dz);
                    }
                }
            }
        }

        // Pillar k of the road stands k * Pillars m along it: a beam under the deck on a wall that widens downwards.
        private void Pillar(int k)
        {
            float s = k * Pillars, y = line.Plain(s), gap = y - line.LowAt(s), length = way.Length;
            if (!line.OpenAt(s - 6f) || !line.OpenAt(s + 6f) || gap < 4f || gap > High && (k & 1) != 0) return;
            foreach (Meeting m in meets)
                if (FromEnd(m, s, length) < 4f) return;
            way.At(s, out double x, out double z, out float plan, out float dx, out float dz);
            float half = way.Main ? 2.4f : 1.2f, deep = (way.Main ? 0.6f : 0.45f) + 0.008f * gap, foot = 1f + 0.012f * gap, bottom = y - gap, top = y - Thick;
            for (int a = -1; a <= 1; a++)
                for (int b = -1; b <= 1; b++)
                {
                    float q = b * half * foot, l = a * deep * foot, g = ground.Lowest(x + q * dz + l * dx, z - q * dx + l * dz);
                    if (float.IsNaN(g)) return;
                    bottom = Math.Min(bottom, g);
                }
            bottom -= 1.5f;
            PillarCount++;
            float beam = way.Main ? 1.1f : 0.7f, wide = way.Half - 0.1f;
            Box(wide, deep + 0.25f, top + 0.02f, wide * 0.8f, deep + 0.25f, top - beam, true);
            Box(half, deep, top - beam + 0.02f, half * foot, deep * foot, bottom, false);

            // Half sizes across and along at the top and at the bottom.
            void Box(float w0, float l0, float y0, float w1, float l1, float y1, bool closed)
            {
                float[] q = { -1f, 1f, 1f, -1f, -1f }, l = { -1f, -1f, 1f, 1f, -1f };
                foreach (int part in new[] { Concrete, -1 })
                {
                    for (int e = 0; e < 4; e++)
                    {
                        float[] v = new float[12];
                        for (int c = 0; c < 2; c++)
                        {
                            At(q[e + c] * w0, l[e + c] * l0, y0, v, 6 * c);
                            At(q[e + c] * w1, l[e + c] * l1, y1, v, 6 * c + 3);
                        }
                        Four(part, v, 0f, (e & 1) == 0 ? 2f * w0 : 2f * l0, 0f, true);
                    }
                    if (!closed || part < 0) continue;
                    float[] u = new float[12];
                    At(-w1, -l1, y1, u, 0);
                    At(w1, -l1, y1, u, 3);
                    At(-w1, l1, y1, u, 6);
                    At(w1, l1, y1, u, 9);
                    Four(part, u, 0f, 2f * l1, 0f, false);
                }
            }

            void At(float q, float l, float h, float[] v, int at)
            {
                v[at] = (float)(x - chunk.X) + q * dz + l * dx;
                v[at + 1] = h - chunk.Y;
                v[at + 2] = (float)(z - chunk.Z) - q * dx + l * dz;
            }
        }

        // The surface for the wheels between two rows, from edge to edge.
        private void Wheels(Row a, Row b, int first, int last)
        {
            int k = WheelVertices.Count / 3;
            foreach (Row r in new[] { a, b })
                foreach (int c in new[] { first, last })
                    for (int i = 0; i < 3; i++) WheelVertices.Add(r.P[4 * c + i]);
            Quad(WheelTriangles, k, k + 2, k + 3, k + 1);
        }

        private void Point(float x, float y, float z, float u, float v, bool concrete = false)
        {
            Vertices.Add(x);
            Vertices.Add(y);
            Vertices.Add(z);
            float tile = way.Main || concrete ? 9f : 3f;   // m the picture covers; smaller, the stones of the country roads are gravel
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

        // Whether it is a bridge s m along the road.
        public bool BridgeAt(float s) => line.OpenAt(s);

        // Height of the surface over (x, z), measured from the stretch's middle; NaN beside it. For checks.
        public float HeightAt(float x, float z)
        {
            float best = float.NaN;
            for (int k = 0; k < WheelTriangles.Count; k += 3)
            {
                int a = 3 * WheelTriangles[k], b = 3 * WheelTriangles[k + 1], c = 3 * WheelTriangles[k + 2];
                float x0 = WheelVertices[a], z0 = WheelVertices[a + 2], ux = WheelVertices[b] - x0, uz = WheelVertices[b + 2] - z0, vx = WheelVertices[c] - x0, vz = WheelVertices[c + 2] - z0;
                float det = ux * vz - uz * vx;
                if (Math.Abs(det) < 0.05f) continue;
                float s = ((x - x0) * vz - (z - z0) * vx) / det, t = (ux * (z - z0) - uz * (x - x0)) / det;
                if (s < -1e-4f || t < -1e-4f || s + t > 1.0001f) continue;
                float y = WheelVertices[a + 1] + s * (WheelVertices[b + 1] - WheelVertices[a + 1]) + t * (WheelVertices[c + 1] - WheelVertices[a + 1]);
                if (float.IsNaN(best) || y > best) best = y;
            }
            return best;
        }
    }
}
