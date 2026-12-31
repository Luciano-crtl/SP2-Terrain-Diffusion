using System;
using SP2TerrainDiffusion.Vegetation;

namespace SP2TerrainDiffusion.Civil
{
    // The pictures of the farmland, drawn by code: each crop from above (24 x 24 m of it, tiling, its rows upwards), some plants from the side with a clear
    // background, and the colours of the cattle, bales and troughs. Plain bytes, made by a worker.
    internal static class CropArt
    {
        private struct Tone
        {
            public float R, G, B;

            public Tone(int rgb)
            {
                R = (rgb >> 16 & 255) / 255f;
                G = (rgb >> 8 & 255) / 255f;
                B = (rgb & 255) / 255f;
            }

            public static Tone Mix(Tone a, Tone b, float t) => new Tone { R = a.R + (b.R - a.R) * t, G = a.G + (b.G - a.G) * t, B = a.B + (b.B - a.B) * t };
            public Tone Times(float k) => new Tone { R = R * k, G = G * k, B = B * k };
        }

        // How a crop looks from above: rows in 24 m, how wide its plants are (of a row), the soil between, the plants' darker and lighter colour.
        private struct Look
        {
            public int Rows;
            public float Wide, Rough;
            public Tone Soil, Dark, Light;

            public Look(int rows, float wide, float rough, int soil, int dark, int light)
            {
                Rows = rows;
                Wide = wide;
                Rough = rough;
                Soil = new Tone(soil);
                Dark = new Tone(dark);
                Light = new Tone(light);
            }
        }

        private static readonly Look[] Looks =     // in the order of Crop
        {
            new Look(40, 0.55f, 0.35f, 0x4a3524, 0x5d4430, 0x75583f),      // ploughed: furrows
            new Look(120, 1.2f, 0.5f, 0x8a7340, 0xb0934f, 0xd2b56c),       // wheat
            new Look(32, 0.85f, 0.7f, 0x4d3d28, 0x3c5a22, 0x5f7f35),       // maize
            new Look(48, 0.8f, 0.6f, 0x5a4731, 0x456329, 0x68853c),        // soy
            new Look(80, 1.2f, 0.7f, 0x6f7a2c, 0xb5a21f, 0xe3cd2e),        // rapeseed
            new Look(32, 0.8f, 0.6f, 0x4b4126, 0x4c6428, 0x6e8234),        // sunflowers
            new Look(16, 0.7f, 0.5f, 0x5b4430, 0x3f6a34, 0x6a9150),        // vegetables, in beds
            new Look(96, 0.75f, 0.4f, 0x54655a, 0x5c8a3c, 0x86ad54),       // rice, water between
            new Look(26, 0.7f, 0.6f, 0x65503a, 0x55633a, 0x7a8455),        // cotton
            new Look(16, 0.95f, 0.9f, 0x4f5a2c, 0x5b7c30, 0x8ba650),       // sugar cane
            new Look(8, 0.5f, 0.6f, 0x97934f, 0xa9a35a, 0xc0b670),         // hay: mown, raked into lines
            new Look(1, 9f, 1f, 0x5f7038, 0x64773a, 0x86904d),             // pasture
            new Look(8, 0.5f, 0.6f, 0x7d6a48, 0x6e7a40, 0x8b9150),        // vines: grass strips between bare ones
            new Look(3, 0.6f, 0.7f, 0x6c7040, 0x5d7336, 0x7d8b48),         // orchard
            new Look(3, 0.5f, 0.6f, 0x8b7650, 0x857a4c, 0x9b8c5c),         // olives
            new Look(8, 0.8f, 0.9f, 0x4a4a28, 0x3f6424, 0x659038),         // bananas
            new Look(3, 0.8f, 0.9f, 0x4c4a28, 0x3d5826, 0x587634),         // oil palms
        };

