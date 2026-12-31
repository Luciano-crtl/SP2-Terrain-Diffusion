using System;
using System.Collections.Generic;
using SP2TerrainDiffusion.Ground;

namespace SP2TerrainDiffusion.Civil
{
    // The shape of a tunnel round its road: m to the right of the middle and over the road.
    internal static class Bore
    {
        public const float Path = 0.9f, Step = 0.15f, Wall = 0.8f;    // m: the footway beside the road and its height; what is between the inside and the outside
        public const float Rise = 0.35f;                              // m over the road from which the ground needs one

        public static float Inner(float half) => half + Path;
        public static float Outer(float half) => half + Path + Wall;
        public static float Spring(float half) => half > 6f ? 4.4f : 3.2f;                       // to where the walls are upright
        public static float Crown(float half) => half > 6f ? 8.4f : 3.4f + 0.75f * half;

        // Heights of the outside: a flat top, sloping sides, upright walls.
        public static float Roof(float half, float off)
        {
            float flat = 0.55f * Inner(half), outer = Outer(half), a = Math.Abs(off);
            if (a <= flat) return Crown(half) + Wall;
            return a > outer ? float.NegativeInfinity : Crown(half) + Wall + (Spring(half) + 0.9f - Crown(half) - Wall) * (a - flat) / (outer - flat);
        }
    }

    // A road in a hill: where the ground comes over it, a portal; from there on a lined tube, which shows its outside until the ground covers it. The
    // ground itself is cut open there by Ground/Cutter.
    internal sealed partial class RoadMesh
    {
        private const float Frame = 0.6f;          // m: how thick the portal is
        private const float Approach = 30f;        // m before it in which walls carry the road, no bridge
        private const float LampEvery = 20f;

        // The lamps in it, lit by day too: x, y, z from the stretch's middle.
        public readonly List<float> TunnelLamps = new List<float>();

        // Where the ground's surface has to be opened for it.
        public readonly List<Cutter.Cut> Cuts = new List<Cutter.Cut>();

        // Finds the parts of a tunnel's road with ground over it. rise: that ground's height over the road, per bin.
        private void Bore(Line l, float[] rise, float last)
        {
            int n = rise.Length;
            bool[] over = new bool[n];
            for (int k = 0; k < n; k++) over[k] = rise[k] > Civil.Bore.Rise;
            // Short gaps are not left open; a hump is no tunnel.
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < n;)
                {
                    int from = k;
                    while (k < n && over[k] == over[from]) k++;
                    if (from == 0 || k == n || k - from > (pass == 0 ? 5 : 2)) continue;
                    float most = 0f;
                    for (int j = from; j < k; j++) most = Math.Max(most, rise[j]);
                    if (pass == 0 ? !over[from] : over[from] && most < 1.2f)
                        for (int j = from; j < k; j++) over[j] = pass == 0;
                }
            l.Bores = new List<KeyValuePair<float, float>>();
            for (int k = 0; k < n;)
            {
                if (!over[k])
                {
                    k++;
                    continue;
                }
                int from = k;
                while (k < n && over[k])
                {
                    l.Lift[k] = 0f;
                    k++;
                }
                float a = from == 0 ? l.First > 0f ? float.NegativeInfinity : 0f : Mouth(l.Way, l.First + (from - 1) * Bin, l.First + from * Bin);
                float b = k == n ? last < l.Way.Length ? float.PositiveInfinity : l.Way.Length : Mouth(l.Way, Math.Min(l.First + k * Bin, last), l.First + (k - 1) * Bin);
                l.Bores.Add(new KeyValuePair<float, float>(a, b));
            }
        }

