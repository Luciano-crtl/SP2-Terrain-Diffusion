using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SP2TerrainDiffusion.Water;

namespace SP2TerrainDiffusion.Civil
{
    // The fields of one square (Farms.Square) as a mesh: what grows is a low sheet over the ground, as high as the crop stands, with upright sides, because the
    // colours of the terrain are far too coarse for the edge of a field. Roads, buildings, airfields and water are cut out of it. Things too thin to be seen from
    // afar are apart: the fences of the pastures, the hedges of vines, the arms of the sprinklers. Only numbers, made by workers.
    internal sealed class FieldMesh
    {
        // One vertex after the other around the square's middle: place 3, normal 3, colour (4 bytes in one float, linear; the alpha is not used), picture 2: the order Unity wants.
        public const int Width = 9;

        public sealed class Part
        {
            public readonly List<float> Data = new List<float>();
            public readonly List<int> Indices = new List<int>();
            public int Points => Data.Count / Width;

            public void Clear()
            {
                Data.Clear();
                Indices.Clear();
            }
        }

        public enum Thin { Fence, Vines, Metal }

        // m that each crop's sheet lies over the ground (Crop).
        public static readonly float[] Tall = { 0.10f, 0.65f, 1.9f, 0.5f, 1.05f, 1.35f, 0.22f, 0.5f, 0.75f, 2.5f, 0.12f, 0.1f, 0.1f, 0.12f, 0.1f, 1.0f, 0.12f };

        public readonly Part[] Sheets = new Part[Farms.Crops];
        public readonly Part[] Things = new Part[3];
        public float Y;                                    // the square's middle, absolute m
        public readonly float[] Low = new float[3], High = new float[3];
        public int Lost;                                   // cells left out: steep or under something

        public const float RoadRoom = 3f, HouseRoom = 7f;  // m kept free beside them
        private float[] slopes;                            // at the corners of the squares
        private bool sloping;                              // whether Room looks at them: not in a square whose corners are all level enough
        private float steep;                               // the most for the crop at hand (Farms.Steep)

        private Func<double, double, float> highest;
        private Func<float, float, float> dry;
        private RoadNet roads;
        private Villages villages;
        private float ox, oz, size, step;
        private int n;
        private float[] h;                                  // the ground at the corners of the cells and one row more around them
        private readonly List<Corner> piece = new List<Corner>(16), other = new List<Corner>(16);
        private readonly Dictionary<int, int> shared = new Dictionary<int, int>();
        private Part into;
        private Farms.Field field;
        private float tall;

        private struct Corner
        {
            public float X, Z, Room;
            public bool Cut;       // the side from here to the next corner is an edge of the field
        }

        private FieldMesh()
        {
            for (int k = 0; k < Sheets.Length; k++) Sheets[k] = new Part();
            for (int k = 0; k < Things.Length; k++) Things[k] = new Part();
        }

        private static readonly ConcurrentBag<FieldMesh> spare = new ConcurrentBag<FieldMesh>();

        // Its lists serve another square: once, when nobody reads them any more.
        public void Recycle()
        {
            foreach (Part p in Sheets) p.Clear();
            foreach (Part p in Things) p.Clear();
            Lost = 0;
            spare.Add(this);
        }

        // highest: the ground in memory as it is drawn (NaN: none). dry: m that a place is away from water, or more. cells: along a side, the lines of the ground's own
        // samples among them. things: with the thin ones. Null where the ground is not all there.
        public static FieldMesh Build(Farms.Square q, int cells, Func<double, double, float> highest, Func<float, float, float> dry, RoadNet roads, Villages villages, bool things)
        {
            FieldMesh m = spare.TryTake(out FieldMesh used) ? used : new FieldMesh();
            m.highest = highest;
            m.dry = dry;
            m.roads = roads;
            m.villages = villages;
            m.ox = q.X;
            m.oz = q.Z;
            m.size = q.Size;
            m.n = cells;
            m.step = q.Size / cells;
            bool whole = m.Ground();
            if (whole)
            {
                foreach (Farms.Field f in q.Fields) m.Sheet(f);
                if (things) foreach (Farms.Field f in q.Fields)
                {
                    m.steep = Farms.Steep[(int)f.Crop];
                    if (f.Crop == Crop.Pasture) m.Fences(f);
                    if (f.Crop == Crop.Vines) m.Hedges(f);
                    if (f.Px == null) m.Sprinkler(f);
                }
                m.Box();
            }
            m.highest = null;
            m.dry = null;
            m.roads = null;
            m.villages = null;
            m.field = null;
            m.into = null;
            if (whole) return m;
            m.Recycle();
            return null;
        }

