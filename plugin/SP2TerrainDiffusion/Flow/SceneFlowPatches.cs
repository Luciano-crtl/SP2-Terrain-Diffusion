using System;
using Assets.Scripts.Scenes.MainMenu;
using HarmonyLib;

namespace SP2TerrainDiffusion.Flow
{
    // SceneManager.OnSceneLoading (private) runs for every scene change, after the game made sure CurrentMap is set and before it copies
    // CurrentMap.Name into GameState. Every route into flight passes here (main menu, Designer, restart), which is what lets FLY load the
    // last used world.
    [HarmonyPatch(typeof(Assets.Scripts.Scenes.SceneManager), "OnSceneLoading", new Type[] { typeof(string) })]
    internal static class SceneLoadingPatch
    {
        private static void Prefix(string sceneName)
        {
            try
            {
                WorldSession.OnSceneLoading(sceneName);
            }
            catch (Exception e)
            {
                Log.Error("[FLOW] scene loading hook failed (the game goes on with its own map): " + e);
            }
        }
    }

    // The main menu's fly dialog: which button the player clicked tells solo from multiplayer.
    [HarmonyPatch(typeof(MainMenuUIScript), "OnFlySoloClicked")]
    internal static class FlySoloPatch
    {
        private static void Prefix()
        {
            WorldSession.MarkSolo("FLY SOLO");
        }
    }

    [HarmonyPatch(typeof(MainMenuUIScript), "OnJoinServerClicked")]
    internal static class JoinServerPatch
    {
        private static void Prefix()
        {
            WorldSession.MarkMultiplayer("JOIN SERVER");
        }
    }

    [HarmonyPatch(typeof(MainMenuUIScript), "OnCreateServerClicked")]
    internal static class CreateServerPatch
    {
        private static void Prefix()
        {
            WorldSession.MarkMultiplayer("CREATE SERVER");
        }
    }

    [HarmonyPatch(typeof(MainMenuUIScript), "OnServerBrowserClicked")]
    internal static class ServerBrowserPatch
    {
        private static void Prefix()
        {
            WorldSession.MarkMultiplayer("server browser");
        }
    }
}