        // Where the portal's face stands between a place in the open and one inside.
        private float Mouth(RoadNet.Way of, float outside, float inside)
        {
            float step = inside > outside ? 0.5f : -0.5f, s = outside;
            for (; Math.Abs(inside - s) > 0.6f; s += step)
            {
                of.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float top = float.NegativeInfinity, bottom = 0f;
                for (int side = -2; side <= 2; side++) Need(x + side * 0.5f * (of.Half + 0.4f) * dz, z - side * 0.5f * (of.Half + 0.4f) * dx, ref top, ref bottom);
                if (top > y + Civil.Bore.Rise) break;
            }
            s = Math.Max(0f, Math.Min(of.Length, s - 3.2f * step));
            float border = (float)Math.Round(s / RoadNet.ChunkLength) * RoadNet.ChunkLength;      // whole on one side of a stretch's end
            return Math.Abs(s - border) < 1f ? border : s;
        }

        private void Tunnels(Row[] rows)
        {
            float half = way.Half, w = Civil.Bore.Inner(half);
            // Its inside from the left edge of the road over the top to the right one.
            List<float> off = new List<float> { -half, -half, -w, -w }, up = new List<float> { 0f, Civil.Bore.Step, Civil.Bore.Step, Civil.Bore.Spring(half) };
            const int parts = 10;
            for (int k = 1; k < parts; k++)
            {
                double t = Math.PI * (1.0 - (double)k / parts);
                off.Add(w * (float)Math.Cos(t));
                up.Add(Civil.Bore.Spring(half) + (Civil.Bore.Crown(half) - Civil.Bore.Spring(half)) * (float)Math.Sin(t));
            }
            for (int k = 3; k >= 0; k--)
            {
                off.Add(-off[k]);
                up.Add(up[k]);
            }
            foreach (KeyValuePair<float, float> b in line.Bores)
            {
                Row[] bored = Array.FindAll(rows, r => r.S > b.Key - 0.05f && r.S < b.Value + 0.05f);
                if (bored.Length > 1)
                {
                    Cutter.Cut cut = new Cutter.Cut { Half = half, OpenStart = bored[0].S < b.Key + 0.05f, OpenEnd = bored[bored.Length - 1].S > b.Value - 0.05f, P = new double[6 * bored.Length] };
                    for (int k = 0; k < bored.Length; k++)
                    {
                        Row r = bored[k];
                        new[] { r.X, r.Z, chunk.Y + r.P[1], r.Dx, r.Dz, r.S }.CopyTo(cut.P, 6 * k);
                    }
                    cut.Measure();
                    Cuts.Add(cut);
                }
                for (int r = 0; r + 1 < rows.Length; r++)
                {
                    Row a = rows[r], c = rows[r + 1];
                    if (a.S < b.Key - 0.05f || c.S > b.Value + 0.05f) continue;
                    TunnelLength += c.S - a.S;
                    float u = 0f;
                    for (int k = 0; k + 1 < off.Count; k++)
                    {
                        float[] v = new float[12];
                        Place(v, 0, a, off[k], up[k]);
                        Place(v, 1, a, off[k + 1], up[k + 1]);
                        Place(v, 2, c, off[k], up[k]);
                        Place(v, 3, c, off[k + 1], up[k + 1]);
                        float x = 0.5f * (a.P[0] + a.P[a.P.Length - 4]), z = 0.5f * (a.P[2] + a.P[a.P.Length - 2]);
                        bool path = k < 2 || k + 3 >= off.Count;
                        foreach (int part in new[] { path ? Concrete : Lining, -1 }) Faced(part, v, a.S, c.S, u, x, a.P[1] + 2.5f, z);
                        u += (float)Math.Sqrt((off[k + 1] - off[k]) * (off[k + 1] - off[k]) + (up[k + 1] - up[k]) * (up[k + 1] - up[k]));
                    }
                    if (a.S > b.Key + 0.05f && c.S < b.Value - 0.05f && (Bare(a) || Bare(c))) Shell(a, c);
                }
                foreach (Row r in rows)
                {
                    if (r.S == b.Key && b.Key < chunk.To) Portal(r, 1f, off, up);
                    if (r.S == b.Value && b.Value > chunk.From) Portal(r, -1f, off, up);
                }
                for (int k = (int)Math.Ceiling(Math.Max(chunk.From, b.Key + 4f) / LampEvery); k * LampEvery < Math.Min(chunk.To, b.Value - 4f); k++) Shine(k * LampEvery);
            }
        }

