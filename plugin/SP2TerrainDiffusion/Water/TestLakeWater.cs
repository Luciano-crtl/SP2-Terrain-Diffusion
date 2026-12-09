using System;
using System.Globalization;
using SP2TerrainDiffusion.Ground;
using UnityEngine;
using WaveHarmonic.Crest;

namespace SP2TerrainDiffusion.Water
{
    // The test island's raised lake ([Test terrain] Lake): a Crest level input over the mesa, at the lake's level out to just inside the
    // rim (whose top is above the water) and at sea level beyond. Land a seaplane on it: if it floats, raised water works in the game.
    internal static class TestLakeWater
    {
        private static LevelLodInput input;
        private static Texture2D texture;
        private static float level;
        private static float lastSea = float.NaN;

        public static void Create(Transform parent, TestTerrain t)
        {
            Destroy();
            if (!t.Lake || !CrestWater.Usable) return;
            const int n = 64;
            float half = t.LakeRadius + TestTerrain.LakeRim;
            float side = 2f * half;
            float step = side / n;
            float edge = half - 20f;
            byte[] rows = new byte[n * n * 4];
            for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
            {
                float x = -half + (c + 0.5f) * step, z = -half + (r + 0.5f) * step;   // row 0 = south
                float v = Mathf.Sqrt(x * x + z * z) < edge ? t.LakeLevel : 0f;
                Buffer.BlockCopy(BitConverter.GetBytes(v), 0, rows, (r * n + c) * 4, 4);
            }
            texture = CrestWater.LevelTexture(n, rows, "SP2TD test lake");
            level = t.LakeLevel;
            input = CrestWater.Create(parent, "SP2TD Test lake", texture, t.LakeX, t.LakeZ, side, side, 0f, level,
                                      CrestWater.ParseBlend(TdConfig.WaterBlend.Value), TdConfig.WaterQueue.Value);
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[WATER] test lake: " + (2f * t.LakeRadius).ToString("0", inv) + " m across at " + level.ToString("0", inv) + " m, centre (" +
                     (t.LakeX / 1000f).ToString("0.0#", inv) + ", " + (t.LakeZ / 1000f).ToString("0.0#", inv) + ") km; Crest: " + CrestWater.Describe() +
                     (CrestWater.LevelsOn ? "" : "  -> turn on the game's \"Rivers and waves\" water setting, or the lake stays dry"));
        }

        public static void Tick()
        {
            if (input == null) return;
            float sea = CrestWater.SeaLevelY;
            if (sea == lastSea) return;
            lastSea = sea;
            CrestWater.UpdateHeights(input, 0f, level);
        }

        public static void Destroy()
        {
            if (input != null) UnityEngine.Object.Destroy(input.gameObject);
            if (texture != null) UnityEngine.Object.Destroy(texture);
            input = null;
            texture = null;
            lastSea = float.NaN;
        }
    }
}
