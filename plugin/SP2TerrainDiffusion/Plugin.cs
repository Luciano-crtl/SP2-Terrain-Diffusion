using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Compat;
using SP2TerrainDiffusion.Flow;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Wind;
using SP2TerrainDiffusion.Ui;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion
{
    // SP2 Terrain Diffusion: infinite procedural terrain for SimplePlanes 2, generated live by the Terrain Diffusion model.
    // P0/P1: the plugin loads, checks the game members it uses, adds a WORLDS card to the main menu's fly dialog, and lets the
    // player create, edit, pick and delete worlds. P3: "Procedural only" worlds get their own map and fly on a test island
    // (Ground/TdFlight); generation comes later. See CLAUDE.md for the phase plan.
    [BepInPlugin(PluginGuid, PluginName, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.luciano.sp2terraindiffusion";
        public const string PluginName = "SP2 Terrain Diffusion";
        public const string Version = "0.1.0";

        internal static ManualLogSource Logger_;
        internal static Plugin Instance;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> ShowWorldLabel;
        internal static ConfigEntry<string> DataFolder;
        internal static ConfigEntry<bool> VerboseLog;

        private bool updateFailureLogged;
        private bool active;

        private void Awake()
        {
            Logger_ = Logger;
            Instance = this;

            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch. Off = the mod does nothing (no menu card, no terrain). Takes effect on the next game start or F6.");
            ShowWorldLabel = Config.Bind("General", "ShowWorldLabel", true,
                "Shows the world that FLY will load (\"World: <name>\") above the FLY button of the main menu.");
            DataFolder = Config.Bind("Paths", "DataFolder", "",
                "Where worlds and caches are kept. Empty = BepInEx\\TerrainDiffusion.");
            VerboseLog = Config.Bind("Debug", "VerboseLog", false,
                "Writes extra [DBG] lines to the log (UI building, file access). Leave off unless asked for a report.");

            Log.Info("[TD] " + PluginName + " " + Version + " loading (Unity " + UnityEngine.Application.unityVersion +
                     ", game " + UnityEngine.Application.version + ")");

            if (!Enabled.Value)
            {
                Log.Info("[TD] disabled in the config (General/Enabled): nothing is patched");
                return;
            }

            TdConfig.Bind(Config);
            CompatibilityCheck.Run();
            WorldStore.Load();
            Patcher.Apply();
            active = true;

            Log.Info("[TD] " + PluginName + " " + Version + " loaded. Worlds folder: " + WorldStore.WorldsFolder +
                     ". Current world: " + WorldStore.CurrentDisplayName());
        }

        private void Update()
        {
            if (!active) return;
            try
            {
                MainMenuButton.Tick();
                WorldSession.Tick();
                Pregen.Tick();
                TdFlight.Tick();
                WindHeightmapFeeder.FlushRetired(false);
                VanillaFootprint.Tick();
            }
            catch (Exception e)
            {
                if (!updateFailureLogged)
                {
                    updateFailureLogged = true;
                    Log.Error("[TD] update failed (said once): " + e);
                }
            }
        }

        private static void Step(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log.Warn("[TD] shutdown (" + what + "): " + e.Message);
            }
        }

        // The plugin was reloaded (F6) or the game is closing: close our dialogs, take our card out of the menu and remove the
        // patches. Each step on its own, so one failing does not leave the others behind.
        private void OnDestroy()
        {
            if (!active) return;
            active = false;
            Step("dialogs", WorldsUi.Shutdown);
            Step("menu", MainMenuButton.Shutdown);
            Step("pregen", Pregen.Shutdown);
            Step("flight", () => TdFlight.End("plugin unloaded"));
            Step("wind", () => WindHeightmapFeeder.FlushRetired(true));
            Step("addons", AddonSwitch.RestoreAll);
            int removed = 0;
            Step("patches", () => removed = Patcher.Remove());
            Log.Info("[TD] unloaded: " + removed + " patches removed");
        }
    }
}
