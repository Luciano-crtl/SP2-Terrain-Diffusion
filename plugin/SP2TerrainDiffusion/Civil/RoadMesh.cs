using System;
using System.Collections.Generic;
using System.Linq;

namespace SP2TerrainDiffusion.Civil
{
    // A stretch of road as a mesh around its middle, and a plainer one for the wheels. Only numbers. The surface follows the planned heights, and goes
    // over the ground where that stands higher (beside rivers, whose banks the road must not cut); where the ground falls away under it, it is a bridge
    // with parapets and pillars. Where roads meet, both come to one height: the ending road widens into the side of the other, ends share a round place.
    // Lanes of interchanges run onto the road they join a little under its surface, and are cut off at its edge. TunnelMesh: where a road goes into a
    // hill; HighwayMesh: what stands on wide roads and roundabouts.
    internal sealed partial class RoadMesh
    {
        public const int Dark = 0, White = 1, Yellow = 2, Dirt = 3, Concrete = 4, Grass = 5, Lining = 6, Ballast = 7, Track = 8, Parts = 9;
        public const float Over = 0.12f, OverWater = 2.5f;   // m over the ground and over water at least
        private const float Bin = 5f, Beside = 480f, Climb = 0.08f;   // the ground is looked at every Bin m, so far past the ends that neighbours agree
        private const float Ramp = 0.9f, Drop = 0.4f, Deck = 2.5f;
        private const float Around = 16f, Blend = 24f;       // m around a meeting place whose ground counts for all; m over which a road comes to its height
        private const float Parapet = 0.8f, Edge = 0.35f, Pillars = 30f, High = 35f;   // m between the pillars, twice as many where they are higher than High
        private const float Joining = 170f, Under = 0.03f;   // m of a road in which a lane joins it; m the lane lies under its surface

        public readonly List<float> Vertices = new List<float>(), Uvs = new List<float>();
        public readonly List<int>[] Triangles = Enumerable.Range(0, Parts).Select(k => new List<int>()).ToArray();
        public readonly List<float> WheelVertices = new List<float>();
        public readonly List<int> WheelTriangles = new List<int>();
        public float HighestLift, DeckLength, TunnelLength;
        public int PillarCount;
        public bool Incomplete;                    // ground near its ends was not in memory
        private int floor;                         // of WheelTriangles: the road's surface and what lies beside it; after them what stands on it

        private sealed class Ground
        {
            public Func<double, double, float> Lowest, Highest, Water;
        }

        // The heights of a road along a part of it.
        private sealed class Line
        {
            public RoadNet.Way Way;
            public float[] Lift, Low;              // per bin: how much over the plan; the lowest ground at its edges
            public float[] Least;                  // how much over the plan it must be at least
            public float[] Foot;                   // the lowest ground where its sides go down
            public bool[] Open;                    // a bridge
            public List<KeyValuePair<float, float>> Bores;     // of a tunnel: from, to (m along) where the ground is over the road
            public float First;                    // m along the way of bin 0
            public bool Incomplete;
            public float Over;                     // m over the ground at least

            public float Plain(float s)
            {
                Way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                return y + Read(Lift, (s - First) / Bin);
            }

            public float LowAt(float s) => Read(Low, (s - First) / Bin);

            public bool OpenAt(float s)
            {
                float at = (s - First) / Bin;
                return Open[Clamp((int)Math.Floor(at + 0.01f), Open.Length)] && Open[Clamp((int)Math.Ceiling(at - 0.01f), Open.Length)] && !BoredAt(s);
            }

            public bool BoredAt(float s)
            {
                if (Bores == null) return false;
                foreach (KeyValuePair<float, float> b in Bores)
                    if (s > b.Key && s < b.Value) return true;
                return false;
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
            public float Y, Rise;                  // of the round place; how much that is over the road's own end
            public Line Next;                      // the road this one goes on as
            public bool NextStart;
            public bool GoesOn => Joint.Straight || Joint.Merge || Joint.Lanes != null;       // no corner, no round place
        }