        private float West => ox - 0.5f * size;
        private float South => oz - 0.5f * size;

        private bool Ground()
        {
            int w = n + 3;
            if (h == null || h.Length < w * w) h = new float[w * w];
            float sum = 0f;
            for (int j = 0; j < w; j++)
            for (int i = 0; i < w; i++)
            {
                float x = West + (i - 1) * step, z = South + (j - 1) * step, y = highest(x, z);
                bool inner = i > 0 && j > 0 && i < w - 1 && j < w - 1;
                if (float.IsNaN(y))
                {
                    if (inner) return false;
                    y = highest(Math.Max(West, Math.Min(West + size, x)), Math.Max(South, Math.Min(South + size, z)));   // a neighbour that is not there yet
                    if (float.IsNaN(y)) return false;
                }
                h[j * w + i] = y;
                if (inner) sum += y;
            }
            Y = sum / ((n + 1) * (n + 1));
            if (slopes == null || slopes.Length < (n + 1) * (n + 1)) slopes = new float[(n + 1) * (n + 1)];
            for (int j = 0; j <= n; j++)
            for (int i = 0; i <= n; i++) slopes[j * (n + 1) + i] = Slope(i, j);
            sloping = true;
            return true;
        }

        private float At(int i, int j) => h[(j + 1) * (n + 3) + i + 1];

        // m, about, to where the ground is too steep to be farmed. Between the lines of the ground's own squares the slope goes over smoothly: whole squares left out
        // would make a jagged edge.
        private float Gentle(float x, float z)
        {
            float fi = Math.Max(0f, Math.Min((float)n, (x - West) / step)), fj = Math.Max(0f, Math.Min((float)n, (z - South) / step));
            int i = Math.Min((int)fi, n - 1), j = Math.Min((int)fj, n - 1);
            float ti = fi - i, tj = fj - j;
            int k = j * (n + 1) + i, l = k + n + 1;
            float low = slopes[k] + (slopes[k + 1] - slopes[k]) * ti, high = slopes[l] + (slopes[l + 1] - slopes[l]) * ti;
            return (steep - low - (high - low) * tj) * 150f;
        }

        // Of the ground around a corner of the squares, over 30 m or two of them.
        private float Slope(int i, int j)
        {
            int k = Math.Max(1, (int)(15f / step + 0.5f)), i0 = Math.Max(-1, i - k), i1 = Math.Min(n + 1, i + k), j0 = Math.Max(-1, j - k), j1 = Math.Min(n + 1, j + k);
            float gx = (At(i1, j) - At(i0, j)) / ((i1 - i0) * step), gz = (At(i, j1) - At(i, j0)) / ((j1 - j0) * step);
            return (float)Math.Sqrt(gx * gx + gz * gz);
        }

        // m that a place is free of everything that is not farmed.
        private float Room(float x, float z)
        {
            float r = roads.Distance(x, z) - RoadRoom;
            r = Math.Min(r, villages.Distance(x, z) - HouseRoom);
            r = Math.Min(r, dry(x, z));
            if (sloping) r = Math.Min(r, Gentle(x, z));
            return Airfields.Level(x, z) ? Math.Min(r, -1f) : r;
        }

        // ---- the sheets -------------------------------------------------------------------------------------------------------------------------

