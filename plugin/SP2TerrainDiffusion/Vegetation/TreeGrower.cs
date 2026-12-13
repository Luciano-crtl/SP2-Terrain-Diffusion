using System;
using System.Collections.Generic;
using UnityEngine;

namespace SP2TerrainDiffusion.Vegetation
{
    // A tree's model as plain arrays (no Unity objects: it is made on a worker and checked outside the game).
    internal sealed class TreeMesh
    {
        public Vector3[] Positions, Normals;
        public Vector4[] Tangents;
        public Vector2[] Uv;
        public Color32[] Colours;       // r: ambient occlusion, g: branch sway, b: leaf flutter, a: phase
        public int[] Bark, Leaves;      // triangles of the two materials
        public Vector3 Centre;          // bounding sphere
        public float Radius;

        public int Triangles => (Bark.Length + Leaves.Length) / 3;
    }

    // Grows a tree from a Species: a trunk, main branches whose tips reach an ellipsoid (the crown), twigs on them, and leaf pictures along
    // the twigs. Two levels of detail from the same skeleton: [0] every stem and picture, [1] trunk and main branches with fewer, larger
    // pictures. The leaves' normals are mostly the crown's (the ellipsoid's), so the crown is lit as one rounded mass, and their occlusion
    // grows toward the crown's middle.
    internal static class TreeGrower
    {
        private sealed class Stem
        {
            public readonly List<Vector3> P = new List<Vector3>();
            public readonly List<float> R = new List<float>();
            public readonly List<float> Along = new List<float>();   // metres from the base
            public int Level;
            public float Phase;
            public float Length => Along.Count > 0 ? Along[Along.Count - 1] : 0f;

            public void Add(Vector3 p, float r)
            {
                Along.Add(P.Count == 0 ? 0f : Along[Along.Count - 1] + Vector3.Distance(P[P.Count - 1], p));
                P.Add(p);
                R.Add(r);
            }

            // Point, direction and radius at a distance along the stem.
            public void At(float d, out Vector3 p, out Vector3 dir, out float r)
            {
                int k = 1;
                while (k < P.Count - 1 && Along[k] < d) k++;
                float span = Mathf.Max(Along[k] - Along[k - 1], 1e-4f), t = Mathf.Clamp01((d - Along[k - 1]) / span);
                p = Vector3.Lerp(P[k - 1], P[k], t);
                dir = (P[k] - P[k - 1]).normalized;
                r = Mathf.Lerp(R[k - 1], R[k], t);
            }
        }

        private struct Card
        {
            public Vector3 Centre, Up, Normal;
            public float Size;
            public int Tile;
            public float Phase;
        }

        private sealed class Skeleton
        {
            public readonly List<Stem> Stems = new List<Stem>();
            public readonly List<Card> Cards = new List<Card>();
            public Vector3 CrownCentre, CrownRadii;
            public float Height;
        }

        public static TreeMesh[] Grow(Species s)
        {
            Skeleton k = Build(s);
            return new[] { Mesh(k, s, 0), Mesh(k, s, 1) };
        }

        // ---- the skeleton ----

