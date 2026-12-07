using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Assets.Scripts;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.Proximity;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Maps;
using SP2TerrainDiffusion.Wind;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // One flight in a procedural-only world: builds the terrain around the spawn, keeps it registered with the game, feeds the wind, and
    // cleans everything up when the scene changes or the plugin is reloaded.
    // P4: the ground is the generator's raw output around the start found by the server (BlockTerrain), on a fixed grid of tiles; blocks
    // not on disk yet are asked from the server and their tiles built when they arrive. Without a start point it is P3's test island.
    // P5 replaces the fixed grid with streaming.
    internal static class TdFlight
    {
        public const int GroundLayer = 20;   // the game's terrain layer (raycasts for landing gear, spawn, camera)

        private sealed class TileHeights
        {
            public float[,] Normalized;
            public float BaseY, SizeY, Min, Max;
            public double Ms;
        }

        private sealed class Tile
        {
            public Vector2Int Key;
            public float X0, Z0;
            public bool Built, Partial;
            public Terrain Terrain;
            public TerrainData Data;
            public Task<TileHeights> Job;
        }

        private sealed class Fetch
        {
            public Task<ServerReply> Task;
            public float RetryAt;
        }

        private static TdMap map;
        private static IHeightField ground;
        private static TestTerrain test;
        private static BlockTerrain blockField;
        private static GameObject root;
        private static readonly Dictionary<Vector2Int, Tile> tiles = new Dictionary<Vector2Int, Tile>();
        private static readonly Dictionary<Vector2Int, Fetch> fetches = new Dictionary<Vector2Int, Fetch>();
        private static readonly List<Vector2Int> missingScratch = new List<Vector2Int>();
        private static bool built;
        private static float nextAdoptCheck, nextServerAsk, nextMissingScan;

        public static bool IsActive => map != null;

        // The ground's height function (test island or generated blocks).
        public static IHeightField Field => ground;

        public static GameObject Root => root;

        // The map is loading (TdMap.LoadMap). Nothing can be built yet: the floating origin does not exist.
        public static void Begin(TdMap tdMap)
        {
            End("new flight");
            map = tdMap;
            if (tdMap.Spawn != null)
            {
                blockField = new BlockTerrain(WorldStore.FolderOf(tdMap.World.Id), tdMap.World.Seed);
                ground = blockField;
            }
            else
            {
                test = new TestTerrain();
                ground = test;
            }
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
            if (blockField != null) TickBlocks();
            WindHeightmapFeeder.Tick(ground);
            ThermalSpawner.Tick(test);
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

                if (test != null) BuildTestIsland(look, clock, lookMs);
                else BuildGenerated(look, clock, lookMs);
            }
            catch (Exception e)
            {
                Log.Error("[GROUND] building the terrain failed: " + e);
            }
        }

        private static void BuildTestIsland(bool look, Stopwatch clock, double lookMs)
        {
            int r = TdConfig.TestGridRadius.Value;
            float size = TdConfig.TestTileSize.Value;
            int res = TdConfig.TestHeightmapResolution.Value;
            List<Tile> wanted = new List<Tile>();
            for (int gz = -r; gz <= r; gz++)
            for (int gx = -r; gx <= r; gx++)
            {
                Tile t = new Tile { Key = new Vector2Int(gx, gz), X0 = (gx - 0.5f) * size, Z0 = (gz - 0.5f) * size };
                tiles[t.Key] = t;
                wanted.Add(t);
            }
            BuildNow(wanted, size, res, look);
            Log.Info("[GROUND] test island built: " + wanted.Count + " tiles of " + size.ToString("0") + " m (" + res + "²), " + test.Describe + "; " +
                     (look ? "SP2 look" : "plain material") + "; " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms (look " +
                     lookMs.ToString("0") + " ms); game terrains: " + ProximityLoader.Instance.Terrains.Count);
        }

        // The tiles of the fixed grid around the start. Tiles whose blocks are all there are built now (heights on worker threads); the
        // spawn's own tiles are built even with blocks missing (filled in when they arrive); the rest wait for the server.
        private static void BuildGenerated(bool look, Stopwatch clock, double lookMs)
        {
            float size = Mathf.Max(100f, TdConfig.GroundTileSize.Value);
            int res = TdConfig.GroundHeightmapResolution.Value;
            int r = Mathf.Clamp(TdConfig.GroundGridRadius.Value, 0, 8);
            Vector3 start = map.StartPoint;
            int cx = Mathf.FloorToInt(start.x / size), cz = Mathf.FloorToInt(start.z / size);
            float guard = TdConfig.SpawnGuardRadius.Value;

            List<Tile> now = new List<Tile>();
            int waiting = 0;
            for (int tz = cz - r; tz <= cz + r; tz++)
            for (int tx = cx - r; tx <= cx + r; tx++)
            {
                Tile t = new Tile { Key = new Vector2Int(tx, tz), X0 = tx * size, Z0 = tz * size };
                tiles[t.Key] = t;
                missingScratch.Clear();
                blockField.Missing(t.X0, t.Z0, t.X0 + size, t.Z0 + size, missingScratch);
                bool nearSpawn = DistanceToRect(start, t.X0, t.Z0, size) <= guard;
                if (missingScratch.Count == 0 || nearSpawn)
                {
                    t.Partial = missingScratch.Count > 0;
                    now.Add(t);
                }
                else
                {
                    waiting++;
                }
            }
            BuildNow(now, size, res, look);

            int partial = 0;
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (Tile t in now)
            {
                if (t.Partial) partial++;
                if (t.Data != null)
                {
                    lo = Mathf.Min(lo, t.Terrain.transform.localPosition.y);
                    hi = Mathf.Max(hi, t.Terrain.transform.localPosition.y + t.Data.size.y);
                }
            }
            Log.Info("[GROUND] generated ground around the start " + map.Spawn.Text + ": " + now.Count + " of " + tiles.Count + " tiles of " +
                     size.ToString("0") + " m (" + res + "²) built in " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms (look " +
                     lookMs.ToString("0") + " ms), heights " + (now.Count > 0 ? lo.ToString("0") + ".." + hi.ToString("0") + " m" : "-") +
                     (partial > 0 ? "; " + partial + " built with blocks still missing" : "") + (waiting > 0 ? "; " + waiting + " wait for the server" : "") +
                     "; " + blockField.Loaded + " block(s) read from disk; game terrains: " + ProximityLoader.Instance.Terrains.Count);
        }

        private static float DistanceToRect(Vector3 p, float x0, float z0, float size)
        {
            float dx = Mathf.Max(0f, Mathf.Max(x0 - p.x, p.x - (x0 + size)));
            float dz = Mathf.Max(0f, Mathf.Max(z0 - p.z, p.z - (z0 + size)));
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // Heights of all tiles in parallel, then the terrains on the main thread.
        private static void BuildNow(List<Tile> list, float size, int res, bool look)
        {
            IHeightField f = ground;
            float floor = TdConfig.SeaFloorClamp.Value;
            Task<TileHeights>[] jobs = new Task<TileHeights>[list.Count];
            for (int k = 0; k < list.Count; k++)
            {
                Tile t = list[k];
                jobs[k] = Task.Run(() => Sample(f, t.X0, t.Z0, size, res, floor));
            }
            Task.WaitAll(jobs);
            for (int k = 0; k < list.Count; k++)
            {
                list[k].Built = true;
                CreateTerrain(list[k], size, jobs[k].Result, look);
            }
            Terrain.SetConnectivityDirty();
            Physics.SyncTransforms();
        }

        // Off the main thread: the tile's heights, normalised to its own vertical range (keeps the 16-bit heightmap precise).
        private static TileHeights Sample(IHeightField f, float x0, float z0, float size, int res, float floor)
        {
            Stopwatch clock = Stopwatch.StartNew();
            float[,] h = new float[res, res];
            float step = size / (res - 1);
            float min = float.MaxValue, max = float.MinValue;
            for (int iz = 0; iz < res; iz++)
            {
                float z = z0 + iz * step;
                for (int ix = 0; ix < res; ix++)
                {
                    float v = f.Height(x0 + ix * step, z);
                    if (v < floor) v = floor;
                    h[iz, ix] = v;
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
            }
            float baseY = min - 1f;
            float sizeY = Mathf.Max(2f, max - min + 2f);
            for (int iz = 0; iz < res; iz++)
            for (int ix = 0; ix < res; ix++)
                h[iz, ix] = (h[iz, ix] - baseY) / sizeY;
            return new TileHeights { Normalized = h, BaseY = baseY, SizeY = sizeY, Min = min, Max = max, Ms = clock.Elapsed.TotalMilliseconds };
        }

        private static void CreateTerrain(Tile t, float size, TileHeights heights, bool look)
        {
            DestroyTerrain(t);
            int res = heights.Normalized.GetLength(0);
            TerrainData td = new TerrainData();
            td.name = "SP2TD_" + t.Key.x + "_" + t.Key.y;
            td.heightmapResolution = res;                          // before size: setting the resolution resets the size
            td.size = new Vector3(size, heights.SizeY, size);
            td.SetHeights(0, 0, heights.Normalized);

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

            GameObject go = Terrain.CreateTerrainGameObject(td);
            go.SetActive(false);
            go.name = "SP2TD Tile " + t.Key.x + "," + t.Key.y;
            go.layer = GroundLayer;
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = new Vector3(t.X0, heights.BaseY, t.Z0);
            Terrain terrain = go.GetComponent<Terrain>();
            if (layers != null) TerrainLook.Apply(terrain);
            else PlainMaterial(terrain);
            go.SetActive(true);
            GameTerrainRegistry.Add(terrain);
            t.Terrain = terrain;
            t.Data = td;
        }

        private static void DestroyTerrain(Tile t)
        {
            if (t.Terrain != null)
            {
                GameTerrainRegistry.Remove(t.Terrain);
                UnityEngine.Object.Destroy(t.Terrain.gameObject);
            }
            if (t.Data != null) UnityEngine.Object.Destroy(t.Data);
            t.Terrain = null;
            t.Data = null;
        }

        // ---- blocks missing at the start: ask the server, build the tiles when they arrive ------------------------------------------

        private static void TickBlocks()
        {
            float now = Time.unscaledTime;

            // Answers from the server.
            List<Vector2Int> finished = null;
            foreach (KeyValuePair<Vector2Int, Fetch> kv in fetches)
            {
                Fetch fetch = kv.Value;
                if (fetch.Task == null || !fetch.Task.IsCompleted) continue;
                ServerReply reply = fetch.Task.Result;
                fetch.Task = null;
                if (reply.Ok && blockField.Put(kv.Key.x, kv.Key.y, reply.Body))
                {
                    Log.Info("[NET] block (" + kv.Key.x + "," + kv.Key.y + ") " + (reply.Ms >= 1000 ? (reply.Ms / 1000).ToString("0.0") + " s" : reply.Ms.ToString("0") + " ms") +
                             " " + (reply.Source == "disk" ? "hit (disk)" : "miss (generated)"));
                    (finished ?? (finished = new List<Vector2Int>())).Add(kv.Key);
                }
                else
                {
                    fetch.RetryAt = now + 10f;
                    Log.Warn("[NET] block (" + kv.Key.x + "," + kv.Key.y + ") failed after " + (reply.Ms / 1000).ToString("0.0") + " s: " +
                             (reply.Ok ? "wrong size (" + reply.Body.Length + " bytes)" : reply.Describe()) + "; retrying in 10 s");
                }
            }
            if (finished != null)
                foreach (Vector2Int b in finished)
                    fetches.Remove(b);

            // Tiles: start the heights of those that can be completed, finish one per frame.
            float size = Mathf.Max(100f, TdConfig.GroundTileSize.Value);
            int res = TdConfig.GroundHeightmapResolution.Value;
            bool scan = now >= nextMissingScan;
            if (scan) nextMissingScan = now + 0.5f;
            bool builtOne = false;
            foreach (Tile t in tiles.Values)
            {
                if (t.Job != null)
                {
                    if (!t.Job.IsCompleted || builtOne) continue;
                    Task<TileHeights> job = t.Job;
                    t.Job = null;
                    if (job.IsFaulted)
                    {
                        Log.Error("[GROUND] tile " + t.Key + " heights failed: " + job.Exception);
                        continue;
                    }
                    Stopwatch clock = Stopwatch.StartNew();
                    bool wasPartial = t.Partial;
                    t.Partial = false;
                    t.Built = true;
                    CreateTerrain(t, size, job.Result, TerrainLook.Layers != null);
                    Terrain.SetConnectivityDirty();
                    builtOne = true;
                    Log.Info("[GROUND] tile " + t.Key.x + "," + t.Key.y + (wasPartial ? " completed" : " built") + ": heights " +
                             job.Result.Ms.ToString("0") + " ms off the main thread, " + clock.Elapsed.TotalMilliseconds.ToString("0.0") +
                             " ms on it; " + job.Result.Min.ToString("0") + ".." + job.Result.Max.ToString("0") + " m");
                    continue;
                }
                if ((t.Built && !t.Partial) || !scan) continue;
                missingScratch.Clear();
                blockField.Missing(t.X0, t.Z0, t.X0 + size, t.Z0 + size, missingScratch);
                if (missingScratch.Count == 0)
                {
                    IHeightField f = ground;
                    float floor = TdConfig.SeaFloorClamp.Value;
                    float x0 = t.X0, z0 = t.Z0;
                    t.Job = Task.Run(() => Sample(f, x0, z0, size, res, floor));
                    continue;
                }
                foreach (Vector2Int b in missingScratch)
                    if (!fetches.ContainsKey(b)) fetches[b] = new Fetch();
            }

            // Ask for the missing blocks once the world is open on the server (starting the server if needed).
            bool open = Pregen.WorldOpenOnServer(map.World.Id);
            foreach (KeyValuePair<Vector2Int, Fetch> kv in fetches)
            {
                Fetch fetch = kv.Value;
                if (fetch.Task != null || now < fetch.RetryAt) continue;
                if (!open)
                {
                    if (now >= nextServerAsk)
                    {
                        nextServerAsk = now + 2f;
                        Pregen.Request(map.World);   // same world: keeps what is running; else starts the server and opens it
                    }
                    break;
                }
                fetch.Task = ServerApi.Get("/block" + ServerApi.Query("world", map.World.Id, "bi", kv.Key.x, "bj", kv.Key.y, "wait", 1),
                    TdConfig.BlockRequestTimeout.Value + 5f);
            }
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
            return ground.Height(x, z);
        }

        public static void End(string why)
        {
            if (map == null && root == null && tiles.Count == 0) return;
            string id = map != null ? map.MapId : "?";
            WindHeightmapFeeder.End();
            ThermalSpawner.End();
            GameTerrainRegistry.Clear();
            int n = 0;
            foreach (Tile t in tiles.Values)
            {
                if (t.Data != null) n++;
                if (t.Data != null) UnityEngine.Object.Destroy(t.Data);
            }
            tiles.Clear();
            fetches.Clear();   // answers still on their way are dropped
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            built = false;
            map = null;
            ground = null;
            test = null;
            blockField = null;
            Log.Info("[GROUND] " + id + " ended (" + why + "): " + n + " tiles freed");
        }
    }
}