        private void Sheet(Farms.Field f)
        {
            field = f;
            steep = Farms.Steep[(int)f.Crop];
            into = Sheets[(int)f.Crop];
            tall = Tall[(int)f.Crop] * (0.9f + 0.2f * f.Luck);
            shared.Clear();
            float reach = 0.71f * step;
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float x = West + (i + 0.5f) * step, z = South + (j + 0.5f) * step, depth = f.Depth(x, z);
                if (depth < -reach) continue;
                int k = j * (n + 1) + i, l = k + n + 1;
                float a = slopes[k], b = slopes[k + 1], c = slopes[l], d = slopes[l + 1];
                sloping = Math.Max(Math.Max(a, b), Math.Max(c, d)) > steep;
                if (sloping && Math.Min(Math.Min(a, b), Math.Min(c, d)) > steep)
                {
                    Lost++;
                    continue;
                }
                float x0 = West + i * step, z0 = South + j * step;
                if (!sloping && Free(x, z, reach)) Cell(x0, z0, step, i, j, depth > reach, false);
                else
                {
                    // Something is near: smaller cells, so that nothing as narrow as a road slips through between their corners.
                    int parts = Math.Max(1, (int)Math.Round(step / 3.75f));
                    float s = step / parts;
                    for (int v = 0; v < parts; v++)
                    for (int u = 0; u < parts; u++) Cell(x0 + u * s, z0 + v * s, s, -1, -1, false, true);
                }
            }
            sloping = true;
        }

        private bool Free(float x, float z, float reach) => Room(x, z) > reach && Room(x - 0.35f * step, z - 0.35f * step) > 0.4f * reach && Room(x + 0.35f * step, z + 0.35f * step) > 0.4f * reach &&
                                                            Room(x - 0.35f * step, z + 0.35f * step) > 0.4f * reach && Room(x + 0.35f * step, z - 0.35f * step) > 0.4f * reach;

        // A square of the sheet as the two triangles the ground there is drawn with (split from south-west to north-east).
        private void Cell(float x, float z, float s, int i, int j, bool whole, bool busy)
        {
            if (whole)
            {
                int a = Shared(i, j), b = Shared(i + 1, j), c = Shared(i + 1, j + 1), d = Shared(i, j + 1);
                into.Indices.Add(a);
                into.Indices.Add(c);
                into.Indices.Add(b);
                into.Indices.Add(a);
                into.Indices.Add(d);
                into.Indices.Add(c);
                return;
            }
            Triangle(x, z, x + s, z, x + s, z + s, busy);
            Triangle(x, z, x + s, z + s, x, z + s, busy);
        }

        private int Shared(int i, int j)
        {
            int key = j * (n + 1) + i;
            if (shared.TryGetValue(key, out int at)) return at;
            float x = West + i * step, z = South + j * step;
            shared[key] = at = Vertex(x, At(i, j) + tall, z);
            return at;
        }

        private void Triangle(float ax, float az, float bx, float bz, float cx, float cz, bool busy)
        {
            piece.Clear();
            piece.Add(new Corner { X = ax, Z = az });
            piece.Add(new Corner { X = bx, Z = bz });
            piece.Add(new Corner { X = cx, Z = cz });
            float mx = field.X, mz = field.Z;
            int sides = field.Px != null ? field.Px.Length : Math.Max(24, (int)(field.Radius / 6f));
            for (int k = 0; k < sides && piece.Count > 0; k++)
            {
                float px, pz, qx, qz;
                if (field.Px != null)
                {
                    int e = k + 1 == sides ? 0 : k + 1;
                    px = mx + field.Px[k];
                    pz = mz + field.Pz[k];
                    qx = mx + field.Px[e];
                    qz = mz + field.Pz[e];
                }
                else
                {
                    double t = 2.0 * Math.PI * k / sides, u = 2.0 * Math.PI * (k + 1) / sides;
                    px = mx + field.Radius * (float)Math.Cos(t);
                    pz = mz + field.Radius * (float)Math.Sin(t);
                    qx = mx + field.Radius * (float)Math.Cos(u);
                    qz = mz + field.Radius * (float)Math.Sin(u);
                }
                float ux = qx - px, uz = qz - pz, l = 1f / (float)Math.Sqrt(ux * ux + uz * uz);
                bool outside = false;
                for (int c = 0; c < piece.Count; c++)
                {
                    Corner p = piece[c];
                    p.Room = (ux * (p.Z - pz) - uz * (p.X - px)) * l;
                    outside |= p.Room < 0f;
                    piece[c] = p;
                }
                if (outside) Clip();
            }
            if (piece.Count < 3) return;
            if (busy)
            {
                bool outside = false;
                for (int c = 0; c < piece.Count; c++)
                {
                    Corner p = piece[c];
                    p.Room = Room(p.X, p.Z);
                    outside |= p.Room < 0f;
                    piece[c] = p;
                }
                if (outside) Clip();
                if (piece.Count < 3) return;
            }
            int first = into.Points;
            foreach (Corner p in piece) Vertex(p.X, highest(p.X, p.Z) + tall, p.Z);
            for (int k = 1; k + 1 < piece.Count; k++)
            {
                into.Indices.Add(first);
                into.Indices.Add(first + k + 1);
                into.Indices.Add(first + k);
            }
            for (int k = 0; k < piece.Count; k++)
                if (piece[k].Cut) Side(piece[k], piece[k + 1 == piece.Count ? 0 : k + 1]);
        }