        private static Skeleton Build(Species s)
        {
            System.Random rng = new System.Random(s.Seed * 7919 + 17);
            Skeleton k = new Skeleton { Height = s.Height };
            float H = s.Height, crownBase = s.Bole * H;
            // The crown: an ellipsoid from the end of the bole to the top.
            float ch = 0.5f * (crownBase + H), ca = 0.5f * (H - crownBase), cb = s.Reach * 0.88f;

            // trunk
            Stem trunk = new Stem { Level = 0 };
            Vector3 dir = Tilt(Vector3.up, s.Lean, rng);
            Vector3 p = new Vector3(0f, -0.5f, 0f);
            float top = s.TrunkTop * H + 0.5f, seg = 0.5f;
            int n = Mathf.Max(8, Mathf.CeilToInt(top / seg));
            for (int i = 0; i <= n; i++)
            {
                float t = (float)i / n;
                float r = s.TrunkRadius * (1.08f - 0.5f * t);
                r *= 1f + (s.Flare - 1f) * Mathf.Exp(-Mathf.Max(p.y, 0f) / 0.55f);
                trunk.Add(p, r);
                dir = Bend(dir, s.Gnarl * seg * 0.5f, 0f, rng);
                if (dir.y < 0.85f) dir = Vector3.Lerp(dir, Vector3.up, 0.3f).normalized;
                p += dir * seg;
            }
            k.Stems.Add(trunk);

            // main branches, then the leaders at the top
            int total = s.Branches + Mathf.RoundToInt(s.Leaders);
            for (int i = 0; i < total; i++)
            {
                bool leader = i >= s.Branches;
                float h, angle;
                if (!leader)
                {
                    float f = (i + 0.2f + 0.6f * (float)rng.NextDouble()) / s.Branches;
                    h = Mathf.Lerp(crownBase, s.TrunkTop * H * 0.97f, f);
                    angle = Mathf.Lerp(s.AngleLow, s.AngleHigh, (h - crownBase) / Mathf.Max(H - crownBase, 1f)) + Range(rng, -8f, 8f);
                }
                else
                {
                    h = s.TrunkTop * H * 0.98f;
                    angle = Range(rng, 12f, 30f);
                }
                Vector3 at, along;
                float pr;
                trunk.At(h + 0.5f, out at, out along, out pr);
                float azimuth = i * 2.3999632f + Range(rng, -0.35f, 0.35f);
                float a = angle * Mathf.Deg2Rad;
                Vector3 d0 = new Vector3(Mathf.Sin(a) * Mathf.Cos(azimuth), Mathf.Cos(a), Mathf.Sin(a) * Mathf.Sin(azimuth));
                float reach = ToEnvelope(at, d0, ch, ca, cb) * Range(rng, 0.82f, 1.02f);
                if (reach < 0.8f) continue;
                Stem b = Grow(at, d0, reach, Mathf.Min(pr * 0.78f, pr * 0.5f * Mathf.Sqrt(Mathf.Clamp(reach / s.Reach, 0.3f, 1f)) + 0.02f), 1, s.Rise, s.Gnarl, 0.6f, rng);
                b.Phase = (float)rng.NextDouble();
                k.Stems.Add(b);
                Twigs(k, b, s, rng);
            }

            // the crown as the pictures make it
            Vector3 sum = Vector3.zero;
            foreach (Card c in k.Cards) sum += c.Centre;
            Vector3 centre = k.Cards.Count > 0 ? sum / k.Cards.Count : new Vector3(0f, ch, 0f);
            List<float> horiz = new List<float>(), ys = new List<float>();
            foreach (Card c in k.Cards)
            {
                horiz.Add(new Vector2(c.Centre.x - centre.x, c.Centre.z - centre.z).magnitude);
                ys.Add(c.Centre.y);
            }
            horiz.Sort();
            ys.Sort();
            float rh = horiz.Count > 0 ? horiz[(int)(horiz.Count * 0.9f)] : cb;
            float y0 = ys.Count > 0 ? ys[(int)(ys.Count * 0.04f)] : crownBase, y1 = ys.Count > 0 ? ys[(int)(ys.Count * 0.97f)] : H;
            k.CrownCentre = new Vector3(centre.x, 0.5f * (y0 + y1), centre.z);
            k.CrownRadii = new Vector3(Mathf.Max(rh, 1f), Mathf.Max(0.5f * (y1 - y0), 1f), Mathf.Max(rh, 1f));
            return k;
        }

