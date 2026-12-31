using System;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace SP2TerrainDiffusion
{
    // Performance presets: one click sets the distances and densities that decide how heavy the generated world is for the game. They only
    // write the ordinary settings, so every slider still works afterwards; the preset in use is found by comparing (none = Custom). Medium is
    // the settings' own defaults. Nothing here is part of a world's generation key: changing the preset never regenerates a world.
    internal static class Presets
    {
        public static readonly string[] Names = { "Low", "Medium", "High", "Ultra" };
        public const int Medium = 1;

        private struct Row
        {
            public ConfigEntryBase Entry;
            public object Low, High, Ultra;

            public object At(int preset) => preset == 0 ? Low : preset == 2 ? High : preset == 3 ? Ultra : Entry.DefaultValue;
        }

        private static Row[] rows;

        private static Row R(ConfigEntryBase entry, object low, object high, object ultra)
        {
            return new Row { Entry = entry, Low = low, High = high, Ultra = ultra };
        }

        private static Row[] Rows()
        {
            return rows ?? (rows = new[]
            {
                R(TdConfig.ViewDistanceKm, 50f, 110f, 150f),
                R(TdConfig.SplitDistancesKm, "4.5,14,30", "8,26,60", "10,35,85"),
                R(TdConfig.FineDistancesKm, "2,0.8", "4,1.8", "5,2.5"),       // only worlds with TerrainSR, as the next two
                R(TdConfig.RiverGround, false, true, true),
                R(TdConfig.RiverDistancesKm, "0.7,0.35", "1.3,0.65", "1.6,0.8"),
                R(TdConfig.FarPixelError, 18f, 9f, 6f),
                R(TdConfig.WaterRadiusKm, 8f, 16f, 22f),
                R(TdConfig.RiversRadiusKm, 6f, 11f, 14f),
                R(TdConfig.FlowEnabled, false, true, true),
                R(TdConfig.FlowRadiusKm, 6f, 8f, 10f),
                R(TdConfig.TreeDistanceKm, 1.5f, 4.5f, 6f),
                R(TdConfig.TreesPerHectare, 20f, 70f, 100f),
                R(TdConfig.GroundCover, false, true, true),
                R(TdConfig.CoverKm, 0.3f, 0.35f, 0.45f),
                R(TdConfig.CoverPerM2, 0.35f, 0.6f, 0.9f),
                R(TdConfig.SheenTextureSize, 1024, 2048, 2048),
                R(TdConfig.AirportBuildingsKm, 5f, 10f, 12f),
                R(TdConfig.RoadsKm, 4f, 8f, 10f),
                R(TdConfig.BuildingsKm, 4f, 8f, 10f),
                R(TdConfig.FarmsKm, 4f, 8f, 10f),
                R(TdConfig.BuildingsNearKm, 0.8f, 2.2f, 3f),
                R(TdConfig.PieceDetail, 0.6f, 1.3f, 1.6f),
                R(TdConfig.SiteKm, 12f, 26f, 32f),
                R(TdConfig.StreetsKm, 0.6f, 1.6f, 2f),
                R(TdConfig.LightsKm, 4f, 8f, 10f),
                R(TdConfig.SmokeKm, 0.8f, 2f, 2.5f),
            });
        }

        // The preset whose values all the settings have, or -1.
        public static int Current()
        {
            for (int k = 0; k < Names.Length; k++)
            {
                bool all = true;
                foreach (Row row in Rows()) all = all && Same(row.Entry.BoxedValue, row.At(k));
                if (all) return k;
            }
            return -1;
        }

        public static string CurrentName()
        {
            int k = Current();
            return k < 0 ? "Custom" : Names[k];
        }

        public static void Apply(int preset)
        {
            ConfigFile file = TdConfig.ViewDistanceKm.ConfigFile;
            bool save = file.SaveOnConfigSet;
            file.SaveOnConfigSet = false;   // one write to the disk instead of one a setting
            try
            {
                foreach (Row row in Rows())
                {
                    object value = row.At(preset);
                    if (!Same(row.Entry.BoxedValue, value)) row.Entry.BoxedValue = value;
                }
            }
            finally
            {
                file.SaveOnConfigSet = save;
                file.Save();
            }
            Log.Info("[TD] performance preset: " + Names[preset]);
        }

        private static bool Same(object a, object b)
        {
            if (a is float && b is float) return Mathf.Abs((float)a - (float)b) < 0.001f;
            string x = a as string, y = b as string;
            if (x == null || y == null) return Equals(a, b);
            string[] p = x.Split(','), q = y.Split(',');   // lists of distances
            if (p.Length != q.Length) return false;
            for (int i = 0; i < p.Length; i++)
            {
                float u, v;
                if (!float.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out u) ||
                    !float.TryParse(q[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v) || Mathf.Abs(u - v) > 0.001f) return false;
            }
            return true;
        }
    }
}
