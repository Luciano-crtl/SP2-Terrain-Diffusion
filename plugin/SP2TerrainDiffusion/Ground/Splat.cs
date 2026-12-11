using System;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // P5's basic splat: the captured SP2 layers chosen by height and slope (sand on the coast, grass and dirt inland, rock and cliff on
    // steep ground, snow up high). Layer indices are found once by name on the main thread; Paint runs on worker threads.
    // P8 replaces the rules with biomes from the climate.
    internal sealed class Splat
    {
        public readonly int Layers;
        private readonly int sand, grass, moss, dirt, rock, cliff, snow, mud;
        private readonly float snowLine, rockSlope, cliffSlope, beach;

        private Splat(TerrainLayer[] layers)
        {
            Layers = layers.Length;
            sand = Find(layers, "Sand");
            grass = Find(layers, "Grass");
            moss = Find(layers, "Mossy_Dirt_3", "Mossy");
            dirt = Find(layers, "Rocky_Dirt", "Dirt");
            rock = Find(layers, "Rock_16", "Rock");
            cliff = Find(layers, "Cliff_16", "Cliff");
            snow = Find(layers, "snow");
            mud = Find(layers, "Mud");
            snowLine = TdConfig.SnowLine.Value;
            rockSlope = Mathf.Max(0.05f, TdConfig.RockSlope.Value);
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
                   n(cliff) + ", snow " + n(snow) + ", mud " + n(mud);
        }

        // heights: absolute metres [z, x], res² samples spanning size metres. Returns [res a, res a, layers].
        // bed: how much of each sample is a stream's gravel (north row first), or null.
        public float[,,] Paint(float[,] heights, float size, int alphaRes, float[] bed = null)
        {
            int res = heights.GetLength(0);
            float spacing = size / (res - 1);
            float[,,] a = Buffers.RentLayers(alphaRes, Layers);
            float[] w = new float[Layers];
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
                Weights(h, slope, w);
                float gravel = bed != null ? bed[(res - 1 - y) * res + x] : 0f;
                if (gravel > 0f)
                {
                    for (int l = 0; l < Layers; l++) w[l] *= 1f - gravel;
                    w[dirt] += gravel * 0.6f;
                    w[rock] += gravel * 0.4f;
                }
                float sum = 0f;
                for (int l = 0; l < Layers; l++) sum += w[l];
                if (sum <= 0f)
                {
                    for (int l = 0; l < Layers; l++) a[ay, ax, l] = l == grass ? 1f : 0f;
                    continue;
                }
                for (int l = 0; l < Layers; l++) a[ay, ax, l] = w[l] / sum;
            }
            return a;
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