        private static void Twigs(Skeleton k, Stem b, Species s, System.Random rng)
        {
            float L = b.Length;
            int count = Mathf.Max(2, Mathf.RoundToInt(s.TwigsPerMetre * L * 0.78f));
            for (int i = 0; i < count; i++)
            {
                float d = L * (0.22f + 0.74f * (i + (float)rng.NextDouble()) / count);
                Vector3 at, along;
                float pr;
                b.At(d, out at, out along, out pr);
                // sideways and somewhat up, alternating
                Vector3 side = Vector3.Cross(along, Vector3.up);
                if (side.sqrMagnitude < 1e-4f) side = Vector3.Cross(along, Vector3.right);
                side.Normalize();
                if ((i & 1) == 1) side = -side;
                Vector3 perp = (side + Vector3.up * Range(rng, 0.2f, 0.9f) + RandomUnit(rng) * 0.35f).normalized;
                float a = (s.TwigAngle + Range(rng, -12f, 12f)) * Mathf.Deg2Rad;
                Vector3 d0 = (along * Mathf.Cos(a) + perp * Mathf.Sin(a)).normalized;
                float len = Mathf.Min(s.TwigMax, s.TwigLength * (L - d) * Range(rng, 0.75f, 1.2f) + 0.7f);
                Stem t = Grow(at, d0, len, Mathf.Max(pr * 0.4f, 0.02f), 2, s.Rise * 0.6f, s.Gnarl * 1.5f, 0.45f, rng);
                t.Phase = b.Phase;
                k.Stems.Add(t);
                Leaves(k, t, 0.15f, s, rng);
            }
            Leaves(k, b, 0.8f, s, rng);   // the branch's own tip
        }

        private static void Leaves(Skeleton k, Stem t, float from, Species s, System.Random rng)
        {
            float L = t.Length;
            for (float d = L * from; d <= L + 1e-3f; d += s.CardSpacing * Range(rng, 0.75f, 1.25f))
            {
                Vector3 at, along;
                float r;
                t.At(Mathf.Min(d, L), out at, out along, out r);
                Vector3 up = (along + RandomUnit(rng) * 0.7f + Vector3.up * 0.25f).normalized;
                Vector3 normal = Vector3.Cross(up, RandomUnit(rng)).normalized;
                float size = s.Card * Range(rng, 0.8f, 1.2f);
                k.Cards.Add(new Card
                {
                    Centre = at + up * (size * 0.4f) + RandomUnit(rng) * s.CardOut, Up = up, Normal = normal, Size = size,
                    Tile = rng.Next(4), Phase = t.Phase,
                });
            }
        }

        // A stem from p along d0 for length metres, curving up by rise over its length, with random bends.
        private static Stem Grow(Vector3 p, Vector3 d0, float length, float r0, int level, float rise, float gnarl, float seg, System.Random rng)
        {
            Stem st = new Stem { Level = level };
            int n = Mathf.Max(3, Mathf.CeilToInt(length / seg));
            float step = length / n;
            Vector3 dir = d0;
            for (int i = 0; i <= n; i++)
            {
                float t = (float)i / n;
                st.Add(p, Mathf.Max(r0 * (1f - 0.82f * t), 0.008f));
                dir = Bend(dir, gnarl * step, rise * step / length * 1.6f, rng);
                p += dir * step;
            }
            return st;
        }

        // How far along d from p until the crown's ellipsoid (centre height ch, half height ca, radius cb, on the axis).
        private static float ToEnvelope(Vector3 p, Vector3 d, float ch, float ca, float cb)
        {
            float px = p.x, py = p.y - ch, pz = p.z;
            float A = d.y * d.y / (ca * ca) + (d.x * d.x + d.z * d.z) / (cb * cb);
            float B = 2f * (py * d.y / (ca * ca) + (px * d.x + pz * d.z) / (cb * cb));
            float C = py * py / (ca * ca) + (px * px + pz * pz) / (cb * cb) - 1f;
            float disc = B * B - 4f * A * C;
            if (disc <= 0f) return 0f;
            return (-B + Mathf.Sqrt(disc)) / (2f * A);
        }

        private static Vector3 Bend(Vector3 dir, float random, float up, System.Random rng)
        {
            dir += RandomUnit(rng) * random + Vector3.up * up;
            return dir.normalized;
        }

        private static Vector3 Tilt(Vector3 v, float angle, System.Random rng)
        {
            float az = (float)rng.NextDouble() * 6.2831853f;
            return (v + new Vector3(Mathf.Cos(az), 0f, Mathf.Sin(az)) * Mathf.Tan(angle * (float)rng.NextDouble())).normalized;
        }

