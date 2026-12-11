using System;
using System.Xml.Linq;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion.Ui
{
    // Opens and closes the mod's two dialogs (the world list and the world editor) and provides their layouts.
    internal static class WorldsUi
    {
        // The paths the game "loads" for our dialogs. UiPatches hands out our own XML for them.
        public const string ListXmlPath = "Mods/SP2TerrainDiffusion/Worlds";
        public const string EditorXmlPath = "Mods/SP2TerrainDiffusion/WorldEditor";

        private static WorldsDialogScript list;
        private static WorldEditorDialogScript editor;

        public static XElement LayoutFor(string path)
        {
            if (path == ListXmlPath) return BuildLayout("sp2td-worlds", "WORLDS", 720, typeof(WorldsDialogScript));
            if (path == EditorXmlPath) return BuildLayout("sp2td-editor", "WORLD SETTINGS", 760, typeof(WorldEditorDialogScript));
            if (path == FlightPanel.XmlPath) return FlightPanel.BuildLayout();
            return null;
        }

        public static void OpenList()
        {
            if (list != null && !list.IsClosed) return;
            try
            {
                list = Assets.Scripts.Game.Instance.UserInterface.CreateDialog<WorldsDialogScript>(ListXmlPath);
                list.Closed += (Assets.Scripts.UI.IDialog d) => list = null;
                Log.Info("[UI] Worlds dialog opened (" + WorldStore.Worlds.Count + " saved worlds)");
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't open the Worlds dialog: " + e);
                list = null;
            }
        }

        // world = null: a new world.
        public static void OpenEditor(WorldDefinition world)
        {
            if (editor != null && !editor.IsClosed) editor.Close();
            try
            {
                editor = Assets.Scripts.Game.Instance.UserInterface.CreateDialog<WorldEditorDialogScript>(EditorXmlPath);
                editor.Begin(world);
                editor.Closed += (Assets.Scripts.UI.IDialog d) => editor = null;
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't open the world editor: " + e);
                editor = null;
            }
        }

        public static void CloseList()
        {
            WorldsDialogScript open = list;
            list = null;
            if (open != null && !open.IsClosed) open.Close();
        }

        // The plugin is being unloaded: close what is open.
        public static void Shutdown()
        {
            WorldEditorDialogScript e = editor;
            editor = null;
            if (e != null && !e.IsClosed) e.Close();
            CloseList();
        }

        // The dialog layout: the game's own "dialog" template with a close button and a scrolling column for PanelBuilder rows.
        // Single quotes keep the C# string readable.
        private static XElement BuildLayout(string id, string title, int width, Type script)
        {
            string xml = @"
<Xml>
   <Stylesheets>
      <Stylesheet path='Xml/Styles' />
      <Stylesheet>
         <Styles>
            <Style class='{ID}-dialog' width='{WIDTH}' maxHeightPercent='88' />
         </Styles>
      </Stylesheet>
   </Stylesheets>
   <Widgets>
      <Instance id='{ID}-dialog' templateId='dialog' class='{ID}-dialog' contentPadding='7 7 7 7'
                anchor='MiddleCenter' position='0 0' script='{SCRIPT}' title='{TITLE}'
                backerVisible='true' buttonRowVisible='false' spacerVisible='false'>
         <Section sectionId='title-buttons'>
            <Button id='{ID}-close-button' class='btn btn-danger' width='35' height='35' anchor='MiddleRight'>
               <Image sprite='Sprites/Common/IconButtonClose' />
            </Button>
         </Section>
         <Section sectionId='content'>
            <ScrollView fitContentHeight='true' verticalScrollbarVisibility='AutoHideAndExpandViewport'>
               <VerticalLayout id='{ID}-content' class='vertical-layout'
                               padding='@HalfSpacing @Spacing @HalfSpacing @HalfSpacing' spacing='@Spacing' />
            </ScrollView>
         </Section>
      </Instance>
   </Widgets>
</Xml>";
            return XElement.Parse(xml
                .Replace("{ID}", id)
                .Replace("{WIDTH}", width.ToString())
                .Replace("{TITLE}", title)
                .Replace("{SCRIPT}", script.FullName));
        }
    }
}
