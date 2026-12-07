using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Scripts.Environment.Wind;
using Assets.Scripts.Flight.Proximity;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // The game finds "the terrain" through ProximityLoader.Terrains: height above ground in the flight UI, the AI's ground avoidance,
    // and the slope-wind source's first measurement. Our tiles are added there and taken out when they go away, raising the loader's
    // TerrainProximityLoaded / Unloaded events like a vanilla island does: the AI keeps a 16x16 height summary per terrain object and
    // must drop it when a pooled tile is reused for another place.
    // "Vanilla + procedural": the slope-wind source measures its area from ProximityLoader.Terrains at the first TerrainProximityLoaded
    // it sees (WindHeightmapSource.OnTerrainProximityLoaded). If that were one of our tiles, the vanilla islands' wind map would be laid
    // over our 7.7 km tile; so our tiles are held back until the source has measured (or HybridRegisterWaitSeconds passed).
    internal static class GameTerrainRegistry
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo LoadedEvent = typeof(ProximityLoader).GetField("TerrainProximityLoaded", Inst);
        private static readonly FieldInfo UnloadedEvent = typeof(ProximityLoader).GetField("TerrainProximityUnloaded", Inst);

        private static readonly FieldInfo WindMeasured = typeof(WindHeightmapSource).GetField("_hasCalculatedDimensions", Inst);

        private static readonly List<Terrain> ours = new List<Terrain>();
        private static readonly List<Terrain> held = new List<Terrain>();
        private static float holdUntil = -1f;
        private static bool eventFailureLogged;

        public static int Count => ours.Count;

        // Hold our tiles back until the vanilla islands' slope-wind area is measured, at most `seconds`.
        public static void HoldForVanilla(float seconds)
        {
            holdUntil = seconds > 0f ? Time.unscaledTime + seconds : -1f;
        }

        // Called every frame of a flight: lets the held tiles in once the wait is over.
        public static void Tick()
        {
            if (holdUntil < 0f) return;
            WindHeightmapSource source = WindHeightmapSource.Instance;
            bool measured = source != null && (WindMeasured == null || (bool)WindMeasured.GetValue(source));
            bool late = Time.unscaledTime > holdUntil;
            if (!measured && !late) return;
            holdUntil = -1f;
            Log.Info("[STREAM] " + (measured ? "the vanilla islands' slope-wind area is measured" : "gave up waiting for the vanilla islands") +
                     ": " + held.Count + " held tile(s) join the game's terrain list");
            List<Terrain> waiting = new List<Terrain>(held);
            held.Clear();
            foreach (Terrain terrain in waiting) Add(terrain);
        }

        public static void Add(Terrain terrain)
        {
            if (holdUntil >= 0f)
            {
                if (terrain != null && !held.Contains(terrain)) held.Add(terrain);
                return;
            }
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader == null || loader.Terrains == null || terrain == null) return;
            if (!loader.Terrains.Contains(terrain)) loader.Terrains.Add(terrain);
            if (!ours.Contains(terrain)) ours.Add(terrain);
            Raise(LoadedEvent, loader, terrain);
        }

        public static void Remove(Terrain terrain)
        {
            if (held.Remove(terrain)) return;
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
            held.Clear();
            holdUntil = -1f;
        }
    }
}