        private static Vector3 RandomUnit(System.Random rng)
        {
            float z = 2f * (float)rng.NextDouble() - 1f, a = 6.2831853f * (float)rng.NextDouble(), r = Mathf.Sqrt(1f - z * z);
            return new Vector3(r * Mathf.Cos(a), z, r * Mathf.Sin(a));
        }

        private static float Range(System.Random rng, float a, float b) => a + (b - a) * (float)rng.NextDouble();

        // ---- the meshes ----

        private sealed class Builder
        {
            public readonly List<Vector3> P = new List<Vector3>(), N = new List<Vector3>();
            public readonly List<Vector4> T = new List<Vector4>();
            public readonly List<Vector2> Uv = new List<Vector2>();
            public readonly List<Color32> C = new List<Color32>();
            public readonly List<int> Bark = new List<int>(), Leaves = new List<int>();
        }

        private static TreeMesh Mesh(Skeleton k, Species s, int lod)
        {
            Builder m = new Builder();
            foreach (Stem st in k.Stems)
            {
                if (lod == 1 && st.Level >= 2) continue;
                int sides = st.Level == 0 ? (lod == 0 ? 12 : 6) : st.Level == 1 ? (lod == 0 ? 7 : 4) : 3;
                Tube(m, st, sides, lod == 1 ? 2 : 1, k, s);
            }
            for (int i = 0; i < k.Cards.Count; i++)
            {
                if (lod == 1 && i % 3 != 0) continue;
                Card c = k.Cards[i];
                if (lod == 1) c.Size *= 1.75f;
                Quad(m, c, k);
            }
            TreeMesh r = new TreeMesh
            {
                Positions = m.P.ToArray(), Normals = m.N.ToArray(), Tangents = m.T.ToArray(), Uv = m.Uv.ToArray(), Colours = m.C.ToArray(),
                Bark = m.Bark.ToArray(), Leaves = m.Leaves.ToArray(),
            };
            Vector3 lo = Vector3.one * 1e9f, hi = -lo;
            foreach (Vector3 v in r.Positions)
            {
                lo = Vector3.Min(lo, v);
                hi = Vector3.Max(hi, v);
            }
            r.Centre = new Vector3(0f, 0.5f * (lo.y + hi.y), 0f);
            float rad = 0f;
            foreach (Vector3 v in r.Positions) rad = Mathf.Max(rad, (v - r.Centre).magnitude);
            r.Radius = rad;
            return r;
        }

        // How deep in the crown a point is: 0 at its centre, 1 on its surface; and the ellipsoid's outward normal there.
        private static float Depth(Skeleton k, Vector3 v, out Vector3 outward)
        {
            Vector3 e = v - k.CrownCentre, rr = k.CrownRadii;
            Vector3 q = new Vector3(e.x / rr.x, e.y / rr.y, e.z / rr.z);
            outward = new Vector3(q.x / rr.x, q.y / rr.y, q.z / rr.z);
            outward = outward.sqrMagnitude > 1e-8f ? outward.normalized : Vector3.up;
            return q.magnitude;
        }

