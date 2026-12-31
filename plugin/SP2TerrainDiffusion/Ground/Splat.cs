using System;
using System.Collections.Generic;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // Which of the captured SP2 layers covers the ground: by the climate, the height and the slope; where the climate is not known, by height
    // and slope alone. Layer indices are found once by name on the main thread; Paint runs on worker threads.
    // The game's shader also draws snow of its own by height (TerrainLook.SetSnow): Paint says from where on it may.
    internal sealed class Splat
    {
        public readonly int Layers;
        private readonly int sand, grass, moss, dirt, rock, cliff, snow, mud, earth, litter, cliffDry;
        private readonly float snowLine, rockSlope, rockSlopeGreen, cliffSlope, beach;

        private Splat(TerrainLayer[] layers)
        {
            Layers = layers.Length;
            sand = Find(layers, "Sand");
            grass = Find(layers, "Grass");
            moss = Find(layers, "Mossy_Dirt_3", "Mossy");
            dirt = Find(layers, "Rocky_Dirt", "Dirt");
            rock = Find(layers, "Rock_16", "Rock");
            cliff = Find(layers, "Cliff_16", "Cliff");
            cliffDry = Find(layers, "Cliff_8", "Cliff");
            snow = Find(layers, "snow");
            mud = Find(layers, "Mud");
            earth = Find(layers, "Dirt_2", "Dirt");
            litter = Find(layers, "Mossy_Dirt_6", "Mossy");
            snowLine = TdConfig.SnowLine.Value;
            rockSlope = Mathf.Max(0.05f, TdConfig.RockSlope.Value);
            rockSlopeGreen = Mathf.Max(rockSlope, TdConfig.RockSlopeGreen.Value);
            cliffSlope = Mathf.Max(rockSlope + 0.05f, TdConfig.CliffSlope.Value);
            beach = TdConfig.BeachHeight.Value;
        }

        private static int Find(TerrainLayer[] layers, params string[] keywords)
        {
            foreach (string k in keywords)
                for (int i = 0; i < layers.Length; i++)
                    if (layers[i] != null && layers[i].name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return i;
            return 0;
        }

        // Null without the SP2 look (plain material: no layers to paint).
        public static Splat Create()
        {
            TerrainLayer[] layers = TerrainLook.Layers;
            return layers == null ? null : new Splat(layers);
        }

        public string Describe()
        {
            TerrainLayer[] l = TerrainLook.Layers;
            Func<int, string> n = i => l != null && i < l.Length ? l[i].name.Replace("microsplat_layer_", "") : "?";
            return "sand " + n(sand) + ", grass " + n(grass) + ", moss " + n(moss) + ", dirt " + n(dirt) + ", rock " + n(rock) + ", cliff " +
                   n(cliff) + ", dry cliff " + n(cliffDry) + ", snow " + n(snow) + ", mud " + n(mud) + ", earth " + n(earth) + ", forest floor " + n(litter);
        }

        // heights: absolute metres [z, x], res² samples spanning size metres. Returns [res a, res a, layers].
        // bed: how much of each sample is a stream's gravel (north row first), or null. climate: of the tile whose south-west corner is at
        // (x0, z0), or null; where it is missing the ground is painted by height alone.
        public float[,,] Paint(float[,] heights, float size, int alphaRes, float[] bed, Biomes.Reader climate, float x0, float z0, out SnowLines snowLines)
        {
            bool complete = true, any = false;
            List<float> free = freeHeights ?? (freeHeights = new List<float>());   // where snow could lie and the climate leaves none
            free.Clear();
            double middle = 0.0;
            int snowyTexels = 0, texels = 0;
            int res = heights.GetLength(0);
            float spacing = size / (res - 1);
            float[,,] a = Buffers.RentLayers(alphaRes, Layers);
            Civil.Airfields.Field[] fields = Civil.Airfields.Near(x0, z0, size);
            Civil.Farms farms = Civil.Farms.Shown;
            bool farmed = farms.Touches(x0, z0, size);
            List<Civil.Villages.House> pits = Civil.Villages.Known.Pits(x0, z0, size);
            float edge = 0.5f * size / alphaRes;
            float[] w = new float[Layers], soil = new float[Layers];
            for (int ay = 0; ay < alphaRes; ay++)
            for (int ax = 0; ax < alphaRes; ax++)
            {
                float fy = (ay + 0.5f) / alphaRes * (res - 1);
                float fx = (ax + 0.5f) / alphaRes * (res - 1);
                int y = Mathf.Clamp((int)fy, 0, res - 2);
                int x = Mathf.Clamp((int)fx, 0, res - 2);
                float h00 = heights[y, x], h01 = heights[y, x + 1], h10 = heights[y + 1, x], h11 = heights[y + 1, x + 1];
                float ty = fy - y, tx = fx - x;
                float h = Mathf.Lerp(Mathf.Lerp(h00, h01, tx), Mathf.Lerp(h10, h11, tx), ty);
                float gx = ((h01 - h00) + (h11 - h10)) * 0.5f / spacing;
                float gz = ((h10 - h00) + (h11 - h01)) * 0.5f / spacing;
                float slope = Mathf.Sqrt(gx * gx + gz * gz);

                Array.Clear(w, 0, w.Length);
                Biomes.Climate c;
                float px = x0 + fx * spacing, pz = z0 + fy * spacing;
                if (climate != null && climate.At(px, pz, gx, gz, out c))
                {
                    Growth g = Biomes.Grow(c, h);
                    float wooded = fields == null ? 1f : Civil.Clearance.Wood(Civil.Clearance.Room(fields, px, pz, h), px, pz);
                    float inside = 0f;
                    Civil.Farms.Field tilled = farmed ? farms.At(px, pz, out inside) : null;
                    int crop = tilled != null ? (int)tilled.Crop : -1;
                    float farm = crop >= 0 ? 1f - Smooth(0.85f * Civil.Farms.Steep[crop], 1.15f * Civil.Farms.Steep[crop], slope) : 0f;      // too steep: left to the wood
                    if (crop >= 0) wooded *= 1f - farm * (1f - Smooth(2f, 8f, -inside));
                    Weights(h, slope, g, px, pz, wooded, w, soil, crop, farm * Smooth(-edge - 1f, edge, inside));
                    if (g.Snow < 0.97f && slope < 0.87f) free.Add(h);
                    if (g.Snow > 0.5f) snowyTexels++;
                    middle += Biomes.SnowHeight(c);
                    texels++;
                }
                else
                {
                    any = true;
                    if (climate != null) complete = false;
                    Weights(h, slope, w);
                }
                float gravel = bed != null ? bed[(res - 1 - y) * res + x] : 0f;
                if (gravel > 0f)
                {
                    for (int l = 0; l < Layers; l++) w[l] *= 1f - gravel;
                    w[dirt] += gravel * 0.6f;
                    w[rock] += gravel * 0.4f;
                }
                if (pits != null)
                    foreach (Civil.Villages.House pit in pits)
                    {
                        // An open pit: bare earth on its steps, broken rock on their faces.
                        float dug = 1f - Smooth(0.46f * pit.Width, 0.52f * pit.Width, Mathf.Sqrt((px - pit.X) * (px - pit.X) + (pz - pit.Z) * (pz - pit.Z)));
                        if (dug <= 0f) continue;
                        for (int l = 0; l < Layers; l++) w[l] *= 1f - dug;
                        float face = Smooth(0.2f, 0.45f, slope);
                        w[cliffDry] += dug * face;
                        w[sand] += dug * (1f - face) * 0.45f;
                        w[dirt] += dug * (1f - face) * 0.55f;
                    }
                KeepThree(w);
                float sum = 0f;
                for (int l = 0; l < Layers; l++) sum += w[l];
                if (sum <= 0f)
                {
                    for (int l = 0; l < Layers; l++) a[ay, ax, l] = l == grass ? 1f : 0f;
                    continue;
                }
                for (int l = 0; l < Layers; l++) a[ay, ax, l] = w[l] / sum;
            }
            snowLines = new SnowLines { Complete = complete, Middle = texels > 0 ? (float)(middle / texels) : snowLine };
            if (any) snowLines.From = snowLine + 150f;   // (partly) painted by height alone
            else if (snowyTexels == 0) snowLines.From = NoSnow;
            else if (free.Count == 0) snowLines.From = -1000f;
            else
            {
                // Over all but the last few spots without snow: there the paint has snow on all ground that holds it, so the shader's changes no
                // colours at the border with a tile that starts elsewhere.
                free.Sort();
                snowLines.From = free[(int)((free.Count - 1) * 0.98f)];
            }
            return a;
        }

        [ThreadStatic] private static List<float> freeHeights;

        public const float NoSnow = 100000f;

        internal struct SnowLines
        {
            public bool Complete;   // false when the climate was missing somewhere
            public float From;      // height (m) from which the shader's own snow may start on this tile
            public float Middle;    // where the permanent snow starts, on average
        }

        // The layers by what grows there: forest floor under the woods, green or dry grass, bare earth, sand in the deserts, snow where it
        // never melts; rock and cliff by the slope. wooded: of the woods left beside an airfield. soil: scratch, as long as w.
        private void Weights(float h, float slope, Growth g, float x, float z, float wooded, float[] w, float[] soil, int crop, float tilled)
        {
            if (h < 0f)
            {
                Weights(h, slope, w);
                return;
            }
            float humid = 1f - Smooth(0.6f, 1.2f, g.Dry), warmth = Smooth(0f, 7f, g.Temp);
            // Roots hold the soil on steeper slopes where it is humid and green; dry or frozen ground is bare rock sooner.
            float hold = Mathf.Max(g.Trees, g.Grass) * (1f - Smooth(0.8f, 2.5f, g.Dry));
            float rocky = Mathf.Lerp(rockSlope, rockSlopeGreen, hold), cliffs = Mathf.Max(cliffSlope, rocky + 0.15f);
            float steep = Smooth(rocky * 0.85f, rocky * 1.15f, slope), cliffy = Smooth(cliffs * 0.85f, cliffs * 1.15f, slope);
            float snowy = g.Snow * SnowHolds(slope);
            float coast = (1f - Smooth(beach * 0.5f, beach * 1.5f, h)) * (1f - g.Snow);
            w[snow] += snowy;
            w[Bright(g.Dry) ? cliffDry : cliff] += cliffy * (1f - snowy);
            w[rock] += steep * (1f - cliffy) * (1f - snowy);
            float flat = (1f - steep) * (1f - snowy);
            w[sand] += flat * coast;
            if (flat * (1f - coast) < 0.01f) return;

            // What each soil has going for it here, times a slow noise of its own, squared: one of them wins in each patch of a hundred or two
            // metres. The game's shader mixes only the three strongest layers of a place, so many weak ones came out as a grey average.
            float wood = wooded * Biomes.Wooded(x, z, g.Trees), open = 1f - wood;
            float grassy = open * g.Grass * (1f - 0.6f * Smooth(2.5f, 5f, g.Dry)), bare = open - grassy;
            float lush = (1f - Smooth(0.7f, 1.5f, g.Dry)) * warmth, dunes = Smooth(2.5f, 8f, g.Dry) * Smooth(6f, 14f, g.Temp);
            Array.Clear(soil, 0, soil.Length);
            soil[litter] += wood * (0.6f + 0.25f * humid);
            soil[moss] += wood * 0.4f * humid + grassy * (lush + 0.6f * humid * (1f - warmth));
            soil[earth] += wood * (0.3f + 0.3f * (1f - humid)) + grassy * 0.4f * Smooth(14f, 20f, g.Temp) + bare * (1f - dunes) * 0.5f * warmth;
            soil[grass] += grassy * (1f - lush) * (0.6f + 0.4f * warmth);
            soil[dirt] += grassy * 0.3f * (1f - lush) + bare * (1f - dunes) * 0.8f;
            soil[rock] += bare * (1f - warmth) * 0.5f;
            soil[sand] += bare * dunes * 1.2f;
            float sum = 0f;
            for (int l = 0; l < soil.Length; l++)
            {
                if (soil[l] <= 0.04f)
                {
                    soil[l] = 0f;
                    continue;
                }
                float v = soil[l] * (0.4f + 1.2f * Water.RiverCurrent.Noise(x / 210.0, z / 210.0, 71 + l));
                soil[l] = v * v;
                sum += soil[l];
            }
            if (crop >= 0 && tilled > 0f)
            {
                // In a field: the layer nearest to what stands in it.
                for (int l = 0; l < soil.Length; l++) soil[l] *= sum > 0f ? (1f - tilled) / sum : 0f;
                soil[Under((Civil.Crop)crop, g)] += tilled;
                sum = 1f;
            }
            if (sum <= 0f) return;
            float land = flat * (1f - coast) / sum;
            for (int l = 0; l < soil.Length; l++) w[l] += soil[l] * land;
        }

        private int Under(Civil.Crop crop, Growth g)
        {
            switch (crop)
            {
                case Civil.Crop.Ploughed: case Civil.Crop.Cotton: case Civil.Crop.Olives: return earth;
                case Civil.Crop.Wheat: case Civil.Crop.Hay: case Civil.Crop.Rapeseed: case Civil.Crop.Sunflowers: return grass;
                case Civil.Crop.Pasture: return g.Dry < 1.1f ? moss : grass;
                case Civil.Crop.Palms: case Civil.Crop.Bananas: return litter;
                default: return moss;
            }
        }

        private static bool Bright(float dry) => dry > 2f;

        // The slope the game's own snow lets go at: it thins from about 30 degrees and is gone at 41.
        private static float SnowHolds(float slope) => 1f - Smooth(0.6f, 0.87f, slope);

        // The strongest three, which are all the shader draws.
        private static void KeepThree(float[] w)
        {
            float a = 0f, b = 0f, c = 0f;
            for (int l = 0; l < w.Length; l++)
            {
                float v = w[l];
                if (v > a) { c = b; b = a; a = v; }
                else if (v > b) { c = b; b = v; }
                else if (v > c) c = v;
            }
            for (int l = 0; l < w.Length; l++)
                if (w[l] < c) w[l] = 0f;
        }

        private void Weights(float h, float slope, float[] w)
        {
            float steep = Smooth(rockSlope * 0.8f, rockSlope * 1.2f, slope);   // 0 flat .. 1 rock
            float cliffy = Smooth(cliffSlope * 0.85f, cliffSlope * 1.15f, slope);
            float flat = 1f - steep;

            // Under water: mud in the deep, sand near the surface.
            if (h < 0f)
            {
                float s = Smooth(-30f, -5f, h);
                w[mud] += (1f - s) * flat;
                w[sand] += s * flat;
                w[rock] += steep;
                return;
            }

            float coast = 1f - Smooth(beach * 0.5f, beach * 1.5f, h);
            float snowy = Smooth(snowLine - 150f, snowLine + 150f, h) * (1f - cliffy);
            float land = flat * (1f - coast) * (1f - snowy);

            w[sand] += flat * coast;
            // Inland: moss low, dry grass mid, dirt high (towards the tree line).
            float high = Smooth(900f, 1800f, h);
            float mid = Smooth(150f, 500f, h) * (1f - high);
            w[moss] += land * (1f - Smooth(150f, 500f, h));
            w[grass] += land * mid;
            w[dirt] += land * high;
            w[snow] += snowy * flat;
            w[rock] += steep * (1f - cliffy);
            w[cliff] += cliffy;
        }

        private static float Smooth(float a, float b, float x)
        {
            float t = Mathf.Clamp01((x - a) / (b - a));
            return t * t * (3f - 2f * t);
        }
    }
}
