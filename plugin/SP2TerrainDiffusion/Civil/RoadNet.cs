using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // The roads of the regions known, as the server laid them (server/sp2td/civ/roads.py). Only numbers; never changes once made, so workers may read it.
    internal sealed class RoadNet
    {
        public const float ChunkLength = 480f;
        public const int Motorway = 7, Ramp = 8, Ring = 9, Pad = 10;      // roads.py, KINDS; no road: the level ground of an interchange
        public const int Railway = 11;                                    // its heights are those of the rails
        private const int Version = 9, Tube = 16;                         // roads.py: VERSION; a flag of the kind (above it others, for the server only)
        private static readonly float[] Halves = { 2.5f, 4f, 2.5f, 4f, 2.2f, 3f, 1.7f, 10.5f, 3f, 4.5f, 0f, 2.6f };
        public static readonly RoadNet Empty = new RoadNet(new List<Way>());

        // Lines of points every 20 m or so: x, z (m), and the height of the surface.
        public sealed class Way
        {
            public int Kind;          // roads.py, KINDS: 0 local, 1 main, 2 street, 3 avenue, 4 farm, 5 second, 6 track, 7 motorway, 8 ramp, 9 ring
            public bool Main;         // asphalt with lines; the rest is dirt
            public bool Tube;         // in a tunnel, with a cutting before it at both ends
            public bool Closed;       // a roundabout: it ends where it starts, and runs as the traffic does
            public bool Rail => Kind == Railway;
            public double[] X, Z;
            public float[] Y, S;      // S: m from its start
            public float Half = 2.5f;
            public float Length => S[S.Length - 1];
            public Joint Start, End;                              // null: the road just ends there
            public Taper AtStart, AtEnd;
            public readonly List<Mouth> Mouths = new List<Mouth>();
            public readonly List<Way> Beside = new List<Way>();   // other railways that come within a few m of this one
            public readonly List<Streets.Walk> Walks = new List<Streets.Walk>();     // what Streets put along it
            public readonly List<Streets.Post> Posts = new List<Streets.Post>(), Trees = new List<Streets.Post>();

            // Half its width s m along it. closer: 0..1, how far it has become the road it goes on as (Taper).
            public float HalfAt(float s) => HalfAt(s, out float closer, out float inner);

            public float HalfAt(float s, out float closer, out float inner)
            {
                bool first = s < 0.5f * Length;
                Taper t = first ? AtStart : AtEnd;
                float u = t.Length > 0f ? Math.Min(1f, (first ? s : Length - s) / t.Length) : 1f;
                closer = 0f;
                inner = t.Inner;
                if (u >= 1f) return Half;
                closer = 1f - u * u * (3f - 2f * u);
                return Half + (t.Half - Half) * closer;
            }

            public void Project(double x, double z, float at, float around, out float s, out float right) => Project(x, z, at, around, out s, out right, out float past);

            // The nearest place on it to (x, z), looked for within `around` m of `at`: m along it, m to its right (signed); past: m beyond its end, or beyond the part looked at.
            public void Project(double x, double z, float at, float around, out float s, out float right, out float past)
            {
                double best = double.MaxValue;
                if (Closed)
                {
                    at = 0f;
                    around = Length + 1f;
                }
                s = at;
                right = past = 0f;
                int k = Array.BinarySearch(S, at - around);
                if (k < 0) k = ~k - 1;
                for (k = Math.Max(k, 0); k + 1 < S.Length && (S[k] <= at + around || k == 0); k++)
                {
                    double ux = X[k + 1] - X[k], uz = Z[k + 1] - Z[k], q = Math.Max(ux * ux + uz * uz, 1e-9);
                    double t = Math.Max(0.0, Math.Min(1.0, ((x - X[k]) * ux + (z - Z[k]) * uz) / q)), ex = x - X[k] - t * ux, ez = z - Z[k] - t * uz, d = ex * ex + ez * ez;
                    if (d >= best) continue;
                    best = d;
                    s = S[k] + (float)t * (S[k + 1] - S[k]);
                }
                At(s, out double cx, out double cz, out float y, out float dx, out float dz);
                right = (float)((x - cx) * dz - (z - cz) * dx);
                if (Closed) return;
                float along = (float)Math.Abs((x - cx) * dx + (z - cz) * dz);
                if (s <= 0f || s >= Length || along > 0.5f) past = along;
            }

            // The place at s m along it, on a curve through the points; (dx, dz): the unit vector along it there.
            public void At(float s, out double x, out double z, out float y, out float dx, out float dz)
            {
                if (Closed) s -= (float)Math.Floor(s / Length) * Length;
                int k = Array.BinarySearch(S, s);
                if (k < 0) k = ~k - 1;
                k = Math.Max(0, Math.Min(k, S.Length - 2));
                float t = Math.Max(0f, Math.Min(1f, (s - S[k]) / Math.Max(S[k + 1] - S[k], 1e-3f)));
                bool first = k == 0, last = k + 2 == S.Length;
                int a = first ? S.Length - 2 : k - 1, d = last ? 1 : k + 2;       // of a ring: it goes on round
                double ax = !first || Closed ? X[a] : 2.0 * X[k] - X[k + 1], az = !first || Closed ? Z[a] : 2.0 * Z[k] - Z[k + 1];
                double ex = !last || Closed ? X[d] : 2.0 * X[k + 1] - X[k], ez = !last || Closed ? Z[d] : 2.0 * Z[k + 1] - Z[k];
                double mx = 0.5 * (X[k + 1] - ax), mz = 0.5 * (Z[k + 1] - az), nx = 0.5 * (ex - X[k]), nz = 0.5 * (ez - Z[k]);
                double t2 = t * t, t3 = t2 * t, h0 = 2 * t3 - 3 * t2 + 1, h1 = t3 - 2 * t2 + t, h2 = -2 * t3 + 3 * t2, h3 = t3 - t2;
                x = h0 * X[k] + h1 * mx + h2 * X[k + 1] + h3 * nx;
                z = h0 * Z[k] + h1 * mz + h2 * Z[k + 1] + h3 * nz;
                y = Y[k] + (Y[k + 1] - Y[k]) * t;
                double g0 = 6 * t2 - 6 * t, g1 = 3 * t2 - 4 * t + 1, g3 = 3 * t2 - 2 * t;
                double ux = g0 * (X[k] - X[k + 1]) + g1 * mx + g3 * nx, uz = g0 * (Z[k] - Z[k + 1]) + g1 * mz + g3 * nz, l = Math.Max(Math.Sqrt(ux * ux + uz * uz), 1e-6);
                dx = (float)(ux / l);
                dz = (float)(uz / l);
            }
        }

        // A road that goes on as one of another width narrows (or widens) to it over the last Length m; Inner: m from its middle to the inner lines there.
        public struct Taper
        {
            public float Length, Half, Inner;
        }

        // Where a road's end meets others: on the line of a road that goes on (Through), or an end among ends, with a round place in its middle.
        // Merge: a lane that ends (or starts) on the surface of a road running the same way; Fork: at that road's end. Straight: two ends are one road.
        // Lanes: those that go on where a road ends, side by side.
        public sealed class Joint
        {
            public double X, Z;
            public Way Through;
            public bool Merge, Fork, Straight;
            public bool Asphalt;                     // the road that ends there is
            public float Dx, Dz;                     // of a straight one: the way through it
            public List<KeyValuePair<Way, bool>> Lanes;
            public float At, Side, Edge, Flare;      // m along that road; the side the ending road comes from (1 right, -1 left); m from its end to that road's edge; how much it widens there
            public float Corner, Least;              // m from its end to where it begins to widen, and to where its edges touch that road's
            public readonly List<KeyValuePair<Way, bool>> Arms = new List<KeyValuePair<Way, bool>>();   // ends: at the road's start or not
            public float Radius;                     // of the round place; at a roundabout half the ending road's width
            public bool Main;
        }

        // Where another road runs into this one.
        public struct Mouth
        {
            public float From, To, Side;
            public Joint Joint;
            public bool Merge => Joint.Merge;        // a lane beside it, else a road into it
        }

        public struct Chunk
        {
            public int Way, Index;
            public int Meets;                 // changes when the roads it meets do
            public float From, To, X, Z, Y;   // m along the way; its middle
        }

        public readonly List<Way> Ways;
        public readonly List<Way> Pads, Tubes;        // of interchanges (not among the ways: Half to each side of their line); those of the ways that are in tunnels
        public readonly List<Chunk> Chunks = new List<Chunk>();
        public readonly float Km;
        private const float Cutting = 115f;           // m of a tunnel at each end where something of it may be seen on 30 m ground
        private readonly float larger;
        private const float Cell = 128f, Margin = 32f;
        private readonly Dictionary<long, List<int>> cells = new Dictionary<long, List<int>>();   // pairs: way, point

        // spacing: m between the samples of the world's ground.
        public RoadNet(List<Way> all, float spacing = 30f)
        {
            larger = Math.Max(1f, spacing / 30f);
            List<Way> ways = Ways = all.FindAll(w => w.Kind != Pad);
            Pads = all.FindAll(w => w.Kind == Pad);
            Tubes = ways.FindAll(w => w.Tube);
            Lines();
            if (Cross())
            {
                cells.Clear();
                Lines();
            }
            foreach (Way w in ways) w.Mouths.Clear();
            Join();
            Tracks();
            for (int w = 0; w < ways.Count; w++)
            {
                Way way = ways[w];
                Km += way.Length / 1000f;
                int n = Math.Max(1, (int)Math.Round(way.Length / ChunkLength));
                for (int k = 0; k < n; k++)
                {
                    // Whole tens of metres, where the dashes begin.
                    Chunk c = new Chunk { Way = w, Index = k, From = k * ChunkLength, To = k == n - 1 ? way.Length : (k + 1) * ChunkLength };
                    way.At(0.5f * (c.From + c.To), out double x, out double z, out c.Y, out float dx, out float dz);
                    c.X = (float)x;
                    c.Z = (float)z;
                    c.Meets = Met(way, c.From - Reach, c.To + Reach);
                    Chunks.Add(c);
                }
            }
        }

        private void Tracks()
        {
            const double Cell = 25.0;       // more than the 20 m between two points of a way
            Dictionary<long, HashSet<Way>> at = new Dictionary<long, HashSet<Way>>();
            List<Way> rails = Ways.FindAll(w => w.Rail);
            foreach (Way w in rails)
            {
                w.Beside.Clear();
                for (int k = 0; k < w.X.Length; k++)
                    for (int i = -1; i <= 1; i++)
                    for (int j = -1; j <= 1; j++)
                    {
                        long key = ((long)Math.Floor(w.X[k] / Cell) + i) * 100000003L + (long)Math.Floor(w.Z[k] / Cell) + j;
                        if (!at.TryGetValue(key, out HashSet<Way> here)) at[key] = here = new HashSet<Way>();
                        foreach (Way o in here)
                        {
                            if (o == w || o.Beside.Contains(w)) continue;
                            o.Beside.Add(w);
                            w.Beside.Add(o);
                        }
                        here.Add(w);
                    }
            }
        }

        private const float Reach = 540f, Same = 3f;    // m: meeting places that far off matter to a stretch; ends closer than that are one place

        // Streets has been along them: the stretches with something beside them are others now.
        public void Dressed()
        {
            for (int k = 0; k < Chunks.Count; k++)
            {
                Chunk c = Chunks[k];
                Way way = Ways[c.Way];
                int h = 0;
                foreach (Streets.Walk w in way.Walks)
                    if (w.To > c.From && w.From < c.To) h = unchecked(h * 31 + (int)w.From * 7 + (int)w.To * 3 + w.Side);
                foreach (Streets.Post p in way.Posts)
                    if (p.S >= c.From && p.S < c.To) h = unchecked(h * 31 + (int)(p.S * 4f) + p.Side + (float.IsNaN(p.Next) ? 0 : (int)p.Next));
                c.Meets = unchecked(c.Meets * 31 + h);
                Chunks[k] = c;
            }
        }

        // The roads that may touch the square.
        public HashSet<Way> Within(float xMin, float zMin, float size)
        {
            HashSet<Way> all = new HashSet<Way>();
            for (int a = Of(xMin); a <= Of(xMin + size); a++)
            for (int b = Of(zMin); b <= Of(zMin + size); b++)
                if (cells.TryGetValue(Key(a, b), out List<int> list))
                    for (int i = 0; i < list.Count; i += 2) all.Add(Ways[list[i]]);
            return all;
        }

        private static int Met(Way way, float from, float to)
        {
            int h = 17;
            Action<Joint, float> add = (j, s) =>
            {
                if (j == null || s < from || s > to) return;
                h = unchecked(h * 31 + (int)Math.Round(j.X) * 7 + (int)Math.Round(j.Z) + j.Arms.Count * 1009 + (int)(j.Radius * 8f) + (j.Through != null ? 5003 : 0) + (j.Lanes != null ? 7001 : 0) + (j.Merge ? 9001 : 0));
            };
            add(way.Start, 0f);
            add(way.End, way.Length);
            foreach (Mouth m in way.Mouths) add(m.Joint, 0.5f * (m.From + m.To));
            return h;
        }

        // Finds the places where roads meet.
        private void Join()
        {
            List<Joint> nodes = new List<Joint>();
            foreach (Way way in Ways)
                if (way.Kind == Ramp || way.Rail)
                    foreach (bool start in new[] { true, false }) Merge(way, start);
            foreach (Way way in Ways)
                foreach (bool start in new[] { true, false })
                {
                    if (way.Closed || (start ? way.Start : way.End) != null) continue;
                    int e = start ? 0 : way.X.Length - 1;
                    double x = way.X[e], z = way.Z[e];
                    Way on = null;
                    float at = 0f, off = Same;
                    if (!way.Rail && cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list))
                        for (int i = 0; i < list.Count; i += 2)
                        {
                            Way o = Ways[list[i]];
                            if (o == way || o.Tube || o.Kind == Ramp) continue;
                            o.Project(x, z, o.S[list[i + 1]], 1f, out float s, out float right);
                            o.At(s, out double ox, out double oz, out float oy, out float odx, out float odz);
                            float d = (float)Math.Sqrt((ox - x) * (ox - x) + (oz - z) * (oz - z));   // only a part of the road was looked at
                            if (!o.Closed && (s < 12f || s > o.Length - 12f) || d >= off || on != null && on.Main && !o.Main || Math.Abs(oy - way.Y[e]) > 5f) continue;
                            on = o;
                            at = s;
                            off = Math.Min(Same, d + 0.01f);
                        }
                    Joint j = null;
                    if (on != null)
                    {
                        // The side it comes from, and how square.
                        way.At(start ? Math.Min(15f, way.Length) : Math.Max(way.Length - 15f, 0f), out double px, out double pz, out float y, out float dx, out float dz);
                        on.Project(px, pz, at, 40f, out float s1, out float right);
                        on.At(at, out double qx, out double qz, out y, out float tx, out float tz);
                        double l = Math.Max(Math.Sqrt((px - x) * (px - x) + (pz - z) * (pz - z)), 1e-3);
                        float sine = Math.Max(0.35f, Math.Min(1f, (float)Math.Abs(((px - x) * tz - (pz - z) * tx) / l))), cosine = (float)(((px - x) * tx + (pz - z) * tz) / l);
                        // At a railway it doesn't widen: the road goes on beyond it.
                        j = new Joint { X = x, Z = z, Through = on, At = at, Side = right >= 0f ? 1f : -1f, Edge = on.Half / sine, Flare = on.Rail ? 0f : way.Main ? 7f : 5f, Main = on.Main, Asphalt = way.Main };
                        if (on.Closed)
                        {
                            if (way.Kind == Motorway) Narrow(way, start, 60f, 6.5f, 1.45f);
                            Enter(on, way, start, j);
                            continue;
                        }
                        float middle = at + on.Half * cosine / sine, half = (way.Half + j.Flare) / sine;
                        j.Corner = j.Edge + j.Flare;
                        j.Least = j.Edge;
                        on.Mouths.Add(new Mouth { From = middle - half, To = middle + half, Side = j.Side, Joint = j });
                    }
                    else
                    {
                        foreach (Joint n in nodes)
                            if ((n.X - x) * (n.X - x) + (n.Z - z) * (n.Z - z) < Same * Same && n.Arms[0].Key.Rail == way.Rail) j = n;
                        if (j == null) nodes.Add(j = new Joint { X = x, Z = z });
                        j.Arms.Add(new KeyValuePair<Way, bool>(way, start));
                        j.Main |= way.Main;
                    }
                    if (start) way.Start = j;
                    else way.End = j;
                }
            foreach (Way ring in Ways)
                if (ring.Closed) Around(ring);
            foreach (Joint n in nodes)
            {
                if (n.Arms.Count == 1)       // nothing to meet
                {
                    if (n.Arms[0].Value) n.Arms[0].Key.Start = null;
                    else n.Arms[0].Key.End = null;
                    continue;
                }
                bool plain = n.Arms.Count == 2;
                float half = 0f;
                float[] tx = new float[2], tz = new float[2];
                for (int k = 0; k < n.Arms.Count; k++)
                {
                    Way w = n.Arms[k].Key;
                    half = Math.Max(half, w.Half);
                    if (k > 1) continue;
                    w.At(n.Arms[k].Value ? 0f : w.Length, out double x, out double z, out float y, out tx[k], out tz[k]);
                    if (n.Arms[k].Value) continue;
                    tx[k] = -tx[k];
                    tz[k] = -tz[k];
                }
                float turn = tx[0] * tx[1] + tz[0] * tz[1];
                n.Straight = plain && turn < (n.Arms[0].Key.Rail ? -0.9f : -0.985f);
                plain &= turn < -0.8f;       // one road going on: only the notch of its bend is filled
                n.Radius = n.Straight ? 0f : half + (plain ? 0f : 3f);
                if (!n.Straight) continue;
                float l = Math.Max((float)Math.Sqrt((tx[0] - tx[1]) * (tx[0] - tx[1]) + (tz[0] - tz[1]) * (tz[0] - tz[1])), 1e-6f);
                n.Dx = (tx[0] - tx[1]) / l;
                n.Dz = (tz[0] - tz[1]) / l;
                // The wider one comes to the width of the other.
                KeyValuePair<Way, bool> a = n.Arms[0], b = n.Arms[1];
                if (a.Key.Half < b.Key.Half) (a, b) = (b, a);
                if (a.Key.Half > b.Key.Half + 0.05f) Narrow(a.Key, a.Value, a.Key.Main ? 6f * (a.Key.Half - b.Key.Half) + 20f : 15f, b.Key.Half, 0.16f);
            }
        }

        private static void Narrow(Way way, bool start, float length, float half, float inner)
        {
            Taper t = new Taper { Length = Math.Min(length, 0.45f * way.Length), Half = half, Inner = inner };
            if (start) way.AtStart = t;
            else way.AtEnd = t;
        }

        private static void Enter(Way ring, Way way, bool start, Joint j)
        {
            if (start) way.Start = j;
            else way.End = j;
            j.Radius = way.HalfAt(start ? 0f : way.Length);
            ring.Mouths.Add(new Mouth { Joint = j, Side = j.Side });
        }

        // The roads into a roundabout widen as far as those beside them leave room.
        private static void Around(Way ring)
        {
            List<Joint> all = new List<Joint>();
            foreach (Mouth m in ring.Mouths) all.Add(m.Joint);
            all.Sort((a, b) => a.At.CompareTo(b.At));
            ring.Mouths.Clear();
            float radius = ring.Length / 6.2832f, edge = radius + ring.Half;
            for (int k = 0; k < all.Count; k++)
            {
                Joint j = all[k];
                float before = k > 0 ? j.At - all[k - 1].At : j.At + ring.Length - all[all.Count - 1].At, after = k + 1 < all.Count ? all[k + 1].At - j.At : all[0].At + ring.Length - j.At;
                // Its corners are arcs that touch its own edge and the roundabout's.
                float Turn() => (float)Math.Asin(Math.Min(1f, (j.Radius + j.Flare) / (edge + j.Flare)));
                while (j.Flare > 1.5f && Turn() > 0.5f * Math.Min(before, after) / radius - 0.02f) j.Flare -= 0.25f;
                float out_ = j.Radius + j.Flare, along = (float)Math.Sqrt(Math.Max((edge + j.Flare) * (edge + j.Flare) - out_ * out_, 0f)), reach = Turn() * radius;
                j.Corner = along - radius;
                j.Least = along * edge / (edge + j.Flare) - radius;
                for (int turn = -1; turn <= 1; turn++)       // it goes on over the ring's start
                    if (j.At + reach > -turn * ring.Length && j.At - reach < (1 - turn) * ring.Length)
                        ring.Mouths.Add(new Mouth { From = j.At + turn * ring.Length - reach, To = j.At + turn * ring.Length + reach, Side = j.Side, Joint = j });
            }
        }

        // The road on whose surface a lane ends (or starts), running the same way; where that road ends too, the lane goes on for it.
        private void Merge(Way ramp, bool start)
        {
            int e = start ? 0 : ramp.X.Length - 1;
            double x = ramp.X[e], z = ramp.Z[e];
            if (!cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return;
            ramp.At(start ? 0f : ramp.Length, out double px, out double pz, out float y, out float dx, out float dz);
            Way on = null;
            float at = 0f, side = 0f, near = float.MaxValue;
            for (int i = 0; i < list.Count; i += 2)
            {
                Way o = Ways[list[i]];
                if (o == ramp || o.Kind == Ramp || o.Tube || o.Closed || o.Rail != ramp.Rail) continue;
                o.Project(x, z, o.S[list[i + 1]], 1f, out float s, out float right, out float past);
                o.At(s, out double ox, out double oz, out float oy, out float odx, out float odz);
                double off = Math.Sqrt((ox - x) * (ox - x) + (oz - z) * (oz - z));      // only a part of the road was looked at
                if (off > o.Half + 1.6f || Math.Abs(right) > o.Half + 1.6f || past > 1f || Math.Abs(oy - y) > 1.5f || Math.Abs(odx * dx + odz * dz) < 0.9f || off >= near) continue;
                on = o;
                at = s;
                side = right;
                near = (float)off;
            }
            if (on == null || ramp.Rail && (at < 2f || at > on.Length - 2f)) return;       // rails that end where others do go on as one
            Joint j = new Joint { X = x, Z = z, Through = on, At = at, Side = side >= 0f ? 1f : -1f, Merge = true, Main = true };
            if (start) ramp.Start = j;
            else ramp.End = j;
            bool first = at < 0.5f;
            if (first || at > on.Length - 0.5f)
            {
                j.Fork = true;
                Joint fork = first ? on.Start : on.End;
                if (fork == null)
                {
                    fork = new Joint { X = on.X[first ? 0 : on.X.Length - 1], Z = on.Z[first ? 0 : on.X.Length - 1], Main = true, Lanes = new List<KeyValuePair<Way, bool>>() };
                    if (first) on.Start = fork;
                    else on.End = fork;
                    Narrow(on, first, 40f, Math.Abs(side) + ramp.Half, Math.Abs(side) - ramp.Half + 0.43f);
                }
                fork.Lanes.Add(new KeyValuePair<Way, bool>(ramp, start));
                return;
            }
            // As far as they lie side by side at one height.
            float from = at, to = at, last = at;
            for (float d = 0f; d < ramp.Length; d += 5f)
            {
                ramp.At(start ? d : ramp.Length - d, out px, out pz, out y, out dx, out dz);
                on.Project(px, pz, last, 30f, out last, out float right, out float past);
                on.At(last, out px, out pz, out float oy, out dx, out dz);
                if (past > 0f || Math.Abs(right) - ramp.Half > on.Half + 0.2f || Math.Abs(oy - y) > 0.3f) break;
                j.Side = right >= 0f ? 1f : -1f;
                from = Math.Min(from, last);
                to = Math.Max(to, last);
            }
            on.Mouths.Add(new Mouth { From = from, To = to, Side = j.Side, Joint = j });
        }

        private struct Cut
        {
            public float S;
            public Way On;
            public double[] At;       // x, z, height
        }

        // Small roads that cross a large one at its level, and all that cross rails, become two that end there, one from each side.
        private bool Cross()
        {
            Dictionary<Way, List<Cut>> cuts = new Dictionary<Way, List<Cut>>();
            foreach (List<int> list in cells.Values)
                for (int i = 0; i < list.Count; i += 2)
                {
                    Way on = Ways[list[i]];
                    if (!on.Main || on.Tube || on.Closed || on.Kind == Ramp) continue;
                    int k = list[i + 1];
                    double ax = on.X[k], az = on.Z[k], ux = on.X[k + 1] - ax, uz = on.Z[k + 1] - az;
                    for (int j = 0; j < list.Count; j += 2)
                    {
                        Way w = Ways[list[j]];
                        if (w == on || w.Tube || w.Closed || w.Kind >= Motorway || w.Main && on.Kind != Motorway && !on.Rail) continue;
                        int e = list[j + 1];
                        double bx = w.X[e], bz = w.Z[e], vx = w.X[e + 1] - bx, vz = w.Z[e + 1] - bz, d = ux * vz - uz * vx;
                        if (Math.Abs(d) < 1e-6) continue;
                        double t = ((bx - ax) * vz - (bz - az) * vx) / d, q = ((bx - ax) * uz - (bz - az) * ux) / d;
                        if (t < 0.0 || t > 1.0 || q < 0.0 || q > 1.0) continue;
                        float s = w.S[e] + (float)q * (w.S[e + 1] - w.S[e]), at = on.S[k] + (float)t * (on.S[k + 1] - on.S[k]), y = w.Y[e] + (float)q * (w.Y[e + 1] - w.Y[e]);
                        if (s < 40f || s > w.Length - 40f || at < 20f || at > on.Length - 20f || Math.Abs(on.Y[k] + (on.Y[k + 1] - on.Y[k]) * t - y) > 3.0) continue;
                        if (!cuts.TryGetValue(w, out List<Cut> all)) cuts[w] = all = new List<Cut>();
                        if (all.TrueForAll(c => Math.Abs(c.S - s) > 60f)) all.Add(new Cut { S = s, On = on, At = new[] { bx + q * vx, bz + q * vz, y } });
                    }
                }
            foreach (KeyValuePair<Way, List<Cut>> cut in cuts)
            {
                Way w = cut.Key;
                cut.Value.Sort((a, b) => a.S.CompareTo(b.S));
                int at = Ways.IndexOf(w), from = 0;
                Ways.RemoveAt(at);
                for (int c = 0; c <= cut.Value.Count; c++)
                {
                    int to = from;
                    while (to < w.S.Length && (c == cut.Value.Count || w.S[to] < cut.Value[c].S - 0.5f)) to++;
                    List<double[]> p = new List<double[]>();
                    if (c > 0) p.Add(cut.Value[c - 1].At);
                    for (int k = from; k < to; k++)
                        if (c == 0 || w.S[k] > cut.Value[c - 1].S + 0.5f) p.Add(new[] { w.X[k], w.Z[k], w.Y[k] });
                    if (c < cut.Value.Count) p.Add(cut.Value[c].At);
                    from = to;
                    // What only ran along it for a while is left out.
                    Way on = cut.Value[Math.Min(c, cut.Value.Count - 1)].On;
                    if ((c < cut.Value.Count ? cut.Value[c].S : w.Length) - (c > 0 ? cut.Value[c - 1].S : 0f) < 250f && !on.Rail && On(on, p[0]) && On(on, p[p.Count - 1])) continue;
                    Way part = new Way { Kind = w.Kind, Main = w.Main, Half = w.Half, X = new double[p.Count], Z = new double[p.Count], Y = new float[p.Count], S = new float[p.Count] };
                    double s = 0.0;
                    for (int k = 0; k < p.Count; k++)
                    {
                        part.X[k] = p[k][0];
                        part.Z[k] = p[k][1];
                        part.Y[k] = (float)p[k][2];
                        if (k > 0) s += Math.Sqrt((p[k][0] - p[k - 1][0]) * (p[k][0] - p[k - 1][0]) + (p[k][1] - p[k - 1][1]) * (p[k][1] - p[k - 1][1]));
                        part.S[k] = (float)s;
                    }
                    Ways.Insert(at++, part);
                }
            }
            return cuts.Count > 0;
        }

        private static bool On(Way way, double[] p)
        {
            way.Project(p[0], p[1], 0.5f * way.Length, way.Length, out float s, out float right, out float past);
            return Math.Abs(right) < way.Half + 1f && past < 1f;
        }

        private void Lines()
        {
            for (int w = 0; w < Ways.Count; w++)
            {
                Way way = Ways[w];
                for (int k = 0; k + 1 < way.X.Length; k++)
                {
                    if (way.Tube && way.S[k] > Cutting * larger && way.S[k + 1] < way.Length - Cutting * larger) continue;     // nothing of it is seen from above
                    for (int a = Of(Math.Min(way.X[k], way.X[k + 1]) - Margin); a <= Of(Math.Max(way.X[k], way.X[k + 1]) + Margin); a++)
                    for (int b = Of(Math.Min(way.Z[k], way.Z[k + 1]) - Margin); b <= Of(Math.Max(way.Z[k], way.Z[k + 1]) + Margin); b++)
                    {
                        if (!cells.TryGetValue(Key(a, b), out List<int> list)) cells[Key(a, b)] = list = new List<int>(8);
                        list.Add(w);
                        list.Add(k);
                    }
                }
            }
        }

        private static int Of(double v) => (int)Math.Floor(v / Cell);
        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        // Whether a road's edge (walks: or its pavement's) is less than `beside` m (at most 23) from the place.
        public bool Near(float x, float z, float beside, bool walks = false)
        {
            if (!cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return false;
            for (int i = 0; i < list.Count; i += 2)
            {
                Way w = Ways[list[i]];
                int k = list[i + 1];
                double ax = x - w.X[k], az = z - w.Z[k], ux = w.X[k + 1] - w.X[k], uz = w.Z[k + 1] - w.Z[k];
                double t = Math.Max(0.0, Math.Min(1.0, (ax * ux + az * uz) / Math.Max(ux * ux + uz * uz, 1e-6)));
                ax -= t * ux;
                az -= t * uz;
                double r = w.Half + beside + (walks && w.Walks.Count > 0 ? Streets.Wide : 0f) + (w.Tube ? Portal : 0f);
                if (ax * ax + az * az < r * r) return true;
            }
            return false;
        }

        private const float Portal = 3f;      // m that what stands at a tunnel's mouth reaches beyond the road

        // On the level ground of an interchange: grass, no trees.
        public bool OnPad(float x, float z)
        {
            foreach (Way p in Pads)
            {
                double r = p.Half + p.Length;
                if (Math.Abs(p.X[0] - x) > r || Math.Abs(p.Z[0] - z) > r) continue;
                for (int k = 0; k + 1 < p.X.Length; k++)
                {
                    double ax = x - p.X[k], az = z - p.Z[k], ux = p.X[k + 1] - p.X[k], uz = p.Z[k + 1] - p.Z[k];
                    double t = Math.Max(0.0, Math.Min(1.0, (ax * ux + az * uz) / Math.Max(ux * ux + uz * uz, 1e-6)));
                    ax -= t * ux;
                    az -= t * uz;
                    if (ax * ax + az * az < p.Half * p.Half) return true;
                }
            }
            return false;
        }

        // Whether a road passes less than `beside` m from the place, more than `lower` m under the height y.
        public bool Under(double x, double z, float y, float lower, float beside, Way not)
        {
            if (!cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return false;
            for (int i = 0; i < list.Count; i += 2)
            {
                Way w = Ways[list[i]];
                int k = list[i + 1];
                if (w == not || w.Tube) continue;
                double ax = x - w.X[k], az = z - w.Z[k], ux = w.X[k + 1] - w.X[k], uz = w.Z[k + 1] - w.Z[k];
                double t = Math.Max(0.0, Math.Min(1.0, (ax * ux + az * uz) / Math.Max(ux * ux + uz * uz, 1e-6)));
                ax -= t * ux;
                az -= t * uz;
                if (ax * ax + az * az < (w.Half + beside) * (w.Half + beside) && w.Y[k] + (w.Y[k + 1] - w.Y[k]) * t < y - lower) return true;
            }
            return false;
        }

        public const float Sees = 25f;

        // m from the place to the nearest road's edge (0: on it), Sees at most.
        public float Distance(float x, float z)
        {
            float best = Sees;
            if (cells.Count == 0 || !cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return best;
            for (int i = 0; i < list.Count; i += 2)
            {
                Way w = Ways[list[i]];
                int k = list[i + 1];
                double ax = x - w.X[k], az = z - w.Z[k], ux = w.X[k + 1] - w.X[k], uz = w.Z[k + 1] - w.Z[k];
                double t = Math.Max(0.0, Math.Min(1.0, (ax * ux + az * uz) / Math.Max(ux * ux + uz * uz, 1e-6)));
                ax -= t * ux;
                az -= t * uz;
                best = Math.Min(best, Math.Max((float)Math.Sqrt(ax * ax + az * az) - w.Half - (w.Tube ? Portal : 0f), 0f));
            }
            return best;
        }

        // Whether one may lie in the square (cells of 128 m are looked at).
        public bool Touches(float xMin, float zMin, float size)
        {
            if (cells.Count == 0) return false;
            for (int a = Of(xMin); a <= Of(xMin + size); a++)
            for (int b = Of(zMin); b <= Of(zMin + size); b++)
                if (cells.ContainsKey(Key(a, b))) return true;
            return false;
        }

        // roads.py's pack(). Its last ones, the stubs at the region's borders, are parts of the others.
        public static List<Way> Read(byte[] data)
        {
            if (data.Length < 24 || data[0] != 'S' || data[1] != 'P' || data[2] != '2' || data[3] != 'R') throw new FormatException("not a file of roads");
            if (BitConverter.ToInt32(data, 4) != Version) throw new FormatException("a file of roads of another version");
            int n = BitConverter.ToInt32(data, 16), at = 24;
            List<Way> ways = new List<Way>(n);
            for (int r = 0; r < n; r++)
            {
                if (at + 32 > data.Length) throw new FormatException("a damaged file of roads");
                int flags = BitConverter.ToInt32(data, at), kind = flags % Tube, points = BitConverter.ToInt32(data, at + 4);
                double x0 = BitConverter.ToDouble(data, at + 8), z0 = BitConverter.ToDouble(data, at + 16);
                float own = (float)BitConverter.ToDouble(data, at + 24);
                at += 32;
                if (flags < 0 || kind >= Halves.Length || points < 2 || points > 1000000 || at + 12L * points > data.Length) throw new FormatException("a damaged file of roads");
                Way w = new Way { Kind = kind, Main = kind == 1 || kind == 3 || kind == 5 || kind >= Motorway,   // main roads, the streets of cities, the roads to the towns
                    Half = kind == Pad ? own : Halves[kind], Tube = (flags & Tube) != 0, Closed = kind == Ring,
                    X = new double[points], Z = new double[points], Y = new float[points], S = new float[points] };
                double s = 0.0;
                for (int k = 0; k < points; k++, at += 12)
                {
                    w.X[k] = x0 + BitConverter.ToSingle(data, at);
                    w.Z[k] = z0 + BitConverter.ToSingle(data, at + 4);
                    w.Y[k] = BitConverter.ToSingle(data, at + 8);
                    if (!(Math.Abs(w.X[k]) < 1e9 && Math.Abs(w.Z[k]) < 1e9 && Math.Abs(w.Y[k]) < 1e6)) throw new FormatException("a damaged file of roads");
                    if (k > 0) s += Math.Sqrt((w.X[k] - w.X[k - 1]) * (w.X[k] - w.X[k - 1]) + (w.Z[k] - w.Z[k - 1]) * (w.Z[k] - w.Z[k - 1]));
                    w.S[k] = (float)s;
                    if (k > 0 && !(w.S[k] - w.S[k - 1] < 1e4f)) throw new FormatException("a damaged file of roads");
                }
                ways.Add(w);
            }
            return ways;
        }
    }
}
