using System;
using Assets.Scripts.Flight.Maps;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Maps;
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
            // Whatever loads next, the flight that was running is over.
            TdFlight.End("scene " + sceneName);
            VanillaFootprint.Cancel();

            Assets.Scripts.Game game = Assets.Scripts.Game.Instance;
            if (sceneName == "MainMenu")
            {
                MarkSolo("main menu");
                ActiveWorld = null;
                RestoreDefaultMap(game);
                return;
            }
            if (sceneName != "Terrain") return;

            WorldDefinition world = MultiplayerIntent ? null : WorldStore.Current;
            ActiveWorld = world;
            AddonSwitch.ApplyFor(world);

            if (world != null && world.Mode == WorldMode.ProceduralOnly && game != null)
            {
                if (game.CurrentMap == null || game.CurrentMap.MapId == "DefaultMap" || TdMap.IsOurs(game.CurrentMap))
                {
                    // The start locations must exist before the flight scene asks for the map's list.
                    TdMap map = new TdMap(world);
                    StartLocations.Register(map.MapId, world.Name, map.StartPoint, map.StartHeading);
                    BlockTerrain.UseScale(world.HorizontalScale);
                    StartLocations.Airports(map.MapId, world, map.Spawn != null ? Civil.Airfields.Remembered(world) : new Civil.Airfields.Field[0], map.StartPoint);
                    if (map.Spawn != null) Log.Info("[FLOW] '" + world.Name + "' starts at " + map.Spawn.Text + " (" + map.Spawn.Kind + ")");
                    else Log.Info("[FLOW] '" + world.Name + "': " + map.NoSpawnReason + " - flying on the test island (let the pre-generation find a start first)");
                    // The game puts the default map back when it finds no level (first flight of a session): give it the same
                    // level it would pick, so our map stays.
                    if (game.CurrentLevel == null) game.CurrentLevel = game.LevelDatabase.GetLevel("LevelSandbox");
                    game.CurrentMap = map;
                }
                else
                {
                    Log.Info("[FLOW] a mod map is selected ('" + game.CurrentMap.Name + "'): it is kept, the procedural world is not loaded");
                }
            }
            else
            {
                RestoreDefaultMap(game);
            }

            // "Vanilla + procedural": the default map with its islands, and the generated ground streamed around them.
            if (world != null && world.Mode == WorldMode.Hybrid && game != null && game.CurrentMap != null && game.CurrentMap.MapId == "DefaultMap")
                TdFlight.BeginHybrid(world);

            string mapName = game != null && game.CurrentMap != null ? game.CurrentMap.Name : "?";
            if (game != null && game.CurrentMap != null && game.CurrentMap.MapId == "DefaultMap") VanillaFootprint.ScheduleBake();

            if (world == null)
            {
                Log.Info("[FLOW] Terrain loading: Vanilla" + (MultiplayerIntent ? " (multiplayer)" : "") + " -> " + mapName);
                return;
            }

            WorldStore.MarkPlayed(world.Id);
            // "Procedural only" flies on the streamed ground from its start (the test island until a start is found);
            // "Vanilla + procedural" flies on the default map with streamed ground around the islands.
            Log.Info("[FLOW] Terrain loading: world '" + world.Name + "' (" + world.Mode + ") -> " + mapName);
        }

        // Our map must not outlive its world (multiplayer, Vanilla, the level menu all expect the default map).
        private static void RestoreDefaultMap(Assets.Scripts.Game game)
        {
            if (game == null || !TdMap.IsOurs(game.CurrentMap)) return;
            game.CurrentMap = new DefaultMap();
            Log.Info("[FLOW] procedural map put back to the default map");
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
