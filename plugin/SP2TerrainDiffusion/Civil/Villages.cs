using System;
using System.Collections.Generic;
using System.Text;

namespace SP2TerrainDiffusion.Civil
{
    // The villages, towns and cities of the regions known, as the server laid them out (server/sp2td/civ/villages.py). Their streets are among the roads
    // (RoadNet); the ground under them is levelled in the blocks. Only numbers; never changes once made, so workers may read it.
    internal sealed class Villages
    {
        public static readonly Villages Empty = new Villages(new List<Place>());
        public static volatile Villages Known = Empty;    // replaced as a whole, with the roads (Roads.Collect)

        // yards.py: up to Depot buildings; then piles, ground covers and other things of our own making; from Thing on, models of the game (Things.Kinds).
        public enum What { House, Barn, Hall, Work, Block, Depot, Logs, Heap, Pier, Yard, Paved, Park, Pitch, Play, Graves, Market, Tower, Bales, Crates, Thing = 100 }

        public struct House
        {
            public float X, Z, SinH, CosH, Heading, Width, Depth;    // the middle (absolute m); its front looks along the heading (radians), Width is across it
            public float Floor, Low;                                 // m, as planned: the floor, the lowest ground under it. The blocks' ground may differ by some metres
            public int Floors;                                       // of what is no building: its variant
            public What Kind;
            public float Luck, LotWidth, LotDepth, Setback;          // 0..1; its lot, in whose middle across it stands; m from the lot's front to its own

            public bool Building => Kind <= What.Depot;
            public bool Cover => Kind >= What.Yard && Kind <= What.Graves;      // lies on the ground; other things may stand on it

            // m from its walls; 0 inside.
            public float Distance(float x, float z)
            {
                float dx = x - X, dz = z - Z;
                float a = Math.Max(Math.Abs(dx * CosH - dz * SinH) - 0.5f * Width, 0f), b = Math.Max(Math.Abs(dx * SinH + dz * CosH) - 0.5f * Depth, 0f);
                return (float)Math.Sqrt(a * a + b * b);
            }

            // On the paving between a town building and its street.
            public bool Forecourt(float x, float z)
            {
                if (Kind != What.Block || Setback <= 1.5f) return false;
                float dx = x - X, dz = z - Z, b = dx * SinH + dz * CosH - 0.5f * Depth;
                return b > 0f && b < Setback + 0.8f && Math.Abs(dx * CosH - dz * SinH) < 0.5f * LotWidth;
            }
        }

        public sealed class Place
        {
            public string Name, Function;
            public bool Town, City, Farm;     // Farm: an estate's farmstead (Farms)
            public int People;
            public float Temp, Dry;      // °C and Holdridge's aridity there
            public double X, Z;          // its middle
            public House[] Houses;
        }

        // The buildings of one square of the world: what Houses shows and drops together.
        public sealed class Square
        {
            public const float Size = 240f;
            public float X, Y, Z;        // its middle, the mean of the planned floors
            public House[] Houses;
            public Place[] Places;       // of each
            public House[] Beside;       // these and the ones just outside, without the covers
        }

        private static readonly string[] Functions = { "farming", "logging", "fishing", "mining", "quarrying", "trade", "roadside" };
        private const int Version = 6;
        public const int Columns = 13;    // of a building in the files
        private const float Cell = 64f, Margin = 40f;    // m: Distance() looks that far
        public const float Far = Margin;

        public readonly List<Place> Places;
        public readonly List<Square> Squares = new List<Square>();
        public readonly int Count;        // of buildings
        private readonly House[] all;
        private readonly Place[] of;
        private readonly Dictionary<long, List<int>> cells = new Dictionary<long, List<int>>();