        private RoadNet net;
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
            RoadMesh m = new RoadMesh { net = net, way = net.Ways[c.Way], chunk = c, ground = new Ground { Lowest = lowest, Highest = highest, Water = water } };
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
            Line l = new Line { Way = way, First = first, Lift = new float[n], Low = new float[n], Foot = new float[n], Open = new bool[n], Over = way.Rail ? RailsOver : Over };
            float climb = way.Rail ? RailsClimb : Climb;
            float[] lift = l.Lift, rise = way.Tube ? new float[n] : null;
            for (int k = 0; k < n; k++)
            {
                float s = Math.Min(first + k * Bin, last), half = way.HalfAt(s);
                bool here = s >= from - Bin && s <= to + Bin;
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float top = float.NegativeInfinity, bottom = float.PositiveInfinity;
                for (int side = -2; side <= 2; side++)
                {
                    float off = side * 0.5f * (half + 0.4f);
                    if (!Need(x + off * dz, z - off * dx, ref top, ref bottom))
                    {
                        if (here && must) return null;
                        l.Incomplete = true;
                    }
                }
                lift[k] = Math.Max(0f, top + l.Over - y);
                if (rise != null) rise[k] = float.IsInfinity(top) ? 1000f : top - y;
                l.Low[k] = float.IsInfinity(bottom) ? y : bottom;
                foreach (int side in new[] { -1, 1 }) Need(x + side * (half + Ramp + 0.3f) * dz, z - side * (half + Ramp + 0.3f) * dx, ref top, ref bottom);
                l.Foot[k] = float.IsInfinity(bottom) ? y : bottom;
                if (!here) continue;
                inside++;
                if (lift[k] > 4f) high++;
            }
            if (rise != null)
            {
                Bore(l, rise, last);
                // Ground that covers the mouth itself has not been cut for the road yet.
                if (levelled && l.Bores.Any(b => from <= 0f && b.Key <= 0f || to >= way.Length && b.Value >= way.Length)) return null;
            }
            else if (levelled && high > inside * 2 / 3) return null;
            float[] foot = (float[])l.Foot.Clone();
            for (int k = 0; k < n; k++) l.Foot[k] = Math.Min(foot[k], Math.Min(foot[Math.Max(k - 1, 0)], foot[Math.Min(k + 1, n - 1)]));
            // At a meeting place the ground around it counts for every road there.
            Action<RoadNet.Joint, float> meet = (j, s) =>
            {
                if (j == null || j.Straight || j.Merge || j.Lanes != null || j.Through != null && j.Through.Closed || s < first - 1f || s > last + 1f) return;
                float top = float.NegativeInfinity, bottom = 0f;
                for (int a = -2; a <= 2; a++)
                    for (int b = -2; b <= 2; b++)
                        if (a * a + b * b < 7) Need(j.X + a * 0.5 * Around, j.Z + b * 0.5 * Around, ref top, ref bottom);
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                int k = Math.Max(0, Math.Min(n - 1, (int)Math.Round((s - first) / Bin)));
                lift[k] = Math.Max(lift[k], top + l.Over - y);
            };
            meet(way.Start, 0f);
            meet(way.End, way.Length);
            foreach (RoadNet.Mouth m in way.Mouths) meet(m.Joint, m.Joint.At);
            l.Least = (float[])lift.Clone();
            // Over the highest places, sloping away from them, rounded without coming lower than it must (nor between two rows).
            for (int k = 1; k < n; k++) lift[k] = Math.Max(lift[k], lift[k - 1] - climb * Bin);
            for (int k = n - 2; k >= 0; k--) lift[k] = Math.Max(lift[k], lift[k + 1] - climb * Bin);
            float[] wide = new float[n];
            for (int k = 0; k < n; k++)
                for (int j = Math.Max(0, k - 5); j <= Math.Min(n - 1, k + 5); j++) wide[k] = Math.Max(wide[k], lift[j]);
            for (int k = 0; k < n; k++)
            {
                float sum = 0f;
                for (int j = k - 3; j <= k + 3; j++) sum += wide[Math.Max(0, Math.Min(n - 1, j))];
                lift[k] = sum / 7f;
            }
            if (way.Closed)                        // a roundabout stays one plane, on the ground
            {
                float most = lift.Max();
                for (int k = 0; k < n; k++) lift[k] = most;
                return l;
            }
            // Bridges: where the ground is far under it, and over the short rises between.
            int since = -1000;
            for (int k = 0; k < n; k++)
            {
                float s = Math.Min(first + k * Bin, last), gap = l.Plain(s) - l.Low[k];
                if (!(gap > Deck) || rise != null && (l.BoredAt(s) || gap < 8f && l.Bores.Any(b => s > b.Key - Approach && s < b.Value + Approach))) continue;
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
                if (j == null || (start ? from : of.Length - to) > (j.Merge ? of.Rail ? 600f : of.Length : 60f)) continue;
                Meeting m = new Meeting { Joint = j, Start = start };
                if (j.Through != null)
                {
                    float along = j.Merge ? Joining : 20f;
                    m.On = Look(j.Through, j.At - along, j.At + along, false);
                    m.OnMeets = depth < 2 ? Meetings(j.Through, j.At - along, j.At + along, depth + 1) : new Meeting[0];
                }
                else
                {
                    m.Y = float.NegativeInfinity;
                    foreach (KeyValuePair<RoadNet.Way, bool> arm in j.Arms)
                    {
                        float s = arm.Value ? 0f : arm.Key.Length;
                        Line l = Look(arm.Key, s, s, false);
                        m.Y = Math.Max(m.Y, l.Plain(s));
                        if (arm.Key == of && arm.Value == start) m.Rise = -l.Plain(s);
                        if (!j.Straight || arm.Key == of && arm.Value == start) continue;
                        m.Next = l;
                        m.NextStart = arm.Value;
                    }
                    m.Rise += m.Y;
                }
                all.Add(m);
            }
            return all.ToArray();
        }

