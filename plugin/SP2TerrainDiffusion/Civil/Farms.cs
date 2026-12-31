using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What grows on a field; the order is the server's (server/sp2td/civ/farms.py, CROPS).
    internal enum Crop { Ploughed, Wheat, Maize, Soy, Rapeseed, Sunflowers, Vegetables, Rice, Cotton, Cane, Hay, Pasture, Vines, Orchard, Olives, Bananas, Palms }

    // The farmland of the regions known, as the server laid it out. The ground under it is the generated one, and what a road, a house or the water takes out of
    // a field is cut out here (FieldMesh, TreePlanter). Only numbers; never changes once made, so workers may read it.
    internal sealed class Farms
    {
        public static readonly Farms Empty = new Farms(new List<Estate>());
        public static volatile Farms Shown = Empty;    // Known, or Empty while they are turned off (Fields): what the ground and the trees go by
        public static volatile Farms Known = Empty;    // replaced as a whole, with the roads (Roads.Collect)

        public const int Crops = 17;
        public const float Rows = 24f;       // m after which the pictures of the crops repeat: 24 rows of maize, 3 of fruit trees
        public const float Trees = 8f;       // m between the trees of an orchard
        public const float Beyond = 24f;     // m: Depth looks that far outside a field

        // The steepest ground (m per m, over 30 m) each crop stands on: the plan knows the land every 240 and 60 m and not the valleys the rivers cut into it later.
        // Beyond that the wood goes on through the field.
        public static readonly float[] Steep = { 0.28f, 0.3f, 0.28f, 0.26f, 0.3f, 0.3f, 0.24f, 0.15f, 0.26f, 0.3f, 0.4f, 0.55f, 0.45f, 0.4f, 0.5f, 0.4f, 0.4f };

        public sealed class Field
        {
            public Crop Crop;
            public float X, Z;                       // its middle (absolute m)
            public float[] Px, Pz;                   // corners from the middle, counted so that the inside is on the left; null: a circle
            public float Radius;                     // of the circle; of the circle around the corners
            public float SinH, CosH;                 // the direction of its rows
            public float Luck;                       // 0..1
            public float Area;                       // m2
            public bool Giant;

            // m inside it (negative: outside, along its sides' lines, so a little less than the true distance at the corners).
            public float Depth(float x, float z)
            {
                float dx = x - X, dz = z - Z;
                if (Px == null) return Radius - (float)Math.Sqrt(dx * dx + dz * dz);
                float best = float.MaxValue;
                for (int k = 0, n = Px.Length; k < n; k++)
                {
                    int e = k + 1 == n ? 0 : k + 1;
                    float ux = Px[e] - Px[k], uz = Pz[e] - Pz[k];
                    best = Math.Min(best, (ux * (dz - Pz[k]) - uz * (dx - Px[k])) / (float)Math.Sqrt(ux * ux + uz * uz));
                }
                return best;
            }

            // Along its rows and across them, m from its middle; and back.
            public void Row(float x, float z, out float along, out float across)
            {
                along = (x - X) * SinH + (z - Z) * CosH;
                across = (x - X) * CosH - (z - Z) * SinH;
            }

            public void Place(float along, float across, out float x, out float z)
            {
                x = X + along * SinH + across * CosH;
                z = Z + along * CosH - across * SinH;
            }
        }

        public sealed class Estate
        {
            public double X, Z;
            public bool Giant;
            public float Temp, Dry, Km2;
            public Field[] Fields;
            public Villages.House[] Houses;
        }

        // The fields that reach into one square of the world: what Fields shows and drops together.
        public sealed class Square
        {
            public float X, Z, Size;     // its middle
            public Field[] Fields;
        }

        private const int Version = 2, Columns = 16;
        private const float Cell = 128f;

        public readonly List<Estate> Estates;
        public readonly List<Square> Squares = new List<Square>();
        public readonly int Count;                   // of fields
        public readonly float Km2;
        private readonly HashSet<long> wide = new HashSet<long>();      // the squares with fields: for large places
        private readonly float side;
        private readonly Dictionary<long, List<Field>> cells = new Dictionary<long, List<Field>>();

        public Farms(List<Estate> estates, float square = 960f)
        {
            Estates = estates;
            side = square;
            Dictionary<long, List<Field>> squares = new Dictionary<long, List<Field>>();
            foreach (Estate e in estates)
            {
                Km2 += e.Km2;
                Count += e.Fields.Length;
                foreach (Field f in e.Fields)
                {
                    Into(cells, f, Cell, Beyond);
                    Into(squares, f, square, 0f);
                }
            }
            foreach (long s in squares.Keys) wide.Add(s);
            foreach (KeyValuePair<long, List<Field>> s in squares)
                Squares.Add(new Square { X = ((int)(s.Key >> 32) + 0.5f) * square, Z = ((int)s.Key + 0.5f) * square, Size = square, Fields = s.Value.ToArray() });
        }

        private static void Into(Dictionary<long, List<Field>> all, Field f, float size, float margin)
        {
            float r = f.Radius + margin, x0 = -r, x1 = r, z0 = -r, z1 = r;
            if (f.Px != null)
            {
                x0 = z0 = float.MaxValue;
                x1 = z1 = float.MinValue;
                for (int k = 0; k < f.Px.Length; k++)
                {
                    x0 = Math.Min(x0, f.Px[k] - margin);
                    x1 = Math.Max(x1, f.Px[k] + margin);
                    z0 = Math.Min(z0, f.Pz[k] - margin);
                    z1 = Math.Max(z1, f.Pz[k] + margin);
                }
            }
            for (int a = (int)Math.Floor((f.X + x0) / size); a <= (int)Math.Floor((f.X + x1) / size); a++)
            for (int b = (int)Math.Floor((f.Z + z0) / size); b <= (int)Math.Floor((f.Z + z1) / size); b++)
            {
                if (f.Depth((a + 0.5f) * size, (b + 0.5f) * size) < -(0.71f * size + margin)) continue;
                if (!all.TryGetValue(Key(a, b), out List<Field> here)) all[Key(a, b)] = here = new List<Field>(4);
                here.Add(f);
            }
        }

        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        // The field at the place, or the nearest one, and m inside it (negative: outside); null and -Beyond where none is near.
        public Field At(float x, float z, out float depth)
        {
            depth = -Beyond;
            if (cells.Count == 0 || !cells.TryGetValue(Key((int)Math.Floor(x / Cell), (int)Math.Floor(z / Cell)), out List<Field> here)) return null;
            Field best = null;
            foreach (Field f in here)
            {
                float d = f.Depth(x, z);
                if (d <= depth) continue;
                depth = d;
                best = f;
                if (d > 0f) break;
            }
            return best;
        }

        // Those that reach into the square (cells of 128 m are looked at), each once.
        public List<Field> In(float xMin, float zMin, float size)
        {
            List<Field> found = null;
            if (cells.Count == 0) return null;
            for (int a = (int)Math.Floor(xMin / Cell); a <= (int)Math.Floor((xMin + size) / Cell); a++)
            for (int b = (int)Math.Floor(zMin / Cell); b <= (int)Math.Floor((zMin + size) / Cell); b++)
            {
                if (!cells.TryGetValue(Key(a, b), out List<Field> here)) continue;
                if (found == null) found = new List<Field>();
                foreach (Field f in here)
                    if (!found.Contains(f)) found.Add(f);
            }
            return found;
        }

        public bool Touches(float xMin, float zMin, float size)
        {
            if (cells.Count == 0) return false;
            if (size > side)
            {
                for (int a = (int)Math.Floor(xMin / side); a <= (int)Math.Floor((xMin + size) / side); a++)
                for (int b = (int)Math.Floor(zMin / side); b <= (int)Math.Floor((zMin + size) / side); b++)
                    if (wide.Contains(Key(a, b))) return true;
                return false;
            }
            for (int a = (int)Math.Floor(xMin / Cell); a <= (int)Math.Floor((xMin + size) / Cell); a++)
            for (int b = (int)Math.Floor(zMin / Cell); b <= (int)Math.Floor((zMin + size) / Cell); b++)
                if (cells.ContainsKey(Key(a, b))) return true;
            return false;
        }

        // Its farmsteads as places of Villages: the same buildings.
        public IEnumerable<Villages.Place> Farmsteads()
        {
            foreach (Estate e in Estates)
                if (e.Houses.Length > 0)
                    yield return new Villages.Place { Name = "a farm", Function = "farming", Farm = true, People = 3 * e.Houses.Length, Temp = e.Temp, Dry = e.Dry, X = e.X, Z = e.Z, Houses = e.Houses };
        }

        // farms.py's pack().
        public static List<Estate> Read(byte[] data)
        {
            if (data.Length < 20 || data[0] != 'S' || data[1] != 'P' || data[2] != '2' || data[3] != 'F' || BitConverter.ToInt32(data, 4) != Version)
                throw new FormatException("not a file of farms");
            int n = BitConverter.ToInt32(data, 16), at = 20;
            List<Estate> all = new List<Estate>();
            for (int k = 0; k < n; k++)
            {
                if (at + 40 > data.Length) throw new FormatException("a damaged file of farms");
                Estate e = new Estate { X = BitConverter.ToDouble(data, at), Z = BitConverter.ToDouble(data, at + 8), Giant = BitConverter.ToInt32(data, at + 24) != 0,
                                        Temp = BitConverter.ToSingle(data, at + 28), Dry = BitConverter.ToSingle(data, at + 32), Km2 = BitConverter.ToSingle(data, at + 36) };
                int fields = BitConverter.ToInt32(data, at + 16), houses = BitConverter.ToInt32(data, at + 20);
                at += 40;
                if (fields < 0 || fields > 100000 || houses < 0 || houses > 1000 || at + 4L * Columns * fields + 4L * Villages.Columns * houses > data.Length || !(Math.Abs(e.X) < 1e9 && Math.Abs(e.Z) < 1e9))
                    throw new FormatException("a damaged file of farms");
                e.Fields = new Field[fields];
                for (int f = 0; f < fields; f++, at += 4 * Columns) e.Fields[f] = One(data, at, e);
                e.Houses = Villages.Buildings(data, at, houses, e.X, e.Z);
                at += 4 * Villages.Columns * houses;
                all.Add(e);
            }
            return all;
        }

        private static Field One(byte[] data, int at, Estate e)
        {
            float F(int c) => BitConverter.ToSingle(data, at + 4 * c);
            for (int c = 0; c < Columns; c++)
                if (!(Math.Abs(F(c)) < 1e5f)) throw new FormatException("a damaged file of farms");
            int crop = (int)F(0), n = (int)F(1);
            if (crop < 0 || crop >= Crops || n != 1 && (n < 3 || n > 6)) throw new FormatException("a damaged file of farms");
            Field f = new Field { Crop = (Crop)crop, SinH = (float)Math.Sin(F(2)), CosH = (float)Math.Cos(F(2)), Luck = F(3), Giant = e.Giant };
            if (n == 1)
            {
                f.X = (float)(e.X + F(4));
                f.Z = (float)(e.Z + F(5));
                f.Radius = F(6);
                if (!(f.Radius > 1f && f.Radius < 2000f)) throw new FormatException("a damaged file of farms");
                f.Area = (float)Math.PI * f.Radius * f.Radius;
                return f;
            }
            double mx = 0.0, mz = 0.0, area = 0.0;
            for (int k = 0; k < n; k++)
            {
                int q = (k + 1) % n;
                mx += F(4 + 2 * k) / n;
                mz += F(5 + 2 * k) / n;
                area += (double)F(4 + 2 * k) * F(5 + 2 * q) - (double)F(4 + 2 * q) * F(5 + 2 * k);
            }
            f.X = (float)(e.X + mx);
            f.Z = (float)(e.Z + mz);
            f.Area = 0.5f * (float)Math.Abs(area);
            f.Px = new float[n];
            f.Pz = new float[n];
            for (int k = 0; k < n; k++)
            {
                int c = area > 0.0 ? k : n - 1 - k;
                f.Px[k] = (float)(e.X + F(4 + 2 * c) - f.X);
                f.Pz[k] = (float)(e.Z + F(5 + 2 * c) - f.Z);
                f.Radius = Math.Max(f.Radius, (float)Math.Sqrt(f.Px[k] * f.Px[k] + f.Pz[k] * f.Pz[k]));
            }
            return f;
        }
    }
}
