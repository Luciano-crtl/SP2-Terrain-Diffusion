using BepInEx.Configuration;

namespace SP2TerrainDiffusion
{
    // Every tunable number of the flight side (P3 on). The menu side keeps its few entries in Plugin.cs.
    internal static class TdConfig
    {
        // ---- Test terrain (P3: a flat island with one ridge, until the generator exists) ----
        public static ConfigEntry<float> TestGroundHeight;
        public static ConfigEntry<int> TestGridRadius;
        public static ConfigEntry<float> TestTileSize;
        public static ConfigEntry<int> TestHeightmapResolution;
        public static ConfigEntry<float> TestRidgeHeight;
        public static ConfigEntry<float> TestRidgeEastKm;
        public static ConfigEntry<float> TestRidgeWidth;
        public static ConfigEntry<bool> TestForce;

        // ---- Water (P7: raised lakes and rivers through Crest's "Water Level" inputs) ----
        public static ConfigEntry<bool> WaterEnabled;
        public static ConfigEntry<float> WaterRadiusKm;
        public static ConfigEntry<float> WaterKeepKm;
        public static ConfigEntry<string> WaterBlend;
        public static ConfigEntry<int> WaterQueue;
        public static ConfigEntry<int> WaterUploadsPerFrame;
        public static ConfigEntry<float> WaterLogSeconds;
        public static ConfigEntry<bool> WaterPrecise;
        public static ConfigEntry<bool> WaterCalm;
        public static ConfigEntry<float> WaterShoreFoam, WaterShoreFoamPart, WaterSink;

        // ---- The rivers' current and foam ----
        public static ConfigEntry<bool> FlowEnabled;
        public static ConfigEntry<float> FlowRadiusKm;
        public static ConfigEntry<float> FlowSpeed;
        public static ConfigEntry<float> FlowMaxSpeed;
        public static ConfigEntry<float> FoamStrength;
        public static ConfigEntry<float> FoamFromSlope;
        public static ConfigEntry<float> FoamFullSlope;

        // ---- Rivers (the narrow ones; ribbons of ours when Crest's levels are off) ----
        public static ConfigEntry<bool> RiversEnabled;
        public static ConfigEntry<float> RiversRadiusKm;
        public static ConfigEntry<UnityEngine.Color> RiversColor;
        public static ConfigEntry<float> RiversOpacity;
        public static ConfigEntry<float> RiversSmoothness;
        public static ConfigEntry<float> RiversLift;
        public static ConfigEntry<float> RiversLiftPerKm;
        public static ConfigEntry<bool> TestLake;
        public static ConfigEntry<float> TestLakeLevel;
        public static ConfigEntry<float> TestLakeRadius;
        public static ConfigEntry<float> TestLakeWestKm;

        // ---- Spawn ----
        public static ConfigEntry<float> SpawnGuardRadius;
        public static ConfigEntry<float> AirStartAltitude;
        public static ConfigEntry<float> AirStartSpeed;

        // ---- Look ----
        public static ConfigEntry<string> PaintLayerKeyword;
        public static ConfigEntry<bool> CopyTerrainSpecificMaps;
        public static ConfigEntry<float> SlopeSun, GroundSheen, ForestFloorSheen, ForestFloorShade;
        public static ConfigEntry<bool> OwnTrees, OwnShadows;
        public static ConfigEntry<string> OwnSpecies;
        public static ConfigEntry<float> OwnShare, OwnNearMetres, OwnMiddleMetres, OwnFadeBand, OwnShadowMargin, OwnWind, OwnWindFrom, OwnSkyLight, OwnTranslucency;
        public static ConfigEntry<int> ImpostorFrames, ImpostorPixels;
        public static ConfigEntry<int> SheenTextureSize;

        // ---- Wind ----
        public static ConfigEntry<bool> FeedWindHeightmap;
        public static ConfigEntry<int> WindWindowResolution;
        public static ConfigEntry<float> WindWindowSpacing;
        public static ConfigEntry<float> WindRecenterKm;
        public static ConfigEntry<bool> ThermalProbe;
        public static ConfigEntry<float> ThermalDiameter;
        public static ConfigEntry<float> ThermalCoreStrength;

        // ---- Vanilla footprint ----
        public static ConfigEntry<float> FootprintBakeDelay;

        // ---- Generator server (P4) ----
        public static ConfigEntry<string> ServerFolder;
        public static ConfigEntry<int> ServerPort;
        public static ConfigEntry<string> ServerProfile;
        public static ConfigEntry<string> ServerCpuPriority;
        public static ConfigEntry<int> ServerCpuThreads;
        public static ConfigEntry<int> ServerFinishJobs;
        public static ConfigEntry<string> ServerPrecision;
        public static ConfigEntry<bool> ServerMigraphx;
        // What the server understands, whatever was typed.
        public static string Precision => ServerPrecision.Value.Trim().ToLowerInvariant() == "fp32" ? "fp32" : "fp16";
        public static ConfigEntry<int> ServerMapJobs;
        public static ConfigEntry<int> PregenRadius;
        public static ConfigEntry<float> ServerStartTimeout;
        public static ConfigEntry<float> BlockRequestTimeout;
        public static ConfigEntry<bool> ShutdownServerOnQuit;

        // ---- Airports ----
        public static ConfigEntry<bool> AirportsEnabled;
        public static ConfigEntry<float> AirportBuildingsKm, AirportLightsKm, AirportPixelError, TreeClearance;
        public static ConfigEntry<int> AirportStartLocations;

        // ---- Roads ----
        public static ConfigEntry<bool> RoadsEnabled, TunnelsEnabled;
        public static ConfigEntry<float> RoadsKm, RoadPixelError;

