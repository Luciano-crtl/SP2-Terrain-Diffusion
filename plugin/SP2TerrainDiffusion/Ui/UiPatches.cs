using System;
using System.Xml.Linq;
using Assets.Scripts.Flight.UI.Panels;
using Assets.Scripts.Scenes.MainMenu;
using HarmonyLib;
using Jundroo.Juicy.Widgets;

namespace SP2TerrainDiffusion.Ui
{
    // The game builds its UI from XML files and finds widget scripts by name inside its own assembly. These patches add our main menu card,
    // hand out our dialogs' layouts and find our script types. (The Server Mod and the Armor Mod patch the same loader methods for their
    // own panels: each answers only for its own names and lets the others through.)

    // 1) The main menu was built: add the WORLDS card to its fly dialog and the world label above FLY.
    [HarmonyPatch(typeof(MainMenuUIScript), "Start")]
    internal static class MainMenuStartPatch
    {
        private static void Postfix(MainMenuUIScript __instance)
        {
            try
            {
                MainMenuButton.Attach(__instance);
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't add the WORLDS card to the main menu: " + e);
            }
        }
    }

    // The flight menu was built: add the button of our panel.
    [HarmonyPatch(typeof(MenuPanelScript), "OnWidgetInitialized")]
    internal static class FlightMenuPatch
    {
        private static void Postfix(Widget widget)
        {
            try
            {
                FlightPanel.AddMenuButton(widget);
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't add the button to the flight menu: " + e);
            }
        }
    }

    // 2) When the game asks for one of our layouts, give it ours instead of looking in its files.
    [HarmonyPatch(typeof(Jundroo.Juicy.ResourceLoader), "LoadXml", new Type[] { typeof(string) })]
    internal static class DialogLayoutPatch
    {
        private static bool Prefix(string path, ref XElement __result)
        {
            XElement layout = WorldsUi.LayoutFor(path);
            if (layout == null) return true;   // not ours: run the original
            __result = layout;
            return false;
        }
    }

    // 3) The layout names our script class. The game only searches its own assembly, so when that fails for one of our names, we answer.
    [HarmonyPatch(typeof(Jundroo.Juicy.ResourceLoader), "GetScriptType", new Type[] { typeof(string) })]
    internal static class DialogScriptTypePatch
    {
        private static void Postfix(string scriptTypeName, ref Type __result)
        {
            if (__result == null && scriptTypeName != null && scriptTypeName.StartsWith("SP2TerrainDiffusion.", StringComparison.Ordinal))
                __result = typeof(Plugin).Assembly.GetType(scriptTypeName);
        }
    }
}