        // Keeps what of the piece has Room >= 0.
        private void Clip()
        {
            other.Clear();
            for (int k = 0; k < piece.Count; k++)
            {
                Corner a = piece[k], b = piece[k + 1 == piece.Count ? 0 : k + 1];
                bool ina = a.Room >= 0f, inb = b.Room >= 0f;
                if (ina) other.Add(a);
                if (ina == inb) continue;
                float t = a.Room / (a.Room - b.Room);
                other.Add(new Corner { X = a.X + (b.X - a.X) * t, Z = a.Z + (b.Z - a.Z) * t, Cut = ina || a.Cut });    // leaving: the new edge follows; coming in: the old one goes on
            }
            piece.Clear();
            for (int k = 0; k < other.Count; k++)
            {
                Corner a = other[k], b = other[k + 1 == other.Count ? 0 : k + 1];
                if (Math.Abs(a.X - b.X) + Math.Abs(a.Z - b.Z) > 0.004f) piece.Add(a);
            }
            if (piece.Count < 3) piece.Clear();
        }

        // The upright side of what grows, down into the ground.
        private void Side(Corner a, Corner b)
        {
            float dx = b.X - a.X, dz = b.Z - a.Z, l = (float)Math.Sqrt(dx * dx + dz * dz);
            if (l < 0.01f) return;
            float nx = dz / l, nz = -dx / l, ya = highest(a.X, a.Z), yb = highest(b.X, b.Z);     // the inside is on the left
            int first = into.Points;
            float shade = tall > 0.3f ? 0.72f : 0.9f;
            Vertex(a.X, ya + tall, a.Z, nx, 0.5f, nz, 1f);
            Vertex(b.X, yb + tall, b.Z, nx, 0.5f, nz, 1f);
            Vertex(b.X, yb - 0.4f, b.Z, nx, 0.5f, nz, shade, tall + 0.4f);
            Vertex(a.X, ya - 0.4f, a.Z, nx, 0.5f, nz, shade, tall + 0.4f);
            Quad(into, first);
        }

        // The last four points as a face seen from where its normal points (the game leaves out the other side).
        private static void Quad(Part p, int first)
        {
            List<float> d = p.Data;
            int a = first * Width, c = a + 2 * Width, b = a + Width, e = c + Width;
            float ux = d[c] - d[a], uy = d[c + 1] - d[a + 1], uz = d[c + 2] - d[a + 2], vx = d[e] - d[b], vy = d[e + 1] - d[b + 1], vz = d[e + 2] - d[b + 2];     // its diagonals
            int turn = (uy * vz - uz * vy) * d[a + 3] + (uz * vx - ux * vz) * d[a + 4] + (ux * vy - uy * vx) * d[a + 5] >= 0f ? 1 : 0;
            p.Indices.Add(first);
            p.Indices.Add(first + 2 - turn);
            p.Indices.Add(first + 1 + turn);
            p.Indices.Add(first);
            p.Indices.Add(first + 3 - turn);
            p.Indices.Add(first + 2 + turn);
        }