        public Villages(List<Place> places)
        {
            Places = places;
            List<House> list = new List<House>();
            List<Place> owners = new List<Place>();
            foreach (Place p in places)
                foreach (House h in p.Houses)
                {
                    list.Add(h);
                    owners.Add(p);
                    if (h.Building) Count++;
                }
            all = list.ToArray();
            of = owners.ToArray();
            for (int k = 0; k < all.Length; k++)
            {
                float r = 0.5f * (float)Math.Sqrt(all[k].Width * all[k].Width + all[k].Depth * all[k].Depth) + Margin;
                for (int a = Of(all[k].X - r); a <= Of(all[k].X + r); a++)
                for (int b = Of(all[k].Z - r); b <= Of(all[k].Z + r); b++)
                {
                    if (!cells.TryGetValue(Key(a, b), out List<int> here)) cells[Key(a, b)] = here = new List<int>(8);
                    here.Add(k);
                }
            }
            Dictionary<long, List<KeyValuePair<House, Place>>> squares = new Dictionary<long, List<KeyValuePair<House, Place>>>();
            foreach (Place p in places)
                foreach (House h in p.Houses)
                {
                    long key = Key((int)Math.Floor(h.X / Square.Size), (int)Math.Floor(h.Z / Square.Size));
                    if (!squares.TryGetValue(key, out List<KeyValuePair<House, Place>> here)) squares[key] = here = new List<KeyValuePair<House, Place>>();
                    here.Add(new KeyValuePair<House, Place>(h, p));
                }
            foreach (KeyValuePair<long, List<KeyValuePair<House, Place>>> s in squares)
            {
                Square q = new Square { X = ((int)(s.Key >> 32) + 0.5f) * Square.Size, Z = ((int)s.Key + 0.5f) * Square.Size, Houses = new House[s.Value.Count], Places = new Place[s.Value.Count] };
                for (int k = 0; k < q.Houses.Length; k++)
                {
                    q.Houses[k] = s.Value[k].Key;
                    q.Places[k] = s.Value[k].Value;
                    q.Y += q.Houses[k].Floor / q.Houses.Length;
                }
                List<House> beside = new List<House>();
                foreach (House h in q.Houses)
                    if (!h.Cover) beside.Add(h);
                for (int k = 0; k < 9; k++)
                    if (k != 4 && squares.TryGetValue(Key((int)(s.Key >> 32) + k % 3 - 1, (int)s.Key + k / 3 - 1), out List<KeyValuePair<House, Place>> others))
                        foreach (KeyValuePair<House, Place> o in others)
                            if (!o.Key.Cover && Math.Max(Math.Abs(o.Key.X - q.X), Math.Abs(o.Key.Z - q.Z)) < 0.5f * Square.Size + 60f) beside.Add(o.Key);
                q.Beside = beside.ToArray();
                Squares.Add(q);
            }
        }

