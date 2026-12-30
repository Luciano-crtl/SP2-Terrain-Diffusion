using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // The roads of the regions known, as the server laid them (server/sp2td/civ/roads.py). Only numbers; never changes once made, so workers may read it.
    internal sealed class RoadNet
    {
        public const float ChunkLength = 480f;
        public static readonly RoadNet Empty = new RoadNet(new List<Way>());

        // Lines of points every 20 m or so: x, z (m), and the height of the surface.
        public sealed class Way
        {
            public bool Main;
            public double[] X, Z;
            public float[] Y, S;      // S: m from its start
            public float Half => Main ? 4f : 2.5f;
            public float Length => S[S.Length - 1];

            // The place at s m along it, on a curve through the points; (dx, dz): the unit vector along it there.
            public void At(float s, out double x, out double z, out float y, out float dx, out float dz)
            {
                int k = Array.BinarySearch(S, s);
                if (k < 0) k = ~k - 1;
                k = Math.Max(0, Math.Min(k, S.Length - 2));
                float t = Math.Max(0f, Math.Min(1f, (s - S[k]) / Math.Max(S[k + 1] - S[k], 1e-3f)));
                int a = Math.Max(k - 1, 0), d = Math.Min(k + 2, S.Length - 1);
                double ax = k > 0 ? X[a] : 2.0 * X[k] - X[k + 1], az = k > 0 ? Z[a] : 2.0 * Z[k] - Z[k + 1];
                double ex = k + 2 < S.Length ? X[d] : 2.0 * X[k + 1] - X[k], ez = k + 2 < S.Length ? Z[d] : 2.0 * Z[k + 1] - Z[k];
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

        public struct Chunk
        {
            public int Way, Index;
            public float From, To, X, Z, Y;   // m along the way; its middle
        }

        public readonly List<Way> Ways;
        public readonly List<Chunk> Chunks = new List<Chunk>();
        public readonly float Km;
        private const float Cell = 128f, Margin = 32f;
        private readonly Dictionary<long, List<int>> cells = new Dictionary<long, List<int>>();   // pairs: way, point

        public RoadNet(List<Way> ways)
        {
            Ways = ways;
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
                    Chunks.Add(c);
                }
                for (int k = 0; k + 1 < way.X.Length; k++)
                    for (int a = Of(Math.Min(way.X[k], way.X[k + 1]) - Margin); a <= Of(Math.Max(way.X[k], way.X[k + 1]) + Margin); a++)
                    for (int b = Of(Math.Min(way.Z[k], way.Z[k + 1]) - Margin); b <= Of(Math.Max(way.Z[k], way.Z[k + 1]) + Margin); b++)
                    {
                        if (!cells.TryGetValue(Key(a, b), out List<int> list)) cells[Key(a, b)] = list = new List<int>(8);
                        list.Add(w);
                        list.Add(k);
                    }
            }
        }

        private static int Of(double v) => (int)Math.Floor(v / Cell);
        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        // Whether a road's edge is less than `beside` m (at most 25) from the place.
        public bool Near(float x, float z, float beside)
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
                double r = w.Half + beside;
                if (ax * ax + az * az < r * r) return true;
            }
            return false;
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
            int n = BitConverter.ToInt32(data, 16), at = 24;
            List<Way> ways = new List<Way>(n);
            for (int r = 0; r < n; r++)
            {
                int kind = BitConverter.ToInt32(data, at), points = BitConverter.ToInt32(data, at + 4);
                double x0 = BitConverter.ToDouble(data, at + 8), z0 = BitConverter.ToDouble(data, at + 16);
                at += 24;
                if (points < 2 || points > 1000000 || at + 12L * points > data.Length) throw new FormatException("a damaged file of roads");
                Way w = new Way { Main = kind == 1, X = new double[points], Z = new double[points], Y = new float[points], S = new float[points] };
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
