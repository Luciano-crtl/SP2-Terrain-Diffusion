using System;
using System.Reflection;
using System.Xml.Linq;
using Assets.Scripts.Scenes.MainMenu;
using HarmonyLib;
using Jundroo.Juicy;
using Jundroo.Juicy.Widgets;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion.Ui
{
    // The main menu's FLY button opens the "HOW DO YOU WANT TO FLY TODAY?" dialog with three cards (JOIN SERVER, CREATE SERVER, FLY SOLO).
    // We add a fourth card, WORLDS, that opens our world list, and a small "World: <name>" label above FLY saying what FLY SOLO will load.
    internal static class MainMenuButton
    {
        private const string CardId = "sp2td-worlds-card";
        private const string LabelId = "sp2td-world-label";

        private static readonly FieldInfo ContextField = AccessTools.Field(typeof(MainMenuUIScript), "_context");
        private static readonly MethodInfo CloseFlyDialog = AccessTools.Method(typeof(MainMenuUIScript), "OnCloseFlyDialogClicked");

        private static MainMenuUIScript menu;
        private static Widget card;
        private static TextWidget label;
        private static int labelVersion = -1;
        private static float attachAt = -1f;

        public static void Attach(MainMenuUIScript script)
        {
            if (script == null || ContextField == null) return;
            WidgetContext context = ContextField.GetValue(script) as WidgetContext;
            if (context == null || context.Root == null) return;

            menu = script;
            Widget root = context.Root;

            Widget panel = root.FindWidget("fly-dialog-panel");
            if (panel == null)
            {
                Log.Warn("[UI] main menu: 'fly-dialog-panel' not found (game update?): no WORLDS card");
            }
            else if (panel.FindWidget(CardId) == null)
            {
                XElement element = new XElement("Button",
                    new XAttribute("id", CardId),
                    new XAttribute("class", "btn btn-primary fly-button"),
                    new XAttribute("tooltip", "Infinite worlds made by Terrain Diffusion: create, pick and pre-generate them."),
                    new XElement("Image", new XAttribute("sprite", "Sprites/Menu/IconFlySolo")),
                    new XElement("Text", new XAttribute("text", "WORLDS")));
                card = context.CreateWidget(element, panel, panel.Stylesheet);
                ButtonWidget button = card as ButtonWidget;
                if (button != null) button.Clicked += (Widget w) => OnWorldsClicked();
                else Log.Warn("[UI] main menu: the WORLDS card is not a button (" + (card != null ? card.GetType().Name : "null") + ")");
                Log.Info("[UI] main menu: WORLDS card added");
            }

            Widget mainUi = root.FindWidget("main-ui");
            if (mainUi != null && Plugin.ShowWorldLabel.Value && mainUi.FindWidget(LabelId) == null)
            {
                XElement text = new XElement("Text",
                    new XAttribute("id", LabelId),
                    new XAttribute("anchor", "BottomRight"),
                    new XAttribute("position", "-55 135"),
                    new XAttribute("width", "700"),
                    new XAttribute("height", "32"),
                    new XAttribute("alignment", "Right"),
                    new XAttribute("fontSize", "22"),
                    new XAttribute("color", "@ColorLabelText"),
                    new XAttribute("text", ""));
                label = context.CreateWidget(text, mainUi, mainUi.Stylesheet) as TextWidget;
                labelVersion = -1;
            }
            RefreshLabel();
        }

        private static void OnWorldsClicked()
        {
            try
            {
                if (menu != null && CloseFlyDialog != null) CloseFlyDialog.Invoke(menu, new object[] { null });
            }
            catch (Exception e)
            {
                Log.Warn("[UI] couldn't close the fly dialog: " + e.Message);
            }
            WorldsUi.OpenList();
        }

        private static void RefreshLabel()
        {
            if (label == null) return;
            labelVersion = WorldStore.Version;
            label.Text = "World: " + WorldStore.CurrentDisplayName();
        }

        public static void Tick()
        {
            // The world changed (picked in our dialog): update the label. One int comparison per frame.
            if (label != null && labelVersion != WorldStore.Version)
            {
                try
                {
                    RefreshLabel();
                }
                catch (Exception)
                {
                    label = null;   // the main menu is gone
                }
            }

            // A copy of the plugin loaded with F6 while the main menu is open missed MainMenuUIScript.Start: attach once, a moment after
            // loading, so the copy it replaces has taken its own card out first. (FindObjectsByType is slow, so only this once.)
            if (attachAt == 0f) return;
            if (attachAt < 0f)
            {
                attachAt = UnityEngine.Time.unscaledTime + 1.5f;
                return;
            }
            if (UnityEngine.Time.unscaledTime < attachAt) return;
            attachAt = 0f;
            foreach (MainMenuUIScript script in UnityEngine.Object.FindObjectsByType<MainMenuUIScript>(
                         UnityEngine.FindObjectsInactive.Exclude, UnityEngine.FindObjectsSortMode.None))
            {
                Attach(script);
            }
        }

        // The plugin is being unloaded: take the card and the label out of the menu.
        public static void Shutdown()
        {
            Widget c = card;
            TextWidget l = label;
            card = null;
            label = null;
            menu = null;
            if (c != null) c.Destroy();
            if (l != null) l.Destroy();
        }
    }
}