        private void Place(float[] v, int corner, Row r, float off, float up) => Set(v, corner, (float)(r.X - chunk.X) + off * r.Dz, r.P[1] + up, (float)(r.Z - chunk.Z) - off * r.Dx);

        // Whether the ground there leaves some of the outside to be seen.
        private bool Bare(Row r)
        {
            float outer = Civil.Bore.Outer(way.Half);
            for (int k = -3; k <= 3; k++)
            {
                float off = k / 3f * (outer - 0.05f);
                if (ground.Lowest(r.X + off * r.Dz, r.Z - off * r.Dx) < chunk.Y + r.P[1] + Civil.Bore.Roof(way.Half, off) + 0.3f) return true;
            }
            return false;
        }

        // m from the road down to the ground at both sides, and some of it.
        private float Down(Row r, float off)
        {
            float low = 0f;
            foreach (int side in new[] { -1, 1 })
            {
                float g = ground.Lowest(r.X + side * off * r.Dz, r.Z - side * off * r.Dx) - chunk.Y - r.P[1];
                if (g < low) low = g;
            }
            return low - 0.8f;
        }

        // The outside between two rows.
        private void Shell(Row a, Row b)
        {
            float half = way.Half, w = Civil.Bore.Outer(half), flat = 0.55f * Civil.Bore.Inner(half), shoulder = Civil.Bore.Spring(half) + 0.9f, top = Civil.Bore.Crown(half) + Civil.Bore.Wall, da = Down(a, w), db = Down(b, w);
            float[] off = { -w, -w, -flat, flat, w, w };
            for (int k = 0; k < 5; k++)
            {
                float[] v = new float[12];
                Place(v, 0, a, off[k], Up(k, da));
                Place(v, 1, a, off[k + 1], Up(k + 1, da));
                Place(v, 2, b, off[k], Up(k, db));
                Place(v, 3, b, off[k + 1], Up(k + 1, db));
                float x = a.P[0] + (0.5f * (off[k] + off[k + 1]) * 9f + half) * a.Dz, z = a.P[2] - (0.5f * (off[k] + off[k + 1]) * 9f + half) * a.Dx;
                foreach (int part in new[] { Concrete, -1 }) Faced(part, v, a.S, b.S, 2f * k, x, a.P[1] + 0.5f * (Up(k, 0f) + Up(k + 1, 0f)) * (k == 0 || k == 4 ? 1f : 9f), z);
            }

            float Up(int k, float down) => k == 0 || k == 5 ? down : k == 1 || k == 4 ? shoulder : top;
        }

