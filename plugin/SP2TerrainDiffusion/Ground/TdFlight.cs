using System;
using System.Collections.Generic;
using System.Diagnostics;
using Assets.Scripts;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.Proximity;
using SP2TerrainDiffusion.Maps;
using SP2TerrainDiffusion.Wind;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // One flight in a procedural-only world: builds the terrain around the spawn, keeps it registered with the game, feeds the wind, and
    // cleans everything up when the scene changes or the plugin is reloaded.
    // P3: the terrain is the fixed test island (TestTerrain); P5 replaces it with streamed tiles.
    internal static class TdFlight
    {
        public const int GroundLayer = 20;   // the game's terrain layer (raycasts for landing gear, spawn, camera)

        private static TdMap map;
        private static TestTerrain shape;
        private static GameObject root;
        private static readonly List<TerrainData> datas = new List<TerrainData>();
        private static bool built;
        private static float nextAdoptCheck;

        public static bool IsActive => map != null;

        public static TestTerrain Shape => shape;

        public static GameObject Root => root;

        // The map is loading (TdMap.LoadMap). Nothing can be built yet: the floating origin does not exist.
        public static void Begin(TdMap tdMap)
        {
            End("new flight");
            map = tdMap;
            shape = new TestTerrain();
        }

        // Called by the spawn guard before the aircraft is placed, and by Tick: builds what is missing near the position.
        public static void EnsureAround(Vector3 absolutePosition, float radius)
        {
            if (!IsActive || built) return;
            Build();
        }

        public static void Tick()
        {
            if (!IsActive)
            {
                TryAdopt();
                return;
            }
            if (!built && FloatingOriginScript.Instance != null && ProximityLoader.Instance != null && GameWorld.Instance != null) Build();
            if (!built) return;
            WindHeightmapFeeder.Tick(shape);
            ThermalSpawner.Tick(shape);
        }

        // After F6 in flight the new copy of the plugin finds the map of the old one: take the flight over so the new code runs.
        private static void TryAdopt()
        {
            if (Time.unscaledTime < nextAdoptCheck) return;
            nextAdoptCheck = Time.unscaledTime + 1f;
            Assets.Scripts.Game game = Assets.Scripts.Game.Instance;
            if (game == null || !TdMap.IsOurs(game.CurrentMap) || FloatingOriginScript.Instance == null || ProximityLoader.Instance == null) return;
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Terrain") return;
            string id = game.CurrentMap.MapId.Substring(TdMap.IdPrefix.Length);
            WorldDefinition world = WorldStore.Get(id);
            if (world == null) return;
            Log.Info("[MAP] taking over the flight in '" + world.Name + "' after a reload");
            Begin(new TdMap(world));
        }

        private static void Build()
        {
            FloatingOriginScript origin = FloatingOriginScript.Instance;
            if (origin == null || GameWorld.Instance == null)
            {
                Log.Warn("[GROUND] can't build the terrain yet: the flight scene's floating origin is missing");
                return;
            }
            built = true;
            Stopwatch clock = Stopwatch.StartNew();
            try
            {
                bool look = TerrainLook.Ensure();
                double lookMs = clock.Elapsed.TotalMilliseconds;

                root = new GameObject("SP2TD Terrain");
                root.transform.SetParent(origin.transform, false);
                root.transform.position = -GameWorld.Instance.FloatingOriginOffset;   // children use absolute coordinates

                int r = TdConfig.TestGridRadius.Value;
                float size = TdConfig.TestTileSize.Value;
                int res = TdConfig.TestHeightmapResolution.Value;
                float baseY = TestTerrain.SeaFloor - 5f;
                float sizeY = shape.MaxHeight - baseY + 10f;
                for (int gz = -r; gz <= r; gz++)
                for (int gx = -r; gx <= r; gx++)
                    BuildTile(gx, gz, size, res, baseY, sizeY, look);
                Terrain.SetConnectivityDirty();
                Physics.SyncTransforms();

                Log.Info("[GROUND] test island built: " + datas.Count + " tiles of " + size.ToString("0") + " m (" + res + "²), ground " +
                         shape.Ground.ToString("0") + " m, ridge " + shape.RidgeHeight.ToString("0") + " m at " + (shape.RidgeX / 1000f).ToString("0.#") +
                         " km E; " + (look ? "SP2 look" : "plain material") + "; " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms (look " +
                         lookMs.ToString("0") + " ms); game terrains: " + ProximityLoader.Instance.Terrains.Count);
            }
            catch (Exception e)
            {
                Log.Error("[GROUND] building the test terrain failed: " + e);
            }
        }

        private static void BuildTile(int gx, int gz, float size, int res, float baseY, float sizeY, bool look)
        {
            float x0 = (gx - 0.5f) * size;
            float z0 = (gz - 0.5f) * size;

            TerrainData td = new TerrainData();
            td.name = "SP2TD_Test_" + gx + "_" + gz;
            td.heightmapResolution = res;                          // before size: setting the resolution resets the size
            td.size = new Vector3(size, sizeY, size);
            float[,] heights = new float[res, res];
            float step = size / (res - 1);
            for (int iz = 0; iz < res; iz++)
            for (int ix = 0; ix < res; ix++)
                heights[iz, ix] = Mathf.Clamp01((shape.Height(x0 + ix * step, z0 + iz * step) - baseY) / sizeY);
            td.SetHeights(0, 0, heights);

            TerrainLayer[] layers = look ? TerrainLook.Layers : null;
            if (layers != null)
            {
                td.terrainLayers = layers;
                td.alphamapResolution = 16;
                int paint = TerrainLook.PaintLayer();
                float[,,] alpha = new float[16, 16, layers.Length];
                for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    alpha[y, x, paint] = 1f;
                td.SetAlphamaps(0, 0, alpha);
            }
            datas.Add(td);

            GameObject go = Terrain.CreateTerrainGameObject(td);
            go.SetActive(false);
            go.name = "SP2TD Tile " + gx + "," + gz;
            go.layer = GroundLayer;
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = new Vector3(x0, baseY, z0);
            Terrain terrain = go.GetComponent<Terrain>();
            if (layers != null) TerrainLook.Apply(terrain);
            else PlainMaterial(terrain);
            go.SetActive(true);
            GameTerrainRegistry.Add(terrain);
        }

        private static Material plain;

        private static void PlainMaterial(Terrain terrain)
        {
            if (plain == null)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Terrain/Lit");
                if (shader != null) plain = new Material(shader);
            }
            if (plain != null) terrain.materialTemplate = plain;
        }

        // Height of our terrain at an absolute position (null = not ours / nothing there).
        public static float? HeightAt(float x, float z)
        {
            if (!IsActive) return null;
            return shape.Height(x, z);
        }

        public static void End(string why)
        {
            if (map == null && root == null && datas.Count == 0) return;
            string id = map != null ? map.MapId : "?";
            WindHeightmapFeeder.End();
            ThermalSpawner.End();
            GameTerrainRegistry.Clear();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            foreach (TerrainData td in datas)
                if (td != null) UnityEngine.Object.Destroy(td);
            int n = datas.Count;
            datas.Clear();
            built = false;
            map = null;
            shape = null;
            Log.Info("[GROUND] " + id + " ended (" + why + "): " + n + " tiles freed");
        }
    }
}
