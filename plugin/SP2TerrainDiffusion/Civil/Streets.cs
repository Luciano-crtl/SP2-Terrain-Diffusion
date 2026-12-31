using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What makes streets of roads: pavements, lamps, wooden poles with wires, and the trees along avenues, in parks, gardens and graveyards. Worked out
    // from the roads and the houses beside them, once, when both are read. Only numbers.
    internal static class Streets
    {
        public const float Wide = 1.8f, Curb = 0.14f;      // m: a pavement, and its height over the road
        public const float LampOff = 0.45f, PoleOff = 1.15f, TreeOff = 0.95f;     // m from the road's edge
        public const float LampHigh = 7.4f, LampArm = 1.5f, PoleHigh = 8.2f, PoleLamp = 5.8f, PoleArm = 1.1f;
        public const float MastHigh = 10.5f, MastArm = 2.6f;      // beside motorways
        private const float Around = 300f;                       // m along a motorway before and after an interchange's lanes that are lit too
        private const float CityNear = 3000f;                    // m from a city's middle in which a motorway is lit
        private const float Step = 4f;

        public struct Walk
        {
            public float From, To;       // m along the road
            public int Side;             // 1 right, -1 left
        }

        public struct Post
        {
            public float S;
            public int Side;
            public bool Wood;            // a pole with wires, else a lamp post
            public bool High;            // that one beside a motorway
            public float Next;           // m along of the pole its wires go to; NaN: none
        }

        public struct Tree
        {
            public float X, Z, Road, Luck, Other, Size;    // Road: height of the street it stands on (NaN: none); Size: 0..1 of what its kind can be
            public Place Where;
        }

        public enum Place { Street, Park, Garden, Graves }

        // Gives every road its pavements, posts and trees.
        public static void Dress(RoadNet net, Villages villages)
        {
            if (villages.Count == 0) return;
            List<(double X, double Z)> heads = new List<(double, double)>();            // of the lamps at interchanges: their pools of light must not overlap
            foreach (RoadNet.Way way in net.Ways)
                if (way.Tube) continue;
                else if (way.Kind == RoadNet.Motorway || way.Kind == RoadNet.Ramp) Masts(net, way, villages, heads);
                else if (way.Closed) Round(way, villages);
                else if (way.Kind != 4 && way.Kind != 6 && way.Kind < RoadNet.Motorway) Dress(way, villages);
            net.Dressed();
        }

        // Tall lamps along a motorway near a city and all over its interchanges, on one side and the other in turn.
        private static void Masts(RoadNet net, RoadNet.Way way, Villages villages, List<(double X, double Z)> heads)
        {
            int k = 0;
            for (float s = 22f; s < way.Length - 10f; s += 45f, k++)
            {
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                bool meeting = way.Kind == RoadNet.Ramp;
                foreach (RoadNet.Mouth m in way.Mouths) meeting |= m.Merge && s > m.From - Around && s < m.To + Around;
                if (!meeting && !InCity(villages, x, z, CityNear)) continue;
                for (int turn = 0; turn < (meeting ? 2 : 1); turn++)      // where one side has no room, the other
                {
                    int side = (k + turn) % 2 == 0 ? 1 : -1;
                    if (!Free(way, s, side, 2f)) continue;
                    Post post = new Post { S = s, Side = side, High = true, Next = float.NaN };
                    if (meeting && !Alone(net, way, post, heads)) continue;
                    way.Posts.Add(post);
                    break;
                }
            }
        }

        // Whether a mast stands clear of the other lanes, and its light of the other masts'.
        private static bool Alone(RoadNet net, RoadNet.Way way, Post post, List<(double X, double Z)> heads)
        {
            Foot(way, post, out double x, out double z, out float y, out float dx, out float dz);
            foreach (RoadNet.Way other in net.Within((float)x - 20f, (float)z - 20f, 40f))
            {
                if (other == way || other.Tube) continue;
                other.Project(x, z, 0.5f * other.Length, other.Length, out float at, out float right, out float past);
                if (past < 1f && Math.Abs(right) < other.HalfAt(at) + 1.5f) return false;
            }
            (double X, double Z) head = (x - post.Side * MastArm * dz, z + post.Side * MastArm * dx);
            foreach ((double X, double Z) h in heads)
                if ((h.X - head.X) * (h.X - head.X) + (h.Z - head.Z) * (h.Z - head.Z) < 37.0 * 37.0) return false;
            heads.Add(head);
            return true;
        }

        // Lamps round a city's roundabout, on its outside between the roads that run in.
        private static void Round(RoadNet.Way way, Villages villages)
        {
            way.At(0f, out double x, out double z, out float y, out float dx, out float dz);
            if (way.Mouths.Count == 0 || !villages.Nearest((float)x, (float)z, false, out Villages.House h, out Villages.Place p, out float d) || !p.City && !p.Town || d > 120f) return;
            int side = way.Mouths[0].Side > 0f ? 1 : -1, n = Math.Max(3, (int)Math.Round(way.Length / 15f));
            if (d < 45f) way.Walks.Add(new Walk { From = 0f, To = way.Length, Side = side });
            for (int k = 0; k < n; k++)
            {
                float s = way.Length * (k + 0.5f) / n;
                if (Free(way, s, side, 0.8f)) way.Posts.Add(new Post { S = s, Side = side, Next = float.NaN });
            }
        }

        private static bool InCity(Villages villages, double x, double z, float near)
        {
            foreach (Villages.Place p in villages.Places)
                if (p.City && (p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) < near * near) return true;
            return false;
        }

        private static void Dress(RoadNet.Way way, Villages villages)
        {
            int n = (int)(way.Length / Step);
            if (n < 4) return;
            byte[][] beside = { new byte[n], new byte[n] };       // 0 nothing, 1 a village, 2 a town, 3 a city
            bool any = false;
            for (int k = 0; k < n; k++)
            {
                float s = (k + 0.5f) * Step;
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                for (int e = 0; e < 2; e++)
                {
                    float off = (e == 0 ? -1f : 1f) * (way.Half + 6f);
                    if (!villages.Nearest((float)(x + off * dz), (float)(z - off * dx), true, out Villages.House h, out Villages.Place p, out float d) || p.Farm || d > 17f) continue;
                    beside[e][k] = (byte)(p.City ? 3 : p.Town ? 2 : 1);
                    any = true;
                }
            }
            if (!any) return;
            bool paved = way.Kind == 3 || way.Kind == 1 || way.Kind == 5;
            uint seed = (uint)(int)(way.X[0] * 3.7) * 2654435761u ^ (uint)(int)(way.Z[0] * 5.3) * 40503u ^ (uint)n;
            if (paved)
                for (int e = 0; e < 2; e++)
                {
                    bool[] on = new bool[n];
                    for (int k = 0; k < n; k++) on[k] = beside[e][k] >= 2;
                    Close(on, way.Kind == 3 ? 22 : 10);
                    for (int k = 0; k < n; k++)
                    {
                        if (!on[k]) continue;
                        int from = k;
                        while (k < n && on[k]) k++;
                        if (k - from < 4) continue;
                        way.Walks.Add(new Walk { From = from == 0 ? 0f : from * Step, To = k == n ? way.Length : k * Step, Side = e == 0 ? -1 : 1 });
                    }
                }
            // Lamp posts stand on the pavements of cities, and trees between them on the avenues.
            foreach (Walk w in way.Walks)
            {
                int middle = Math.Min(n - 1, (int)(0.5f * (w.From + w.To) / Step));
                bool city = false;
                for (int k = Math.Max(0, (int)(w.From / Step)); k < Math.Min(n, w.To / Step); k++) city |= beside[w.Side < 0 ? 0 : 1][k] == 3;
                if (!city) continue;
                for (float s = (float)Math.Ceiling(w.From / 7f) * 7f; s < w.To - 1f; s += 7f)
                {
                    int turn = ((int)Math.Round(s / 7f) + (w.Side > 0 ? 0 : 2)) % 4;
                    if (turn % 2 == 0 && turn == 0)
                    {
                        if (Free(way, s, w.Side, 1.2f)) way.Posts.Add(new Post { S = s, Side = w.Side, Next = float.NaN });
                    }
                    else if (turn % 2 == 1 && (way.Kind == 3 || way.Kind == 1) && Free(way, s, w.Side, 6f) && Hash(seed, s, 1) < 0.86f) way.Trees.Add(new Post { S = s, Side = w.Side });
                }
            }
            if (way.Posts.Count > 0) return;
            // Elsewhere poles with wires, on one side.
            bool[] lit = new bool[n];
            for (int k = 0; k < n; k++) lit[k] = beside[0][k] > 0 || beside[1][k] > 0;
            Close(lit, 20);
            int side = Hash(seed, 0f, 2) < 0.5f ? 1 : -1;
            for (int k = 0; k < n; k++)
            {
                if (!lit[k]) continue;
                int from = k;
                while (k < n && lit[k]) k++;
                float a = Math.Max(from * Step, 9f), b = Math.Min(k * Step, way.Length - 9f);
                if (b - a < 30f) continue;
                int spans = Math.Max(1, (int)Math.Round((b - a) / 38f));
                List<float> at = new List<float>();
                for (int j = 0; j <= spans; j++)
                {
                    float s = Aside(way, a + (b - a) * j / spans, side);
                    way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                    float off = side * (way.Half + PoleOff);
                    if (villages.Clear((float)(x + off * dz), (float)(z - off * dx)) > 0.7f && (at.Count == 0 || s > at[at.Count - 1] + 6f)) at.Add(s);
                }
                for (int j = 0; j < at.Count; j++) way.Posts.Add(new Post { S = at[j], Side = side, Wood = true, Next = j + 1 < at.Count && at[j + 1] - at[j] < 80f ? at[j + 1] : float.NaN });
            }
        }

        private static void Close(bool[] on, int gap)
        {
            int last = -1;
            for (int k = 0; k < on.Length; k++)
            {
                if (!on[k]) continue;
                if (last >= 0 && k - last <= gap)
                    for (int j = last + 1; j < k; j++) on[j] = true;
                last = k;
            }
            // Up to the next corner.
            if (last >= 0 && on.Length - 1 - last <= gap / 2)
                for (int j = last + 1; j < on.Length; j++) on[j] = true;
            int first = Array.IndexOf(on, true);
            if (first > 0 && first <= gap / 2)
                for (int j = 0; j < first; j++) on[j] = true;
        }

        // Away from where other roads run in, and from the ends that join others.
        private static bool Free(RoadNet.Way way, float s, int side, float room)
        {
            if (way.Start != null && s < 9f + room || way.End != null && s > way.Length - 9f - room) return false;
            foreach (RoadNet.Mouth m in way.Mouths)
                if (m.Side * side > 0f && s > m.From - room && s < m.To + room) return false;
            return true;
        }

        private static float Aside(RoadNet.Way way, float s, int side)
        {
            foreach (RoadNet.Mouth m in way.Mouths)
                if (m.Side * side > 0f && s > m.From - 1f && s < m.To + 1f) return s - m.From < m.To - s && m.From > 3f ? m.From - 1.5f : Math.Min(m.To + 1.5f, way.Length - 2f);
            return s;
        }

        private static float Hash(uint seed, float s, int salt) => Water.RiverCurrent.Hash(seed & 0xFFFFFF, (int)Math.Round(s), 400 + salt);

        // Where a post stands: its foot (y: of the road there) and the way along the road.
        public static void Foot(RoadNet.Way way, Post p, out double x, out double z, out float y, out float dx, out float dz)
        {
            way.At(p.S, out x, out z, out y, out dx, out dz);
            float off = p.Side * (way.Half + (p.Wood ? PoleOff : LampOff));
            x += off * dz;
            z -= off * dx;
        }

        // ---- trees ------------------------------------------------------------------------------------------------------------------------------------------

        // Whether a house has a tree in its garden, and where (from its middle: across, to the front).
        public static bool GardenTree(Villages.House h, out float a, out float b)
        {
            a = b = 0f;
            float w = 0.5f * h.LotWidth, back = 0.5f * h.Depth + h.Setback - h.LotDepth, luck = h.Luck * 37f % 1f;
            if (h.Kind != Villages.What.House || luck > 0.55f || w < 5f || -0.5f * h.Depth - back < 6f) return false;
            a = (h.Luck * 53f % 1f < 0.5f ? -1f : 1f) * (w - 2.6f);
            b = back + 3f;
            return true;
        }

        // The trees people planted in a square of ground; none: null.
        public static List<Tree> Trees(RoadNet net, Villages villages, float x0, float z0, float size)
        {
            List<Tree> all = null;
            void Add(double x, double z, Place where, float luck, float other, float big, float road = float.NaN)
            {
                if (x < x0 || z < z0 || x >= x0 + size || z >= z0 + size) return;
                (all = all ?? new List<Tree>()).Add(new Tree { X = (float)x, Z = (float)z, Road = road, Where = where, Luck = luck, Other = other, Size = big });
            }
            foreach (RoadNet.Way way in net.Within(x0, z0, size))
                foreach (Post t in way.Trees)
                {
                    way.At(t.S, out double x, out double z, out float y, out float dx, out float dz);
                    float off = t.Side * (way.Half + TreeOff);
                    uint seed = (uint)(int)(way.X[0] * 3.7) ^ (uint)(int)(way.Z[0] * 5.3);
                    Add(x + off * dz, z - off * dx, Place.Street, (seed % 997) / 997f, Hash(seed, t.S, 3), 0.15f + 0.2f * Hash(seed, t.S, 4), y);     // one kind along a street
                }
            // Those of a park reach over the square's edge.
            const float reach = 70f;
            List<KeyValuePair<Villages.House, Villages.Place>> green = villages.In(x0 - reach, z0 - reach, size + 2f * reach, h => h.Kind == Villages.What.House || h.Kind == Villages.What.Park || h.Kind == Villages.What.Graves || h.Kind == Villages.What.Play);
            if (green == null) return all;
            foreach (KeyValuePair<Villages.House, Villages.Place> kv in green)
            {
                Villages.House h = kv.Key;
                float ha = 0.5f * h.Width, hb = 0.5f * h.Depth;
                int own = (int)(h.Luck * 1e6f);
                void Put(float a, float b, Place where, float luck, float other, float big) => Add(h.X + a * h.CosH + b * h.SinH, h.Z - a * h.SinH + b * h.CosH, where, luck, other, big);
                if (h.Kind == Villages.What.House)
                {
                    if (GardenTree(h, out float ta, out float tb)) Put(ta, tb, Place.Garden, h.Luck * 71f % 1f, h.Luck * 97f % 1f, 0.05f + 0.3f * (h.Luck * 131f % 1f));
                    continue;
                }
                if (h.Kind == Villages.What.Graves || h.Kind == Villages.What.Play)
                {
                    for (int k = 0; k < 4; k++) Put((k % 2 == 0 ? -1f : 1f) * (ha - 1.9f), (k < 2 ? -1f : 1f) * (hb - 1.9f), h.Kind == Villages.What.Graves ? Place.Graves : Place.Park, h.Luck, Rand(own, k, 7), 0.2f + 0.4f * Rand(own, k, 8));
                    continue;
                }
                float ring = 0.24f * Math.Min(ha, hb), diagonal = (float)Math.Sqrt((ha - 1f) * (ha - 1f) + (hb - 1f) * (hb - 1f)), ua = (ha - 1f) / diagonal, ub = (hb - 1f) / diagonal;
                int na = Math.Max(1, (int)(2f * ha / 8.5f)), nb = Math.Max(1, (int)(2f * hb / 8.5f));
                for (int i = 0; i < na; i++)
                for (int j = 0; j < nb; j++)
                {
                    int k = i * 64 + j;
                    float a = ((i + 0.5f) / na * 2f - 1f) * (ha - 1f) + 3f * (Rand(own, k, 1) - 0.5f), b = ((j + 0.5f) / nb * 2f - 1f) * (hb - 1f) + 3f * (Rand(own, k, 2) - 0.5f);
                    // Off the paths, whichever this park has.
                    if (a * a + b * b < (ring + 4f) * (ring + 4f) || Math.Abs(Math.Abs(a) * ub - Math.Abs(b) * ua) < 2.6f || Math.Abs(a) < 2.4f || Math.Abs(b) < 2.4f) continue;
                    if (Math.Abs(a) > ha - 1.8f || Math.Abs(b) > hb - 1.8f || Rand(own, k, 3) > 0.8f) continue;
                    Put(a, b, Place.Park, Rand(own, k, 4), Rand(own, k, 5), 0.2f + 0.6f * Rand(own, k, 6));
                }
            }
            return all;
        }

        private static float Rand(int own, int k, int salt) => Water.RiverCurrent.Hash(own, k, 420 + salt);
    }
}