        // What YardMesh lays and stacks: lawns, leaves of hedges and beds, straw, bark (its ridges along u).
        public static TreeTextures.Picture Cover(HouseMesh.Part part, int size)
        {
            if (part == HouseMesh.Part.Beds) return Above(Crop.Vegetables, size);
            if (part == HouseMesh.Part.Panels) return Cells(size);
            byte[] px = new byte[size * size * 4];
            int seed = 500 + (int)part;
            Tone dark = new Tone(part == HouseMesh.Part.Lawn ? 0x46602a : part == HouseMesh.Part.LawnDark ? 0x395223 : part == HouseMesh.Part.Leaves ? 0x1c2d10 : part == HouseMesh.Part.Straw ? 0x8f713a : 0x3a2c20);
            Tone light = new Tone(part == HouseMesh.Part.Lawn ? 0x647d38 : part == HouseMesh.Part.LawnDark ? 0x536b30 : part == HouseMesh.Part.Leaves ? 0x5f8238 : part == HouseMesh.Part.Straw ? 0xdcc07c : 0x7d6550);
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size, v = (y + 0.5f) / size, grain = TreeTextures.Rand(x, y, seed), t, shade = 1f;
                switch (part)
                {
                    case HouseMesh.Part.Leaves:
                    {
                        // Small leaves over each other, dark gaps between.
                        float a = TreeTextures.Fbm(u, v, 26, 26, 3, seed + 1), b = TreeTextures.Fbm(u, v, 60, 52, 2, seed + 2), deep = TreeTextures.Fbm(u, v, 9, 9, 3, seed + 3);
                        t = Smooth(0.3f, 0.72f, 0.55f * a + 0.45f * b) * (0.55f + 0.9f * Smooth(0.25f, 0.6f, deep));
                        shade = 0.88f + 0.24f * grain;
                        break;
                    }
                    case HouseMesh.Part.Straw:
                    {
                        float a = TreeTextures.Fbm(u, v, 14, 150, 2, seed + 1), b = TreeTextures.Fbm(u, v, 120, 22, 2, seed + 2);
                        t = Clamp01(0.5f + 1.6f * (Math.Max(a, b) - 0.6f));
                        shade = 0.9f + 0.2f * grain;
                        break;
                    }
                    case HouseMesh.Part.Bark:
                    {
                        float a = TreeTextures.Fbm(u, v, 5, 30, 4, seed + 1), b = TreeTextures.Fbm(u, v, 16, 70, 2, seed + 2);
                        t = Smooth(0.36f, 0.66f, 0.7f * a + 0.3f * b);
                        shade = 0.92f + 0.16f * grain;
                        break;
                    }
                    default:
                    {
                        float a = TreeTextures.Fbm(u, v, 150, 130, 2, seed + 1), b = TreeTextures.Fbm(u, v, 22, 22, 3, seed + 2);
                        t = Clamp01(0.5f + 1.5f * (a - 0.5f) + 0.6f * (b - 0.5f));
                        shade = 0.93f + 0.14f * grain;
                        break;
                    }
                }
                Tone c = Tone.Mix(dark, light, Clamp01(t)).Times(shade);
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R);
                px[at + 1] = Byte(c.G);
                px[at + 2] = Byte(c.B);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        // A railway from above, 3.4 m across and 3 m along (v): stones, and with `track` four sleepers and the rails on them; tiles both ways.
        public static TreeTextures.Picture Railway(bool track, int size)
        {
            const float across = 3.4f, along = 3f;
            const int cu = 62, cv = 55, seed = 830;             // stones
            byte[] px = new byte[size * size * 4];
            Tone gap = new Tone(0x37322c), rust = new Tone(0x6b4b36), head = new Tone(0xa3a19c), wood = new Tone(0x3f3228), worn = new Tone(0x6e5c49);
            Tone[] stones = { new Tone(0x837e75), new Tone(0x6b665e), new Tone(0x979187), new Tone(0x77695b), new Tone(0x5d5a55) };
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size, v = (y + 0.5f) / size, a = u * cu, b = v * cv, first = 9f, second = 9f;
                int stone = 0;
                for (int j = (int)b - 1; j <= (int)b + 1; j++)
                for (int i = (int)a - 1; i <= (int)a + 1; i++)
                {
                    int p = (i + cu) % cu, q = (j + cv) % cv;
                    float dx = i + 0.5f + 0.8f * (TreeTextures.Rand(p, q, seed) - 0.5f) - a, dy = j + 0.5f + 0.8f * (TreeTextures.Rand(p, q, seed + 1) - 0.5f) - b, d = dx * dx + dy * dy;
                    if (d < first)
                    {
                        second = first;
                        first = d;
                        stone = q * cu + p;
                    }
                    else if (d < second) second = d;
                }
                float rim = (float)(Math.Sqrt(second) - Math.Sqrt(first)), off = Math.Abs(u - 0.5f) * across, grain = TreeTextures.Rand(x, y, seed + 2);
                Tone c = Tone.Mix(gap, stones[(int)(TreeTextures.Rand(stone, 1, seed + 3) * 4.99f)].Times(0.82f + 0.36f * TreeTextures.Rand(stone, 2, seed + 4)), Smooth(0.02f, 0.3f, rim));
                c = c.Times(0.92f + 0.16f * grain);
                if (track)
                {
                    c = Tone.Mix(c, rust, 0.4f * Smooth(0.4f, 0.08f, Math.Abs(off - 0.7175f)));      // what comes off the wheels
                    float tie = Math.Abs(v * along % 0.75f - 0.375f);
                    if (off < 1.3f && tie < 0.13f)
                    {
                        int k = (int)(v * 4f);
                        c = Tone.Mix(wood, worn, Smooth(0.3f, 0.7f, TreeTextures.Fbm(u, v, 6, 90, 3, seed + 10 + k))).Times(tie > 0.115f || off > 1.285f ? 0.6f : 0.93f + 0.14f * grain);
                    }
                    else if (off < 1.32f && tie < 0.17f) c = c.Times(0.62f);                               // the shade beside it
                    float rail = Math.Abs(off - 0.7175f);
                    if (rail < 0.036f) c = head;
                    else if (rail < 0.075f) c = rust.Times(0.75f);
                }
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R);
                px[at + 1] = Byte(c.G);
                px[at + 2] = Byte(c.B);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        // Solar panels, four beside each other and two rows of them: dark cells with cut corners in a frame.
        private static TreeTextures.Picture Cells(int size)
        {
            byte[] px = new byte[size * size * 4];
            Tone frame = new Tone(0x9aa0a6), gap = new Tone(0x3c4450), cell = new Tone(0x0d1a38), other = new Tone(0x15284f), wire = new Tone(0x4a5a7a);
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = 4f * (x + 0.5f) / size, v = 2f * (y + 0.5f) / size;
                int panel = (int)u + 4 * (int)v;
                u -= (int)u;
                v -= (int)v;
                float rim = Math.Min(Math.Min(u, 1f - u), 2f * Math.Min(v, 1f - v));          // a panel is twice as long as wide
                Tone c;
                if (rim < 0.035f) c = frame;
                else
                {
                    float a = (u - 0.05f) / 0.9f * 6f, b = (v - 0.025f) / 0.95f * 12f, fa = a - (float)Math.Floor(a), fb = b - (float)Math.Floor(b);
                    float da = Math.Min(fa, 1f - fa), db = Math.Min(fb, 1f - fb);
                    if (da < 0.04f || db < 0.04f || da + db < 0.2f || a < 0f || b < 0f || a > 6f || b > 12f) c = gap;
                    else
                    {
                        float tone = 0.35f * TreeTextures.Rand(panel, 1, 640) + 0.45f * TreeTextures.Rand((int)a + 7 * panel, (int)b, 641);
                        c = Tone.Mix(cell, other, tone);
                        if (Math.Abs(fa - 0.33f) < 0.035f || Math.Abs(fa - 0.67f) < 0.035f) c = Tone.Mix(c, wire, 0.6f);
                    }
                }
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R);
                px[at + 1] = Byte(c.G);
                px[at + 2] = Byte(c.B);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        // Rooms behind lit windows, in the order of HouseMesh.Pane, each size x size.
        public static TreeTextures.Picture Panes(int size)
        {
            int across = HouseMesh.PanesAcross, wide = size * across, high = size * HouseMesh.PanesDown;
            byte[] px = new byte[wide * high * 4];
            Tone warm = new Tone(0xffd08a), deep = new Tone(0xc97a34), white = new Tone(0xfff0d4), cool = new Tone(0xeaf2ff), frame = new Tone(0x1c1712), cloth = new Tone(0xd8813c);
            Tone[] goods = { new Tone(0xb5482f), new Tone(0x3f7a8c), new Tone(0xd9b24a), new Tone(0x5f8f4a), new Tone(0xe6e0d0), new Tone(0x7a4a68) };
            for (int y = 0; y < high; y++)
            for (int x = 0; x < wide; x++)
            {
                HouseMesh.Pane pane = (HouseMesh.Pane)(y / size * across + x / size);
                float u = (x % size + 0.5f) / size, v = (y % size + 0.5f) / size, grain = TreeTextures.Rand(x, y, 700);      // v from below
                float glow = Smooth(1.1f, 0.1f, (float)Math.Sqrt((u - 0.5f) * (u - 0.5f) * 1.4f + (v - 0.8f) * (v - 0.8f)));     // a lamp under the ceiling
                Tone c;
                bool shop = pane == HouseMesh.Pane.Shop || pane == HouseMesh.Pane.Shelves;
                switch (pane)
                {
                    case HouseMesh.Pane.Curtains:
                    {
                        float open = 0.2f + 0.06f * v, fold = 0.82f + 0.18f * (float)Math.Sin(u * 95f);
                        c = Math.Min(u, 1f - u) < open ? Tone.Mix(cloth, warm, 0.25f + 0.3f * glow).Times(fold * 0.85f) : Tone.Mix(deep, warm, 0.35f + 0.65f * glow);
                        break;
                    }
                    case HouseMesh.Pane.Blinds:
                        c = Tone.Mix(deep, white, 0.3f + 0.6f * glow).Times(v * 14f % 1f < 0.28f ? 0.5f : 0.95f);
                        break;
                    case HouseMesh.Pane.Office:
                        c = Tone.Mix(cool.Times(0.55f), cool, glow);
                        if (v > 0.84f && v < 0.9f && Math.Abs(u - 0.5f) < 0.38f) c = new Tone(0xffffff);      // tubes
                        if (v < 0.24f) c = c.Times(u * 3f % 1f < 0.7f ? 0.45f : 0.8f);                          // desks
                        break;
                    case HouseMesh.Pane.Dim:
                        c = Tone.Mix(deep.Times(0.4f), deep, glow);
                        break;
                    case HouseMesh.Pane.Screen:
                        c = Tone.Mix(new Tone(0x24384f), new Tone(0x86aee0), Smooth(0.75f, 0.1f, (float)Math.Sqrt((u - 0.6f) * (u - 0.6f) + (v - 0.35f) * (v - 0.35f))));
                        break;
                    case HouseMesh.Pane.Shop:
                    case HouseMesh.Pane.Shelves:
                    {
                        c = Tone.Mix(warm.Times(0.8f), white, 0.4f + 0.6f * glow);
                        bool shelves = pane == HouseMesh.Pane.Shelves;
                        int row = (int)(v * 5f), place = (int)(u * 9f + 0.37f * row);
                        float up = v * 5f - row, side = (u * 9f + 0.37f * row) % 1f, tall = 0.35f + 0.5f * TreeTextures.Rand(place, row, 710);
                        if (shelves && row < 4 && up > 0.12f && up < tall && side > 0.12f && side < 0.88f) c = goods[(int)(TreeTextures.Rand(place, row, 711) * 5.99f)].Times(0.95f);
                        else if (shelves && row < 4 && up < 0.1f) c = c.Times(0.4f);
                        else if (!shelves && v < 0.3f && u > 0.08f && u < 0.92f)      // a display in the window
                        {
                            int k = (int)(u * 6f);
                            if (v < 0.12f + 0.16f * TreeTextures.Rand(k, 3, 712) && u * 6f % 1f > 0.18f) c = goods[(int)(TreeTextures.Rand(k, 4, 713) * 5.99f)];
                        }
                        if (v > 0.9f) c = c.Times(0.75f);
                        break;
                    }
                    default:
                        c = Tone.Mix(deep, warm, 0.25f + 0.75f * glow);
                        if (v < 0.3f && u > 0.55f && u < 0.85f) c = c.Times(0.6f);       // a piece of furniture
                        break;
                }
                if (Math.Min(Math.Min(u, 1f - u), Math.Min(v, 1f - v)) < 0.025f || !shop && (Math.Abs(v - 0.52f) < 0.018f || Math.Abs(u - 0.5f) < 0.018f) || shop && Math.Abs(u - 0.5f) < 0.008f) c = frame;
                c = c.Times(0.97f + 0.06f * grain);
                int at = (y * wide + x) * 4;
                px[at] = Byte(c.R);
                px[at + 1] = Byte(c.G);
                px[at + 2] = Byte(c.B);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = wide, Height = high, Mips = TreeTextures.Mips(px, wide, high, false, 0f) };
        }

