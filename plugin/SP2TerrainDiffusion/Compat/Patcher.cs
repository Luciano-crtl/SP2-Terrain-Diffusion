using System;
using HarmonyLib;

namespace SP2TerrainDiffusion.Compat
{
    // Applies every [HarmonyPatch] class of the mod, each one on its own so that one failing patch does not stop the others, and takes them
    // all off again when the plugin is unloaded. The Harmony id is unique to this copy of the plugin: ScriptEngine (F6) creates the new copy
    // before destroying the old one, so a shared id would let the old copy remove the new copy's patches.
    internal static class Patcher
    {
        private static Harmony harmony;
        private static int applied;

        public static int Applied
        {
            get { return applied; }
        }

        public static void Apply()
        {
            harmony = new Harmony(Plugin.PluginGuid + "." + Guid.NewGuid().ToString("N"));
            applied = 0;
            int failed = 0;
            foreach (Type type in typeof(Patcher).Assembly.GetTypes())
            {
                if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                    applied++;
                    Log.Debug("patch applied: " + type.Name);
                }
                catch (Exception e)
                {
                    failed++;
                    Log.Error("[TD] patch " + type.Name + " failed: " + e.Message);
                }
            }
            Log.Info("[TD] patches: " + applied + " applied" + (failed > 0 ? ", " + failed + " FAILED" : ""));
        }

        // Returns how many patch classes were active.
        public static int Remove()
        {
            if (harmony == null) return 0;
            harmony.UnpatchSelf();
            harmony = null;
            int n = applied;
            applied = 0;
            return n;
        }
    }
}
