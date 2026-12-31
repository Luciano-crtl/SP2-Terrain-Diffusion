using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Assets.Scripts.UI;
using Jundroo.Juicy.Widgets;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ui
{
    // The world creation / edit screen. Works on a copy of the world; nothing is written until Save.
    public class WorldEditorDialogScript : PanelDialogScript
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private Widget content;
        private PanelBuilder builder;
        private WorldDefinition draft;
        private bool isNew;
        private string originalKey = "";
        private bool originalFine;
        private bool originalGullies;
        private (float, float, float, float, float, float) originalCivil;
        private bool rebuildRequested;

        public override void OnWidgetInitialized(Widget widget)
        {
            base.OnWidgetInitialized(widget);
            widget.FindWidget("sp2td-editor-close-button").Clicked += (Widget w) => Close();
            content = widget.FindWidget("sp2td-editor-content");
        }

        // world = null: a new world with defaults.
        public void Begin(WorldDefinition world)
        {
            isNew = world == null;
            draft = isNew ? WorldStore.CreateDraft() : world.Clone();
            originalKey = isNew ? "" : world.GenerationKey();
            originalFine = draft.FineGround;
            originalGullies = draft.Gullies;
            originalCivil = Civil();
            Title = isNew ? "NEW WORLD" : "EDIT WORLD";
            AddonRegistry.Refresh();
            BuildContent();
        }

        private void BuildContent()
        {
            if (content == null || draft == null) return;
            foreach (Widget child in content.Widgets.ToList())
                child.Destroy();
            builder = new PanelBuilder(content);

            try
            {
                BuildBasics();
                BuildAddons();
                BuildShape();
                BuildDetail();
                BuildTectonicsClimate();
                BuildCivilization();
                BuildFooter();
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't build the world editor: " + e);
            }
        }

        // ---- Sections --------------------------------------------------------------

        private void BuildBasics()
        {
            builder.Header("Basics");
            builder.TextInput("Name", "Shown in the world list.", draft.Name, 40, text => draft.Name = text.Trim());
            builder.TextInput("Seed", "The same seed and settings always make the same world.", draft.Seed.ToString(Inv), 11, text =>
            {
                int seed;
                if (int.TryParse(text.Trim(), NumberStyles.Integer, Inv, out seed)) draft.Seed = seed;
                rebuildRequested = true;   // show the value actually kept
            });
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Random seed", () =>
                {
                    draft.Seed = WorldStore.RandomSeed();
                    rebuildRequested = true;
                }),
            });

            builder.Text("Mode", draft.ModeText);
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>(WorldDefinition.ModeName(WorldMode.Hybrid), () => SetMode(WorldMode.Hybrid)),
                new KeyValuePair<string, Action>(WorldDefinition.ModeName(WorldMode.ProceduralOnly), () => SetMode(WorldMode.ProceduralOnly)),
            }, draft.Mode == WorldMode.Hybrid ? 0 : 1);
            builder.Note("", draft.Mode == WorldMode.Hybrid
                ? "The vanilla islands stay, inside a giant lake; the procedural world surrounds them, without end."
                : "Only the procedural world, without the vanilla islands.");
        }

        private void SetMode(WorldMode mode)
        {
            draft.Mode = mode;
            rebuildRequested = true;
        }

        private void BuildAddons()
        {
            builder.Header("Island mods (add-ons)");
            IReadOnlyList<AddonInfo> installed = AddonRegistry.Installed;
            if (installed.Count == 0)
                builder.Note("", "None detected. East Island and Classic Islands show up here when they are installed.");

            foreach (AddonInfo addon in installed)
            {
                string guid = addon.Guid;
                builder.Toggle(addon.Name + " " + addon.Version,
                    "Keep this mod's island in this world. The generator leaves ocean around it; unchecked islands are switched off in this world.",
                    draft.Addons.Contains(guid), on => SetAddon(guid, on));
            }

            // Add-ons the world keeps but that are not installed now: they can still be removed.
            foreach (string guid in draft.Addons.Where(g => installed.All(a => a.Guid != g)).ToList())
                builder.Toggle(guid + " (not installed)", "This world keeps this island mod, but it is not installed now.", true,
                    on => SetAddon(guid, on));

            if (draft.Mode == WorldMode.ProceduralOnly && installed.Any(a => a.Family == "Classic Islands"))
                builder.Note("", "Classic Islands only exist on the vanilla map: in a procedural-only world they stay off.");
        }

        private void SetAddon(string guid, bool on)
        {
            draft.Addons.Remove(guid);
            if (on) draft.Addons.Add(guid);
        }

        private void BuildShape()
        {
            builder.Header("World shape");
            Slide("Horizontal scale", "1 = real size (one model pixel = 30 m). 2 = mountains and coasts twice as wide.",
                WorldLimits.HorizontalScale, draft.HorizontalScale, x => "x" + x.ToString("0.00", Inv), x => draft.HorizontalScale = x);
            Slide("Vertical exaggeration", "1 = real heights (mountains up to ~9 km). Below 1 flattens, above 1 steepens.",
                WorldLimits.VerticalExaggeration, draft.VerticalExaggeration, x => "x" + x.ToString("0.00", Inv), x => draft.VerticalExaggeration = x);
            Slide("Water", "Less or more ocean than the model makes on its own. Natural = like the Earth.",
                WorldLimits.WaterBias, draft.WaterBias, WaterText, x => draft.WaterBias = x);
            Slide("Lake size", "Vanilla + procedural only: water between the vanilla islands and the shore, on average (from half to about twice this, following the terrain). The land around the lake is generated.",
                WorldLimits.LakeSizeKm, draft.LakeSizeKm, x => x.ToString("0", Inv) + " km", x => draft.LakeSizeKm = x);
            Slide("Rock detail", "Relief the rock carves on steep ground, by its kind: ledges and cliffs where layered rock (sandstone, limestone, lava flows) meets the slope, jointed blocks and domes in granite, ribs in metamorphic rock, gullies in soft ash. The rock follows the plates, as on the Earth (see the Geology layer of the map). Off = the slopes as the model drew them.",
                WorldLimits.RockRelief, draft.RockRelief, x => x <= 0f ? "Off" : "x" + x.ToString("0.0", Inv), x => draft.RockRelief = x);
            builder.Toggle("Rivers and lakes", "Rivers and lakes from the rain and the climate: water drains down the land, fills basins into lakes (salt lakes and salt flats in dry places), and the rivers are carved into the terrain. Lakes above sea level float a seaplane (needs the game's \"Rivers and waves\" water setting). Off = only the sea.",
                draft.Hydrology, on =>
                {
                    draft.Hydrology = on;
                    rebuildRequested = true;
                });
            if (draft.Hydrology)
                Slide("River size", "How wide the rivers are for the water they carry; the depth follows. x1 = as on the Earth: a river draining an area the size of Portugal is about 200 m wide. Larger rivers are easier to see from the air and to land on.",
                    WorldLimits.RiverSize, draft.RiverSize, x => "x" + x.ToString("0.0", Inv), x => draft.RiverSize = x);
        }

        private void BuildDetail()
        {
            builder.Header("Ground detail");
            const string missing = "not installed (add-on of the mod's installer)";
            bool network = ServerProcess.HasAutoencoder || draft.Autoencoder;
            builder.Text("Detail network", draft.Autoencoder ? "Autoencoder" : "Diffusion decoder");
            if (!ServerProcess.HasAutoencoder) builder.Text("Autoencoder", missing);
            if (network) builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Diffusion decoder", () => SetAutoencoder(false)),
                new KeyValuePair<string, Action>("Autoencoder", () => SetAutoencoder(true)),
            }, draft.Autoencoder ? 1 : 0);
            builder.Note("", draft.Autoencoder && !ServerProcess.HasAutoencoder
                ? "This world cannot make new ground without the autoencoder: install it, or pick the diffusion decoder."
                : draft.Autoencoder
                ? "Faster to generate. The same mountains and valleys, but smoother up close, most of all on plains."
                : "The model's own network: the sharpest 30 m ground, slower to generate.");
            if (!ServerProcess.HasTerrainSr) builder.Text("TerrainSR (7.5 m ground)", missing);
            else builder.Toggle("TerrainSR (7.5 m ground)", "Finer ground near the aircraft: a second network (TerrainSR) turns the 30 m ground into 7.5 m, with gullies, ledges and rough slopes, also for collisions. Shores and river beds stay as they are. Costs extra GPU time in flight and more terrain to draw. Can be switched at any time: the world is not generated again.",
                draft.FineGround, on =>
                {
                    draft.FineGround = on;
                    rebuildRequested = true;
                });
            if (draft.UsesFineGround)
                builder.Toggle("Valley gullies", "Gullies running down the smooth sides of river valleys, where TerrainSR adds little of its own. Can be switched at any time: only the 7.5 m ground is made again.",
                    draft.Gullies, on => draft.Gullies = on);
            if (draft.Autoencoder && draft.UsesFineGround)
                builder.Note("", "Together they can show faint straight lines on flat ground. TerrainSR looks best with the diffusion decoder.");
        }

        private void SetAutoencoder(bool on)
        {
            draft.Autoencoder = on;
            rebuildRequested = true;
        }

        private void BuildTectonicsClimate()
        {
            builder.Header("Tectonics & climate");
            Slide("Plate size", "Size of the large tectonic plates (the Earth's are about 5000 km); small plates and microplates form between them. Mountain ranges and trenches form where plates meet.",
                WorldLimits.PlateSizeKm, draft.PlateSizeKm, x => x.ToString("0", Inv) + " km", x => draft.PlateSizeKm = x);
            Slide("Sub-plate size", "Size of the small plates each large plate is made of. Land and sea alternate at this scale: coasts inside a plate are calm (shelf, no mountains), and sub-plates near a plate border can be microplates. Mountain belts and trenches shrink with small sub-plates (a miniature Earth). The Earth's is about 1250 km; at or above the plate size there is only one level.",
                WorldLimits.SubPlateKm, draft.SubPlateKm, x => x >= draft.PlateSizeKm ? x.ToString("0", Inv) + " km (= plates)" : x.ToString("0", Inv) + " km", x => draft.SubPlateKm = x);
            Slide("Tectonic activity", "0 = old, worn-down continents. 2 = young, high, sharp mountain ranges.",
                WorldLimits.TectonicActivity, draft.TectonicActivity, x => "x" + x.ToString("0.0", Inv), x => draft.TectonicActivity = x);
            Slide("Temperature", "Shifts the whole world's climate: colder means more snow and ice, warmer more desert and jungle.",
                WorldLimits.TemperatureOffsetC, draft.TemperatureOffsetC, x => (x >= 0 ? "+" : "") + x.ToString("0", Inv) + " °C", x => draft.TemperatureOffsetC = x);
            Slide("Humidity", "Rain overall: more rivers, lakes and green land, or drier land.",
                WorldLimits.Humidity, draft.Humidity, x => "x" + x.ToString("0.00", Inv), x => draft.Humidity = x);
            Slide("Prevailing wind from", "Where the main wind comes from. It brings rain to the windward side of mountains and leaves a dry rain shadow behind them. With latitude zones on, the wind follows the zones instead (from the east in the tropics, from the west further out).",
                WorldLimits.PrevailingWindDeg, draft.PrevailingWindDeg, WindText, x => draft.PrevailingWindDeg = x);
            Slide("Climate from the land", "How much the land shapes the climate, as on the Earth: coasts facing the wind get more rain and mild seasons; far inland, downwind of a lot of land, it is drier with hot summers and cold winters. 0 = climate as random patches.",
                WorldLimits.ClimateGeography, draft.ClimateGeography, x => x <= 0f ? "Off" : "x" + x.ToString("0.0", Inv), x => draft.ClimateGeography = x);
            Slide("Latitude zones", "Climate bands from north to south, like the Earth's: hot and wet near the equator, deserts around 25 degrees, temperate and then cold toward 60 degrees, and back. This is the distance from the equator to 60 degrees (the Earth's is about 6600 km). Off = no bands.",
                WorldLimits.ClimateZonesKm, draft.ClimateZonesKm, x => x <= 0f ? "Off" : x.ToString("0", Inv) + " km", x => draft.ClimateZonesKm = x);
            Slide("Latitude at the start", "With latitude zones: the latitude around the start (the vanilla islands). It grows toward the north.",
                WorldLimits.StartLatitudeDeg, draft.StartLatitudeDeg, x => x.ToString("0", Inv) + "°" + (draft.ClimateZonesKm <= 0f ? " (zones off)" : ""), x => draft.StartLatitudeDeg = x);
        }

        private void BuildCivilization()
        {
            builder.Header("Civilization");
            builder.Note("", "Airports, roads, towns, villages and farmland, power plants and mines (key M, Civilization). Changing these does not generate the terrain again: the ground under runways, roads and houses is levelled again.");
            Slide("Airports", "How many places ask for an airport: regional and local ones for cities and towns, dirt and mountain strips for villages. 0 = none.",
                WorldLimits.AirportDensity, draft.AirportDensity, DensityText, x => draft.AirportDensity = x);
            Slide("Roads", "Roads between the cities and to the villages. Less = remote villages stay without one. 0 = none.",
                WorldLimits.RoadDensity, draft.RoadDensity, DensityText, x => draft.RoadDensity = x);
            Slide("Villages", "How many cities, towns and villages there are, with their squares, gardens, factories and street lights. 0 = nobody lives here.",
                WorldLimits.VillageDensity, draft.VillageDensity, DensityText, x => draft.VillageDensity = x);
            Slide("Farms", "How much of the good land is farmed: fields, orchards and pastures along the roads. 0 = none.",
                WorldLimits.FarmDensity, draft.FarmDensity, DensityText, x => draft.FarmDensity = x);
            Slide("Industry", "Outside the towns: power plants of every kind with their lines, dams that flood a valley, refineries, oil fields, mines, ports, petrol stations, masts and lighthouses. 0 = none.",
                WorldLimits.IndustryDensity, draft.IndustryDensity, DensityText, x => draft.IndustryDensity = x);
            Slide("Railways", "Freight lines that bring grain, timber, ore and oil to the ports, with freight yards, bridges, tunnels and level crossings. They need Roads and Industry. 0 = none.",
                WorldLimits.RailDensity, draft.RailDensity, DensityText, x => draft.RailDensity = x);
        }

        private void BuildFooter()
        {
            builder.Header("Save");
            if (!isNew)
                builder.Note("", "Changing the seed, the mode, the island mods, the detail network or any slider above Civilization makes this world's terrain be generated again. TerrainSR does not.");
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>(isNew ? "Create" : "Save", Save),
                new KeyValuePair<string, Action>("Defaults", ResetDefaults),
                new KeyValuePair<string, Action>("Cancel", Close),
            }, 0);
        }

        // ---- Actions --------------------------------------------------------------

        private void Save()
        {
            draft.ClampAll();
            if (!WorldStore.Save(draft))
            {
                Assets.Scripts.Game.Instance.UserInterface.CreateMessageDialog("The world could not be saved. See BepInEx\\LogOutput.log.", "WORLDS");
                return;
            }

            bool generationChanged = !isNew && (originalKey != draft.GenerationKey() || originalFine != draft.FineGround || originalGullies != draft.Gullies ||
                                                  originalCivil != Civil());
            if (isNew)
            {
                WorldStore.SetCurrent(draft.Id);   // a new world is the one FLY loads
                Pregen.Request(WorldStore.Get(draft.Id));
            }
            else if (generationChanged && WorldStore.CurrentId == draft.Id)
            {
                Pregen.Request(WorldStore.Get(draft.Id));
            }
            Close();
        }

        private (float, float, float, float, float, float) Civil()
        {
            return (draft.AirportDensity, draft.RoadDensity, draft.VillageDensity, draft.FarmDensity, draft.IndustryDensity, draft.RailDensity);
        }

        // Back to the default sliders (name, seed, mode and add-ons stay).
        private void ResetDefaults()
        {
            WorldDefinition d = new WorldDefinition();
            draft.HorizontalScale = d.HorizontalScale;
            draft.VerticalExaggeration = d.VerticalExaggeration;
            draft.WaterBias = d.WaterBias;
            draft.LakeSizeKm = d.LakeSizeKm;
            draft.RockRelief = d.RockRelief;
            draft.Hydrology = d.Hydrology;
            draft.RiverSize = d.RiverSize;
            draft.Autoencoder = d.Autoencoder;
            draft.FineGround = d.FineGround;
            draft.Gullies = d.Gullies;
            draft.PlateSizeKm = d.PlateSizeKm;
            draft.SubPlateKm = d.SubPlateKm;
            draft.TectonicActivity = d.TectonicActivity;
            draft.TemperatureOffsetC = d.TemperatureOffsetC;
            draft.Humidity = d.Humidity;
            draft.PrevailingWindDeg = d.PrevailingWindDeg;
            draft.ClimateGeography = d.ClimateGeography;
            draft.ClimateZonesKm = d.ClimateZonesKm;
            draft.StartLatitudeDeg = d.StartLatitudeDeg;
            draft.AirportDensity = d.AirportDensity;
            draft.RoadDensity = d.RoadDensity;
            draft.VillageDensity = d.VillageDensity;
            draft.FarmDensity = d.FarmDensity;
            draft.IndustryDensity = d.IndustryDensity;
            draft.RailDensity = d.RailDensity;
            rebuildRequested = true;
        }

        // ---- Helpers ---------------------------------------------------------------

        private void Slide(string label, string tooltip, WorldLimits.Range range, float value, Func<float, string> format, Action<float> set)
        {
            builder.Slider(label, tooltip, range.Min, range.Max, range.Steps, value, "", format, x => set(range.Clamp(x)), null);
        }

        private static string WaterText(float x)
        {
            if (Mathf.Abs(x) < 0.005f) return "natural";
            return (x > 0 ? "+" : "") + (x * 100f).ToString("0", Inv) + "%";
        }

        private static string DensityText(float x)
        {
            return x < 0.005f ? "none" : "x" + x.ToString("0.0", Inv);
        }

        private static readonly string[] Compass = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

        private static string WindText(float deg)
        {
            int i = (int)Mathf.Repeat(Mathf.Round(deg / 45f), 8f);
            return deg.ToString("0", Inv) + "° (" + Compass[i] + ")";
        }

        protected void Update()
        {
            // Never rebuild inside a click (it would destroy the control being clicked): clicks only ask, and it happens here.
            if (!rebuildRequested) return;
            rebuildRequested = false;
            BuildContent();
        }
    }
}
