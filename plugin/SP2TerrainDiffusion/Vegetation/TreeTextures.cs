using System;
using UnityEngine;

namespace SP2TerrainDiffusion.Vegetation
{
    // The pictures of a species, drawn by code (no files: nothing to license). Plain byte arrays, made on a worker; the plugin turns them
    // into textures. Bark: albedo (sRGB) and normal (linear, x y z in RGB), tiling around the trunk and along it, 1.1 x 2.2 m.
    // Leaves: a 2 x 2 atlas of twigs with leaves, alpha = leaf, each mip with the same share of pixels above the cut-off as the first, so
    // crowns do not thin out with distance.
    internal static class TreeTextures
    {
        public sealed class Picture
        {
            public int Width, Height;
            public byte[][] Mips;   // RGBA32, the first is full size
        }

        // ---- noise that tiles ----

        private static uint Hash(int x, int y, int seed)
        {
            uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2246822519u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }

        internal static float Rand(int x, int y, int seed) => (Hash(x, y, seed) & 0xFFFFFF) / 16777216f;

        // value noise with periods px, py (cells)
        internal static float Value(float x, float y, int px, int py, int seed)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            float fx = x - x0, fy = y - y0;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            int a0 = Mod(x0, px), a1 = Mod(x0 + 1, px), b0 = Mod(y0, py), b1 = Mod(y0 + 1, py);
            float v00 = Rand(a0, b0, seed), v10 = Rand(a1, b0, seed), v01 = Rand(a0, b1, seed), v11 = Rand(a1, b1, seed);
            return Lerp(Lerp(v00, v10, fx), Lerp(v01, v11, fx), fy);
        }

        internal static float Fbm(float u, float v, int px, int py, int octaves, int seed)
        {
            float sum = 0f, amp = 0.5f, norm = 0f;
            for (int o = 0; o < octaves; o++)
            {
                sum += amp * Value(u * px, v * py, px, py, seed + o * 101);
                norm += amp;
                amp *= 0.5f;
                px *= 2;
                py *= 2;
            }
            return sum / norm;
        }

        private static int Mod(int a, int m) => ((a % m) + m) % m;
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
        private static float Smooth(float a, float b, float x) { float t = Clamp01((x - a) / (b - a)); return t * t * (3f - 2f * t); }

        // ---- bark ----

