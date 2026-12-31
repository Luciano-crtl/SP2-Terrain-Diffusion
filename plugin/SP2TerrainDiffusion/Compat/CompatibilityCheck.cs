using System;
using System.Linq;
using System.Reflection;

namespace SP2TerrainDiffusion.Compat
{
    // The game changes between updates (a member can vanish or change type, and code compiled against the old one then dies only when it
    // runs). This looks, by reflection, at everything the mod uses by name (Harmony targets, private fields) and writes [COMPAT] lines to
    // the log: ask for them in any report after a game update.
    internal static class CompatibilityCheck
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static int checkedCount;

        public static int Missing { get; private set; }

        public static void Run()
        {
            Missing = 0;
            checkedCount = 0;
            try
            {
                Assembly game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Game");
                if (game == null)
                {
                    Fail("the game's assembly (Game) is not loaded");
                    return;
                }

                // Main menu: our WORLDS card goes into its fly dialog; the fly buttons tell solo from multiplayer.
                Type menu = Find(game, "Assets.Scripts.Scenes.MainMenu.MainMenuUIScript");
                MethodNamed(menu, "Start");
                Field(menu, "_context", "Jundroo.Juicy.WidgetContext");
                MethodNamed(menu, "OnCloseFlyDialogClicked");
                MethodNamed(menu, "OnFlySoloClicked");
                MethodNamed(menu, "OnJoinServerClicked");
                MethodNamed(menu, "OnCreateServerClicked");
                MethodNamed(menu, "OnServerBrowserClicked");

                // Scene flow: which map the flight scene loads is decided just before the game copies its name.
                Type scenes = Find(game, "Assets.Scripts.Scenes.SceneManager");
                Method(scenes, "OnSceneLoading", typeof(string));
                MethodNamed(scenes, "LoadFlight");
                Type main = Find(game, "Assets.Scripts.Game");
                Property(main, "Instance");
                Property(main, "CurrentMap");
                Property(main, "CurrentLevel");
                Property(main, "SceneManager");
                Property(main, "UserInterface");
                Find(game, "Assets.Scripts.Flight.Maps.MapBase");
                Find(game, "Assets.Scripts.Flight.Maps.DefaultMap");

                // Our dialogs: the game's UI library hands out our XML and our script types.
                Type loader = Find(game, "Jundroo.Juicy.ResourceLoader");
                Method(loader, "LoadXml", typeof(string));
                Method(loader, "GetScriptType", typeof(string));
                Type userInterface = Find(game, "Assets.Scripts.UI.UserInterface");
                MethodNamed(userInterface, "CreateDialog");
                MethodNamed(userInterface, "CreateMessageDialog");
                Find(game, "Assets.Scripts.UI.PanelDialogScript");
                Find(game, "Jundroo.Juicy.WidgetContext");

                // The flight panel: its button goes into the flight menu.
                MethodNamed(Find(game, "Assets.Scripts.Flight.UI.Panels.MenuPanelScript"), "OnWidgetInitialized");

                // Procedural map: the level the game falls back to, the map's start locations.
                Property(main, "LevelDatabase");
                Property(main, "Settings");
                Type locations = Find(game, "Assets.Scripts.Settings.LocationSettings");
                Type startData = Find(game, "Assets.Scripts.Flight.StartLocations.StartLocationData");
                if (startData != null) Method(locations, "RegisterDefaultLocation", typeof(string), startData);
                Method(locations, "GetAvailableLocations", typeof(string));
                Type levelBase = Find(game, "Assets.Scripts.Levels.LevelBase");
                Field(levelBase, "AllowAutopilot", "System.Boolean");
                Field(levelBase, "AutoPilotDisablesSomeAchievements", "System.Boolean");
                Find(game, "Assets.Scripts.Levels.LevelSandboxScript");

                // Terrain: the spawn guard's target, the game's terrain list, the floating origin.
                Type position = Find(game, "Assets.Scripts.Flight.PositionUtility");
                MethodNamed(position, "PositionAtLocationInternal");
                // The map's teleport.
                Type startLocation = Find(game, "Assets.Scripts.Flight.StartLocations.StartLocation");
                if (startLocation != null) Method(position, "TeleportPlayer", startLocation);
                Type proximity = Find(game, "Assets.Scripts.Flight.Proximity.ProximityLoader");
                Property(proximity, "Terrains");
                FieldAny(proximity, "_proximityLoadedObjects");
                // P5: raised for our tiles so the AI refreshes its height summary of a reused terrain.
                FieldAny(proximity, "TerrainProximityLoaded");
                FieldAny(proximity, "TerrainProximityUnloaded");
                Property(Find(game, "Assets.Scripts.Flight.Proximity.ProximityLoadedObject"), "Terrains");
                Property(Find(game, "Assets.Scripts.Flight.FloatingOriginScript"), "Instance");
                Property(Find(game, "Assets.Scripts.GameWorld"), "FloatingOriginOffset");
                MethodNamed(Find(game, "JBooth.MicroSplat.MicroSplatTerrain"), "Sync");
                MethodNamed(Find(game, "JBooth.MicroSplat.MicroSplatTerrain"), "add_OnMaterialSync");

                // Trees (P15): the game's instancer, compiled against.
                Type instancer = Find(game, "GPUInstancerPro.GPUICoreAPI");
                MethodNamed(instancer, "RegisterRenderer");
                MethodNamed(instancer, "SetTransformBufferData");
                MethodNamed(instancer, "SetInstanceCount");
                MethodNamed(instancer, "DisposeRenderer");
                MethodNamed(Find(game, "GPUInstancerPro.GPUITransformBufferUtility"), "ApplyMatrixOffsetToTransforms");
                MethodNamed(Find(game, "GPUInstancerPro.TerrainModule.GPUITreeManager"), "GetPrototype");

                // Civilization (C2): the game's buildings away from their islands, their doors, and its building maker.
                Type trigger = Find(game, "Assets.Scripts.Flight.WorldObjects.Structures.NetworkTriggerStateScript");
                FieldAny(trigger, "_targets");
                Field(trigger, "_closeDelay", "System.Single");
                Type building = Find(game, "Assets.Scripts.Environment.BuildingScript");
                Field(building, "_buildingStyle", "Assets.Scripts.Environment.BuildingStyle");
                Field(building, "_root", "UnityEngine.Transform");
                foreach (string f in new[] { "_numFloors", "_numColumnsX", "_numColumnsZ" }) Field(building, f, "System.Int32");
                foreach (string f in new[] { "_windowsFront", "_windowsRight", "_windowsBack", "_windowsLeft" }) Field(building, f, "System.Boolean");

                // Wind: the slope-wind heightmap we replace, thermals, and the query used by the probes.
                Type heightmap = Find(game, "Assets.Scripts.Environment.Wind.WindHeightmapSource");
                FieldAny(heightmap, "<HeightmapData>k__BackingField");
                FieldAny(heightmap, "<MipLevels>k__BackingField");
                Field(heightmap, "_worldOrigin", "UnityEngine.Vector2");
                Field(heightmap, "_worldSize", "UnityEngine.Vector2");
                Field(heightmap, "_hasCalculatedDimensions", "System.Boolean");
                Field(heightmap, "_maxMipLevels", "System.Int32");
                Type zone = Find(game, "Assets.Scripts.Environment.Wind.WindZoneVolume");
                Field(zone, "_type", "Assets.Scripts.Environment.Wind.WindZoneType");
                Field(zone, "_shape", "Assets.Scripts.Environment.Wind.WindZoneShape");
                Field(zone, "_thermalCoreStrength", "System.Single");
                Method(Find(game, "Assets.Scripts.Environment.Wind.WindQueryManager"), "QueryWindVelocity", typeof(UnityEngine.Vector3));

                // P7 water: Crest's level input is given its mode and data by reflection (the rest is its public API, compiled against).
                Type lodInput = Find(game, "WaveHarmonic.Crest.LodInput");
                Field(lodInput, "_Mode", "WaveHarmonic.Crest.LodInputMode");
                Field(lodInput, "_Data", "WaveHarmonic.Crest.LodInputData");
                Field(Find(game, "WaveHarmonic.Crest.LodInputData"), "_Input", "WaveHarmonic.Crest.LodInput");
                Type levelInput = Find(game, "WaveHarmonic.Crest.LevelLodInput");
                Property(levelInput, "OverrideHeight");
                Property(levelInput, "HeightRange");
                Property(Find(game, "WaveHarmonic.Crest.LevelTextureLodInputData"), "Texture");
                Type waterRenderer = Find(game, "WaveHarmonic.Crest.WaterRenderer");
                Property(waterRenderer, "Instance");
                Property(waterRenderer, "LevelLod");
                Property(waterRenderer, "SeaLevel");
                Property(waterRenderer, "AnimatedWavesLod");
                Property(waterRenderer, "DepthLod");
                Property(waterRenderer, "FlowLod");
                Property(waterRenderer, "FoamLod");
                Property(Find(game, "WaveHarmonic.Crest.DirectionalTextureLodInputData"), "NegativeValues");
                Find(game, "WaveHarmonic.Crest.FlowLodInput");
                Find(game, "WaveHarmonic.Crest.FlowTextureLodInputData");
                Find(game, "WaveHarmonic.Crest.FoamLodInput");
                Find(game, "WaveHarmonic.Crest.FoamTextureLodInputData");
                Property(Find(game, "WaveHarmonic.Crest.DepthLod"), "IncludeTerrainHeight");
                Property(Find(game, "WaveHarmonic.Crest.Lod"), "TextureFormatMode");
                Property(Find(game, "WaveHarmonic.Crest.FoamLod"), "Settings");
                Property(Find(game, "WaveHarmonic.Crest.FoamLodSettings"), "ShorelineFoamMaximumDepth");
                Property(Find(game, "WaveHarmonic.Crest.FoamLodSettings"), "ShorelineFoamStrength");
            }
            catch (Exception e)
            {
                Fail("the check itself failed: " + e.Message);
            }

            if (Missing == 0) Log.Info("[COMPAT] " + checkedCount + "/" + checkedCount + " members found");
            else Log.Warn("[COMPAT] " + Missing + " of " + checkedCount + " member(s) missing: the mod may not work with this version of the game");
        }