        // The wall round the mouth. into: 1 where the tunnel is ahead of it, -1 behind it. off, up: the tube's inside.
        private void Portal(Row r, float into, List<float> off, List<float> up)
        {
            float half = way.Half, w = Civil.Bore.Inner(half), f = Civil.Bore.Outer(half) + 0.6f, spring = Civil.Bore.Spring(half), top = Civil.Bore.Crown(half) + Civil.Bore.Wall + 0.8f - spring, down = Down(r, f);
            // Round the opening, and straight outwards from there to the wall's edge; its corners too.
            float arch = Civil.Bore.Crown(half) - spring;
            double corner = Math.Atan2(top * w, f * arch);
            const int parts = 10;
            SortedSet<double> angles = new SortedSet<double> { corner, Math.PI - corner };
            for (int k = 0; k <= parts; k++) angles.Add(Math.PI * k / parts);
            List<float[]> inner = new List<float[]> { new[] { w, down } }, outer = new List<float[]> { new[] { f, down } };
            foreach (double t in angles)
            {
                float c = w * (float)Math.Cos(t), s = arch * (float)Math.Sin(t);
                if (t == corner || t == Math.PI - corner)
                {
                    // On the straight piece of the tube there.
                    double a = Math.PI * Math.Floor(t / Math.PI * parts) / parts, b = a + Math.PI / parts, ax = w * Math.Cos(a), ay = arch * Math.Sin(a), bx = w * Math.Cos(b) - ax, by = arch * Math.Sin(b) - ay;
                    float back = (float)((ax * by - ay * bx) / (c * by - s * bx));
                    c *= back;
                    s *= back;
                }
                float reach = Math.Min(f / Math.Max(Math.Abs(c), 1e-4f), top / Math.Max(s, 1e-4f));
                inner.Add(new[] { c, spring + s });
                outer.Add(new[] { reach * c, spring + reach * s });
            }
            inner.Add(new[] { -w, down });
            outer.Add(new[] { -f, down });
            float x = (float)(r.X - chunk.X), z = (float)(r.Z - chunk.Z), deep = into * Frame;
            foreach (int part in new[] { Concrete, -1 })
            {
                for (int k = 0; k + 1 < inner.Count; k++)
                {
                    float[] front = new float[12], back = new float[12], side = new float[12];
                    for (int e = 0; e < 2; e++)
                    {
                        Place(front, 2 * e, r, inner[k + e][0], inner[k + e][1]);
                        Place(front, 2 * e + 1, r, outer[k + e][0], outer[k + e][1]);
                    }
                    for (int i = 0; i < 12; i++) back[i] = front[i] + (i % 3 == 0 ? deep * r.Dx : i % 3 == 2 ? deep * r.Dz : 0f);
                    Array.Copy(front, 3, side, 0, 3);
                    Array.Copy(back, 3, side, 3, 3);
                    Array.Copy(front, 9, side, 6, 3);
                    Array.Copy(back, 9, side, 9, 3);
                    Faced(part, front, 0f, 1f, 0f, x - 900f * into * r.Dx, r.P[1], z - 900f * into * r.Dz);
                    Faced(part, back, 0f, 1f, 0f, x + 900f * into * r.Dx, r.P[1], z + 900f * into * r.Dz);
                    float mx = 0.5f * (outer[k][0] + outer[k + 1][0]), my = 0.5f * (outer[k][1] + outer[k + 1][1]);
                    Faced(part, side, 0f, Frame, 0f, x + 9f * mx * r.Dz, r.P[1] + spring + 9f * (my - spring), z - 9f * mx * r.Dx);
                }
                // Under the footways and the road.
                foreach (float[] p in new[] { new[] { -w, -half, Civil.Bore.Step }, new[] { -half, half, -0.03f }, new[] { half, w, Civil.Bore.Step } })
                {
                    float[] v = new float[12];
                    Place(v, 0, r, p[0], down);
                    Place(v, 1, r, p[0], p[2]);
                    Place(v, 2, r, p[1], down);
                    Place(v, 3, r, p[1], p[2]);
                    Faced(part, v, p[0], p[1], 0f, x - 900f * into * r.Dx, r.P[1], z - 900f * into * r.Dz);
                }
            }
        }

        // Lamps under the vault, over both roads of a motorway.
        private void Shine(float s)
        {
            foreach (float off in way.Half > 6f ? new[] { -0.5f * way.Half, 0.5f * way.Half } : new[] { 0f })
            {
                float w = Civil.Bore.Inner(way.Half), spring = Civil.Bore.Spring(way.Half), up = spring + (Civil.Bore.Crown(way.Half) - spring) * (float)Math.Sqrt(1f - off * off / (w * w)) - 0.18f;
                float[] v = new float[9];
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float px = (float)(x - chunk.X) + off * dz, py = Height(line, meets, x, z, s) - chunk.Y + up, pz = (float)(z - chunk.Z) - off * dx;
                Beam(px - 0.8f * dx, py, pz - 0.8f * dz, px + 0.8f * dx, py, pz + 0.8f * dz, 0.24f, Metal);
                TunnelLamps.AddRange(new[] { px, py - 0.2f, pz });
                Pool(s, off, way.Half > 6f ? 12f : 10f);
            }
        }
    }
}