        private int Vertex(float x, float y, float z)
        {
            // The slope of the ground there, over a cell.
            float fi = Math.Max(0f, Math.Min((float)n, (x - West) / step)), fj = Math.Max(0f, Math.Min((float)n, (z - South) / step));
            int i = Math.Min((int)fi, n - 1), j = Math.Min((int)fj, n - 1);
            float ti = fi - i, tj = fj - j, gx = 0f, gz = 0f;
            for (int k = 0; k < 4; k++)
            {
                int a = i + (k & 1), b = j + (k >> 1);
                float w = ((k & 1) == 1 ? ti : 1f - ti) * (k >> 1 == 1 ? tj : 1f - tj);
                gx += w * (At(a + 1, b) - At(a - 1, b));
                gz += w * (At(a, b + 1) - At(a, b - 1));
            }
            gx /= 2f * step;
            gz /= 2f * step;
            float l = 1f / (float)Math.Sqrt(gx * gx + gz * gz + 1f);
            return Vertex(x, y, z, -gx * l, l, -gz * l, 1f);
        }

        private int Vertex(float x, float y, float z, float nx, float ny, float nz, float shade, float down = 0f)
        {
            field.Row(x, z, out float along, out float across);
            float luck = field.Luck, other = Frac(luck * 7.31f), patch = RiverCurrent.Noise(x / 140.0, z / 140.0, 141) - 0.5f, small = RiverCurrent.Noise(x / 37.0, z / 37.0, 142) - 0.5f;
            shade *= 0.8f + 0.22f * (luck - 0.5f) + 0.16f * patch + 0.08f * small;
            float warm = 0.12f * (other - 0.5f) + 0.08f * patch;
            return Put(into, x - ox, y - Y, z - oz, nx, ny, nz, (across + down) / Farms.Rows, along / Farms.Rows, shade * (1f + warm), shade, shade * (1f - warm));
        }

        private static float Frac(float v) => v - (float)Math.Floor(v);

        private static int Put(Part p, float x, float y, float z, float nx, float ny, float nz, float u, float v, float r, float g, float b)
        {
            int at = p.Points;
            List<float> d = p.Data;
            d.Add(x);
            d.Add(y);
            d.Add(z);
            d.Add(nx);
            d.Add(ny);
            d.Add(nz);
            // Its highest byte is the alpha: 63, so that the float is an ordinary number.
            d.Add(BitConverter.Int32BitsToSingle(Byte(r) | Byte(g) << 8 | Byte(b) << 16 | 63 << 24));
            d.Add(u);
            d.Add(v);
            return at;
        }

        private static int Byte(float v) => Math.Max(0, Math.Min(255, (int)(v * 255f + 0.5f)));

        // ---- the thin things ---------------------------------------------------------------------------------------------------------------------------

        // A box around the line from a to b (from the square's middle), `half` thick to its sides and `up` high.
        private static void Bar(Part p, float ax, float ay, float az, float bx, float by, float bz, float half, float up, float shade)
        {
            float dx = bx - ax, dz = bz - az, l = (float)Math.Sqrt(dx * dx + dz * dz);
            float sx = l > 1e-3f ? dz / l : 1f, sz = l > 1e-3f ? -dx / l : 0f;
            for (int k = 0; k < 3; k++)      // right, left, top
            {
                float side = k == 0 ? 1f : -1f, nx = k < 2 ? side * sx : 0f, nz = k < 2 ? side * sz : 0f, ny = k < 2 ? 0.3f : 1f;
                int first = p.Points;
                float ox1 = side * sx * half, oz1 = side * sz * half, y0 = k < 2 ? 0f : up;
                float ox2 = k < 2 ? ox1 : -ox1, oz2 = k < 2 ? oz1 : -oz1;
                Put(p, ax + ox1, ay + y0, az + oz1, nx, ny, nz, 0f, 0f, shade, shade, shade);
                Put(p, ax + ox2, ay + up, az + oz2, nx, ny, nz, 1f, 0f, shade, shade, shade);
                Put(p, bx + ox2, by + up, bz + oz2, nx, ny, nz, 1f, l, shade, shade, shade);
                Put(p, bx + ox1, by + y0, bz + oz1, nx, ny, nz, 0f, l, shade, shade, shade);
                Quad(p, first);
            }
        }