        // ---- Buildings ----
        public static ConfigEntry<bool> BuildingsEnabled;
        public static ConfigEntry<float> BuildingsKm, BuildingsNearKm, SiteKm, PieceDetail, StreetsKm, LightsKm, LightsBright, SmokeKm;
        public static ConfigEntry<bool> PiecesEnabled, StreetsEnabled, LightsEnabled, SmokeEnabled;

        // ---- Farms ----
        public static ConfigEntry<bool> FarmsEnabled;
        public static ConfigEntry<float> FarmsKm;

        public static ConfigEntry<bool> Biomes;
        public static ConfigEntry<bool> TreesEnabled;
        public static ConfigEntry<float> TreeDistanceKm, TreesPerHectare, TreeUpdateSeconds;
        public static ConfigEntry<int> TreeWorkers;
        public static ConfigEntry<bool> GroundCover;
        public static ConfigEntry<float> CoverKm, CoverPerM2;

        // ---- Streaming (P5) ----
        public static ConfigEntry<float> ViewDistanceKm;
        public static ConfigEntry<string> SplitDistancesKm;
        public static ConfigEntry<string> FineDistancesKm;
        public static ConfigEntry<float> FineHoldHeight;
        public static ConfigEntry<bool> RiverGround;
        public static ConfigEntry<string> RiverDistancesKm;

        // Distance (km) under which 7.5 m tiles with a river become 3.8 m ones (0) and those 1.9 m ones (1).
        public static float RiverKm(int step)
        {
            string[] parts = (RiverDistancesKm.Value ?? "").Split(',');
            float km;
            if (step >= parts.Length || !float.TryParse(parts[step].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out km) || float.IsNaN(km)) km = step == 0 ? 0.9f : 0.45f;
            return UnityEngine.Mathf.Clamp(km, 0f, 5f);
        }

        // Distance (km) under which 240 m tiles become 30 m ones (0), 480 m ones 240 m (1) and 960 m ones 480 m (2).
        public static float SplitKm(int step)
        {
            string[] parts = (SplitDistancesKm.Value ?? "").Split(',');
            float km;
            if (step >= parts.Length || !float.TryParse(parts[step].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out km) || float.IsNaN(km)) km = step == 0 ? 6f : step == 1 ? 20f : 45f;
            return UnityEngine.Mathf.Clamp(km, 0f, 300f);
        }

        // Distance (km) under which 30 m tiles become 15 m ones (0) and those 7.5 m ones (1), in worlds with TerrainSR.
        public static float FineKm(int step)
        {
            string[] parts = (FineDistancesKm.Value ?? "").Split(',');
            float km;
            if (step >= parts.Length || !float.TryParse(parts[step].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out km) || float.IsNaN(km)) km = step == 0 ? 3f : 1.2f;
            return UnityEngine.Mathf.Clamp(km, 0f, 15f);
        }
        public static ConfigEntry<float> MainThreadBudgetMs;
        public static ConfigEntry<int> PoolPerLevel;
        public static ConfigEntry<float> PrefetchSeconds;
        public static ConfigEntry<int> MaxParallelPrepares;
        public static ConfigEntry<int> MaxRequests;
        public static ConfigEntry<int> KeepBlocksRadius;
        public static ConfigEntry<float> FarPixelError;
        public static ConfigEntry<float> SkirtDepth;
        public static ConfigEntry<UnityEngine.Color> SkirtColor;
        public static ConfigEntry<float> SeaFloorClamp;
        public static ConfigEntry<float> StatsSeconds;

        // ---- Splat (P5: by height and slope) ----
        public static ConfigEntry<float> SnowLine;
        public static ConfigEntry<float> RockSlope;
        public static ConfigEntry<float> RockSlopeGreen;
        public static ConfigEntry<bool> ShaderSnow;
        public static ConfigEntry<float> CliffSlope;
        public static ConfigEntry<float> BeachHeight;
        public static ConfigEntry<int> AlphamapNear;
        public static ConfigEntry<int> AlphamapFar;

        // ---- Vanilla + procedural (P5, P6) ----
        public static ConfigEntry<float> HybridFalloffKm;
        public static ConfigEntry<float> HybridReservedDepth;
        public static ConfigEntry<float> HybridWindKeepVanillaKm;
        public static ConfigEntry<float> HybridRegisterWaitSeconds;
        public static ConfigEntry<float> AddonSeaKm;
        public static ConfigEntry<float> ClassicIslandHalfKm;

        // ---- Generator (part of every world's generation key: changing one regenerates the terrain) ----
        public static ConfigEntry<float> ReliefFromTectonics;
        public static ConfigEntry<float> ElevationConditioningNoise;

        // ---- World map (key M) ----
        public static ConfigEntry<bool> MapEnabled;
        public static ConfigEntry<string> MapKey;
        public static ConfigEntry<float> MapStartMetresPerPixel;
        public static ConfigEntry<float> MapDetailBias;
        public static ConfigEntry<float> MapZoomStep;
        public static ConfigEntry<int> MapMaxRequests;
        public static ConfigEntry<int> MapUploadsPerFrame;
        public static ConfigEntry<int> MapCachedTiles;
        public static ConfigEntry<float> MapPollSeconds;
        public static ConfigEntry<float> MapRefreshSeconds;
        public static ConfigEntry<float> MapRequestTimeout;

