using System.Collections.Generic;
using Assets.Scripts.Flight.Maps;
using Assets.Scripts.Levels;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Maps
{
    // The map of a "Procedural only" world. Like the game's ModMap but without a Map component: an empty root with a sandbox level
    // script. Because its name is not "Default Map", the vanilla islands' proximity loaders destroy themselves, so the world is empty
    // apart from the ocean; our terrain is built around the start location (SpawnGuard / TdFlight).
    internal sealed class TdMap : MapBase
    {
        public const string IdPrefix = "TD_";

        public WorldDefinition World { get; }

        // Where the generated world starts (null: not found yet; the flight then uses the test island).
        public SpawnInfo Spawn { get; }

        public string NoSpawnReason { get; }

        public TdMap(WorldDefinition world)
        {
            World = world;
            string why;
            if (TdConfig.TestForce.Value)
            {
                NoSpawnReason = "the test island is forced ([Test terrain] Force)";
                return;
            }
            Spawn = SpawnInfo.Read(world, out why);
            NoSpawnReason = why ?? "";
        }

        // Ground point and heading of the start, in absolute coordinates.
        public Vector3 StartPoint => Spawn != null
            ? new Vector3(Spawn.X, Spawn.Water ? 0f : Spawn.Height, Spawn.Z)
            : new Vector3(0f, new TestTerrain().Height(0f, 0f), 0f);

        public float StartHeading => Spawn != null ? Spawn.Heading : 0f;

        public override string MapId => MapIdFor(World.Id);

        public override string Name => "Terrain Diffusion: " + World.Name;

        public static string MapIdFor(string worldId)
        {
            return IdPrefix + worldId;
        }

        // Our map, also when it was made by an older copy of the plugin (F6 makes a new TdMap type).
        public static bool IsOurs(MapBase map)
        {
            return map != null && map.MapId != null && map.MapId.StartsWith(IdPrefix, System.StringComparison.Ordinal);
        }

        public override MapLoadResult LoadMap(LevelInfo level)
        {
            GameObject root = new GameObject("SP2TD Map " + World.Id);
            LevelBase levelBase = root.AddComponent<LevelSandboxScript>();
            levelBase.AllowAutopilot = true;
            levelBase.AutoPilotDisablesSomeAchievements = false;
            if (level != null && !level.IsSandbox)
                Log.Warn("[MAP] level '" + level.Id + "' is not a sandbox level; the procedural map loads it as a sandbox");

            // The look of SP2's own terrain: loaded in the background now, needed when the first tile is built.
            TerrainLook.BeginCapture();
            TdFlight.Begin(this);
            Log.Info("[MAP] procedural-only map " + MapId + " loaded ('" + World.Name + "')");
            return new MapLoadResult(new List<GameObject> { root }, levelBase, null);
        }
    }
}
