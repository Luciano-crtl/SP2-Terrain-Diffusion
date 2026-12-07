using System.Collections.Generic;
using Assets.Scripts.Flight.Proximity;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // The game finds "the terrain" through ProximityLoader.Terrains: height above ground in the flight UI, the AI's ground avoidance,
    // and the slope-wind source's first measurement. Our tiles are added there (without raising the loaded event, which belongs to the
    // vanilla islands) and taken out when they go away.
    internal static class GameTerrainRegistry
    {
        private static readonly List<Terrain> ours = new List<Terrain>();

        public static int Count => ours.Count;

        public static void Add(Terrain terrain)
        {
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader == null || loader.Terrains == null || terrain == null) return;
            if (!loader.Terrains.Contains(terrain)) loader.Terrains.Add(terrain);
            if (!ours.Contains(terrain)) ours.Add(terrain);
        }

        public static void Remove(Terrain terrain)
        {
            ours.Remove(terrain);
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader != null && loader.Terrains != null) loader.Terrains.Remove(terrain);
        }

        // Scene change or unload: forget ours (and take them out if the loader still exists).
        public static void Clear()
        {
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader != null && loader.Terrains != null)
            {
                foreach (Terrain terrain in ours) loader.Terrains.Remove(terrain);
                loader.Terrains.RemoveAll(t => t == null);
            }
            ours.Clear();
        }
    }
}
