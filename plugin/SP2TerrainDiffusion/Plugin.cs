using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Backend;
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
    // player create, edit, pick and delete worlds. P3: "Procedural only" worlds get their own map (Ground/TdFlight). P4: a local Python
    // server (Backend/) generates the world's blocks; the menu pre-generates them and the flight starts on them. See CLAUDE.md.
    [BepInPlugin(PluginGuid, PluginName, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.luciano.sp2terraindiffusion";
        public const string PluginName = "SP2 Terrain Diffusion";
        public const string Version = "0.9.2.2";

        internal static ManualLogSource Logger_;
        internal static Plugin Instance;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> ShowWorldLabel;
        internal static ConfigEntry<string> DataFolder;
        internal static ConfigEntry<bool> VerboseLog;
        internal static ConfigEntry<float> PerfLogSeconds;

        private bool updateFailureLogged;
        private bool active;
        private float attachAt = -1f;   // when to look for a flight menu that was built before this copy was loaded

        // [PERF]: what the plugin's own Update costs, next to the frame time, so a slowdown can be pinned on it or cleared.
        private long perfTicks, perfWorstTicks;
        private int perfFrames;
        private float perfFrameTime, perfWorstFrame, perfNextLog = -1f;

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
            PerfLogSeconds = Config.Bind("Debug", "PerfLogSeconds", 30f,
                "Every this many seconds, a [PERF] line says what the mod's own per-frame work cost, next to the frame time. 0 = off.");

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
            attachAt = UnityEngine.Time.unscaledTime + 1f;

            Log.Info("[TD] " + PluginName + " " + Version + " loaded. Worlds folder: " + WorldStore.WorldsFolder +
                     ". Current world: " + WorldStore.CurrentDisplayName());
        }

        private void Update()
        {
            if (!active) return;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                MainMenuButton.Tick();
                if (attachAt > 0f && UnityEngine.Time.unscaledTime >= attachAt)
                {
                    attachAt = -1f;
                    FlightPanel.AttachToExistingMenus();
                }
                WorldSession.Tick();
                ServerProcess.Tick();
                Pregen.Tick();
                TdFlight.Tick();
                WindHeightmapFeeder.FlushRetired(false);
                VanillaFootprint.Tick();
                WorldMap.MapOverlay.Tick();
                Diagnostics.AutoTest.Tick();
            }
            catch (Exception e)
            {
                if (!updateFailureLogged)
                {
                    updateFailureLogged = true;
                    Log.Error("[TD] update failed (said once): " + e);
                }
            }
            MeasureUpdate(System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }

        private void MeasureUpdate(long ticks)
        {
            float every = PerfLogSeconds.Value;
            if (every <= 0f) return;
            float now = UnityEngine.Time.unscaledTime;
            float frame = UnityEngine.Time.unscaledDeltaTime;
            perfTicks += ticks;
            if (ticks > perfWorstTicks) perfWorstTicks = ticks;
            perfFrames++;
            perfFrameTime += frame;
            if (frame > perfWorstFrame) perfWorstFrame = frame;
            if (perfNextLog < 0f) perfNextLog = now + every;
            if (now < perfNextLog || perfFrames == 0) return;

            double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            float avgFrameMs = perfFrameTime / perfFrames * 1000f;
            Log.Info("[PERF] own Update: average " + (perfTicks * toMs / perfFrames).ToString("0.000") + " ms a frame, worst " +
                     (perfWorstTicks * toMs).ToString("0.00") + " ms, over " + perfFrames + " frames in '" +
                     UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'; frame " + avgFrameMs.ToString("0.0") + " ms on average (" +
                     (avgFrameMs > 0f ? 1000f / avgFrameMs : 0f).ToString("0") + " FPS), worst " + (perfWorstFrame * 1000f).ToString("0") + " ms");
            perfTicks = perfWorstTicks = 0;
            perfFrames = 0;
            perfFrameTime = perfWorstFrame = 0f;
            perfNextLog = now + every;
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
            Step("flight panel", FlightPanel.Shutdown);
            Step("map", WorldMap.MapOverlay.Shutdown);
            Step("menu", MainMenuButton.Shutdown);
            Step("pregen", Pregen.Shutdown);
            Step("server", ServerProcess.Unhook);   // the server keeps running for the next copy (F6)
            Step("flight", () => TdFlight.End("plugin unloaded"));
            Step("wind", () => WindHeightmapFeeder.FlushRetired(true));
            Step("addons", AddonSwitch.RestoreAll);
            int removed = 0;
            Step("patches", () => removed = Patcher.Remove());
            Log.Info("[TD] unloaded: " + removed + " patches removed");
        }
    }
}
