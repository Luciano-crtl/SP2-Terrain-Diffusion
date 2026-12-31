using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Assets.Scripts;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.Proximity;
using SP2TerrainDiffusion.Maps;
using SP2TerrainDiffusion.Water;
using SP2TerrainDiffusion.Wind;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // One flight with generated ground: builds it, keeps it registered with the game, feeds the wind, and cleans everything up when the
    // scene changes or the plugin is reloaded. Three kinds:
    //   Generated  "Procedural only" with a start point: the Streamer, started synchronously around the spawn.
    //   Hybrid     "Vanilla + procedural": the default map with its islands, the Streamer around them (kept clear by the HybridMask).
    //   Test       "Procedural only" before the server found a start point: P3's test island.
    internal static class TdFlight
    {
        public const int GroundLayer = 20;   // the game's terrain layer (raycasts for landing gear, spawn, camera)

        private enum Kind { None, Test, Generated, Hybrid }

        private static Kind kind;
        private static WorldDefinition world;
        private static TdMap map;
        private static TestTerrain test;
        private static HybridMask mask;
        private static Streamer streamer;
        private static WaterStreamer water;
        private static RiverStreamer rivers;
        private static FlowStreamer current;
        private static bool testLake;
        private static GameObject root;
        private static readonly List<TerrainData> testDatas = new List<TerrainData>();
        private static bool built;
        private static float nextAdoptCheck;

        public static bool IsActive => kind != Kind.None;

        public static GameObject Root => root;
        public static void Sharpen() => streamer?.Sharpen();

        // For the map's teleport (null: the test island / no vanilla islands).
        public static Streamer Ground => streamer;
        public static HybridMask Mask => mask;
        public static WorldDefinition World => world;

        // ---- the water at a point, for the teleport (its own try/catch: Crest's types) ----

        // Level of the water surface at (x, z), m above sea level: the world's lakes and rivers where Crest can show them, else the sea.
        public static float WaterLevel(float x, float z)
        {
            try
            {
                if (water != null && CrestWater.LevelsOn) return water.LevelAt(x, z);
            }
            catch (Exception e)
            {
                Log.Warn("[WATER] reading the water level: " + e.Message);
            }
            return 0f;
        }

        public static bool WaterReady(float x, float z)
        {
            return water == null || water.ReadyAt(x, z);
        }

        // Keep water near this point too (null: only near the camera).
        public static void FocusWater(Vector2? at)
        {
            if (water != null) water.Focus = at;
        }

        // The ground's height function (test island or streamed ground).
        public static IHeightField Field => streamer != null ? streamer.Field : test;

        // The procedural map is loading (TdMap.LoadMap). Nothing can be built yet: the floating origin does not exist.
        public static void Begin(TdMap tdMap)
        {
            End("new flight");
            map = tdMap;
            world = tdMap.World;
            BlockTerrain.UseScale(world.HorizontalScale);
            if (tdMap.Spawn != null)
            {
                kind = Kind.Generated;
            }
            else
            {
                kind = Kind.Test;
                test = new TestTerrain();
            }
        }

        // A "Vanilla + procedural" flight on the default map (called while the scene loads).
        public static void BeginHybrid(WorldDefinition hybridWorld)
        {
            End("new flight");
            world = hybridWorld;
            kind = Kind.Hybrid;
            BlockTerrain.UseScale(world.HorizontalScale);
            string source;
            mask = HybridMask.Load(world.LakeSizeKm, out source);
            Log.Info("[STREAM] '" + hybridWorld.Name + "' vanilla + procedural: " + mask.Text + " (" + source + "); lake " +
                     hybridWorld.LakeSizeKm.ToString("0.#") + " km made by the generator");
        }

        // Called by the spawn guard before the aircraft is placed, and by Tick: builds what is missing near the position.
        public static void EnsureAround(Vector3 absolutePosition, float radius, bool onGround)
        {
            if (!IsActive) return;
            if (!built)
            {
                if (kind == Kind.Hybrid) return;   // the aircraft starts on a vanilla island
                Build();
            }
            // Far from what is drawn: an airport as the start, or the game's list of locations used in flight.
            if (!onGround || streamer == null || root == null || mask != null && mask.Distance(absolutePosition.x, absolutePosition.z) <= 0f) return;
            Vector2 at = new Vector2(absolutePosition.x, absolutePosition.z);
            Civil.Airfields.Open(world);
            if (float.IsNaN(streamer.DrawnHeight(at.x, at.y))) streamer.BuildAround(at, radius);
            Civil.Airports.PaveNow(streamer, at.x, at.y);
        }

        // ms each part has taken since the self-test last asked.
        public static readonly Dictionary<string, double> Costs = new Dictionary<string, double>();
        private static readonly System.Diagnostics.Stopwatch watch = new System.Diagnostics.Stopwatch();

        private static void Took(string part)
        {
            Costs.TryGetValue(part, out double before);
            Costs[part] = before + watch.Elapsed.TotalMilliseconds;
            watch.Restart();
        }

        public static void Tick()
        {
            if (!IsActive)
            {
                TryAdopt();
                return;
            }
            if (!built && FloatingOriginScript.Instance != null && ProximityLoader.Instance != null && GameWorld.Instance != null) Build();
            if (!built || root == null) return;   // leaving the flight: the scene took our tiles away already
            GameTerrainRegistry.Tick();
            GroundSheen.Tick();

            Vector2 camera;
            bool haveCamera = CameraPosition(out camera);
            if (streamer != null && haveCamera)
            {
                Civil.Airfields.Tick(world, streamer, camera, AircraftPosition());
                watch.Restart();
                streamer.Tick(camera, CameraHeight(), AircraftPosition());
                Took("ground");
                Civil.Airports.Tick(streamer, camera);
                Took("airports");
                Civil.StreetLights.Tick();
                Civil.Roads.Tick(streamer, camera, AircraftPosition());
                Took("roads");
                Civil.Houses.Tick(streamer, camera, AircraftPosition());
                Took("houses");
                Civil.Things.Tick(streamer, camera, AircraftPosition());
                Took("models");
                Civil.Smoke.Tick(camera);
                Took("smoke");
                Civil.Fields.Tick(streamer, camera);
                Took("fields");
            }
            if (water != null && haveCamera)
            {
                try
                {
                    water.Tick(camera);
                }
                catch (Exception e)
                {
                    Log.Error("[WATER] raised water stopped: " + e);
                    StopWater();
                }
            }
            TickTrees(haveCamera, camera);
            if (current != null && haveCamera)
            {
                try
                {
                    current.Tick(camera);
                }
                catch (Exception e)
                {
                    Log.Error("[CURRENT] stopped: " + e);
                    StopCurrent();
                }
            }
            if (rivers != null && haveCamera)
            {
                try
                {
                    rivers.Tick(camera, water == null || (CrestWater.HasWater && !CrestWater.LevelsOn));
                }
                catch (Exception e)
                {
                    Log.Error("[RIVERS] stopped: " + e);
                    StopRivers();
                }
            }
            if (testLake)
            {
                try
                {
                    TestLakeWater.Tick();
                }
                catch (Exception e)
                {
                    Log.Error("[WATER] test lake stopped: " + e);
                    testLake = false;
                }
            }

            if (kind == Kind.Hybrid)
            {
                // Near the vanilla islands their own slope-wind map stays; farther out ours replaces it.
                bool ours = haveCamera && mask.Distance(camera.x, camera.y) > TdConfig.HybridWindKeepVanillaKm.Value * 1000f;
                if (ours) WindHeightmapFeeder.Tick(Field);
                else WindHeightmapFeeder.RestoreVanilla();
            }
            else
            {
                WindHeightmapFeeder.Tick(Field);
            }
            ThermalSpawner.Tick(test);
        }

        // ---- trees (P15); the instancer's types stay in TreeStreamer ----

        private static TreeStreamer trees;
        private static bool treesFailed;

        public static TreeStreamer Trees => trees;

        private static void TickTrees(bool haveCamera, Vector2 camera)
        {
            if (TreeShow.IsOpen) TreeShow.Tick();
            if (Civil.PieceShow.IsOpen) Civil.PieceShow.Tick();
            if (streamer == null || treesFailed) return;
            if (!TdConfig.TreesEnabled.Value || Civil.PieceShow.IsOpen)   // they would stand in the way of the pieces
            {
                if (trees != null) StopTrees();
                return;
            }
            if (!haveCamera) return;
            try
            {
                if (trees == null)
                {
                    TerrainLook.Ensure();   // reads the models too
                    trees = TreeStreamer.Create(streamer, WorldStore.FolderOf(world.Id), root);
                    if (trees == null)
                    {
                        treesFailed = true;
                        return;
                    }
                }
                trees.Tick(camera);
            }
            catch (Exception e)
            {
                Log.Error("[TREES] stopped: " + e);
                treesFailed = true;
                StopTrees();
            }
        }

        private static void StopTrees()
        {
            TreeStreamer t = trees;
            trees = null;
            if (t == null) return;
            try
            {
                t.Dispose();
            }
            catch (Exception e)
            {
                Log.Warn("[TREES] taking the trees away: " + e.Message);
            }
        }

        // New airfields are places to start from at once: the game's list of locations reads them when it opens.
        public static void OfferAirports()
        {
            if (kind == Kind.Generated && map != null) StartLocations.Airports(map.MapId, world, Civil.Airfields.All, map.StartPoint);
        }

        private static float CameraHeight()
        {
            return Eye.HasValue ? Eye.Value.y : Camera.main.transform.position.y + GameWorld.Instance.FloatingOriginOffset.y;
        }

        private static Vector3? AircraftPosition()
        {
            FlightSceneScript scene = FlightSceneScript.Instance;
            return scene != null && scene.LocalPlayer != null ? scene.LocalPlayer.GlobalPosition : (Vector3?)null;
        }

        // Where the self-test takes its pictures from (absolute): everything is built around it instead of the camera. Null otherwise.
        public static Vector3? Eye;

        // Absolute x/z of the camera (the aircraft in normal flight).
        public static bool CameraPosition(out Vector2 xz)
        {
            xz = Vector2.zero;
            Camera camera = Camera.main;
            if (camera == null || GameWorld.Instance == null) return false;
            Vector3 p = Eye ?? camera.transform.position + GameWorld.Instance.FloatingOriginOffset;
            xz = new Vector2(p.x, p.z);
            return true;
        }

        // After F6 in flight the new copy of the plugin finds the flight of the old one: take it over so the new code runs.
        private static void TryAdopt()
        {
            if (Time.unscaledTime < nextAdoptCheck) return;
            nextAdoptCheck = Time.unscaledTime + 1f;
            Assets.Scripts.Game game = Assets.Scripts.Game.Instance;
            if (game == null || game.CurrentMap == null || FloatingOriginScript.Instance == null || ProximityLoader.Instance == null) return;
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Terrain") return;
            if (TdMap.IsOurs(game.CurrentMap))
            {
                string id = game.CurrentMap.MapId.Substring(TdMap.IdPrefix.Length);
                WorldDefinition w = WorldStore.Get(id);
                if (w == null) return;
                Log.Info("[MAP] taking over the flight in '" + w.Name + "' after a reload");
                Begin(new TdMap(w));
            }
            else if (game.CurrentMap.MapId == "DefaultMap" && !Flow.WorldSession.MultiplayerIntent)
            {
                WorldDefinition w = WorldStore.Current;
                if (w == null || w.Mode != WorldMode.Hybrid) return;
                Log.Info("[MAP] taking over the vanilla + procedural flight in '" + w.Name + "' after a reload");
                BeginHybrid(w);
            }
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

                switch (kind)
                {
                    case Kind.Test:
                        BuildTestIsland(look, clock, lookMs);
                        StartTestLake();
                        break;
                    case Kind.Generated:
                        streamer = new Streamer(world, root, null);
                        Vector3 start = map.StartPoint;
                        streamer.Start(new Vector2(start.x, start.z), true);
                        Log.Info("[GROUND] '" + world.Name + "' starts at " + map.Spawn.Text + "; look " + (look ? "SP2" : "plain") + " (" +
                                 lookMs.ToString("0") + " ms); game terrains: " + ProximityLoader.Instance.Terrains.Count);
                        StartWater();
                        break;
                    case Kind.Hybrid:
                        GameTerrainRegistry.HoldForVanilla(TdConfig.HybridRegisterWaitSeconds.Value);
                        streamer = new Streamer(world, root, mask);   // starts at the camera on the first Tick
                        StartWater();
                        break;
                }
            }
            catch (Exception e)
            {
                Log.Error("[GROUND] building the terrain failed: " + e);
            }
        }

        // ---- P7: raised water (Crest level inputs) ---------------------------------------------------------------------------------
        // Everything that touches Crest's types sits in Water/ and is called inside try/catch: a Crest that changed fails here, not the
        // terrain.

        // The server changed the water of these blocks (a reservoir) and what lies in these fine units.
        public static void WaterAgain(HashSet<Vector2Int> blocks, HashSet<Vector2Int> units)
        {
            water?.Again(blocks, units);
            rivers?.Again(blocks);
            current?.Again(blocks, units);
        }

        private static void StartWater()
        {
            if (streamer == null) return;
            if (!world.Hydrology)
            {
                Log.Info("[WATER] '" + world.Name + "' has no rivers and lakes (world option off): only the sea");
                return;
            }
            if (TdConfig.RiversEnabled.Value)
            {
                try
                {
                    rivers = new RiverStreamer(WorldStore.FolderOf(world.Id), streamer, mask, root.transform);
                }
                catch (Exception e)
                {
                    Log.Error("[RIVERS] narrow rivers are off: " + e);
                    rivers = null;
                }
            }
            if (!TdConfig.WaterEnabled.Value) return;
            try
            {
                if (!CrestWater.Usable) return;
                water = new WaterStreamer(WorldStore.FolderOf(world.Id), streamer, mask, root.transform);
            }
            catch (Exception e)
            {
                Log.Error("[WATER] raised water is off: " + e);
                water = null;
            }
            if (water == null || !TdConfig.RiversEnabled.Value || !TdConfig.FlowEnabled.Value) return;
            try
            {
                current = new FlowStreamer(WorldStore.FolderOf(world.Id), streamer, mask, root.transform, world.RiverSize);
            }
            catch (Exception e)
            {
                Log.Error("[CURRENT] the rivers stand still: " + e);
                current = null;
            }
        }

        private static void StopRivers()
        {
            try
            {
                if (rivers != null) rivers.Dispose();
            }
            catch (Exception e)
            {
                Log.Warn("[RIVERS] freeing the rivers: " + e.Message);
            }
            rivers = null;
        }

        private static void StopCurrent()
        {
            try
            {
                if (current != null) current.Dispose();
            }
            catch (Exception e)
            {
                Log.Warn("[CURRENT] freeing the current: " + e.Message);
            }
            current = null;
        }

        private static int StopWater()
        {
            StopCurrent();
            int n = 0;
            try
            {
                if (water != null) n = water.Dispose();
            }
            catch (Exception e)
            {
                Log.Warn("[WATER] freeing the water inputs: " + e.Message);
            }
            water = null;
            return n;
        }

        private static void StartTestLake()
        {
            if (!TdConfig.TestLake.Value) return;
            try
            {
                TestLakeWater.Create(root.transform, test);
                testLake = true;
            }
            catch (Exception e)
            {
                Log.Error("[WATER] the test lake can't be made: " + e);
            }
        }

        // ---- P3's test island ---------------------------------------------------------------------------------------------------

        private static void BuildTestIsland(bool look, Stopwatch clock, double lookMs)
        {
            int r = TdConfig.TestGridRadius.Value;
            float size = TdConfig.TestTileSize.Value;
            int res = TdConfig.TestHeightmapResolution.Value;
            float baseY = TestTerrain.SeaFloor - 5f;
            float sizeY = test.MaxHeight - baseY + 10f;
            List<Vector2Int> keys = new List<Vector2Int>();
            for (int gz = -r; gz <= r; gz++)
            for (int gx = -r; gx <= r; gx++)
                keys.Add(new Vector2Int(gx, gz));
            TestTerrain shape = test;
            Task<float[,]>[] jobs = new Task<float[,]>[keys.Count];
            for (int k = 0; k < keys.Count; k++)
            {
                float x0 = (keys[k].x - 0.5f) * size, z0 = (keys[k].y - 0.5f) * size;
                jobs[k] = Task.Run(() =>
                {
                    float[,] h = new float[res, res];
                    float step = size / (res - 1);
                    for (int iz = 0; iz < res; iz++)
                    for (int ix = 0; ix < res; ix++)
                        h[iz, ix] = Mathf.Clamp01((shape.Height(x0 + ix * step, z0 + iz * step) - baseY) / sizeY);
                    return h;
                });
            }
            Task.WaitAll(jobs);
            for (int k = 0; k < keys.Count; k++)
                BuildTestTile(keys[k], (keys[k].x - 0.5f) * size, (keys[k].y - 0.5f) * size, size, baseY, sizeY, jobs[k].Result, look);
            Terrain.SetConnectivityDirty();
            Physics.SyncTransforms();
            Log.Info("[GROUND] test island built: " + keys.Count + " tiles of " + size.ToString("0") + " m (" + res + "²), " + test.Describe + "; " +
                     (look ? "SP2 look" : "plain material") + "; " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms (look " +
                     lookMs.ToString("0") + " ms); game terrains: " + ProximityLoader.Instance.Terrains.Count);
        }

        private static void BuildTestTile(Vector2Int key, float x0, float z0, float size, float baseY, float sizeY, float[,] heights, bool look)
        {
            int res = heights.GetLength(0);
            TerrainData td = new TerrainData();
            td.name = "SP2TD_Test_" + key.x + "_" + key.y;
            td.heightmapResolution = res;
            td.size = new Vector3(size, sizeY, size);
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
            testDatas.Add(td);
            GameObject go = Terrain.CreateTerrainGameObject(td);
            go.SetActive(false);
            go.name = "SP2TD Test " + key.x + "," + key.y;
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

        internal static void PlainMaterial(Terrain terrain)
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
            IHeightField f = Field;
            return IsActive && f != null ? f.Height(x, z) : (float?)null;
        }

        public static void End(string why)
        {
            if (kind == Kind.None && root == null) return;
            if (WorldMap.Teleport.Pending) WorldMap.Teleport.Cancel("the flight ended");
            string what = kind == Kind.Hybrid ? "vanilla + procedural" : map != null ? map.MapId : "?";
            WindHeightmapFeeder.End();
            ThermalSpawner.End();
            int n = 0;
            int waterInputs = StopWater();
            StopRivers();
            StopTrees();
            try
            {
                if (TreeShow.IsOpen) TreeShow.Close();
                if (Civil.PieceShow.IsOpen) Civil.PieceShow.Close();
            }
            catch (Exception e)
            {
                Log.Warn("[SHOW] closing: " + e.Message);
            }
            treesFailed = false;
            if (testLake)
            {
                try
                {
                    TestLakeWater.Destroy();
                }
                catch (Exception e)
                {
                    Log.Warn("[WATER] freeing the test lake: " + e.Message);
                }
                testLake = false;
            }
            if (streamer != null) n += streamer.Dispose();
            Civil.Fields.Clear();
            Civil.Smoke.Clear();
            Civil.Things.Clear();
            Civil.Houses.Clear();
            Civil.Roads.Clear();
            Civil.StreetLights.Clear();
            Civil.Airports.Clear();
            Civil.Airfields.Clear();
            GameTerrainRegistry.Clear();
            foreach (TerrainData td in testDatas)
                if (td != null)
                {
                    UnityEngine.Object.Destroy(td);
                    n++;
                }
            testDatas.Clear();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            streamer = null;
            built = false;
            kind = Kind.None;
            map = null;
            world = null;
            test = null;
            mask = null;
            Log.Info("[GROUND] " + what + " ended (" + why + "): " + n + " tiles freed" + (waterInputs > 0 ? ", " + waterInputs + " water inputs" : ""));
        }
    }
}