        public static void Bind(ConfigFile config)
        {
            TestGroundHeight = config.Bind("Test terrain", "GroundHeight", 20f,
                "P3 test island: height of its flat ground above sea level, in metres.");
            TestGridRadius = config.Bind("Test terrain", "GridRadius", 1,
                new ConfigDescription("P3 test island: tiles around the centre (1 = 3x3 tiles).", new AcceptableValueRange<int>(0, 4)));
            TestTileSize = config.Bind("Test terrain", "TileSize", 2000f,
                new ConfigDescription("P3 test island: tile size in metres.", new AcceptableValueRange<float>(500f, 8000f)));
            TestHeightmapResolution = config.Bind("Test terrain", "HeightmapResolution", 513,
                new ConfigDescription("P3 test island: heightmap samples per tile side (2^n + 1).", new AcceptableValueList<int>(129, 257, 513, 1025)));
            TestRidgeHeight = config.Bind("Test terrain", "RidgeHeight", 400f,
                "P3 test island: height of the north-south ridge above the ground, in metres (it is there to test slope wind).");
            TestRidgeEastKm = config.Bind("Test terrain", "RidgeEastKm", 2f,
                "P3 test island: how far east of the spawn the ridge runs, in km.");
            TestRidgeWidth = config.Bind("Test terrain", "RidgeWidth", 300f,
                "P3 test island: half-width of the ridge, in metres.");

            TestForce = config.Bind("Test terrain", "Force", false,
                "Procedural-only flights use the test island even when the generator found a start point (to test the mod's own pieces, " +
                "such as the test lake, without the server).");
            TestLake = config.Bind("Test terrain", "Lake", true,
                "A raised lake on the test island: a mesa with a round lake on top whose water comes from a Crest level input. " +
                "Land a seaplane on it to check that raised water floats (needs the game's \"Rivers and waves\" water setting).");
            TestLakeLevel = config.Bind("Test terrain", "LakeLevel", 300f,
                new ConfigDescription("Height of the test lake's water above sea level (m).", new AcceptableValueRange<float>(5f, 3000f)));
            TestLakeRadius = config.Bind("Test terrain", "LakeRadius", 600f,
                new ConfigDescription("Radius of the test lake (m).", new AcceptableValueRange<float>(100f, 1500f)));
            TestLakeWestKm = config.Bind("Test terrain", "LakeWestKm", 1.6f,
                "Distance of the test lake's centre west of the spawn (km).");

            WaterEnabled = config.Bind("Water", "Enabled", true,
                "Raised water: the world's lakes and rivers (and inland basins below sea level kept dry) near the aircraft go into Crest, " +
                "the game's water, as \"Water Level\" inputs, so seaplanes float on them. Needs the game's \"Rivers and waves\" " +
                "water setting and a world with \"Rivers and lakes\" on.");
            WaterRadiusKm = config.Bind("Water", "RadiusKm", 12f,
                new ConfigDescription("Generated blocks (15.4 km squares at scale 1) closer than this to the camera get their water.",
                    new AcceptableValueRange<float>(1f, 60f)));
            WaterKeepKm = config.Bind("Water", "KeepKm", 4f,
                new ConfigDescription("A block's water is removed only this much farther away than RadiusKm.", new AcceptableValueRange<float>(0f, 30f)));
            WaterBlend = config.Bind("Water", "Blend", "Off",
                "How our water level goes into Crest's: Off (replaces it, the default), Additive (adds to it) or Maximum (keeps the higher).");
            WaterQueue = config.Bind("Water", "Queue", -100,
                "Order of our level inputs among Crest's (lower draws first, so the game's own rivers on the vanilla islands draw over ours).");
            WaterUploadsPerFrame = config.Bind("Water", "UploadsPerFrame", 1,
                new ConfigDescription("Water textures (1 MB each) sent to the GPU per frame.", new AcceptableValueRange<int>(1, 8)));
            WaterLogSeconds = config.Bind("Water", "LogSeconds", 30f,
                "How often the [WATER] line reports Crest's water state and our inputs (0 = only at the start).");
            WaterPrecise = config.Bind("Water", "PreciseHeights", true,
                "Crest keeps water heights as 32-bit floats while our lakes are around. With its usual 16 bits a lake at 3000 m is off by up " +
                "to a metre. Costs some video memory.");

            WaterCalm = config.Bind("Water", "CalmShallows", true,
                "The generated ground calms the waves where the water is shallow: rivers and shores. Off: waves as high as at sea everywhere.");
            WaterShoreFoam = config.Bind("Water", "ShoreFoamDepth", 0.12f,
                new ConfigDescription("Near raised water only water shallower than this (m) gets the shore's foam. The game's own value (0.65) would cover brooks in foam.",
                    new AcceptableValueRange<float>(0.01f, 2f)));
            WaterShoreFoamPart = config.Bind("Water", "ShoreFoam", 0.3f,
                new ConfigDescription("Strength of the shore's foam near raised water, as a part of the game's own.", new AcceptableValueRange<float>(0f, 1f)));
            WaterSink = config.Bind("Water", "SinkPerKm", 40f,
                new ConfigDescription("Under dry ground the water's level falls by so many m per km from the water, so that it does not show on fields or " +
                    "far mountainsides (0 = as the generator made it).", new AcceptableValueRange<float>(0f, 500f)));

            FlowEnabled = config.Bind("Current", "Enabled", true,
                "The rivers near the camera flow: the water's ripples and foam run downstream, faster where the river is steep, with white water on " +
                "rapids. Only to look at, nothing drifts with it. Needs the game's \"Rivers and waves\" setting and water quality Medium or better.");
            FlowRadiusKm = config.Bind("Current", "RadiusKm", 6f,
                new ConfigDescription("Rivers closer than this to the camera get their current (only on the 30 m ground tiles and finer).",
                    new AcceptableValueRange<float>(1f, 20f)));
            FlowSpeed = config.Bind("Current", "Speed", 1f,
                new ConfigDescription("Multiplies the speed the river has by its water and slope (Manning's formula; mostly 0.5 to 3 m/s).",
                    new AcceptableValueRange<float>(0f, 5f)));
            FlowMaxSpeed = config.Bind("Current", "MaxSpeed", 5f,
                new ConfigDescription("Fastest current (m/s). The ripples smear when it is very fast.", new AcceptableValueRange<float>(0.5f, 15f)));
            FoamStrength = config.Bind("Current", "Foam", 1.5f,
                new ConfigDescription("Foam made every second on the steepest water (0 = none). It needs the game's foam setting.",
                    new AcceptableValueRange<float>(0f, 10f)));
            FoamFromSlope = config.Bind("Current", "FoamFromSlope", 0.006f,
                new ConfigDescription("Slope of the water (m per m) from which a river has some foam.", new AcceptableValueRange<float>(0f, 0.5f)));
            FoamFullSlope = config.Bind("Current", "FoamFullSlope", 0.035f,
                new ConfigDescription("Slope from which it is white all over.", new AcceptableValueRange<float>(0.001f, 1f)));

            RiversEnabled = config.Bind("Rivers", "Enabled", true,
                "The rivers under 90 m wide, near the camera: in the game's water like the lakes, or as plain ribbons (nothing floats on " +
                "those) while the game's \"Rivers and waves\" water setting is off. The other settings here are for the ribbons.");
            RiversRadiusKm = config.Bind("Rivers", "RadiusKm", 8f,
                new ConfigDescription("Blocks closer than this to the camera get their rivers (seen only on the 30 m ground tiles).",
                    new AcceptableValueRange<float>(1f, 40f)));
            RiversColor = config.Bind("Rivers", "Color", new UnityEngine.Color(0.07f, 0.16f, 0.19f, 1f), "Colour of the ribbons.");
            RiversOpacity = config.Bind("Rivers", "Opacity", 0.88f,
                new ConfigDescription("1 = solid.", new AcceptableValueRange<float>(0.1f, 1f)));
            RiversSmoothness = config.Bind("Rivers", "Smoothness", 0.9f,
                new ConfigDescription("How sharply they reflect the sky.", new AcceptableValueRange<float>(0f, 1f)));
            RiversLift = config.Bind("Rivers", "Lift", 0.05f, "Raises the ribbons this much over the water level (m).");
            RiversLiftPerKm = config.Bind("Rivers", "LiftPerKm", 0.8f,
                "Raises them this much more per km from the camera, so the simplified far ground does not hide them (m).");

            SpawnGuardRadius = config.Bind("Spawn", "GuardRadius", 2600f,
                "Before the aircraft is placed, terrain within this radius (metres) of the start location is built at once.");
            AirStartAltitude = config.Bind("Spawn", "AirStartAltitude", 600f,
                "Altitude of the airborne start location of procedural worlds, in metres.");
            AirStartSpeed = config.Bind("Spawn", "AirStartSpeed", 80f,
                "Speed of the airborne start location, in m/s.");

            PaintLayerKeyword = config.Bind("Look", "PaintLayerKeyword", "grass",
                "P3: the game's terrain texture layer whose name contains this is painted on the test island (the layer names are in the log).");
            CopyTerrainSpecificMaps = config.Bind("Look", "CopyTerrainSpecificMaps", false,
                "Also copy the maps MicroSplat keeps per island (normal, tint, snow mask...). They belong to that island, so they look wrong elsewhere.");

            FeedWindHeightmap = config.Bind("Wind", "FeedHeightmap", true,
                "Gives the game's slope-wind (ridge lift) a heightmap of our terrain around the aircraft.");
            WindWindowResolution = config.Bind("Wind", "WindowResolution", 512,
                new ConfigDescription("Samples per side of the slope-wind heightmap window.", new AcceptableValueList<int>(128, 256, 512, 1024)));
            WindWindowSpacing = config.Bind("Wind", "WindowSpacing", 128f,
                new ConfigDescription("Metres between slope-wind heightmap samples.", new AcceptableValueRange<float>(30f, 512f)));
            WindRecenterKm = config.Bind("Wind", "RecenterKm", 8f,
                "The slope-wind window is rebuilt around the aircraft after it moves this far from the window's centre.");
            ThermalProbe = config.Bind("Wind", "ThermalProbe", true,
                "P3: puts one thermal 3 km north of the spawn and logs how strong it is.");
            ThermalDiameter = config.Bind("Wind", "ThermalDiameter", 300f, "P3 probe thermal: diameter in metres.");
            ThermalCoreStrength = config.Bind("Wind", "ThermalCoreStrength", 10f, "P3 probe thermal: core strength (the game's default is 10).");

            FootprintBakeDelay = config.Bind("Footprint", "BakeDelaySeconds", 8f,
                "In a flight on the default map, wait this long (islands finish loading) before recording where the vanilla islands are.");

            ServerFolder = config.Bind("Server", "Folder", "",
                "Folder of the generator server (run_server.py and its Python, in python\\ or .venv\\). Empty = BepInEx\\TerrainDiffusion\\server, where the " +
                "installer puts it.");
            ServerPort = config.Bind("Server", "Port", 47860,
                "Local port of the generator server (127.0.0.1 only). A server already answering there is used as it is.");
            ServerProfile = config.Bind("Server", "Profile", "auto",
                "VRAM profile of the generator: auto, or a name from server/sp2td/profiles.py. Read when the server starts.");
            ServerCpuPriority = config.Bind("Server", "CpuPriority", "below_normal",
                "Priority of the generator process against the game: below_normal (default), idle or normal. The server never runs on the game's " +
                "main thread, but it shares the CPU cores with it; below normal, the game always wins a busy core. Read when the server starts.");
            ServerCpuThreads = config.Bind("Server", "CpuThreads", 2,
                "Most CPU threads the generator's numeric libraries (NumPy, PyTorch, ONNX Runtime) use at once. 1..16. Read when the server starts.");
            ServerFinishJobs = config.Bind("Server", "FinishJobs", 2,
                "Blocks the server finishes on the CPU (rock relief, rivers, files) at the same time, beside the thread that feeds the GPU, so the GPU " +
                "does not wait for them. 1..8. Read when the server starts.");
            ServerPrecision = config.Bind("Server", "Precision", "fp16",
                "Number format of the terrain networks: fp32 or fp16. fp16 is faster and draws less GPU power, with fewer power peaks; the " +
                "ground moves by a few metres, so worlds are generated again when this changes. Read when a world is opened.");
            ServerMigraphx = config.Bind("Server", "Migraphx", false,
                "Run the detail network on AMD's MIGraphX instead of DirectML (~1.5x faster for that network, a few per cent overall). Needs fp16, an " +
                "RDNA 3 or newer GPU, Windows 11 24H2 or newer and one run of server\\setup.ps1 -Migraphx install; otherwise DirectML is used. " +
                "The ground stays the same within centimetres, but narrow rivers may take another course: change it before making a world, not in the middle " +
                "of one. Worlds with the autoencoder do not use it. Read when the server starts.");
            ServerMapJobs = config.Bind("Server", "MapCpuJobs", 1,
                "Map tiles (key M) the server draws on the CPU at the same time, on its lowest-priority threads. 1..8. Read when the server starts.");
            PregenRadius = config.Bind("Server", "PregenRadius", 2,
                "Blocks (15.4 km each) generated around the start when a world is picked in the menu: 1 = 3x3, 2 = 5x5 (77 km square). 0..16.");
            ServerStartTimeout = config.Bind("Server", "StartTimeoutSeconds", 120f,
                "How long to wait for a started server to answer before giving up (it loads Python and the model first).");
            BlockRequestTimeout = config.Bind("Server", "BlockTimeoutSeconds", 180f,
                "How long a flight waits for one missing block from the server.");
            ShutdownServerOnQuit = config.Bind("Server", "ShutdownOnQuit", true,
                "Stop the server when the game closes. Plugin reloads (F6) never stop it: the next copy reuses it, model already loaded.");

            ViewDistanceKm = config.Bind("Streaming", "ViewDistanceKm", 80f,
                "How far generated ground is shown around the camera, in km.");
            SplitDistancesKm = config.Bind("Streaming", "SplitDistancesKm", "6,20,45",
                "Distances (km) under which a tile is replaced by its 4 finer children: 15 km tiles -> 7.7 km (30 m, with collision), " +
                "31 km -> 15 km (240 m), 61 km -> 31 km (480 m). Smaller = fewer tiles and less detail.");
            FineDistancesKm = config.Bind("Streaming", "FineDistancesKm", "3,1.2",
                "Worlds with TerrainSR: distances (km, the height above the ground counts too) under which a 7.7 km tile (30 m) is replaced by " +
                "3.8 km ones (15 m), and those by 1.9 km ones (7.5 m). Smaller = fewer tiles and less GPU work.");
            FineHoldHeight = config.Bind("Streaming", "FineHoldHeight", 60f,
                "Worlds with TerrainSR: while the aircraft is lower than this (m) over a 30 m tile, that tile is not replaced by finer ones, whose " +
                "ground can be a few metres higher or lower.");
            RiverGround = config.Bind("Streaming", "RiverGround", true,
                "Worlds with TerrainSR: ground of 3.8 m and 1.9 m around the rivers closest to the camera: streams of their real width, falls and " +
                "pools where they are steep, smoother shores. Made by the plugin itself, nothing is generated again.");
            RiverDistancesKm = config.Bind("Streaming", "RiverDistancesKm", "0.9,0.45",
                "Distances (km, the height above the ground counts too) under which a 1.9 km tile with a river (7.5 m) is replaced by 1 km ones " +
                "(3.8 m), and those by 0.5 km ones (1.9 m).");
            MainThreadBudgetMs = config.Bind("Streaming", "MainThreadBudgetMs", 4f,
                "Main-thread time a frame may spend putting tiles in place. One tile always fits; more only while under the budget.");
            PoolPerLevel = config.Bind("Streaming", "PoolPerLevel", 6,
                "Unused tiles kept per detail level for reuse (no new objects while flying).");
            PrefetchSeconds = config.Bind("Streaming", "PrefetchSeconds", 25f,
                "Detailed blocks are asked for where the aircraft will be in this many seconds.");
            MaxParallelPrepares = config.Bind("Streaming", "MaxParallelPrepares", 3,
                "Tiles whose heights and splat are computed at once on worker threads.");
            MaxRequests = config.Bind("Streaming", "MaxRequests", 3,
                "Requests to the generator server in flight at once.");
            KeepBlocksRadius = config.Bind("Streaming", "KeepBlocksRadius", 3,
                "Detailed blocks (1 MB each) kept in memory within this many blocks of the aircraft.");
            FarPixelError = config.Bind("Streaming", "FarPixelError", 12f,
                "Terrain pixel error of the far (no-collision) tiles: higher = fewer triangles in the distance.");
            SkirtDepth = config.Bind("Streaming", "SkirtDepth", 150f,
                "Metres of the vertical strip hanging from each tile edge, hiding the small holes where tiles of different detail meet (0 = off).");
            SkirtColor = config.Bind("Streaming", "SkirtColor", new UnityEngine.Color(0.33f, 0.35f, 0.29f, 1f),
                "Colour of those strips (seen only through the holes, in the distance).");
            SeaFloorClamp = config.Bind("Streaming", "SeaFloorClamp", -200f,
                "Sea floor deeper than this (metres) is raised to it: the ocean hides it, and the tiles keep their height precision.");
            StatsSeconds = config.Bind("Streaming", "StatsSeconds", 15f,
                "Every this many seconds a [STREAM] line sums up tiles, data and main-thread cost. 0 = off.");

            Ground.DetailDistances.Bind();

            OwnTrees = config.Bind("Vegetation", "OwnTrees", false,
                "Test of our own trees (model, pictures and shaders made by the mod, drawn by the mod): some of the broadleaf trees are ours. " +
                "Needs BepInEx/TerrainDiffusion/tdvegetation (built by unity/TdVegetation). Read at the start of a flight.");
            OwnSpecies = config.Bind("Vegetation", "Species", "oak", "Our species (only 'oak' for now).");
            OwnShare = config.Bind("Vegetation", "Share", 0.5f, "Share of the broadleaf trees that are ours (the rest stay the game's, to compare). 0..1.");
            OwnNearMetres = config.Bind("Vegetation", "NearMetres", 60f, "Full model up to this distance (m, for an 18 m tree; bigger trees keep it farther).");
            OwnMiddleMetres = config.Bind("Vegetation", "MiddleMetres", 220f, "Simpler model up to this distance; beyond it, a picture.");
            OwnFadeBand = config.Bind("Vegetation", "FadeBand", 0.15f, "Width of the crossfade between two levels, as a share of the distance. 0.02..0.5.");
            OwnShadowMargin = config.Bind("Vegetation", "ShadowMargin", 40f, "Trees this far (m) outside the view are still drawn, so their shadows reach into it.");
            OwnShadows = config.Bind("Vegetation", "Shadows", true, "Our trees cast shadows.");
            OwnWind = config.Bind("Vegetation", "Wind", 0.3f, "How hard the wind moves our trees. 0..1.");
            OwnWindFrom = config.Bind("Vegetation", "WindFrom", 250f, "Where the wind comes from, degrees from north.");
            OwnSkyLight = config.Bind("Vegetation", "SkyLight", 1f, "Light from the sky on our trees, times the scene's ambient light.");
            OwnTranslucency = config.Bind("Vegetation", "Translucency", 1f, "Sunlight through the leaves.");
            ImpostorFrames = config.Bind("Vegetation", "ImpostorFrames", 8, "Directions along a side of the far picture (8 = 64 directions). 4..16.");
            ImpostorPixels = config.Bind("Vegetation", "ImpostorPixels", 128, "Pixels of each direction of the far picture. 64..512.");
            SlopeSun = config.Bind("Splat", "SlopeSun", 1f,
                "How much a slope's facing changes its climate: slopes facing the sun are warmer and drier (higher tree line, drier grass), the others colder " +
                "(snow stays, more conifers). 0 = off, 1 = about -3..+2 C on steep slopes. 0..2.");
            GroundSheen = config.Bind("Look", "GroundSheen", 0.5f,
                "Our ground's smoothness against the game's (1). Lower takes away the shine of the sky on the ground seen at a low angle, " +
                "which stays even in the shade. Snow keeps its own. Read at the start of a flight. 0..1.");
            ForestFloorSheen = config.Bind("Look", "ForestFloorSheen", 0f,
                "The same for the forest floor texture, which is painted where trees stand. 0..1.");
            ForestFloorShade = config.Bind("Look", "ForestFloorShade", 0.7f,
                "Light from the sky on the forest floor texture (its ambient occlusion), against the game's (1): under the trees the sky is mostly hidden. 0.2..1.");
            SheenTextureSize = config.Bind("Look", "SheenTextureSize", 2048,
                "Size of our copy of the ground's smoothness pictures (made once a session at the start of a flight). 512, 1024 or 2048.");
            Biomes = config.Bind("Splat", "Biomes", true,
                "The ground's textures follow the world's climate (forest floor, green or dry grass, desert, tundra, permanent snow). Off = only height " +
                "and slope. Takes effect on ground drawn from then on.");
            AirportsEnabled = config.Bind("Airports", "Enabled", true,
                "Runways, buildings and lights on the ground the generator levelled for airports. How many airports a world has is set in the world itself.");
            AirportBuildingsKm = config.Bind("Airports", "BuildingsKm", 8f,
                new ConfigDescription("An airport's buildings are there when you are this close (km). Runways show wherever the ground is drawn at 30 m or finer.",
                    new AcceptableValueRange<float>(1f, 25f)));
            AirportLightsKm = config.Bind("Airports", "LightsKm", 15f,
                new ConfigDescription("Runway lights and beacons are seen from this far after dark (km).", new AcceptableValueRange<float>(1f, 50f)));
            TreeClearance = config.Bind("Airports", "TreeClearance", 1f,
                "Trees near an airfield stay under the surfaces real ones keep free (approach, take-off and sides, by the kind of airfield). 1 = as real ones; more = lower trees; 0 = only its level ground is free. 0..3. Read as the trees are planted.");
            AirportPixelError = config.Bind("Airports", "GroundError", 0.1f,
                new ConfigDescription("How far off (screen pixels) the ground around an airport may be drawn. Larger = a little lighter, but grass may cover " +
                    "parts of a runway.", new AcceptableValueRange<float>(0.02f, 5f)));
            RoadsEnabled = config.Bind("Roads", "Enabled", true,
                "Roads between the towns and villages, on the ground the generator levelled for them. How many a world has is set in the world itself.");
            RoadsKm = config.Bind("Roads", "RadiusKm", 6f,
                new ConfigDescription("Roads are there when you are this close (km), and only where the ground is drawn at 30 m or finer.",
                    new AcceptableValueRange<float>(1f, 15f)));
            RoadPixelError = config.Bind("Roads", "GroundError", 0.5f,
                new ConfigDescription("How far off (screen pixels) the ground around roads may be drawn. Larger = lighter, but the ground may cover parts of a " +
                    "road.", new AcceptableValueRange<float>(0.02f, 5f)));
            TunnelsEnabled = config.Bind("Roads", "Tunnels", true,
                "Tunnels where a road goes through a mountain, with the ground opened at their ends. Off = such roads end at the mountain.");
            BuildingsEnabled = config.Bind("Buildings", "Enabled", true,
                "Houses and other buildings of the villages and cities. How many villages a world has is set in the world itself.");
            BuildingsKm = config.Bind("Buildings", "RadiusKm", 6f,
                new ConfigDescription("Buildings are there when you are this close (km), and only where the ground is drawn at 30 m or finer. Farther than NearKm " +
                    "they are plain shapes without windows, and nothing collides with them.", new AcceptableValueRange<float>(1f, 15f)));
            BuildingsNearKm = config.Bind("Buildings", "NearKm", 1.5f,
                new ConfigDescription("Buildings closer than this (km) have windows, doors, shadows and collision.", new AcceptableValueRange<float>(0.5f, 6f)));
            PiecesEnabled = config.Bind("Buildings", "Pieces", true,
                "The game's own models in the villages and cities: petrol stations, factories, cranes, silos, chimneys. Off = their places stay empty.");
            PieceDetail = config.Bind("Buildings", "PieceDetail", 1f,
                new ConfigDescription("How far those models are seen, times the usual distance (some 90 times their size, 0.7 km at least).", new AcceptableValueRange<float>(0.2f, 3f)));
            SiteKm = config.Bind("Buildings", "SiteKm", 20f,
                new ConfigDescription("The large models of power plants, wind farms, refineries and ports, and dams, are seen from this far at most (km). Each one is there " +
                    "as far as its size asks: a cooling tower or a wind turbine at 16 km, a hall at 3 to 8.", new AcceptableValueRange<float>(2f, 40f)));
            SmokeEnabled = config.Bind("Buildings", "Smoke", true, "Smoke over some chimneys, carried by the wind.");
            SmokeKm = config.Bind("Buildings", "SmokeKm", 1.5f,
                new ConfigDescription("Chimneys smoke when you are this close (km); tall ones two to five times as far, cooling towers ten times.", new AcceptableValueRange<float>(0.2f, 5f)));
            StreetsEnabled = config.Bind("Streets", "Posts", true, "Lamp posts in the cities, wooden poles with wires in the villages.");
            StreetsKm = config.Bind("Streets", "PostsKm", 1.2f,
                new ConfigDescription("Posts and wires are there when you are this close (km).", new AcceptableValueRange<float>(0.2f, 5f)));
            LightsEnabled = config.Bind("Streets", "Lights", true, "Street lamps and lit windows after dark.");
            LightsKm = config.Bind("Streets", "LightsKm", 6f,
                new ConfigDescription("The lights of villages and cities are seen from this far (km), not farther than their roads and buildings are there.", new AcceptableValueRange<float>(0.5f, 15f)));
            LightsBright = config.Bind("Streets", "LightOnGround", 1f,
                new ConfigDescription("How bright the ground under the lamps is. 0 = only the lamps glow.", new AcceptableValueRange<float>(0f, 3f)));
            FarmsEnabled = config.Bind("Farms", "Enabled", true,
                "Fields, vineyards, orchards and pastures along the roads. How much of the land is farmed is set in the world itself.");
            FarmsKm = config.Bind("Farms", "RadiusKm", 6f,
                new ConfigDescription("Fields are drawn sharply when you are this close (km), and only where the ground is drawn at 30 m or finer; farther away they are " +
                    "only colours of the ground.", new AcceptableValueRange<float>(1f, 15f)));
            AirportStartLocations = config.Bind("Airports", "StartLocations", 12,
                new ConfigDescription("Procedural-only worlds: this many airports nearest to the start are in the game's list of locations.", new AcceptableValueRange<int>(0, 60)));

            TreesEnabled = config.Bind("Trees", "Enabled", true,
                "The game's own trees on the generated ground, where the climate lets them grow. Without collisions for now.");
            TreeDistanceKm = config.Bind("Trees", "DistanceKm", 3f, "How far trees are planted and drawn (km). 0.5..10.");
            TreesPerHectare = config.Bind("Trees", "PerHectare", 40f, "Trees on a hectare (100 x 100 m) of closed wood. 1..400.");
            TreeUpdateSeconds = config.Bind("Trees", "UpdateSeconds", 1f,
                "While flying, the list of trees is handed to the graphics card at most this often (a few milliseconds each time).");
            GroundCover = config.Bind("Trees", "GroundCover", true, "Grass, reeds and flowers near the camera, where the climate lets grass grow.");
            CoverKm = config.Bind("Trees", "GroundCoverKm", 0.3f, "How far grass and flowers are drawn (km). 0.1..1. Read at the start of a flight.");
            CoverPerM2 = config.Bind("Trees", "GroundCoverPerM2", 0.35f, "Tufts on a square metre of all-grass ground. 0.02..3.");
            TreeWorkers = config.Bind("Trees", "Workers", 2, "Squares of 480 m planted at once on worker threads. 1..8.");
            SnowLine = config.Bind("Splat", "SnowLine", 2400f, "Height (m) above which flat ground is snow, where the climate is not used or known.");
            RockSlope = config.Bind("Splat", "RockSlope", 0.45f, "Slope (rise over run) where the soil turns to rock, on dry or frozen ground (0.45 = 24 degrees).");
            RockSlopeGreen = config.Bind("Splat", "RockSlopeGreen", 0.7f, "The same on humid, green ground, where roots hold the soil (0.7 = 35 degrees).");
            ShaderSnow = config.Bind("Splat", "ShaderSnow", true,
                "Where the climate has snow that never melts, the game's own snow is drawn too: it blends with the rock pixel by pixel. Off = only painted snow. " +
                "Takes effect on ground drawn from then on.");
            CliffSlope = config.Bind("Splat", "CliffSlope", 0.8f, "Slope where rock turns to cliff.");
            BeachHeight = config.Bind("Splat", "BeachHeight", 4f, "Height (m) up to which the coast is sand.");
            AlphamapNear = config.Bind("Splat", "AlphamapNear", 128, "Splat texels per edge of a 7.7 km tile (128 = 60 m).");
            AlphamapFar = config.Bind("Splat", "AlphamapFar", 32, "Splat texels per edge of the far tiles.");

            // The lake itself (its size is the world's "Lake size") is made by the generator; these only hide the generated lake bed under
            // the vanilla islands' own terrain.
            HybridReservedDepth = config.Bind("Vanilla + procedural", "ReservedDepth", -800f,
                "Under the vanilla islands' own area the generated ground is pushed this deep (below their sea floor).");
            HybridFalloffKm = config.Bind("Vanilla + procedural", "FalloffKm", 3f,
                new ConfigDescription("Width of the slope from that depth up to the generated lake bed, outside the vanilla area.",
                    new AcceptableValueRange<float>(0.1f, 20f)));
            HybridRegisterWaitSeconds = config.Bind("Vanilla + procedural", "RegisterWaitSeconds", 60f,
                new ConfigDescription("Our tiles join the game's terrain list only after the vanilla islands did (the slope wind measures its " +
                                      "area on the first terrain it sees); at most this long.", new AcceptableValueRange<float>(0f, 600f)));
            AddonSeaKm = config.Bind("Vanilla + procedural", "AddonSeaKm", 15f,
                new ConfigDescription("Open sea the generator keeps around each add-on island a world keeps (East Island, Classic Islands).",
                    new AcceptableValueRange<float>(2f, 100f)));
            ClassicIslandHalfKm = config.Bind("Vanilla + procedural", "ClassicIslandHalfKm", 10f,
                new ConfigDescription("Half-width of the square reserved for a Classic Islands island around its CenterX / CenterZ.",
                    new AcceptableValueRange<float>(2f, 50f)));
            HybridWindKeepVanillaKm = config.Bind("Vanilla + procedural", "WindKeepVanillaKm", 20f,
                "Within this distance of the vanilla area the game's own slope-wind map (the islands) is kept; farther out ours is used.");

            ReliefFromTectonics = config.Bind("Generator", "ReliefFromTectonics", 1f,
                new ConfigDescription("How much the tectonic setting decides how rugged the land is (the coarse model's relief channel): " +
                    "0 = the model's own guess from the elevation alone; 1 = the Earth's factors (foothills over a subduction zone up to 4x " +
                    "as rugged, old interiors far from any plate border ~0.8x); 2 = twice as strong. Changing it regenerates the terrain.",
                    new AcceptableValueRange<float>(0f, 2f)));
            ElevationConditioningNoise = config.Bind("Generator", "ElevationConditioningNoise", 0.5f,
                new ConfigDescription("Noise the coarse model sees on the tectonic elevation map (its conditioning SNR setting for that " +
                    "channel; 0.5 = the model's own default). Lower = the terrain follows the tectonic map (Model input on the map) more " +
                    "closely; higher = the model makes up more of its own. Changing it regenerates the terrain.",
                    new AcceptableValueRange<float>(0.02f, 2f)));
            MapEnabled = config.Bind("Map", "Enabled", true, "The world map in flight (satellite view and tectonic plates of the generated world).");
            MapKey = config.Bind("Map", "Key", "M", "Key that opens and closes the map (a name of the Input System's Key enum: M, Tab, F7...).");
            MapStartMetresPerPixel = config.Bind("Map", "StartMetresPerPixel", 60f,
                new ConfigDescription("Zoom the map opens at the first time, in metres per screen pixel.", new AcceptableValueRange<float>(4f, 100000f)));
            MapDetailBias = config.Bind("Map", "DetailBias", 0.5f,
                new ConfigDescription("Which detail level a zoom asks for: lower = sharper tiles but more of them to generate (0.5 = nearest level).",
                    new AcceptableValueRange<float>(-1f, 2f)));
            MapZoomStep = config.Bind("Map", "ZoomStep", 1.3f,
                new ConfigDescription("Zoom factor of one wheel step.", new AcceptableValueRange<float>(1.05f, 4f)));
            MapMaxRequests = config.Bind("Map", "MaxRequests", 3,
                new ConfigDescription("Map tiles asked from the server at once.", new AcceptableValueRange<int>(1, 16)));
            MapUploadsPerFrame = config.Bind("Map", "UploadsPerFrame", 4,
                new ConfigDescription("Map tiles turned into textures per frame (about 0.2 ms each, main thread).", new AcceptableValueRange<int>(1, 32)));
            MapCachedTiles = config.Bind("Map", "CachedTiles", 400,
                new ConfigDescription("Map tiles kept in memory (192 KB each).", new AcceptableValueRange<int>(64, 4000)));
            MapPollSeconds = config.Bind("Map", "PollSeconds", 1.5f,
                "A tile that is not final yet is asked for again this often (a cheap 'nothing new' answer unless the world's map moved on).");
            MapRefreshSeconds = config.Bind("Map", "RefreshSeconds", 8f,
                "A tile that is not final is rendered again at least this often, so the data it waits for is queued again if it was dropped.");
            MapRequestTimeout = config.Bind("Map", "RequestTimeout", 30f, "Seconds a map tile request may take.");
        }
    }
}
