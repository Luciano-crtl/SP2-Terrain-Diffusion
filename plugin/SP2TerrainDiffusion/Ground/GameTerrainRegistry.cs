using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Scripts.Flight.Proximity;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // The game finds "the terrain" through ProximityLoader.Terrains: height above ground in the flight UI, the AI's ground avoidance,
    // and the slope-wind source's first measurement. Our tiles are added there and taken out when they go away, raising the loader's
    // TerrainProximityLoaded / Unloaded events like a vanilla island does: the AI keeps a 16x16 height summary per terrain object and
    // must drop it when a pooled tile is reused for another place.
    internal static class GameTerrainRegistry
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo LoadedEvent = typeof(ProximityLoader).GetField("TerrainProximityLoaded", Inst);
        private static readonly FieldInfo UnloadedEvent = typeof(ProximityLoader).GetField("TerrainProximityUnloaded", Inst);

        private static readonly List<Terrain> ours = new List<Terrain>();
        private static bool eventFailureLogged;

        public static int Count => ours.Count;

        public static void Add(Terrain terrain)
        {
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader == null || loader.Terrains == null || terrain == null) return;
            if (!loader.Terrains.Contains(terrain)) loader.Terrains.Add(terrain);
            if (!ours.Contains(terrain)) ours.Add(terrain);
            Raise(LoadedEvent, loader, terrain);
        }

        public static void Remove(Terrain terrain)
        {
            if (!ours.Remove(terrain)) return;
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader == null) return;
            if (loader.Terrains != null) loader.Terrains.Remove(terrain);
            Raise(UnloadedEvent, loader, terrain);
        }

        private static void Raise(FieldInfo field, ProximityLoader loader, Terrain terrain)
        {
            if (field == null) return;
            try
            {
                (field.GetValue(loader) as ProximityLoader.TerrainLoadedEventHandler)?.Invoke(terrain);
            }
            catch (Exception e)
            {
                if (eventFailureLogged) return;
                eventFailureLogged = true;
                Log.Warn("[STREAM] a game handler of " + field.Name + " failed (said once): " + e.Message);
            }
        }

        // Scene change or unload: forget ours (and take them out if the loader still exists).
        public static void Clear()
        {
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader != null && loader.Terrains != null)
            {
                foreach (Terrain terrain in ours)
                {
                    loader.Terrains.Remove(terrain);
                    if (terrain != null) Raise(UnloadedEvent, loader, terrain);
                }
                loader.Terrains.RemoveAll(t => t == null);
            }
            ours.Clear();
        }
    }
}