        private static float Smooth(float from, float to, float v)
        {
            v = Math.Max(0f, Math.Min(1f, (v - from) / (to - from)));
            return v * v * (3f - 2f * v);
        }

        // Height of the surface of a road at a place on it, s m along.
        private static float Height(Line l, Meeting[] meets, double x, double z, float s)
        {
            float y = l.Plain(s) - (l.Way.Main ? 0f : 0.03f);   // under the main road it joins
            foreach (Meeting m in meets)
            {
                float end = m.Start ? s : l.Way.Length - s;
                if (m.Joint.Lanes != null || end > 60f && !m.Joint.Merge) continue;
                float off, to, w = 1f, under = l.Way.Main ? 0.02f : 0.04f;
                if (m.On != null)
                {
                    m.Joint.Through.Project(x, z, m.Joint.At, m.Joint.Merge ? Joining : 60f, out float at, out float right, out float past);
                    off = Math.Abs(right) - m.Joint.Through.HalfAt(at);
                    if (m.Joint.Through.Rail && !m.Joint.Merge) under = 0f;       // the road covers the sleepers, up to the rails
                    if (m.Joint.Merge)
                    {
                        // Only where both are planned at one height: it may pass over or under it too.
                        off = Math.Max(off, past);
                        l.Way.At(s, out double ax, out double az, out float own, out float dx, out float dz);
                        m.Joint.Through.At(at, out ax, out az, out float other, out dx, out dz);
                        w = 1f - Smooth(0.1f, 0.4f, Math.Abs(own - other));
                        under = m.Joint.Fork ? 0f : Under;
                    }
                    if (off > 1f + Blend || w <= 0f) continue;
                    to = Height(m.On, m.OnMeets, x, z, at);
                }
                else
                {
                    if (m.Joint.Straight)
                    {
                        y += (m.Rise - under + (l.Way.Main ? 0f : 0.03f)) * (1f - Smooth(1f, 1f + Blend, end));
                        continue;
                    }
                    off = (float)Math.Sqrt((x - m.Joint.X) * (x - m.Joint.X) + (z - m.Joint.Z) * (z - m.Joint.Z)) - m.Joint.Radius;
                    to = m.Y;
                }
                w *= 1f - Smooth(1f, 1f + Blend, off);
                // Beyond the other's edge it goes on as planned, higher or lower by what is between them at the edge.
                float own_ = y;
                if (!m.Joint.Merge && off > 0f) own_ += l.Plain(m.Start ? Math.Max(s - off, 0f) : Math.Min(s + off, l.Way.Length)) - l.Plain(s);
                y += (to - under - own_) * w;
                if (!m.Joint.Merge || off <= 0f) continue;
                // Beside the other the ground may be higher than that one is.
                l.Way.At(s, out double px, out double pz, out float plan, out float ux, out float uz);
                y = Math.Max(y, y + (plan + Read(l.Least, (s - l.First) / Bin) - y) * Smooth(0f, 3f, off));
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
            public float S, Lo, Hi, Low;           // Lo, Hi: m to the right of the middle where its surface begins and ends
            public double X, Z;                    // of its middle
            public float Dx, Dz;
            public float[] P;                      // the columns: x, y, z, m across
            public bool Free;                      // no parapets: another road is here
            public bool CutLo, CutHi, TightLo, TightHi;       // that edge lies on another road's surface; it is too close to one for a parapet
            public float Closer, Inner;            // how far it has become the road it goes on as

            public float Half => Math.Max(-Lo, Hi);
            public bool Cut(int side) => side < 0 ? CutLo : CutHi;
            public bool Tight(int side) => side < 0 ? TightLo : TightHi;
        }

        // m from the end that the road still lies on the other (negative there), or on the round place; large where it just goes on.
        private static float FromEnd(Meeting m, float s, float length) => m.GoesOn ? 1000f : (m.Start ? s : length - s) - (m.On != null ? m.Joint.Edge : m.Joint.Radius);

        private float[] Rows()
        {
            if (way.Closed)
            {
                int n = (int)Math.Ceiling(way.Length / 2.5f);
                return Enumerable.Range(0, n + 1).Select(k => way.Length * k / n).ToArray();
            }
            // Every 10 m and where the dashes of the middle line end; closer where roads meet and on winding lanes.
            SortedSet<float> special = new SortedSet<float> { chunk.From, chunk.To };
            Action<float> add = s =>
            {
                if (s > chunk.From + 0.4f && s < chunk.To - 0.4f) special.Add(s);
            };
            foreach (Meeting m in meets)
                if (!m.GoesOn)
                    foreach (float d in new[] { -0.6f, 0f, 1f, 2f, 3.5f, 5f, 7f, 10f, 14f, 18f, 22f, 26f })
                    {
                        float s = d + (m.On != null ? m.Joint.Edge : m.Joint.Radius);
                        add(m.Start ? s : way.Length - s);
                    }
            foreach (Meeting m in meets)
                if (m.On != null && m.On.Way.Closed)
                    foreach (float s in new[] { m.Joint.Least, m.Joint.Corner }) add(m.Start ? s : way.Length - s);
            if (!way.Rail)
                foreach (RoadNet.Mouth m in way.Mouths)
                {
                    add(m.From);
                    add(m.To);
                }
            if (line.Bores != null)
                foreach (KeyValuePair<float, float> b in line.Bores)
                    foreach (float s in new[] { b.Key, b.Key + Frame, b.Value - Frame, b.Value }) add(s);
            if (way.Kind == RoadNet.Motorway)
                foreach (KeyValuePair<float, float> f in Gaps())
                    foreach (float s in new[] { f.Key - Slope, f.Key, f.Value, f.Value + Slope }) add(s);
            List<float> all = special.ToList();
            float step = way.Kind == RoadNet.Ramp || way.Rail ? 5f : 10f;
            for (float s = chunk.From; s < chunk.To - 0.5f; s += step)
                foreach (float t in new[] { s, s + 4f })
                    if ((way.Main && step > 5f || t == s) && t < chunk.To - 0.4f && !special.GetViewBetween(t - 0.4f, t + 0.4f).Any()) all.Add(t);
            all.Sort();
            List<float> rows = new List<float>();
            foreach (float s in all)
                if (rows.Count == 0 || s - rows[rows.Count - 1] > 0.05f) rows.Add(s);
                else if (s == chunk.To) rows[rows.Count - 1] = s;
            return rows.ToArray();
        }

        // Where the lines run, m to the right of the middle.
        private float[] Columns(Row r)
        {
            float lo = r.Lo, hi = r.Hi;
            float[] c;
            if (!way.Main) c = new[] { lo, 0f, hi };
            else if (way.Rail) c = new[] { lo, -BallastTop, BallastTop, hi };
            else if (way.Kind == RoadNet.Motorway)
            {
                // Hard shoulder, two lanes, the barrier's side; closer: the lines go over into those of a road with one lane each way.
                float t = r.Closer, a = 2.4f - 2.15f * t, b = 2.6f - 2.2f * t, d = 4.5f + (0.5f * (r.Inner + hi) - 4.5f) * t, i = 1f + (r.Inner - 1f) * t;
                c = new[] { lo, lo + a, lo + b, -d - 0.08f, -d + 0.08f, -i - 0.08f, -i + 0.08f, 0f, i - 0.08f, i + 0.08f, d - 0.08f, d + 0.08f, hi - b, hi - a, hi };
            }
            else if (way.Kind == RoadNet.Ramp || way.Closed) c = new[] { lo, lo + 0.25f, lo + 0.4f, hi - 0.4f, hi - 0.25f, hi };
            else c = new[] { lo, lo + 0.25f, lo + 0.4f, -0.08f, 0.08f, hi - 0.4f, hi - 0.25f, hi };
            for (int k = 0; k < c.Length; k++) c[k] = Math.Max(lo, Math.Min(hi, c[k]));
            for (int k = 1; k < c.Length; k++) c[k] = Math.Max(c[k], c[k - 1]);
            return c;
        }

        private Row Make(float s)
        {
            Row r = new Row { S = s, Low = Read(line.Foot, (s - line.First) / Bin) };
            way.At(s, out r.X, out r.Z, out float plan, out r.Dx, out r.Dz);
            HighestLift = Math.Max(HighestLift, Read(line.Lift, (s - line.First) / Bin));
            r.Hi = way.HalfAt(s, out r.Closer, out r.Inner);
            r.Lo = -r.Hi;
            float drop = 0f;
            Meeting on = null;
            foreach (Meeting m in meets)
            {
                if (m.Joint.Straight)              // square to the way through it, for both
                {
                    float w = 1f - Smooth(0f, 15f, m.Start ? s : way.Length - s), sign = r.Dx * m.Joint.Dx + r.Dz * m.Joint.Dz < 0f ? -1f : 1f;
                    float ux = r.Dx + (sign * m.Joint.Dx - r.Dx) * w, uz = r.Dz + (sign * m.Joint.Dz - r.Dz) * w, l = (float)Math.Sqrt(ux * ux + uz * uz);
                    r.Dx = ux / l;
                    r.Dz = uz / l;
                }
                if (m.Joint.Merge) Join(m, r, ref drop);
                if (m.GoesOn) continue;
                float end = m.Start ? s : way.Length - s, f = m.Joint.Flare;
                if (end < (m.On != null ? m.Joint.Corner : m.Joint.Radius) + 1f) r.Free = true;
                if (m.On == null || end >= m.Joint.Corner) continue;
                on = m;
                float d = m.Joint.Corner - Math.Max(end, m.Joint.Least);
                r.Hi += f - (float)Math.Sqrt(Math.Max(f * f - d * d, 0f));
                r.Lo = -r.Hi;
            }
            // No parapet between two tracks beside each other.
            foreach (RoadNet.Way other in way.Beside)
            {
                other.Project(r.X, r.Z, 0f, other.Length, out float there, out float aside, out float past);
                if (past > 0.6f || Math.Abs(aside) > 2f * way.Half + 3f) continue;
                other.At(there, out double ox, out double oz, out float oy, out float ax, out float az);
                if (Math.Abs(oy - plan) > 2f || Math.Abs(ax * r.Dx + az * r.Dz) < 0.8f) continue;
                if ((ox - r.X) * r.Dz - (oz - r.Z) * r.Dx > 0.0) r.TightHi = true;
                else r.TightLo = true;
            }
            float[] across = Columns(r);
            r.P = new float[4 * across.Length];
            for (int c = 0; c < across.Length; c++)
            {
                double x = r.X + across[c] * r.Dz, z = r.Z - across[c] * r.Dx;
                if (on != null)                    // not beyond the middle of the other road
                {
                    on.Joint.Through.Project(x, z, on.Joint.At, 60f, out float at, out float right);
                    if (right * on.Joint.Side < 0f || on.Joint.Through.Rail && (on.Start ? s : way.Length - s) < 0.01f)      // across rails the other half begins there
                    {
                        on.Joint.Through.At(at, out double hx, out double hz, out plan, out float tx, out float tz);
                        float turn = r.Dx * tz - r.Dz * tx;
                        if (on.Joint.Through.Rail && Math.Abs(turn) > 0.2f)      // along the road, which keeps its width
                        {
                            x -= right / turn * r.Dx;
                            z -= right / turn * r.Dz;
                        }
                        else
                        {
                            x = hx;
                            z = hz;
                        }
                    }
                }
                r.P[4 * c] = (float)(x - chunk.X);
                r.P[4 * c + 1] = Height(line, meets, x, z, s) - drop - chunk.Y;
                r.P[4 * c + 2] = (float)(z - chunk.Z);
                r.P[4 * c + 3] = across[c];
            }
            if (on != null || r.Free)              // wider than looked at
                foreach (int side in new[] { -1, 1 })
                    foreach (float a in new[] { -3f, 0f, 3f })
                    {
                        float top = 0f, o = side * (r.Half + Ramp);
                        Need(r.X + o * r.Dz + a * r.Dx, r.Z - o * r.Dx + a * r.Dz, ref top, ref r.Low);
                    }
            return r;
        }

        // A lane where it lies beside or on the road it joins: its surface ends at that road's edge, and midway to the other lane that starts there.
        private void Join(Meeting m, Row r, ref float drop)
        {
            RoadNet.Way host = m.Joint.Through;
            float own = Height(line, meets, r.X, r.Z, r.S);
            host.Project(r.X, r.Z, m.Joint.At, Joining, out float at, out float right, out float past);
            host.At(at, out double x, out double z, out float y, out float dx, out float dz);
            float along = r.Dx * dx + r.Dz * dz, higher = Height(m.On, m.OnMeets, x, z, at) - own;
            if (!m.Joint.Fork && past < 0.6f && Math.Abs(along) > 0.5f && higher > -0.4f && higher < 2.5f)
            {
                // Where the other stands higher, as far as its side slopes down.
                float side = right >= 0f ? 1f : -1f;
                float edge = way.Rail ? BallastTop - 0.1f : host.HalfAt(at) - 0.3f;      // one bed of stones for both tracks
                Limit(r, (side * (edge + (host.HalfAt(at) + Ramp - edge) * Smooth(0.1f, Drop, higher)) - right) / along, side * along < 0f);
            }
            if (!m.Joint.Fork) return;
            RoadNet.Joint fork = m.Joint.At < 1f ? host.Start : host.End;
            float end = m.Start ? r.S : way.Length - r.S;
            if (end > 80f) return;
            for (int k = 0; k < fork.Lanes.Count; k++)
            {
                RoadNet.Way other = fork.Lanes[k].Key;
                if (other == way)
                {
                    if (k > 0) drop = 0.015f;
                    continue;
                }
                other.Project(r.X, r.Z, fork.Lanes[k].Value ? 0f : other.Length, 160f, out at, out right);
                other.At(at, out x, out z, out y, out dx, out dz);
                float to = (float)((x - r.X) * r.Dz - (z - r.Z) * r.Dx);
                if (Math.Abs(y - own) < 1.5f && Math.Abs(to) < 12f) Limit(r, 0.5f * to + (to > 0f ? 0.05f : -0.05f), to > 0f);
            }
        }

        // Nothing of the row beyond `at` m to the right of the middle (above) or before it.
        private void Limit(Row r, float at, bool above)
        {
            if (above)
            {
                if (at < r.Hi + 0.6f) r.TightHi = true;
                if (at >= r.Hi) return;
                r.Hi = Math.Max(at, r.Lo + 0.05f);
                r.CutHi = true;
            }
            else
            {
                if (at > r.Lo - 0.6f) r.TightLo = true;
                if (at <= r.Lo) return;
                r.Lo = Math.Min(at, r.Hi - 0.05f);
                r.CutLo = true;
            }
        }

        // The colour between two columns. left, right: another road runs in on that side; besideLeft, besideRight: a lane does. dash: here the broken lines are.
        private int Paint(int c, float nearest, bool dash, float closer, bool left, bool right, bool besideLeft, bool besideRight, bool cutLeft, bool cutRight)
        {
            if (!way.Main) return Dirt;
            if (way.Rail) return c == 1 ? Track : Ballast;
            bool wide = way.Kind == RoadNet.Motorway, plain = way.Kind == RoadNet.Ramp || way.Closed;
            int last = wide ? 12 : plain ? 3 : 5;
            if (c == 1 || c == last)
            {
                bool gone = c == 1 ? left || cutLeft : right || cutRight, broken = c == 1 ? besideLeft : besideRight;
                return !gone && nearest > 0f && (!broken || dash) ? White : Dark;
            }
            if (wide)
            {
                if (c == 3 || c == 10) return dash && closer < 0.25f && nearest > 3f ? White : Dark;
                return (c == 5 || c == 8) && nearest > island ? Yellow : Dark;
            }
            return !plain && c == 3 && dash && nearest > Math.Max(3f, island) ? Yellow : Dark;
        }

        private float island;                      // m from a roundabout's edge that the island in the middle of the road reaches

        private void Surface()
        {
            foreach (Meeting m in meets)
                if (m.On != null && m.On.Way.Closed) island = Math.Max(island, IslandEnd);
            Row[] rows = Rows().Select(Make).ToArray();
            int n = rows.Length, columns = rows[0].P.Length / 4, main = way.Rail ? Ballast : way.Main ? Dark : Dirt;
            bool[] open = new bool[n], bored = new bool[n];             // of the piece from row r on
            for (int r = 0; r + 1 < n; r++)
            {
                float s = 0.5f * (rows[r].S + rows[r + 1].S);
                open[r] = line.OpenAt(s);
                bored[r] = line.BoredAt(s);
            }
            if (way.Rail) Bed(rows, open, bored);
            foreach (Row r in rows)
                for (int c = 0; c < columns; c++) Point(r.P[4 * c], r.P[4 * c + 1], r.P[4 * c + 2], r.P[4 * c + 3], r.S);
            for (int r = 0; r + 1 < n; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                float s = 0.5f * (a.S + b.S), nearest = 1000f;
                foreach (Meeting m in meets) nearest = Math.Min(nearest, FromEnd(m, s, way.Length));
                bool dash = way.Main && (s - chunk.From) % 10f < 4f, left = false, right = false, besideLeft = false, besideRight = false;
                foreach (RoadNet.Mouth m in way.Mouths)
                {
                    if (s < m.From || s > m.To) continue;
                    left |= m.Side < 0f && !m.Merge;
                    right |= m.Side > 0f && !m.Merge;
                    besideLeft |= m.Side < 0f && m.Merge;
                    besideRight |= m.Side > 0f && m.Merge;
                }
                for (int c = 0; c + 1 < columns; c++)
                {
                    int part = Paint(c, nearest, dash, Math.Max(a.Closer, b.Closer), left, right, besideLeft, besideRight, a.CutLo && b.CutLo, a.CutHi && b.CutHi), k = r * columns + c;
                    Quad(Triangles[part], k, k + columns, k + columns + 1, k + 1);
                }
                if (way.Rail)
                    for (int c = 0; c + 1 < columns; c++) Wheels(a, b, c, c + 1);
                else Wheels(a, b, 0, columns - 1);
                if (bored[r]) continue;            // TunnelMesh has its sides
                if (open[r]) DeckLength += b.S - a.S;
                foreach (int side in new[] { -1, 1 })
                {
                    if (nearest < -0.5f && Covered(a, b, side) || a.Cut(side) && b.Cut(side)) continue;     // on the other road: its sides are not seen
                    if (way.Closed && side == Inside) continue;
                    bool rail = open[r] && !a.Free && !b.Free && !(side < 0 ? left || besideLeft : right || besideRight) && !a.Tight(side) && !b.Tight(side);
                    bool first = rail && (r == 0 ? a.S < 0.01f && !NextOpen(true) : !Rail(rows, open, r - 1, side));
                    bool last = rail && (r + 2 >= n ? b.S > way.Length - 0.01f && !NextOpen(false) : !Rail(rows, open, r + 1, side));
                    if (!Paved(a, b, open[r], side)) Side(a, b, side, open[r], rail, first, last, main);
                }
                if (!open[r]) continue;
                Below(a, b);
                if (r == 0 ? a.S < 0.01f && !NextOpen(true) : !open[r - 1]) Abutment(a, false);
                if (r + 2 >= n ? b.S > way.Length - 0.01f && !NextOpen(false) : !open[r + 1]) Abutment(b, true);
            }
            if (chunk.From <= 0f && way.Start == null && !way.Closed) End(rows[0], -1f, main);
            if (chunk.To >= way.Length && way.End == null && !way.Closed) End(rows[n - 1], 1f, main);
            foreach (Meeting m in meets)
                if (m.On == null && !m.GoesOn && m.Joint.Arms[0].Key == way && m.Joint.Arms[0].Value == m.Start && (m.Start ? chunk.From <= 0f : chunk.To >= way.Length)) Round(m);
            for (int k = (int)Math.Floor(chunk.From / Pillars) + 1; k * Pillars <= chunk.To; k++) Pillar(k);
            if (way.Rail) Rails(rows);
            Street(rows, open);
            floor = WheelTriangles.Count;
            Highway(rows, open);
            if (line.Bores != null) Tunnels(rows);
        }

        private bool Rail(Row[] rows, bool[] open, int r, int side) =>
            open[r] && !rows[r].Free && !rows[r + 1].Free && !AtMouth(rows[r], rows[r + 1], side) && !rows[r].Tight(side) && !rows[r + 1].Tight(side);

        // Whether the road goes on as a bridge past its start or its end.
        private bool NextOpen(bool start)
        {
            foreach (Meeting m in meets)
            {
                if (m.Start != start) continue;
                if (m.Joint.Lanes != null) return true;       // the lanes begin on the same ground
                if (m.Joint.Merge) return m.Joint.Fork && m.On.OpenAt(m.Joint.At < 1f ? 1f : m.Joint.At - 1f);
                if (m.Next != null) return m.Next.OpenAt(m.NextStart ? 1f : m.Next.Way.Length - 1f);
            }
            return false;
        }

        // Whether that edge between the two rows lies on the road this one runs into.
        private bool Covered(Row a, Row b, int side)
        {
            foreach (Meeting m in meets)
            {
                if (m.On == null || m.GoesOn || FromEnd(m, 0.5f * (a.S + b.S), way.Length) > 0f) continue;
                if (m.On.Way.Rail) return m.Joint.Merge;       // the edges of a level crossing are seen
                if (!m.On.Way.Closed) return true;
                foreach (Row r in new[] { a, b })
                {
                    int k = side < 0 ? 0 : r.P.Length - 4;
                    m.On.Way.Project(chunk.X + r.P[k], chunk.Z + r.P[k + 2], 0f, 0f, out float at, out float right);
                    if (Math.Abs(right) > m.On.Way.Half - 0.1f) return false;
                }
                return true;
            }
            return true;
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
            Four(Concrete, v, 0f, r.Hi - r.Lo, 0f, far);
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
            // Beside the roads under it, if there is one where it would stand.
            float s = k * Pillars, wall = way.Main ? 0.6f * way.Half : 1.2f;
            foreach (float shift in new[] { 0f, 3f, -3f, 6f, -6f, 9f, -9f, 12f, -12f })
            {
                s = Math.Max(0f, Math.Min(way.Length, k * Pillars + shift));
                way.At(s, out double px, out double pz, out float over, out float ux, out float uz);
                bool clear = true;
                for (int b = -2; b <= 2; b++) clear &= !net.Under(px + 0.6f * b * wall * uz, pz - 0.6f * b * wall * ux, over, 2f, 0.3f * wall + 1.2f, way);
                if (clear) break;
                if (shift == -12f) return;
            }
            float y = line.Plain(s), gap = y - line.LowAt(s), length = way.Length;
            if (!line.OpenAt(Math.Max(s - 6f, 0f)) || !line.OpenAt(Math.Min(s + 6f, length)) || gap < 4f || gap > High && (k & 1) != 0) return;
            foreach (Meeting m in meets)
                if (FromEnd(m, s, length) < 4f) return;
            way.At(s, out double x, out double z, out float plan, out float dx, out float dz);
            float half = wall, deep = (way.Main ? 0.6f : 0.45f) + 0.008f * gap, foot = 1f + 0.012f * gap, bottom = y - gap, top = y - Thick;
            for (int a = -1; a <= 1; a++)
                for (int b = -1; b <= 1; b++)
                {
                    float q = b * half * foot, l = a * deep * foot, g = ground.Lowest(x + q * dz + l * dx, z - q * dx + l * dz);
                    if (float.IsNaN(g)) return;
                    bottom = Math.Min(bottom, g);
                }
            bottom -= 1.5f;
            PillarCount++;
            float beam = way.Main ? 1.1f : 0.7f, wide = way.HalfAt(s) - 0.1f;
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
            if (way.Rail && !concrete)
            {
                Uvs.Add(u / (2f * BallastTop) + 0.5f);
                Uvs.Add((v - chunk.From) / (4f * Sleepers));
                return;
            }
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

        // Whether it is in a tunnel there.
        public bool BoredAt(float s) => line.BoredAt(s);

        // Height of the surface over (x, z), measured from the stretch's middle; NaN beside it.
        public float HeightAt(float x, float z)
        {
            float best = float.NaN;
            for (int k = 0; k < floor; k += 3)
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
