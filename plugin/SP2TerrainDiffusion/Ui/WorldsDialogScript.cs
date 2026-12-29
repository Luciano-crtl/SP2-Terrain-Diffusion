using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts.UI;
using Assets.Scripts.UI.Controls;
using Jundroo.Juicy.Widgets;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Flow;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ui
{
    // The world list (main menu > FLY > WORLDS). Vanilla first, then the saved worlds. Per world: Select (FLY loads it from now on and its
    // start area is pre-generated in the background), Enter now (fly into it at once, even while it is still generating), Edit, Delete.
    public class WorldsDialogScript : PanelDialogScript
    {
        private const float RefreshInterval = 0.5f;

        private Widget content;
        private PanelBuilder builder;
        private readonly List<Action> refreshers = new List<Action>();
        private float nextRefresh;
        private bool rebuildRequested;
        private int builtVersion = -1;

        public override void OnWidgetInitialized(Widget widget)
        {
            base.OnWidgetInitialized(widget);
            widget.FindWidget("sp2td-worlds-close-button").Clicked += (Widget w) => Close();
            content = widget.FindWidget("sp2td-worlds-content");
            AddonRegistry.Refresh();
            BuildContent();
        }

        private void BuildContent()
        {
            foreach (Widget child in content.Widgets.ToList())
                child.Destroy();
            refreshers.Clear();
            builder = new PanelBuilder(content);
            builtVersion = WorldStore.Version;

            try
            {
                BuildTop();
                BuildPresets();
                BuildVanilla();
                foreach (WorldDefinition world in WorldStore.Worlds)
                    BuildWorld(world);
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't build the Worlds dialog: " + e);
            }
        }

        private void BuildTop()
        {
            builder.Header(Plugin.PluginName + " " + Plugin.Version);
            Live("FLY loads", WorldStore.CurrentDisplayName);
            IReadOnlyList<AddonInfo> addons = AddonRegistry.Installed;
            builder.Text("Island mods", addons.Count == 0 ? "none detected" : string.Join(", ", addons.Select(a => a.Name)));
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("New world", () => WorldsUi.OpenEditor(null)),
                new KeyValuePair<string, Action>("Open worlds folder", OpenFolder),
            });
        }

        private void BuildPresets()
        {
            builder.Header("Performance");
            if (!ServerProcess.Installed)
                builder.Note("Generator", "NOT INSTALLED. Close the game and run the mod's Install.bat, or worlds will have no ground.", 60);
            builder.Buttons(Presets.Names.Select((name, k) => new KeyValuePair<string, Action>(name, () =>
            {
                Presets.Apply(k);
                rebuildRequested = true;
            })).ToList(), Presets.Current());
            if (Presets.Current() < 0) builder.Text("Preset", "Custom");
            builder.Note("", "How far and how dense the generated world is drawn. Every distance can be changed in flight: menu > Terrain Diffusion.", 60);
        }

        private void BuildVanilla()
        {
            bool current = WorldStore.CurrentId == WorldStore.VanillaId;
            builder.Header(current ? "Vanilla  (selected)" : "Vanilla");
            builder.Note("", "The game's own map, unchanged. Island mods behave as they normally do.");
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Select", () => Select(WorldStore.VanillaId)),
                new KeyValuePair<string, Action>("Fly", () => Enter(WorldStore.VanillaId)),
            }, current ? 0 : -1);
        }

        private void BuildWorld(WorldDefinition world)
        {
            string id = world.Id;
            bool current = WorldStore.CurrentId == id;
            builder.Header(current ? world.Name + "  (selected)" : world.Name, collapsed: !current && WorldStore.Worlds.Count > 3);
            builder.Text("Mode", world.ModeText);
            builder.Text("Seed", world.Seed.ToString());
            builder.Text("Island mods", AddonsText(world));
            builder.Text("Disk", WorldStore.SizeText(WorldStore.FolderSizeBytes(id)));
            if (!string.IsNullOrEmpty(world.LastPlayedUtc)) builder.Text("Last played", world.LastPlayedUtc.Replace('T', ' ').TrimEnd('Z') + " UTC");
            Live("Pre-generation", () => Pregen.StatusFor(id));
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Select", () => Select(id)),
                new KeyValuePair<string, Action>("Enter now", () => Enter(id)),
                new KeyValuePair<string, Action>("Edit", () => WorldsUi.OpenEditor(WorldStore.Get(id))),
                new KeyValuePair<string, Action>("Delete", () => ConfirmDelete(id)),
            }, current ? 0 : -1);
        }

        private static string AddonsText(WorldDefinition world)
        {
            if (world.Addons.Count == 0) return "none";
            return string.Join(", ", world.Addons.Select(g =>
            {
                AddonInfo a = AddonRegistry.Find(g);
                return a != null ? a.Name : g + " (not installed)";
            }));
        }

        // ---- Actions --------------------------------------------------------------

        private void Select(string id)
        {
            WorldStore.SetCurrent(id);
            Pregen.Request(WorldStore.Get(id));   // null (Vanilla) cancels any pre-generation
            rebuildRequested = true;
        }

        private void Enter(string id)
        {
            if (WorldStore.CurrentId != id) Select(id);
            Close();
            WorldSession.LaunchFlight();
        }

        private void ConfirmDelete(string id)
        {
            WorldDefinition world = WorldStore.Get(id);
            if (world == null) return;
            string size = WorldStore.SizeText(WorldStore.FolderSizeBytes(id));
            MessageDialogScript dialog = Assets.Scripts.Game.Instance.UserInterface.CreateMessageDialog(MessageDialogType.OkayCancel,
                "Delete the world '" + world.Name + "' and everything generated for it (" + size + ")? This cannot be undone.",
                "DELETE WORLD",
                d =>
                {
                    d.Close();   // with a handler the game leaves closing to us
                    if (Pregen.WorldId == id) Pregen.Cancel();
                    WorldStore.Delete(id);   // the list rebuilds itself when WorldStore.Version changes
                });
            dialog.OkayButtonText = "Delete";
            dialog.UseDangerButtonStyle = true;
        }

        private static void OpenFolder()
        {
            try
            {
                System.IO.Directory.CreateDirectory(WorldStore.WorldsFolder);
                Application.OpenURL("file:///" + WorldStore.WorldsFolder.Replace('\\', '/'));
            }
            catch (Exception e)
            {
                Log.Warn("[UI] couldn't open the worlds folder: " + e.Message);
            }
        }

        // ---- Live rows -------------------------------------------------------------

        private void Live(string label, Func<string> getText)
        {
            TextControl row = builder.Text(label, getText());
            refreshers.Add(() =>
            {
                string text = getText();
                if (row.ValueText.Text != text) row.ValueText.Text = text;
            });
        }

        protected void Update()
        {
            // Never rebuild inside a click (it would destroy the control being clicked): clicks only ask, and it happens here.
            if (rebuildRequested || builtVersion != WorldStore.Version)
            {
                rebuildRequested = false;
                BuildContent();
                return;
            }

            if (Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + RefreshInterval;
            foreach (Action refresh in refreshers)
            {
                try
                {
                    refresh();
                }
                catch (Exception e)
                {
                    Log.Warn("[UI] Worlds dialog refresh failed: " + e.Message);
                }
            }
        }
    }
}