        // Ridges along the trunk broken into plates, darker in the furrows, lichen on the ridges.
        public static void Bark(Species s, int w, int h, out Picture albedo, out Picture normal)
        {
            float[] height = new float[w * h];
            float[] lichen = new float[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float u = (float)x / w, v = (float)y / h;
                // the furrows wander sideways along the trunk
                float warp = 0.08f * (Fbm(u, v, 3, 2, 3, s.Seed + 11) - 0.5f);
                float ridges = (u + warp) * 7f;
                float f = ridges - (float)Math.Floor(ridges);
                float ridge = 1f - Math.Abs(2f * f - 1f);                       // 0 in the furrow, 1 on the ridge
                // plates: the ridges are cut across here and there
                float cut = Fbm(u * 0.5f + 0.25f * (float)Math.Floor(ridges) / 7f, v, 2, 6, 2, s.Seed + 23);
                float plate = Smooth(0.25f, 0.6f, ridge) * (0.75f + 0.25f * Smooth(0.35f, 0.55f, cut));
                float grain = Fbm(u, v, 16, 24, 3, s.Seed + 37);
                height[y * w + x] = plate * 0.85f + 0.15f * grain;
                lichen[y * w + x] = Smooth(0.58f, 0.75f, Fbm(u, v, 4, 6, 4, s.Seed + 51)) * Smooth(0.4f, 0.8f, plate);
            }
            byte[] a = new byte[w * h * 4], n = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float hv = height[i];
                Color c = Color.Lerp(s.BarkDark, s.Bark, Smooth(0.05f, 0.7f, hv));
                c = Color.Lerp(c, s.Lichen, 0.75f * lichen[i]);
                float shade = 0.9f + 0.2f * (Rand(x, y, s.Seed + 3) - 0.5f);
                a[i * 4] = Byte(c.r * shade);
                a[i * 4 + 1] = Byte(c.g * shade);
                a[i * 4 + 2] = Byte(c.b * shade);
                a[i * 4 + 3] = 255;
                // the normal from the height's slope (the picture is 1.1 x 2.2 m; furrows ~2 cm deep)
                float dx = (height[y * w + Mod(x + 1, w)] - height[y * w + Mod(x - 1, w)]) * 0.5f * w / 1.1f * 0.02f;
                float dy = (height[Mod(y + 1, h) * w + x] - height[Mod(y - 1, h) * w + x]) * 0.5f * h / 2.2f * 0.02f;
                Vector3 nv = new Vector3(-dx * 18f, -dy * 18f, 1f).normalized;
                n[i * 4] = Byte(nv.x * 0.5f + 0.5f);
                n[i * 4 + 1] = Byte(nv.y * 0.5f + 0.5f);
                n[i * 4 + 2] = Byte(nv.z * 0.5f + 0.5f);
                n[i * 4 + 3] = 255;
            }
            albedo = new Picture { Width = w, Height = h, Mips = Mips(a, w, h, false, 0f) };
            normal = new Picture { Width = w, Height = h, Mips = Mips(n, w, h, false, 0f) };
        }

        // ---- leaves ----

        // Four twigs with leaves in a 2 x 2 atlas of size x size. Each tile stands for one leaf picture of Species.Card metres: the twig comes in
        // at the bottom middle (where it joins the branch), splits, and holds leaves at its tips.
        public static Picture Leaves(Species s, int size, float cutoff)
        {
            const int Super = 2;
            int tile = size / 2, big = tile * Super;
            float[] r = new float[size * size], g = new float[size * size], b = new float[size * size], al = new float[size * size];
            float[] tr = new float[big * big], tg = new float[big * big], tb = new float[big * big], ta = new float[big * big];
            for (int t = 0; t < 4; t++)
            {
                Array.Clear(tr, 0, tr.Length);
                Array.Clear(tg, 0, tg.Length);
                Array.Clear(tb, 0, tb.Length);
                Array.Clear(ta, 0, ta.Length);
                System.Random rng = new System.Random(s.Seed * 97 + t * 13 + 1);
                float metre = big / s.Card;   // pixels a metre
                Twig(s, rng, big, metre, tr, tg, tb, ta);
                int ox = (t & 1) * tile, oy = (t >> 1) * tile;
                for (int y = 0; y < tile; y++)
                for (int x = 0; x < tile; x++)
                {
                    float sr = 0, sg = 0, sb = 0, sa = 0;
                    for (int yy = 0; yy < Super; yy++)
                    for (int xx = 0; xx < Super; xx++)
                    {
                        int k = (y * Super + yy) * big + x * Super + xx;
                        sr += tr[k] * ta[k];
                        sg += tg[k] * ta[k];
                        sb += tb[k] * ta[k];
                        sa += ta[k];
                    }
                    int o = (oy + y) * size + ox + x;
                    al[o] = sa / (Super * Super);
                    if (sa > 0f)
                    {
                        r[o] = sr / sa;
                        g[o] = sg / sa;
                        b[o] = sb / sa;
                    }
                }
            }
            // empty pixels take the colour of the nearest leaf (no dark rims in the mips)
            Bleed(r, g, b, al, size);
            byte[] px = new byte[size * size * 4];
            for (int i = 0; i < size * size; i++)
            {
                px[i * 4] = Byte(r[i]);
                px[i * 4 + 1] = Byte(g[i]);
                px[i * 4 + 2] = Byte(b[i]);
                px[i * 4 + 3] = Byte(al[i]);
            }
            return new Picture { Width = size, Height = size, Mips = Mips(px, size, size, true, cutoff) };
        }

        private static void Twig(Species s, System.Random rng, int big, float metre, float[] r, float[] g, float[] b, float[] a)
        {
            // stems: from the bottom middle, forking twice
            var tips = new System.Collections.Generic.List<Vector4>();   // x, y, direction (radians), length left
            var stems = new System.Collections.Generic.List<Vector4>();  // segments x0 y0 x1 y1
            float x = big * 0.5f, y = big * 0.02f, dir = Mathf.PI * 0.5f + (float)(rng.NextDouble() - 0.5) * 0.3f;
            Grow(rng, x, y, dir, big * 0.92f, 0, stems, tips);
            Color wood = Color.Lerp(s.BarkDark, s.Bark, 0.5f);
            foreach (Vector4 seg in stems) Line(seg, Mathf.Max(1.5f, 0.006f * metre), wood, big, r, g, b, a);
            // leaves: a rosette at each tip and some along the way, drawn from the back
            var leaves = new System.Collections.Generic.List<Vector4>();  // x, y, angle, length
            foreach (Vector4 tip in tips)
            {
                int n = 6 + rng.Next(3);
                for (int i = 0; i < n; i++)
                {
                    float ang = tip.z + (i - (n - 1) * 0.5f) * 0.6f + (float)(rng.NextDouble() - 0.5) * 0.4f;
                    leaves.Add(new Vector4(tip.x, tip.y, ang, s.LeafLength * metre * (0.75f + 0.5f * (float)rng.NextDouble())));
                }
            }
            foreach (Vector4 seg in stems)
            {
                if (rng.NextDouble() < 0.15) continue;
                float side = rng.NextDouble() < 0.5 ? -1f : 1f, ang = Mathf.Atan2(seg.w - seg.y, seg.z - seg.x) + side * (0.9f + 0.3f * (float)rng.NextDouble());
                leaves.Add(new Vector4(Mathf.Lerp(seg.x, seg.z, 0.6f), Mathf.Lerp(seg.y, seg.w, 0.6f), ang, s.LeafLength * metre * (0.7f + 0.4f * (float)rng.NextDouble())));
            }
            // shuffle: the order is the depth
            for (int i = leaves.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                Vector4 t = leaves[i]; leaves[i] = leaves[j]; leaves[j] = t;
            }
            for (int i = 0; i < leaves.Count; i++)
            {
                float depth = (float)i / Mathf.Max(leaves.Count - 1, 1);   // 0 back .. 1 front
                Color c = Color.Lerp(s.LeafA, s.LeafB, (float)rng.NextDouble());
                c *= 0.72f + 0.33f * depth;
                Leaf(leaves[i], c, s.LeafLobes, (float)rng.NextDouble(), big, r, g, b, a);
            }
        }

        private static void Grow(System.Random rng, float x, float y, float dir, float length, int depth,
                                 System.Collections.Generic.List<Vector4> stems, System.Collections.Generic.List<Vector4> tips)
        {
            float l = length * 0.35f;
            float x1 = x + Mathf.Cos(dir) * l, y1 = y + Mathf.Sin(dir) * l;
            stems.Add(new Vector4(x, y, x1, y1));
            if (depth >= 3)
            {
                tips.Add(new Vector4(x1, y1, dir, 0f));
                return;
            }
            int forks = depth == 2 ? 2 : 3;
            for (int i = 0; i < forks; i++)
            {
                float d = dir + (i - (forks - 1) * 0.5f) * (depth == 0 ? 0.6f : 0.5f) + (float)(rng.NextDouble() - 0.5) * 0.3f;
                Grow(rng, x1, y1, d, length * 0.65f, depth + 1, stems, tips);
            }
        }

        private static void Line(Vector4 s, float width, Color c, int big, float[] r, float[] g, float[] b, float[] a)
        {
            int x0 = Math.Max(0, (int)(Math.Min(s.x, s.z) - width - 1)), x1 = Math.Min(big - 1, (int)(Math.Max(s.x, s.z) + width + 1));
            int y0 = Math.Max(0, (int)(Math.Min(s.y, s.w) - width - 1)), y1 = Math.Min(big - 1, (int)(Math.Max(s.y, s.w) + width + 1));
            Vector2 p0 = new Vector2(s.x, s.y), d = new Vector2(s.z - s.x, s.w - s.y);
            float len2 = Mathf.Max(d.sqrMagnitude, 1e-4f);
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                Vector2 q = new Vector2(x + 0.5f, y + 0.5f) - p0;
                float t = Mathf.Clamp01(Vector2.Dot(q, d) / len2);
                float dist = (q - d * t).magnitude;
                float cover = Clamp01(width * (1.15f - 0.4f * t) - dist + 0.5f);
                Put(y * big + x, c, cover, r, g, b, a);
            }
        }

        // An oak-like leaf from (x, y) at angle, length long: obovate, with lobes; a lighter midrib.
        private static void Leaf(Vector4 l, Color c, float lobes, float phase, int big, float[] r, float[] g, float[] b, float[] a)
        {
            float len = l.w, ang = l.z, ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            float reach = len * 1.05f;
            int x0 = Math.Max(0, (int)(l.x - reach)), x1 = Math.Min(big - 1, (int)(l.x + reach));
            int y0 = Math.Max(0, (int)(l.y - reach)), y1 = Math.Min(big - 1, (int)(l.y + reach));
            float stalk = 0.08f;
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float dx = x + 0.5f - l.x, dy = y + 0.5f - l.y;
                float u = (dx * ca + dy * sa) / len, v = (-dx * sa + dy * ca) / len;   // along, across
                if (u < 0f || u > 1f) continue;
                float w;
                if (u < stalk) w = 0.012f;
                else
                {
                    float t = (u - stalk) / (1f - stalk);
                    float shape = Mathf.Sin(Mathf.PI * Mathf.Pow(t, 0.8f)) * (0.55f + 0.45f * t);   // widest beyond the middle
                    float lobe = 0.7f + 0.3f * Mathf.Abs(Mathf.Sin((t * lobes + phase * 0.5f) * Mathf.PI));
                    w = 0.3f * shape * lobe;
                }
                float edge = (w - Math.Abs(v)) * len;   // pixels inside the edge
                float cover = Clamp01(edge + 0.5f);
                if (cover <= 0f) continue;
                Color col = c * (0.88f + 0.2f * u);
                if (u > stalk && Math.Abs(v) * len < 0.9f) col = Color.Lerp(col, new Color(0.5f, 0.55f, 0.3f), 0.35f);   // midrib
                Put(y * big + x, col, cover, r, g, b, a);
            }
        }

        private static void Put(int k, Color c, float cover, float[] r, float[] g, float[] b, float[] a)
        {
            if (cover <= 0f) return;
            r[k] = Lerp(r[k], c.r, cover);
            g[k] = Lerp(g[k], c.g, cover);
            b[k] = Lerp(b[k], c.b, cover);
            a[k] = Math.Max(a[k], cover);
        }

        internal static void Bleed(float[] r, float[] g, float[] b, float[] a, int size)
        {
            bool[] known = new bool[size * size];
            for (int i = 0; i < known.Length; i++) known[i] = a[i] > 0.02f;
            for (int pass = 0; pass < 12; pass++)
            {
                bool[] next = (bool[])known.Clone();
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int i = y * size + x;
                    if (known[i]) continue;
                    float sr = 0, sg = 0, sb = 0;
                    int n = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), yy = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                        if (xx < 0 || yy < 0 || xx >= size || yy >= size) continue;
                        int j = yy * size + xx;
                        if (!known[j]) continue;
                        sr += r[j]; sg += g[j]; sb += b[j]; n++;
                    }
                    if (n == 0) continue;
                    r[i] = sr / n; g[i] = sg / n; b[i] = sb / n;
                    next[i] = true;
                }
                known = next;
            }
        }

        // ---- mips ----

        internal static byte[][] Mips(byte[] first, int w, int h, bool coverage, float cutoff)
        {
            int levels = 1;
            for (int s = Math.Max(w, h); s > 1; s >>= 1) levels++;
            byte[][] mips = new byte[levels][];
            mips[0] = first;
            float want = coverage ? Covered(first, cutoff, 1f) : 0f;
            int cw = w, chh = h;
            for (int m = 1; m < levels; m++)
            {
                int nw = Math.Max(1, cw / 2), nh = Math.Max(1, chh / 2);
                byte[] src = mips[m - 1], dst = new byte[nw * nh * 4];
                for (int y = 0; y < nh; y++)
                for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int sx = Math.Min(x * 2, cw - 1), sy = Math.Min(y * 2, chh - 1), sx1 = Math.Min(sx + 1, cw - 1), sy1 = Math.Min(sy + 1, chh - 1);
                    int sum = src[(sy * cw + sx) * 4 + c] + src[(sy * cw + sx1) * 4 + c] + src[(sy1 * cw + sx) * 4 + c] + src[(sy1 * cw + sx1) * 4 + c];
                    dst[(y * nw + x) * 4 + c] = (byte)((sum + 2) / 4);
                }
                if (coverage && want > 0f)
                {
                    // the alpha scale that keeps the share of pixels above the cut-off
                    float lo = 0.5f, hi = 4f;
                    for (int it = 0; it < 14; it++)
                    {
                        float mid = 0.5f * (lo + hi);
                        if (Covered(dst, cutoff, mid) < want) lo = mid; else hi = mid;
                    }
                    float k = 0.5f * (lo + hi);
                    for (int i = 3; i < dst.Length; i += 4) dst[i] = Byte(dst[i] / 255f * k);
                }
                mips[m] = dst;
                cw = nw;
                chh = nh;
            }
            return mips;
        }

        private static float Covered(byte[] px, float cutoff, float scale)
        {
            int n = 0, total = px.Length / 4;
            float limit = cutoff * 255f / scale;
            for (int i = 3; i < px.Length; i += 4) if (px[i] > limit) n++;
            return (float)n / total;
        }

        private static byte Byte(float v) => (byte)(v <= 0f ? 0 : v >= 1f ? 255 : (int)(v * 255f + 0.5f));
    }
}