        private static void Post(Part p, float x, float y, float z, float half, float up, float shade)
        {
            for (int k = 0; k < 4; k++)
            {
                float nx = k == 0 ? 1f : k == 1 ? -1f : 0f, nz = k == 2 ? 1f : k == 3 ? -1f : 0f;
                int first = p.Points;
                float cx = x + nx * half, cz = z + nz * half, tx = nz * half, tz = nx * half;
                Put(p, cx - tx, y, cz - tz, nx, 0.2f, nz, 0f, 0f, shade, shade, shade);
                Put(p, cx - tx, y + up, cz - tz, nx, 0.2f, nz, 0f, up, shade, shade, shade);
                Put(p, cx + tx, y + up, cz + tz, nx, 0.2f, nz, 1f, up, shade, shade, shade);
                Put(p, cx + tx, y, cz + tz, nx, 0.2f, nz, 1f, 0f, shade, shade, shade);
                Quad(p, first);
            }
        }

        private bool Inside(float x, float z) => x >= West && x < West + size && z >= South && z < South + size;

        // Posts and two rails along the sides of a pasture.
        private void Fences(Farms.Field f)
        {
            if (f.Px == null) return;
            Part p = Things[(int)Thin.Fence];
            const float gap = 5f;
            for (int k = 0; k < f.Px.Length; k++)
            {
                int e = k + 1 == f.Px.Length ? 0 : k + 1;
                float ax = f.X + f.Px[k], az = f.Z + f.Pz[k], ux = f.Px[e] - f.Px[k], uz = f.Pz[e] - f.Pz[k], l = (float)Math.Sqrt(ux * ux + uz * uz);
                int parts = Math.Max(1, (int)Math.Round(l / gap));
                for (int s = 0; s < parts; s++)
                {
                    float x0 = ax + ux * s / parts, z0 = az + uz * s / parts;
                    if (!Inside(x0, z0) || Room(x0, z0) < 0.5f) continue;
                    float y0 = highest(x0, z0);
                    Post(p, x0 - ox, y0 - 0.3f - Y, z0 - oz, 0.07f, 1.55f, 0.75f);
                    float x1 = ax + ux * (s + 1) / parts, z1 = az + uz * (s + 1) / parts;
                    if (Room(x1, z1) < 0.5f) continue;
                    float y1 = highest(x1, z1);
                    if (float.IsNaN(y1)) continue;
                    foreach (float up in new[] { 0.55f, 1.05f }) Bar(p, x0 - ox, y0 + up - Y, z0 - oz, x1 - ox, y1 + up - Y, z1 - oz, 0.03f, 0.09f, 0.7f);
                }
            }
        }

        public const float VineRows = 3f;    // m; eight in the picture of the ground between them

        // The rows of a vineyard: hedges a metre and a half high.
        private void Hedges(Farms.Field f)
        {
            Part p = Things[(int)Thin.Vines];
            float reach = f.Radius + VineRows, piece = 30f, half = 0.71f * size;
            f.Row(ox, oz, out float ca, out float cr);     // the square's middle among the rows
            for (int r = (int)Math.Ceiling(Math.Max(-reach, cr - half) / VineRows); r <= Math.Min(reach, cr + half) / VineRows; r++)
            {
                float across = (r + 0.5f) * VineRows;
                for (int s = (int)Math.Floor(Math.Max(-reach, ca - half) / piece); s <= Math.Min(reach, ca + half) / piece; s++)
                {
                    float a0 = s * piece, a1 = (s + 1) * piece;
                    f.Place(0.5f * (a0 + a1), across, out float mx, out float mz);
                    if (!Inside(mx, mz)) continue;
                    // Whole pieces only, a little shorter at the field's ends.
                    f.Place(a0, across, out float x0, out float z0);
                    f.Place(a1, across, out float x1, out float z1);
                    float d0 = f.Depth(x0, z0) - 2f, d1 = f.Depth(x1, z1) - 2f;
                    if (d0 < 0f && d1 < 0f) continue;
                    if (d0 < 0f) { float t = d0 / (d0 - d1); x0 += (x1 - x0) * t; z0 += (z1 - z0) * t; }
                    if (d1 < 0f) { float t = d1 / (d1 - d0); x1 += (x0 - x1) * t; z1 += (z0 - z1) * t; }
                    if (Room(mx, mz) < 0.5f * piece && (Room(x0, z0) < 1f || Room(x1, z1) < 1f || Room(mx, mz) < 1f)) continue;
                    float y0 = highest(x0, z0), y1 = highest(x1, z1);
                    if (float.IsNaN(y0) || float.IsNaN(y1)) continue;
                    float shade = 0.72f + 0.2f * RiverCurrent.Hash(r, s, 143);
                    Bar(p, x0 - ox, y0 + 0.35f - Y, z0 - oz, x1 - ox, y1 + 0.35f - Y, z1 - oz, 0.28f, 1.25f, shade);
                }
            }
        }

