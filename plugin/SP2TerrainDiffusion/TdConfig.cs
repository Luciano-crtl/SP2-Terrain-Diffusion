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

        // ---- Spawn ----
        public static ConfigEntry<float> SpawnGuardRadius;
        public static ConfigEntry<float> AirStartAltitude;
        public static ConfigEntry<float> AirStartSpeed;

        // ---- Look ----
        public static ConfigEntry<string> PaintLayerKeyword;
        public static ConfigEntry<bool> CopyTerrainSpecificMaps;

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
        public static ConfigEntry<int> PregenRadius;
        public static ConfigEntry<float> ServerStartTimeout;
        public static ConfigEntry<float> BlockRequestTimeout;
        public static ConfigEntry<bool> ShutdownServerOnQuit;

        // ---- Generated ground (P4: the area around the spawn) ----
        public static ConfigEntry<int> GroundGridRadius;
        public static ConfigEntry<float> GroundTileSize;
        public static ConfigEntry<int> GroundHeightmapResolution;
        public static ConfigEntry<float> SeaFloorClamp;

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

            ServerFolder = config.Bind("Server", "Folder", @"C:\Users\lucia\source\repos\SP2-ProceduralMap-Mod\server",
                "Folder of the generator server (run_server.py and its .venv). Started with .venv\\Scripts\\python.exe when a procedural world is picked or flown.");
            ServerPort = config.Bind("Server", "Port", 47860,
                "Local port of the generator server (127.0.0.1 only). A server already answering there is used as it is.");
            ServerProfile = config.Bind("Server", "Profile", "auto",
                "VRAM profile of the generator: auto, or a name from server/sp2td/profiles.py. Read when the server starts.");
            PregenRadius = config.Bind("Server", "PregenRadius", 2,
                "Blocks (15.4 km each) generated around the start when a world is picked in the menu: 1 = 3x3, 2 = 5x5 (77 km square). 0..16.");
            ServerStartTimeout = config.Bind("Server", "StartTimeoutSeconds", 120f,
                "How long to wait for a started server to answer before giving up (it loads Python and the model first).");
            BlockRequestTimeout = config.Bind("Server", "BlockTimeoutSeconds", 180f,
                "How long a flight waits for one missing block from the server.");
            ShutdownServerOnQuit = config.Bind("Server", "ShutdownOnQuit", true,
                "Stop the server when the game closes. Plugin reloads (F6) never stop it: the next copy reuses it, model already loaded.");

            GroundGridRadius = config.Bind("Generated ground", "GridRadius", 2,
                "P4: tiles built around the spawn in each direction (2 = 5x5 tiles). Streaming while flying comes in P5.");
            GroundTileSize = config.Bind("Generated ground", "TileSize", 2000f,
                "Edge of one terrain tile in metres. Tiles sit on a fixed world grid.");
            GroundHeightmapResolution = config.Bind("Generated ground", "HeightmapResolution", 513,
                "Heightmap samples per tile edge (2^n + 1). The generator's data is 30 m apart; more samples only smooth it.");
            SeaFloorClamp = config.Bind("Generated ground", "SeaFloorClamp", -200f,
                "Sea floor deeper than this (metres) is raised to it: the ocean hides it, and the tiles keep their height precision.");
        }
    }
}
