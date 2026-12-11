using System;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // How close to the camera each level of the ground is used, in km, as one list from the finest (level -4, 1.9 m) to the coarsest (level 3, 960 m:
    // how far the ground is shown at all). They are kept in four settings ([Streaming] RiverDistancesKm, FineDistancesKm, SplitDistancesKm,
    // ViewDistanceKm); the flight panel changes them here and the Streamer reads them again when Version changes.
    internal static class DetailDistances
    {
        public const int Finest = -4, Coarsest = 3;

        private static readonly float[] Least = { 0f, 0f, 0f, 0f, 2f, 5f, 10f, 20f };
        private static readonly float[] Most = { 1.5f, 3f, 6f, 12f, 25f, 60f, 120f, 200f };

        // Goes up when one of the settings changes, from the panel or anywhere else.
        public static int Version { get; private set; } = 1;

        public static void Bind()
        {
            TdConfig.ViewDistanceKm.SettingChanged += Changed;
            TdConfig.SplitDistancesKm.SettingChanged += Changed;
            TdConfig.FineDistancesKm.SettingChanged += Changed;
            TdConfig.RiverDistancesKm.SettingChanged += Changed;
            TdConfig.RiverGround.SettingChanged += Changed;
        }

        private static void Changed(object sender, EventArgs e) => Version++;

        public static float Min(int level) => Least[level - Finest];

        public static float Max(int level) => Most[level - Finest];

        // Metres between two samples of a level's ground.
        public static float Step(int level)
        {
            return BlockTerrain.Spacing * (level <= 0 ? Mathf.Pow(2f, level) : 4f * (1 << level));
        }

        public static float Km(int level)
        {
            switch (level)
            {
                case -4: return TdConfig.RiverKm(1);
                case -3: return TdConfig.RiverKm(0);
                case -2: return TdConfig.FineKm(1);
                case -1: return TdConfig.FineKm(0);
                case 3: return Mathf.Max(5f, TdConfig.ViewDistanceKm.Value);
                default: return TdConfig.SplitKm(level);
            }
        }

        // Changes one distance. A finer level never reaches farther than a coarser one, so the others follow where they must. finest: the finest
        // level the world uses; the ones below it are left alone.
        public static void Set(int level, float km, int finest)
        {
            float[] d = new float[Coarsest - Finest + 1];
            for (int l = Finest; l <= Coarsest; l++) d[l - Finest] = Km(l);
            km = Mathf.Clamp(km, Min(level), Max(level));
            d[level - Finest] = km;
            for (int l = level + 1; l <= Coarsest; l++) d[l - Finest] = Mathf.Max(d[l - Finest], km);
            for (int l = level - 1; l >= finest; l--) d[l - Finest] = Mathf.Min(d[l - Finest], km);
            Write(TdConfig.RiverDistancesKm, d[1], d[0]);
            Write(TdConfig.FineDistancesKm, d[3], d[2]);
            Write(TdConfig.SplitDistancesKm, d[4], d[5], d[6]);
            if (TdConfig.ViewDistanceKm.Value != d[7]) TdConfig.ViewDistanceKm.Value = d[7];
        }

        public static void Reset()
        {
            foreach (ConfigEntryBase entry in new ConfigEntryBase[]
                     {
                         TdConfig.RiverDistancesKm, TdConfig.FineDistancesKm, TdConfig.SplitDistancesKm, TdConfig.ViewDistanceKm, TdConfig.RiverGround,
                     })
                entry.BoxedValue = entry.DefaultValue;
        }

        private static void Write(ConfigEntry<string> entry, params float[] km)
        {
            string text = string.Join(",", Array.ConvertAll(km, x => x.ToString("0.##", CultureInfo.InvariantCulture)));
            if (entry.Value != text) entry.Value = text;
        }
    }
}