        // The arm of a sprinkler that goes around: a pipe on towers with wheels, from the middle to the edge.
        private void Sprinkler(Farms.Field f)
        {
            Part p = Things[(int)Thin.Metal];
            double turn = 6.2831853 * Frac(f.Luck * 13.7f);
            float ux = (float)Math.Sin(turn), uz = (float)Math.Cos(turn);
            int spans = Math.Max(2, (int)(f.Radius / 48f));
            float span = (f.Radius - 4f) / spans;
            for (int k = 0; k <= spans; k++)
            {
                float x = f.X + ux * span * k, z = f.Z + uz * span * k;
                if (!Inside(x, z)) continue;
                float y = highest(x, z);
                for (int s = -1; s <= 1; s += 2)     // two legs, a wheel under each
                {
                    float wx = x + uz * 1.9f * s, wz = z - ux * 1.9f * s, wy = highest(wx, wz);
                    if (float.IsNaN(wy)) continue;
                    Bar(p, wx - ox, wy + 0.3f - Y, wz - oz, x - ox, y + 3.7f - Y, z - oz, 0.05f, 0.1f, 0.75f);
                    if (k > 0) Bar(p, wx - ox - uz * 0.55f, wy - Y, wz - oz + ux * 0.55f, wx - ox + uz * 0.55f, wy - Y, wz - oz - ux * 0.55f, 0.14f, 1.1f, 0.12f);
                }
                if (k == spans) continue;
                float x1 = f.X + ux * span * (k + 1), z1 = f.Z + uz * span * (k + 1), y1 = highest(x1, z1);
                if (float.IsNaN(y1)) continue;
                Bar(p, x - ox, y + 3.7f - Y, z - oz, x1 - ox, y1 + 3.7f - Y, z1 - oz, 0.09f, 0.18f, 0.8f);
                // The truss below the pipe.
                float mx = 0.5f * (x + x1), mz = 0.5f * (z + z1), my = 0.5f * (y + y1) + 3f;
                Bar(p, x - ox, y + 3.65f - Y, z - oz, mx - ox, my - Y, mz - oz, 0.03f, 0.06f, 0.7f);
                Bar(p, mx - ox, my - Y, mz - oz, x1 - ox, y1 + 3.65f - Y, z1 - oz, 0.03f, 0.06f, 0.7f);
            }
        }

        private void Box()
        {
            for (int a = 0; a < 3; a++)
            {
                Low[a] = float.MaxValue;
                High[a] = float.MinValue;
            }
            foreach (Part[] parts in new[] { Sheets, Things })
                foreach (Part p in parts)
                    for (int k = 0; k < p.Data.Count; k += Width)
                        for (int a = 0; a < 3; a++)
                        {
                            Low[a] = Math.Min(Low[a], p.Data[k + a]);
                            High[a] = Math.Max(High[a], p.Data[k + a]);
                        }
            for (int a = 0; a < 3; a++)
                if (Low[a] > High[a]) Low[a] = High[a] = 0f;
        }
    }
}