        private static int Of(float v) => (int)Math.Floor(v / Cell);
        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        // m to the nearest building's walls or whatever else the place has there (0: under or on one), Far at most.
        public float Distance(float x, float z)
        {
            float best = Far;
            if (cells.Count == 0 || !cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return best;
            foreach (int k in list) best = Math.Min(best, all[k].Forecourt(x, z) ? 0f : all[k].Distance(x, z));
            return best;
        }

        // Whether anything of a village may be in the square or less than Far from it.
        public bool Touches(float xMin, float zMin, float size)
        {
            if (cells.Count == 0) return false;
            for (int a = Of(xMin); a <= Of(xMin + size); a++)
            for (int b = Of(zMin); b <= Of(zMin + size); b++)
                if (cells.ContainsKey(Key(a, b))) return true;
            return false;
        }

        // The same without what lies flat on the ground: what an aircraft would run into.
        public float Clear(float x, float z)
        {
            float best = Far;
            if (cells.Count == 0 || !cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return best;
            foreach (int k in list)
                if (!all[k].Cover) best = Math.Min(best, all[k].Distance(x, z));
            return best;
        }

        // The nearest building (or anything people laid out) less than Far away, and the place it belongs to. False: none.
        public bool Nearest(float x, float z, bool anything, out House house, out Place place, out float distance)
        {
            distance = Far;
            house = default;
            place = null;
            if (cells.Count == 0 || !cells.TryGetValue(Key(Of(x), Of(z)), out List<int> list)) return false;
            foreach (int k in list)
            {
                if (!all[k].Building && !anything) continue;
                float d = all[k].Distance(x, z);
                if (d >= distance) continue;
                distance = d;
                house = all[k];
                place = of[k];
            }
            return place != null;
        }

        // The ground covers and lots with a middle in the square; none: null.
        public List<KeyValuePair<House, Place>> In(float xMin, float zMin, float size, Func<House, bool> which)
        {
            List<KeyValuePair<House, Place>> found = null;
            if (cells.Count == 0) return null;
            for (int a = Of(xMin); a <= Of(xMin + size); a++)
            for (int b = Of(zMin); b <= Of(zMin + size); b++)
            {
                if (!cells.TryGetValue(Key(a, b), out List<int> list)) continue;
                foreach (int k in list)
                    if (Of(all[k].X) == a && Of(all[k].Z) == b && all[k].X >= xMin && all[k].Z >= zMin && all[k].X < xMin + size && all[k].Z < zMin + size && which(all[k]))
                        (found = found ?? new List<KeyValuePair<House, Place>>()).Add(new KeyValuePair<House, Place>(all[k], of[k]));
            }
            return found;
        }

        // villages.py's pack().
        public static List<Place> Read(byte[] data)
        {
            if (data.Length < 20 || data[0] != 'S' || data[1] != 'P' || data[2] != '2' || data[3] != 'V' || BitConverter.ToInt32(data, 4) != Version)
                throw new FormatException("not a file of villages");
            int n = BitConverter.ToInt32(data, 16), at = 20;
            List<Place> places = new List<Place>();
            for (int v = 0; v < n; v++)
            {
                if (at + 64 > data.Length) throw new FormatException("a damaged file of villages");
                Place p = new Place { X = BitConverter.ToDouble(data, at), Z = BitConverter.ToDouble(data, at + 8) };
                int function = BitConverter.ToInt32(data, at + 16), houses = BitConverter.ToInt32(data, at + 28), side = BitConverter.ToInt32(data, at + 40), letters = BitConverter.ToInt32(data, at + 52);
                p.Town = BitConverter.ToInt32(data, at + 20) == 1;
                p.City = BitConverter.ToInt32(data, at + 20) == 2;
                p.People = BitConverter.ToInt32(data, at + 24);
                p.Temp = BitConverter.ToSingle(data, at + 44);
                p.Dry = BitConverter.ToSingle(data, at + 48);
                at += 64;
                if (function < 0 || function >= Functions.Length || houses < 0 || houses > 100000 || side < 0 || side > 10000 || letters < 0 || letters > 1000 ||
                    at + letters + 4L * houses * Columns + 8L * side * side > data.Length || !(Math.Abs(p.X) < 1e9 && Math.Abs(p.Z) < 1e9)) throw new FormatException("a damaged file of villages");
                p.Function = Functions[function];
                p.Name = Encoding.UTF8.GetString(data, at, letters);
                at += letters;
                p.Houses = Buildings(data, at, houses, p.X, p.Z);
                at += 4 * Columns * houses + 8 * side * side;    // the ground's plan is the server's own
                places.Add(p);
            }
            return places;
        }

        // Rows of buildings, their places counted from (x, z).
        public static House[] Buildings(byte[] data, int at, int count, double x, double z)
        {
            House[] all = new House[count];
            for (int k = 0; k < count; k++, at += 4 * Columns)
            {
                int row = at;
                float F(int c) => BitConverter.ToSingle(data, row + 4 * c);
                for (int c = 0; c < Columns; c++)
                    if (!(Math.Abs(F(c)) < 1e6f)) throw new FormatException("a damaged file of buildings");
                if (!(Math.Abs(F(0)) < 1e4f && Math.Abs(F(1)) < 1e4f && F(3) > 0f && F(3) < 300f && F(4) > 0f && F(4) < 300f)) throw new FormatException("a damaged file of buildings");
                all[k] = new House
                {
                    X = (float)(x + F(0)), Z = (float)(z + F(1)), Heading = F(2), SinH = (float)Math.Sin(F(2)), CosH = (float)Math.Cos(F(2)), Width = F(3), Depth = F(4), Floor = F(5), Low = F(6),
                    Floors = (int)F(7), Kind = (What)(int)F(8), Luck = F(9), LotWidth = F(10), LotDepth = F(11), Setback = F(12),
                };
            }
            return all;
        }
    }
}