        public static TreeTextures.Picture Above(Crop crop, int size)
        {
            Look l = Looks[(int)crop];
            byte[] px = new byte[size * size * 4];
            int seed = 300 + (int)crop;
            bool sown = crop == Crop.Wheat || crop == Crop.Maize || crop == Crop.Soy || crop == Crop.Rapeseed || crop == Crop.Sunflowers || crop == Crop.Cotton || crop == Crop.Rice || crop == Crop.Vegetables;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                float grain = TreeTextures.Rand(x, y, seed), leaf = TreeTextures.Fbm(u, v, 96, 72, 2, seed + 1), clump = TreeTextures.Fbm(u, v, 20, 12, 3, seed + 2), wide = TreeTextures.Fbm(u, v, 3, 3, 3, seed + 3);
                float row = u * l.Rows, across = Math.Abs(row - (float)Math.Floor(row) - 0.5f) * 2f;     // 0 in the middle of a row, 1 between two
                int which = (int)row;
                float edge = l.Wide * (1f + l.Rough * (leaf - 0.5f) * 1.6f) - across;
                float plant = Smooth(-0.18f, 0.18f, edge);
                Tone c = Tone.Mix(l.Dark, l.Light, Clamp01(0.5f + 1.3f * (leaf - 0.5f) + 0.8f * (clump - 0.5f) + 0.35f * (1f - across) - 0.1f));
                c = Tone.Mix(l.Soil.Times(0.75f + 0.5f * clump), c, plant);
                float shade = 0.92f + 0.16f * (grain - 0.5f) + 0.05f * (wide - 0.5f);     // hardly any wide patches: the picture comes again every 24 m
                switch (crop)
                {
                    case Crop.Ploughed:
                        shade *= 0.8f + 0.35f * (1f - across) + 0.3f * (clump - 0.5f);
                        break;
                    case Crop.Sunflowers:
                    case Crop.Cotton:
                    {
                        // A head every so often along the row; bolls in clusters.
                        int along = crop == Crop.Sunflowers ? 54 : 80;
                        float a = v * along;
                        int cell = (int)a;
                        float off = 0.35f * (TreeTextures.Rand(which, cell, seed + 5) - 0.5f), da = (a - cell - 0.5f + off) / along * 24f, dr = (row - which - 0.5f + off) / l.Rows * 24f;
                        float d = (float)Math.Sqrt(da * da + dr * dr), full = TreeTextures.Rand(which, cell, seed + 6);
                        if (crop == Crop.Sunflowers && full < 0.93f)
                        {
                            if (d < 0.17f) c = Tone.Mix(new Tone(0xe0a81c), c, Smooth(0.13f, 0.17f, d));
                            if (d < 0.075f) c = new Tone(0x4e3216);
                        }
                        if (crop == Crop.Cotton && grain > 0.45f && d < 0.13f + 0.1f * leaf && full < 0.95f) c = new Tone(0xe6e2d6);
                        break;
                    }
                    case Crop.Vegetables:
                    {
                        // Beds of different things.
                        int bed = which / 2;
                        float pick = TreeTextures.Rand(bed, 7, seed + 5);
                        Tone other = pick < 0.35f ? new Tone(0x7fa25c) : pick < 0.6f ? new Tone(0x4d7750) : pick < 0.78f ? new Tone(0x6d4d5e) : new Tone(0x8fae48);
                        c = Tone.Mix(c, other, 0.65f * plant);
                        break;
                    }
                    case Crop.Hay:
                        shade *= which % 2 == 0 ? 0.95f : 1.05f;
                        break;
                    case Crop.Pasture:
                        c = Tone.Mix(c, new Tone(0x9a8f58), 0.6f * Smooth(0.52f, 0.72f, clump));
                        c = Tone.Mix(c, new Tone(0x4c5f2c), 0.6f * Smooth(0.55f, 0.8f, TreeTextures.Fbm(u, v, 23, 23, 3, seed + 7)));
                        break;
                    case Crop.Cane:
                    case Crop.Bananas:
                    case Crop.Palms:
                        shade *= 0.75f + 0.5f * clump;
                        break;
                }
                // The tracks of the tractor, once in the picture.
                if (sown)
                {
                    float t = Math.Min(Math.Abs(u * 24f - 5.1f), Math.Abs(u * 24f - 6.9f));
                    if (t < 0.26f) c = Tone.Mix(l.Soil.Times(0.95f), c, 0.25f + 0.75f * Smooth(0.14f, 0.26f, t));
                }
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R * shade);
                px[at + 1] = Byte(c.G * shade);
                px[at + 2] = Byte(c.B * shade);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        // For FieldMesh.Thin: weathered wood along v; leaves; grey metal.
        public static TreeTextures.Picture Thing(FieldMesh.Thin what, int size)
        {
            byte[] px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                Tone c;
                if (what == FieldMesh.Thin.Vines)
                {
                    float a = TreeTextures.Fbm(u, v, 5, 14, 3, 351), b = TreeTextures.Rand(x / 2, y / 2, 352);
                    c = Tone.Mix(new Tone(0x2f4a1c), new Tone(0x7d9a45), Clamp01(0.5f + 1.6f * (a - 0.5f) + 0.5f * (b - 0.5f)));
                }
                else if (what == FieldMesh.Thin.Fence) c = Tone.Mix(new Tone(0x5f5345), new Tone(0x9a8c78), TreeTextures.Fbm(u, v, 14, 2, 3, 353));
                else c = Tone.Mix(new Tone(0x8f9599), new Tone(0xb6bbbd), TreeTextures.Fbm(u, v, 4, 4, 2, 354));
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R);
                px[at + 1] = Byte(c.G);
                px[at + 2] = Byte(c.B);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        // ---- plants from the side ----------------------------------------------------------------------------------------------------------------------