        private static byte B(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

        private static void Tube(Builder m, Stem st, int sides, int every, Skeleton k, Species s)
        {
            List<int> rings = new List<int>();
            for (int i = 0; i < st.P.Count; i += every) rings.Add(i);
            if (rings[rings.Count - 1] != st.P.Count - 1) rings.Add(st.P.Count - 1);
            // a frame carried along the stem
            Vector3 t0 = (st.P[1] - st.P[0]).normalized;
            Vector3 nrm = Vector3.Cross(t0, Mathf.Abs(t0.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            float circumference = 2f * Mathf.PI * st.R[0];
            float uRepeat = Mathf.Max(1f, Mathf.Round(circumference / 1.1f));
            int start = m.P.Count;
            for (int ri = 0; ri < rings.Count; ri++)
            {
                int i = rings[ri];
                Vector3 tan = (st.P[Mathf.Min(i + 1, st.P.Count - 1)] - st.P[Mathf.Max(i - 1, 0)]).normalized;
                nrm = (nrm - tan * Vector3.Dot(nrm, tan)).normalized;
                Vector3 bin = Vector3.Cross(tan, nrm);
                float along = st.Along[i];
                Vector3 outward;
                float depth = Depth(k, st.P[i], out outward);
                float ao = st.Level == 0 && st.P[i].y < s.Bole * s.Height
                    ? 0.88f * (st.P[i].y < 1.2f ? 0.72f + 0.28f * Mathf.Clamp01(st.P[i].y / 1.2f) : 1f)
                    : 0.5f + 0.42f * Mathf.SmoothStep(0.2f, 1.1f, depth);
                float sway = st.Level == 0 ? 0f : st.Level == 1 ? 0.2f + 0.45f * along / Mathf.Max(st.Length, 0.1f) : 0.65f + 0.3f * along / Mathf.Max(st.Length, 0.1f);
                for (int j = 0; j <= sides; j++)
                {
                    float a = 6.2831853f * j / sides;
                    Vector3 o = nrm * Mathf.Cos(a) + bin * Mathf.Sin(a);
                    m.P.Add(st.P[i] + o * st.R[i]);
                    m.N.Add(o);
                    Vector3 around = -nrm * Mathf.Sin(a) + bin * Mathf.Cos(a);
                    m.T.Add(new Vector4(around.x, around.y, around.z, 1f));
                    m.Uv.Add(new Vector2(uRepeat * j / sides, along / 2.2f));
                    m.C.Add(new Color32(B(ao), B(sway), 0, B(st.Phase)));
                }
            }
            int w = sides + 1;
            for (int ri = 0; ri < rings.Count - 1; ri++)
            for (int j = 0; j < sides; j++)
            {
                int a = start + ri * w + j, b = a + w;
                m.Bark.Add(a); m.Bark.Add(b); m.Bark.Add(a + 1);
                m.Bark.Add(a + 1); m.Bark.Add(b); m.Bark.Add(b + 1);
            }
        }

        private static void Quad(Builder m, Card c, Skeleton k)
        {
            Vector3 right = Vector3.Cross(c.Up, c.Normal).normalized * (c.Size * 0.5f), up = c.Up * (c.Size * 0.5f);
            int start = m.P.Count;
            float u0 = (c.Tile & 1) * 0.5f, v0 = (c.Tile >> 1) * 0.5f;
            for (int corner = 0; corner < 4; corner++)
            {
                float x = (corner & 1) == 0 ? -1f : 1f, y = corner < 2 ? -1f : 1f;
                Vector3 v = c.Centre + right * x + up * y;
                Vector3 outward;
                float depth = Depth(k, v, out outward);
                Vector3 flat = c.Normal;
                if (Vector3.Dot(flat, outward) < 0f) flat = -flat;
                Vector3 n = Vector3.Lerp(flat, outward, 0.72f).normalized;
                float h = Mathf.Clamp01((v.y - (k.CrownCentre.y - k.CrownRadii.y)) / (2f * k.CrownRadii.y));
                float ao = (0.38f + 0.62f * Mathf.SmoothStep(0.15f, 1.05f, depth)) * (0.82f + 0.18f * h);
                m.P.Add(v);
                m.N.Add(n);
                Vector3 r = right.normalized;
                m.T.Add(new Vector4(r.x, r.y, r.z, 1f));
                m.Uv.Add(new Vector2(u0 + (x * 0.5f + 0.5f) * 0.5f, v0 + (y * 0.5f + 0.5f) * 0.5f));
                m.C.Add(new Color32(B(ao), 255, 255, B(c.Phase)));
            }
            m.Leaves.Add(start); m.Leaves.Add(start + 2); m.Leaves.Add(start + 1);
            m.Leaves.Add(start + 1); m.Leaves.Add(start + 2); m.Leaves.Add(start + 3);
        }
    }
}
