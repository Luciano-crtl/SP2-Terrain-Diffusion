using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;

namespace SP2TerrainDiffusion.Addons
{
    public sealed class AddonInfo
    {
        public string Guid;
        public string Name;
        public string Version;
        public string Family;   // "East Island", "Classic Islands"
    }

    // Other mods that put islands into the default map. A world can keep them as add-ons: the generator then leaves ocean around them
    // (P6), and the ones a world does not keep are switched off for that flight (P3).
    // Detection only looks at plugin GUIDs, never at their code.
    internal static class AddonRegistry
    {
        private const string EastIslandGuid = "com.user.sp2.eastisland";
        private const string ClassicIslandsPrefix = "rygar.sp2.island.";

        private static List<AddonInfo> installed;
        private static string lastLogged;

        public static IReadOnlyList<AddonInfo> Installed
        {
            get
            {
                if (installed == null) Refresh();
                return installed;
            }
        }

        public static AddonInfo Find(string guid)
        {
            return Installed.FirstOrDefault(a => a.Guid == guid);
        }

        // Looks again (plugins load one by one, so ours may run before the island mods; the menu calls this when it opens).
        public static void Refresh()
        {
            Dictionary<string, AddonInfo> found = new Dictionary<string, AddonInfo>();

            // Plugins loaded by BepInEx at start.
            try
            {
                foreach (KeyValuePair<string, PluginInfo> pair in Chainloader.PluginInfos)
                {
                    BepInPlugin meta = pair.Value != null ? pair.Value.Metadata : null;
                    if (meta != null) Consider(found, meta);
                }
            }
            catch (Exception e)
            {
                Log.Warn("[ADDON] couldn't read the BepInEx plugin list: " + e.Message);
            }

            // Plugins loaded later by ScriptEngine (BepInEx\scripts) are not in that list: look at the loaded assemblies' plugin classes.
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name;
                if (IsSystemAssembly(name) || assembly == typeof(AddonRegistry).Assembly) continue;
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray();
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (Type type in types)
                {
                    BepInPlugin meta;
                    try
                    {
                        meta = type.GetCustomAttributes(typeof(BepInPlugin), false).FirstOrDefault() as BepInPlugin;
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (meta != null) Consider(found, meta);
                }
            }

            installed = found.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            string summary = installed.Count == 0
                ? "none (East Island / Classic Islands not loaded)"
                : string.Join(", ", installed.Select(a => a.Name + " " + a.Version));
            if (summary != lastLogged)
            {
                lastLogged = summary;
                Log.Info("[ADDON] detected: " + summary);
            }
        }

        private static void Consider(Dictionary<string, AddonInfo> found, BepInPlugin meta)
        {
            string guid = meta.GUID ?? "";
            string family;
            if (guid == EastIslandGuid) family = "East Island";
            else if (guid.StartsWith(ClassicIslandsPrefix, StringComparison.Ordinal)) family = "Classic Islands";
            else return;

            if (found.ContainsKey(guid)) return;
            found[guid] = new AddonInfo
            {
                Guid = guid,
                Name = string.IsNullOrEmpty(meta.Name) ? guid : meta.Name,
                Version = meta.Version != null ? meta.Version.ToString() : "?",
                Family = family,
            };
        }

        private static bool IsSystemAssembly(string name)
        {
            return name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Unity", StringComparison.Ordinal) ||
                   name.StartsWith("Mono", StringComparison.Ordinal) || name.StartsWith("mscorlib", StringComparison.Ordinal) ||
                   name.StartsWith("netstandard", StringComparison.Ordinal) || name.StartsWith("Microsoft", StringComparison.Ordinal) ||
                   name.StartsWith("Jundroo", StringComparison.Ordinal) || name.StartsWith("BepInEx", StringComparison.Ordinal) ||
                   name.StartsWith("0Harmony", StringComparison.Ordinal) || name.StartsWith("HarmonyX", StringComparison.Ordinal) ||
                   name.StartsWith("Mono.Cecil", StringComparison.Ordinal) || name.StartsWith("WaveHarmonic", StringComparison.Ordinal) ||
                   name.StartsWith("FishNet", StringComparison.Ordinal) || name.StartsWith("NWH", StringComparison.Ordinal) ||
                   name.StartsWith("JBooth", StringComparison.Ordinal) || name.StartsWith("GPUInstancer", StringComparison.Ordinal) ||
                   name.StartsWith("Enviro", StringComparison.Ordinal) || name == "Game" || name.StartsWith("Steamworks", StringComparison.Ordinal) ||
                   name.StartsWith("Cysharp", StringComparison.Ordinal) || name.StartsWith("UniTask", StringComparison.Ordinal);
        }
    }
}