        private sealed class Canvas
        {
            public readonly int Size;
            public readonly float[] R, G, B, A;

            public Canvas(int size)
            {
                Size = size;
                R = new float[size * size];
                G = new float[size * size];
                B = new float[size * size];
                A = new float[size * size];
            }

            private void Dot(int x, int y, Tone c, float cover)
            {
                // An edge over nothing keeps its own colour, or every leaf would have a dark outline.
                int k = y * Size + x;
                float part = cover / (cover + A[k] * (1f - cover));
                R[k] += (c.R - R[k]) * part;
                G[k] += (c.G - G[k]) * part;
                B[k] += (c.B - B[k]) * part;
                A[k] = Math.Max(A[k], cover);
            }

            public void Blob(float x, float y, float rx, float ry, Tone c)
            {
                float X = x * Size, Y = y * Size, RX = Math.Max(rx * Size, 0.6f), RY = Math.Max(ry * Size, 0.6f);
                for (int j = Math.Max(0, (int)(Y - RY - 1)); j <= Math.Min(Size - 1, (int)(Y + RY + 1)); j++)
                for (int i = Math.Max(0, (int)(X - RX - 1)); i <= Math.Min(Size - 1, (int)(X + RX + 1)); i++)
                {
                    float dx = (i + 0.5f - X) / RX, dy = (j + 0.5f - Y) / RY, d = (float)Math.Sqrt(dx * dx + dy * dy), cover = Clamp01((1f - d) * Math.Min(RX, RY) + 0.5f);
                    if (cover > 0f) Dot(i, j, c.Times(1f + 0.18f * (dy - 0.3f * dx)), cover);
                }
            }

