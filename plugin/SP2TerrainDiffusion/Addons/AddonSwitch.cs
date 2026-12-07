using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Addons
{
    // Switches the island mods on or off for one flight, as the world asks (unchecked add-ons are off; Classic Islands are always off in
    // a procedural-only world, since they only exist on the default map). Vanilla restores what the player had.
    // Only in memory: the island mods' config files are never written (SaveOnConfigSet is held off while the value changes).
    //   East Island      static bool EastIsland.Cfg.Enabled (read every half second; its config entry is only read at start)
    //   Classic Islands  config entry [Island] Enabled (read when the flight starts)
    internal static class AddonSwitch
    {
        private sealed class Original
        {
            public bool Value;
            public Action<bool> Set;
            public string Name;
        }

        // guid -> what the player had before we touched it
        private static readonly Dictionary<string, Original> originals = new Dictionary<string, Original>();

        // world == null: Vanilla (or multiplayer).
        public static void ApplyFor(WorldDefinition world)
        {
            foreach (AddonInfo addon in AddonRegistry.Installed)
            {
                try
                {
                    Original original = Remember(addon);
                    if (original == null) continue;
                    bool on = world == null
                        ? original.Value
                        : world.Addons.Contains(addon.Guid) && !(world.Mode == WorldMode.ProceduralOnly && addon.Family == "Classic Islands");
                    original.Set(on);
                    if (world != null || on != original.Value)
                        Log.Info("[ADDON] " + addon.Name + ": Enabled=" + (on ? "true" : "false") + (world != null ? " for this world" : " (restored)"));
                }
                catch (Exception e)
                {
                    Log.Warn("[ADDON] couldn't switch " + addon.Name + ": " + e.Message);
                }
            }
        }

        // The plugin is unloading: give the island mods back what the player had.
        public static void RestoreAll()
        {
            foreach (KeyValuePair<string, Original> pair in originals)
            {
                try
                {
                    pair.Value.Set(pair.Value.Value);
                }
                catch (Exception e)
                {
                    Log.Warn("[ADDON] couldn't restore " + pair.Value.Name + ": " + e.Message);
                }
            }
            originals.Clear();
        }

        private static Original Remember(AddonInfo addon)
        {
            Original original;
            if (originals.TryGetValue(addon.Guid, out original)) return original;

            BaseUnityPlugin plugin = FindPlugin(addon.Guid);
            if (plugin == null)
            {
                Log.Warn("[ADDON] " + addon.Name + " is detected but its plugin object was not found: left as it is");
                return null;
            }

            if (addon.Family == "East Island")
            {
                Type cfg = plugin.GetType().Assembly.GetType("EastIsland.Cfg");
                FieldInfo field = cfg != null ? cfg.GetField("Enabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                if (field == null || field.FieldType != typeof(bool))
                {
                    Log.Warn("[ADDON] " + addon.Name + ": EastIsland.Cfg.Enabled not found (another version?): left as it is");
                    return null;
                }
                original = new Original { Name = addon.Name, Value = (bool)field.GetValue(null), Set = v => field.SetValue(null, v) };
            }
            else
            {
                ConfigFile config = plugin.Config;
                ConfigDefinition key = new ConfigDefinition("Island", "Enabled");
                ConfigEntry<bool> entry = config.ContainsKey(key) ? config[key] as ConfigEntry<bool> : null;
                if (entry == null)
                {
                    Log.Warn("[ADDON] " + addon.Name + ": config entry [Island] Enabled not found: left as it is");
                    return null;
                }
                original = new Original
                {
                    Name = addon.Name,
                    Value = entry.Value,
                    Set = v =>
                    {
                        if (entry.Value == v) return;
                        bool save = config.SaveOnConfigSet;
                        config.SaveOnConfigSet = false;
                        try
                        {
                            entry.Value = v;
                        }
                        finally
                        {
                            config.SaveOnConfigSet = save;
                        }
                    },
                };
            }
            originals[addon.Guid] = original;
            return original;
        }

        // Plugins loaded by BepInEx are in the chainloader's list; ones loaded by ScriptEngine are only scene objects.
        // Called once per flight start, never periodically.
        private static BaseUnityPlugin FindPlugin(string guid)
        {
            PluginInfo info;
            if (Chainloader.PluginInfos.TryGetValue(guid, out info) && info.Instance != null) return info.Instance;
            foreach (BaseUnityPlugin p in UnityEngine.Object.FindObjectsByType<BaseUnityPlugin>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (p != null && GuidOf(p) == guid) return p;
            return null;
        }

        private static string GuidOf(BaseUnityPlugin plugin)
        {
            BepInPlugin meta = plugin.GetType().GetCustomAttributes(typeof(BepInPlugin), false).FirstOrDefault() as BepInPlugin;
            return meta != null ? meta.GUID : null;
        }
    }
}
