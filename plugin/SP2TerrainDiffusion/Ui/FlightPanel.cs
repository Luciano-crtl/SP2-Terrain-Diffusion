using System;
using System.Xml.Linq;
using Assets.Scripts.Flight.UI.Panels;
using Jundroo.Juicy.Widgets;

namespace SP2TerrainDiffusion.Ui
{
    // The mod's panel in flight (FlightPanelScript): its button in the flight menu and its layout. Same scheme as the Armor Mod's panel, which is
    // known to work in the game.
    internal static class FlightPanel
    {
        public const string XmlPath = "Mods/SP2TerrainDiffusion/FlightPanel";
        private const string ButtonId = "sp2td-flight-button";
        private const string ButtonColor = "#2E8B6B";
        private const string ButtonColorActive = "#1C5C46";

        private static FlightPanelScript panel;
        private static ButtonWidget menuButton;

        public static bool IsOpen => panel != null && !panel.IsClosed;

        // Called each time the flight menu is built.
        public static void AddMenuButton(Widget menu)
        {
            if (menu == null || menu.FindWidget(ButtonId) != null) return;
            XElement element = new XElement("Button",
                new XAttribute("id", ButtonId),
                new XAttribute("class", "btn btn-default menu-tooltip"),
                new XAttribute("color", ButtonColor),
                new XAttribute("tooltip", "Generated ground: what is being made, and how far each level of detail reaches."),
                new XElement("Text", new XAttribute("text", "Terrain Diffusion")));
            ButtonWidget button = (ButtonWidget)menu.Context.CreateWidget(element, menu, menu.Stylesheet);
            button.Clicked += (Widget w) => Toggle();
            menuButton = button;
            panel = null;   // a new flight scene: any old panel is gone
            UpdateButtonColor();
        }

        // After a reload (F6) in flight the game does not build its menu again: the button goes into the one that is there. Called once, a
        // moment after loading, so the old copy took its own button out first.
        public static void AttachToExistingMenus()
        {
            foreach (MenuPanelScript script in UnityEngine.Object.FindObjectsByType<MenuPanelScript>(
                         UnityEngine.FindObjectsInactive.Include, UnityEngine.FindObjectsSortMode.None))
            {
                Widget widget = script != null ? script.Widget : null;
                if (widget != null) AddMenuButton(widget);
            }
        }

        public static void Toggle()
        {
            if (IsOpen)
            {
                panel.Close();
                return;
            }
            try
            {
                panel = Assets.Scripts.Game.Instance.UserInterface.CreateDialog<FlightPanelScript>(XmlPath);
                panel.Closed += (Assets.Scripts.UI.IDialog d) =>
                {
                    panel = null;
                    UpdateButtonColor();
                };
                Log.Info("[UI] flight panel opened");
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't open the flight panel: " + e);
                panel = null;
            }
            UpdateButtonColor();
        }

        // The plugin is being unloaded: the panel closes and the button leaves the menu.
        public static void Shutdown()
        {
            ButtonWidget button = menuButton;
            menuButton = null;
            FlightPanelScript open = panel;
            panel = null;
            if (open != null && !open.IsClosed) open.Close();
            if (button != null) button.Destroy();
        }

        private static void UpdateButtonColor()
        {
            if (menuButton != null) menuButton.SetStyle("color", IsOpen ? ButtonColorActive : ButtonColor);
        }

        public static XElement BuildLayout()
        {
            string xml = @"
<Xml>
   <Stylesheets>
      <Stylesheet path='Xml/Styles' />
      <Stylesheet>
         <Styles>
            <Style class='sp2td-flight-dialog' width='640' maxHeightPercent='90' />
         </Styles>
      </Stylesheet>
   </Stylesheets>
   <Widgets>
      <Instance id='sp2td-flight-dialog' templateId='dialog' class='sp2td-flight-dialog' contentPadding='7 7 7 7'
                anchor='TopLeft' position='25 -25' script='{SCRIPT}' title='TERRAIN DIFFUSION'
                backerVisible='false' buttonRowVisible='false' spacerVisible='false'>
         <Section sectionId='title-buttons'>
            <Button id='sp2td-flight-close-button' class='btn btn-danger' width='35' height='35' anchor='MiddleRight'>
               <Image sprite='Sprites/Common/IconButtonClose' />
            </Button>
         </Section>
         <Section sectionId='content'>
            <ScrollView fitContentHeight='true' verticalScrollbarVisibility='AutoHideAndExpandViewport'>
               <VerticalLayout id='sp2td-flight-content' class='vertical-layout'
                               padding='@HalfSpacing @Spacing @HalfSpacing @HalfSpacing' spacing='@Spacing' />
            </ScrollView>
         </Section>
      </Instance>
   </Widgets>
</Xml>";
            return XElement.Parse(xml.Replace("{SCRIPT}", typeof(FlightPanelScript).FullName));
        }
    }
}