            // A blade: a bent line that starts `wide` wide and ends in a point (or stays as wide: point false).
            public void Blade(float x0, float y0, float x1, float y1, float x2, float y2, float wide, Tone c, bool point = true)
            {
                int n = Math.Max(4, (int)(Size * (Math.Abs(x1 - x0) + Math.Abs(y1 - y0) + Math.Abs(x2 - x1) + Math.Abs(y2 - y1)) * 0.8f));
                for (int k = 0; k <= n; k++)
                {
                    float t = k / (float)n, a = (1f - t) * (1f - t), b = 2f * t * (1f - t), e = t * t;
                    float w = point ? wide * (float)Math.Pow(Math.Max(0f, 1f - t), 0.6f) * Math.Min(1f, 0.35f + 3f * t) : wide;
                    Blob(a * x0 + b * x1 + e * x2, a * y0 + b * y1 + e * y2, 0.5f * w, 0.5f * w, c.Times(0.8f + 0.3f * t));
                }
            }
        }

        // Null for a crop without tall plants.
        public static TreeTextures.Picture Beside(Crop crop, int size, float cutoff)
        {
            Canvas p = new Canvas(size);
            Random r = new Random(700 + (int)crop);
            float N() => (float)r.NextDouble();
            float M(float a, float b) => a + (b - a) * N();
            Tone Of(int a, int b) => Tone.Mix(new Tone(a), new Tone(b), N());
            switch (crop)
            {
                case Crop.Wheat:
                case Crop.Rice:
                {
                    bool rice = crop == Crop.Rice;
                    for (int k = 0; k < 30; k++)
                    {
                        float x = M(0.08f, 0.92f), top = M(0.72f, 0.93f), lean = M(-0.07f, 0.07f), tip = x + lean;
                        p.Blade(x, 0f, x + 0.3f * lean, 0.5f * top, tip, top, 0.012f, rice ? Of(0x5f8a35, 0x8fb454) : Of(0xa88a48, 0xc9a95e), false);
                        if (k % 2 == 0) p.Blade(x, 0.1f, x + M(-0.1f, 0.1f), 0.5f, x + M(-0.2f, 0.2f), M(0.35f, 0.6f), 0.016f, rice ? Of(0x4e7a2c, 0x86ad4c) : Of(0x9c8344, 0xbd9f58));
                        if (rice && k % 3 != 0) continue;
                        for (int e = 0; e < 7; e++) p.Blob(tip + 0.004f * (e % 2 == 0 ? 1 : -1) + lean * 0.02f * e, top - 0.045f + 0.017f * e, 0.012f, 0.014f, rice ? Of(0xb9a850, 0xd3c270) : Of(0xc09a4c, 0xe0bf74));
                    }
                    break;
                }
                case Crop.Maize:
                case Crop.Cane:
                {
                    bool cane = crop == Crop.Cane;
                    for (int s = 0; s < (cane ? 6 : 2); s++)
                    {
                        float x = cane ? M(0.25f, 0.75f) : 0.33f + 0.34f * s, top = cane ? M(0.6f, 0.78f) : 0.86f;
                        p.Blade(x, 0f, x, 0.4f, x + M(-0.02f, 0.02f), top, 0.022f, cane ? Of(0x8d8f4a, 0xa9a45c) : new Tone(0x5d7a34), false);
                        int leaves = cane ? 7 : 11;
                        for (int k = 0; k < leaves; k++)
                        {
                            float y = cane ? M(0.4f, top) : 0.1f + 0.7f * k / leaves, side = (k + s) % 2 == 0 ? 1f : -1f, reach = M(0.16f, 0.3f);
                            p.Blade(x, y, x + side * 0.5f * reach, y + M(0.14f, 0.24f), x + side * reach, y + M(-0.08f, 0.12f), 0.034f, cane ? Of(0x5f8232, 0x9ab65a) : Of(0x3d6322, 0x769a42));
                        }
                        if (cane) continue;
                        for (int k = 0; k < 6; k++) p.Blade(x, 0.84f, x + M(-0.03f, 0.03f), 0.9f, x + M(-0.09f, 0.09f), M(0.93f, 0.99f), 0.012f, Of(0xb79f5c, 0xd6c07c));
                        p.Blade(x + 0.02f, 0.42f, x + 0.05f, 0.5f, x + 0.06f, 0.58f, 0.045f, new Tone(0x9aa654));
                    }
                    break;
                }
                case Crop.Rapeseed:
                    for (int k = 0; k < 11; k++)
                    {
                        float x = M(0.15f, 0.85f), top = M(0.66f, 0.9f), tip = x + M(-0.08f, 0.08f);
                        p.Blade(x, 0f, x, 0.4f, tip, top, 0.012f, Of(0x5d7c34, 0x7d9a48), false);
                        p.Blade(x, M(0.1f, 0.4f), x + M(-0.1f, 0.1f), 0.45f, x + M(-0.16f, 0.16f), M(0.3f, 0.5f), 0.045f, Of(0x4b6d2c, 0x6f8f44));
                        for (int e = 0; e < 26; e++) p.Blob(tip + M(-0.065f, 0.065f), top + M(-0.12f, 0.08f), 0.014f, 0.013f, Of(0xd9bd18, 0xf4e04a));
                    }
                    break;
                case Crop.Sunflowers:
                    for (int s = 0; s < 2; s++)
                    {
                        float x = 0.3f + 0.4f * s, top = 0.78f + 0.05f * s;
                        p.Blade(x, 0f, x, 0.4f, x + 0.01f, top, 0.022f, new Tone(0x5f7c36), false);
                        for (int k = 0; k < 8; k++)
                        {
                            float y = 0.12f + 0.075f * k, side = k % 2 == 0 ? 1f : -1f;
                            p.Blade(x, y, x + side * 0.07f, y + 0.08f, x + side * M(0.13f, 0.2f), y + M(-0.04f, 0.04f), 0.085f, Of(0x3f6126, 0x6d8c3c));
                        }
                        for (int k = 0; k < 18; k++)
                        {
                            double a = 2.0 * Math.PI * k / 18;
                            float ex = x + 0.125f * (float)Math.Cos(a), ey = top + 0.04f + 0.125f * (float)Math.Sin(a);
                            p.Blade(x, top + 0.04f, 0.5f * (x + ex), 0.5f * (top + 0.04f + ey), ex, ey, 0.05f, Of(0xe0a010, 0xf6c838));
                        }
                        p.Blob(x, top + 0.04f, 0.06f, 0.06f, new Tone(0x4a2f15));
                        p.Blob(x, top + 0.04f, 0.03f, 0.03f, new Tone(0x6b4a22));
                    }
                    break;
                case Crop.Soy:
                case Crop.Cotton:
                case Crop.Vegetables:
                    for (int k = 0; k < 9; k++)
                    {
                        float x = 0.5f + M(-0.05f, 0.05f), ex = M(0.12f, 0.88f), ey = M(0.35f, 0.85f);
                        p.Blade(x, 0f, 0.5f * (x + ex), 0.3f, ex, ey, 0.012f, Of(0x5a6d33, 0x76804a), false);
                    }
                    for (int k = 0; k < 62; k++)
                    {
                        float x = M(0.1f, 0.9f), y = M(0.12f, 0.9f - 1.2f * (x - 0.5f) * (x - 0.5f));
                        p.Blob(x, y, M(0.035f, 0.06f), M(0.03f, 0.045f), crop == Crop.Cotton ? Of(0x4d5d30, 0x7b8a50) : crop == Crop.Soy ? Of(0x3f5f25, 0x76963f) : Of(0x4a7a3a, 0x8fb560));
                    }
                    if (crop == Crop.Cotton)
                        for (int k = 0; k < 22; k++) p.Blob(M(0.14f, 0.86f), M(0.3f, 0.85f), 0.03f, 0.028f, Of(0xe4e0d4, 0xfaf8f2));
                    break;
                default:
                    return null;
            }
            TreeTextures.Bleed(p.R, p.G, p.B, p.A, size);
            byte[] px = new byte[size * size * 4];
            for (int k = 0; k < size * size; k++)
            {
                px[4 * k] = Byte(p.R[k]);
                px[4 * k + 1] = Byte(p.G[k]);
                px[4 * k + 2] = Byte(p.B[k]);
                px[4 * k + 3] = Byte(p.A[k]);
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, true, cutoff) };
        }