        private static Type Find(Assembly game, string name)
        {
            checkedCount++;
            Type type = game.GetType(name);
            if (type == null)
            {
                // Not in the game's own assembly (the UI library and some helpers live in others).
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    type = assembly.GetType(name);
                    if (type != null) break;
                }
            }
            if (type == null) Fail("type " + name);
            return type;
        }

        // Any overload with that name (for methods with several, or generic ones).
        private static void MethodNamed(Type type, string name)
        {
            if (type == null) return;
            checkedCount++;
            if (!type.GetMethods(Any).Any(m => m.Name == name)) Fail("method " + type.Name + "." + name);
        }

        private static void Method(Type type, string name, params Type[] parameters)
        {
            if (type == null) return;
            checkedCount++;
            if (type.GetMethod(name, Any, null, parameters, null) == null) Fail("method " + type.Name + "." + name);
        }

        private static void Property(Type type, string name)
        {
            if (type == null) return;
            checkedCount++;
            for (Type t = type; t != null; t = t.BaseType)   // static ones of a base class are not found from the class itself
                if (t.GetProperty(name, Any | BindingFlags.DeclaredOnly) != null) return;
            Fail("property " + type.Name + "." + name);
        }

        private static void Field(Type type, string name, string fieldTypeName)
        {
            if (type == null) return;
            checkedCount++;
            FieldInfo field = type.GetField(name, Any);
            if (field == null) Fail("field " + type.Name + "." + name);
            else if (field.FieldType.FullName != fieldTypeName) Fail("field " + type.Name + "." + name + " is a " + field.FieldType.FullName);
        }

        // A field of any type (generic types have unwieldy full names).
        private static void FieldAny(Type type, string name)
        {
            if (type == null) return;
            checkedCount++;
            if (type.GetField(name, Any) == null) Fail("field " + type.Name + "." + name);
        }

        private static void Fail(string what)
        {
            Missing++;
            Log.Warn("[COMPAT] missing: " + what);
        }
    }
}
