using System;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion.Flow
{
    // Which world the flight scene gets, and how the player got there.
    // Rule (from the interview): FLY SOLO, the Designer and restarts load the LAST USED world (WorldStore.Current); joining or hosting a
    // server always loads Vanilla, because v1 is single-player only.
    internal static class WorldSession
    {
        // What the player last clicked in the main menu. Reset to solo whenever the main menu loads.
        public static bool MultiplayerIntent { get; private set; }

        // The world of the flight scene now loading or loaded (null = Vanilla).
        public static WorldDefinition ActiveWorld { get; private set; }

        private static float launchAt = -1f;

        public static void MarkSolo(string why)
        {
            if (MultiplayerIntent) Log.Info("[FLOW] solo (" + why + ")");
            MultiplayerIntent = false;
        }

        public static void MarkMultiplayer(string why)
        {
            if (!MultiplayerIntent) Log.Info("[FLOW] multiplayer intent (" + why + "): flights load Vanilla until the main menu");
            MultiplayerIntent = true;
        }

        // Called (by a patch) just before the game copies the map's name for the scene that is loading.
        public static void OnSceneLoading(string sceneName)
        {
            if (sceneName == "MainMenu")
            {
                MarkSolo("main menu");
                ActiveWorld = null;
                return;
            }
            if (sceneName != "Terrain") return;

            WorldDefinition world = MultiplayerIntent ? null : WorldStore.Current;
            ActiveWorld = world;

            string mapName = Assets.Scripts.Game.Instance != null && Assets.Scripts.Game.Instance.CurrentMap != null ? Assets.Scripts.Game.Instance.CurrentMap.Name : "?";
            if (world == null)
            {
                Log.Info("[FLOW] Terrain loading: Vanilla" + (MultiplayerIntent ? " (multiplayer)" : "") + " -> " + mapName);
                return;
            }

            WorldStore.MarkPlayed(world.Id);
            // P1: decision only. P3 switches Game.Instance.CurrentMap to the procedural map for "Procedural only";
            // P5 starts the terrain streaming.
            Log.Info("[FLOW] Terrain loading: world '" + world.Name + "' (" + world.Mode + ") -> " + mapName +
                     " (generation not active yet)");
        }

        // "Enter now" in the Worlds menu: fly solo into the current world. Done a moment later (like the game's own FLY SOLO, which
        // waits 0.35 s), so the click handler and the closing dialog finish first.
        public static void LaunchFlight()
        {
            MarkSolo("Worlds menu");
            launchAt = UnityEngine.Time.unscaledTime + 0.35f;
        }

        public static void Tick()
        {
            if (launchAt < 0f || UnityEngine.Time.unscaledTime < launchAt) return;
            launchAt = -1f;
            try
            {
                Log.Info("[FLOW] Worlds menu: flying into " + WorldStore.CurrentDisplayName());
                Assets.Scripts.Game.Instance.SceneManager.LoadFlight();
            }
            catch (Exception e)
            {
                Log.Error("[FLOW] couldn't start the flight: " + e);
            }
        }
    }
}