        // ---- cattle, bales, troughs --------------------------------------------------------------------------------------------------------------------

        // 4 x 4 patches of 32 pixels: hides (black and white, brown, cream, grey), muzzle, horn, hoof, udder, straw around a bale and at its ends, metal, water.
        public const int Patches = 4;

        public static TreeTextures.Picture Animals()
        {
            const int size = 128, one = size / Patches;
            int[] tones = { 0xe9e6df, 0x7a4526, 0xd9c7a0, 0x8b8781, 0x3a2f2a, 0xcfc4a8, 0x2c2622, 0xd9a294, 0xc3a35a, 0xb08f49, 0x9aa0a2, 0x3f5560, 0x6f7376, 0x5b4a36, 0x7a7a55, 0x808080 };
            byte[] px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int patch = y / one * Patches + x / one;
                float u = x % one / (float)one, v = y % one / (float)one, n = TreeTextures.Fbm(u, v, 3, 3, 2, 400 + patch);
                Tone c = new Tone(tones[patch]);
                if (patch == 0 && n > 0.5f) c = new Tone(0x24201e);
                if (patch == 1 && n > 0.66f) c = new Tone(0xd8c8b4);
                float shade = patch == 8 ? 0.8f + 0.4f * TreeTextures.Fbm(u, v, 16, 3, 2, 420) : patch == 9 ? 0.75f + 0.25f * (float)Math.Cos(40.0 * Math.Sqrt((u - 0.5) * (u - 0.5) + (v - 0.5) * (v - 0.5))) + 0.1f : 0.93f + 0.14f * TreeTextures.Rand(x, y, 430);
                int at = (y * size + x) * 4;
                px[at] = Byte(c.R * shade);
                px[at + 1] = Byte(c.G * shade);
                px[at + 2] = Byte(c.B * shade);
                px[at + 3] = 255;
            }
            return new TreeTextures.Picture { Width = size, Height = size, Mips = TreeTextures.Mips(px, size, size, false, 0f) };
        }

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        private static float Smooth(float a, float b, float x)
        {
            float t = Clamp01((x - a) / (b - a));
            return t * t * (3f - 2f * t);
        }

        private static byte Byte(float v) => (byte)(v <= 0f ? 0 : v >= 1f ? 255 : (int)(v * 255f + 0.5f));
    }
}
