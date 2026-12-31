using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SP2TerrainDiffusion.Worlds
{
    public enum WorldMode
    {
        // The game's own map, with the procedural world generated around it: the vanilla islands end up in a giant lake.
        Hybrid,
        // Only the procedural world (no vanilla islands).
        ProceduralOnly,
    }

    // The accepted range and default of every world setting. The editor's sliders and the loader's clamping both read these, so a
    // hand-edited world.json can never carry a value the generator was not designed for.
    internal static class WorldLimits
    {
        public sealed class Range
        {
            public readonly float Min, Max, Default;
            public readonly int Steps;   // slider positions (0 = smooth)

            public Range(float min, float max, float def, int steps)
            {
                Min = min; Max = max; Default = def; Steps = steps;
            }

            public float Clamp(float v)
            {
                if (float.IsNaN(v) || float.IsInfinity(v)) return Default;
                return v < Min ? Min : (v > Max ? Max : v);
            }
        }

        // 1 = real size (one model pixel = 30 m); 2 = everything twice as wide.
        public static readonly Range HorizontalScale = new Range(0.25f, 4f, 1f, 75);
        public static readonly Range VerticalExaggeration = new Range(0.25f, 3f, 1f, 55);
        // -1..+1: less or more water than the model makes on its own; 0 = natural.
        public static readonly Range WaterBias = new Range(-1f, 1f, 0f, 40);
        // Water beyond the farthest vanilla island, in km (Vanilla + procedural only).
        public static readonly Range LakeSizeKm = new Range(5f, 200f, 25f, 39);
        // Rock relief the geology carves into the terrain (ledges, joints, ribs, gullies on steep ground); 0 = off.
        public static readonly Range RockRelief = new Range(0f, 2f, 1f, 20);
        // How wide the rivers are for their water: 1 = as on the Earth.
        public static readonly Range RiverSize = new Range(0.5f, 3f, 1f, 25);
        public static readonly Range PlateSizeKm = new Range(100f, 8000f, 5000f, 79);
        // The small plates the large ones are made of; the generator caps it at the plate size (then: one level).
        public static readonly Range SubPlateKm = new Range(25f, 2000f, 1250f, 79);
        public static readonly Range TectonicActivity = new Range(0f, 2f, 1f, 20);
        public static readonly Range TemperatureOffsetC = new Range(-20f, 20f, 0f, 40);
        public static readonly Range Humidity = new Range(0.25f, 2f, 1f, 35);
        // Where the prevailing wind comes FROM, degrees clockwise from north (270 = westerly).
        public static readonly Range PrevailingWindDeg = new Range(0f, 345f, 270f, 23);
        // Climate from the land: coasts and the land the wind crosses change rain and seasons as on the Earth (0 = off).
        public static readonly Range ClimateGeography = new Range(0f, 2f, 1f, 20);
        // Latitude zones: km from the equator to 60 degrees; 0 = no zones.
        public static readonly Range ClimateZonesKm = new Range(0f, 20000f, 0f, 40);
        public static readonly Range StartLatitudeDeg = new Range(0f, 60f, 40f, 12);
        public static readonly Range AirportDensity = new Range(0f, 2f, 1f, 20);
        public static readonly Range RoadDensity = new Range(0f, 2f, 1f, 20);
        public static readonly Range VillageDensity = new Range(0f, 2f, 1f, 20);
        public static readonly Range FarmDensity = new Range(0f, 2f, 1f, 20);
        public static readonly Range IndustryDensity = new Range(0f, 2f, 1f, 20);
        public static readonly Range RailDensity = new Range(0f, 2f, 1f, 20);
    }

    // One saved world: what the player chose on the creation screen. Stored as world.json in the world's own folder.
    public sealed class WorldDefinition
    {
        public const int FormatVersion = 1;

        public string Id = "";
        public string Name = "New World";
        public int Seed;
        public WorldMode Mode = WorldMode.Hybrid;
        public List<string> Addons = new List<string>();   // plugin GUIDs of other mods' islands that this world keeps

        // World shape
        public float HorizontalScale = WorldLimits.HorizontalScale.Default;
        public float VerticalExaggeration = WorldLimits.VerticalExaggeration.Default;
        public float WaterBias = WorldLimits.WaterBias.Default;
        public float LakeSizeKm = WorldLimits.LakeSizeKm.Default;
        public float RockRelief = WorldLimits.RockRelief.Default;
        // Rivers and lakes from the rain (drainage on the coarse map, carved into the blocks, raised water in Crest).
        public bool Hydrology = true;
        public float RiverSize = WorldLimits.RiverSize.Default;
        // The network that draws the 30 m detail: false = the model's diffusion decoder, true = its autoencoder (faster, smoother).
        public bool Autoencoder;
        // 7.5 m ground near the aircraft (TerrainSR on the server). Not part of the generation key: the blocks stay the same.
        public bool FineGround;

        // The option above, when the network that makes it is installed (it is an add-on). Without it the world has its 30 m ground.
        public bool UsesFineGround => FineGround && Backend.ServerProcess.HasTerrainSr;
        // Gullies down the smooth valley sides of the 7.5 m ground. Not part of the generation key either: only that ground is made again.
        public bool Gullies = true;

        // Tectonics and climate
        public float PlateSizeKm = WorldLimits.PlateSizeKm.Default;
        public float SubPlateKm = WorldLimits.SubPlateKm.Default;
        public float TectonicActivity = WorldLimits.TectonicActivity.Default;
        public float TemperatureOffsetC = WorldLimits.TemperatureOffsetC.Default;
        public float Humidity = WorldLimits.Humidity.Default;
        public float PrevailingWindDeg = WorldLimits.PrevailingWindDeg.Default;
        public float ClimateGeography = WorldLimits.ClimateGeography.Default;
        public float ClimateZonesKm = WorldLimits.ClimateZonesKm.Default;
        public float StartLatitudeDeg = WorldLimits.StartLatitudeDeg.Default;

        // Civilization
        public float AirportDensity = WorldLimits.AirportDensity.Default;
        public float RoadDensity = WorldLimits.RoadDensity.Default;
        public float VillageDensity = WorldLimits.VillageDensity.Default;
        public float FarmDensity = WorldLimits.FarmDensity.Default;
        public float IndustryDensity = WorldLimits.IndustryDensity.Default;
        public float RailDensity = WorldLimits.RailDensity.Default;
        // The three were once part of the generation key though they changed nothing. A world keeps the values it had there, so that moving
        // them does not make its terrain again.
        private string civilKey = CivilKeyOf(1f, 1f, 1f);

        private static string CivilKeyOf(float airports, float roads, float villages)
        {
            return string.Join("|", new[] { airports, roads, villages }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
        }

        public string CreatedUtc = "";
        public string LastPlayedUtc = "";

        public WorldDefinition Clone()
        {
            WorldDefinition c = (WorldDefinition)MemberwiseClone();
            c.Addons = new List<string>(Addons);
            return c;
        }

        public string ModeText
        {
            get { return ModeName(Mode); }
        }

        public static string ModeName(WorldMode mode)
        {
            return mode == WorldMode.ProceduralOnly ? "Procedural only" : "Vanilla + procedural";
        }

        // Everything that changes the generated terrain, in a fixed order. When this changes, the world's terrain cache no longer matches.
        // (Name, add-on list order and play dates are not part of it; the add-ons are, because they reserve ocean.)
        public string GenerationKey()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("v").Append(FormatVersion).Append('|').Append(Seed).Append('|').Append(Mode);
            foreach (float v in new[]
                     {
                         HorizontalScale, VerticalExaggeration, WaterBias, LakeSizeKm, PlateSizeKm, SubPlateKm, TectonicActivity,
                         TemperatureOffsetC, Humidity, PrevailingWindDeg,
                     })
                sb.Append('|').Append(v.ToString("R", CultureInfo.InvariantCulture));
            sb.Append('|').Append(civilKey);
            foreach (float v in new[] { ClimateGeography, ClimateZonesKm, StartLatitudeDeg, RockRelief })
                sb.Append('|').Append(v.ToString("R", CultureInfo.InvariantCulture));
            sb.Append("|h:").Append(Hydrology ? 1 : 0);
            if (Hydrology && RiverSize != 1f) sb.Append("|r:").Append(RiverSize.ToString("R", CultureInfo.InvariantCulture));
            if (Autoencoder) sb.Append("|d:ae");   // off keeps the keys from before the option
            foreach (string a in Addons.OrderBy(x => x, StringComparer.Ordinal))
                sb.Append("|a:").Append(a);
            return sb.ToString();
        }

        public void ClampAll()
        {
            if (string.IsNullOrWhiteSpace(Name)) Name = "Unnamed world";
            if (Name.Length > 40) Name = Name.Substring(0, 40);
            HorizontalScale = WorldLimits.HorizontalScale.Clamp(HorizontalScale);
            VerticalExaggeration = WorldLimits.VerticalExaggeration.Clamp(VerticalExaggeration);
            WaterBias = WorldLimits.WaterBias.Clamp(WaterBias);
            LakeSizeKm = WorldLimits.LakeSizeKm.Clamp(LakeSizeKm);
            RockRelief = WorldLimits.RockRelief.Clamp(RockRelief);
            RiverSize = WorldLimits.RiverSize.Clamp(RiverSize);
            PlateSizeKm = WorldLimits.PlateSizeKm.Clamp(PlateSizeKm);
            SubPlateKm = WorldLimits.SubPlateKm.Clamp(SubPlateKm);
            TectonicActivity = WorldLimits.TectonicActivity.Clamp(TectonicActivity);
            TemperatureOffsetC = WorldLimits.TemperatureOffsetC.Clamp(TemperatureOffsetC);
            Humidity = WorldLimits.Humidity.Clamp(Humidity);
            PrevailingWindDeg = WorldLimits.PrevailingWindDeg.Clamp(PrevailingWindDeg);
            ClimateGeography = WorldLimits.ClimateGeography.Clamp(ClimateGeography);
            ClimateZonesKm = WorldLimits.ClimateZonesKm.Clamp(ClimateZonesKm);
            StartLatitudeDeg = WorldLimits.StartLatitudeDeg.Clamp(StartLatitudeDeg);
            AirportDensity = WorldLimits.AirportDensity.Clamp(AirportDensity);
            RoadDensity = WorldLimits.RoadDensity.Clamp(RoadDensity);
            VillageDensity = WorldLimits.VillageDensity.Clamp(VillageDensity);
            FarmDensity = WorldLimits.FarmDensity.Clamp(FarmDensity);
            IndustryDensity = WorldLimits.IndustryDensity.Clamp(IndustryDensity);
            RailDensity = WorldLimits.RailDensity.Clamp(RailDensity);
            Addons = Addons.Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
        }

        // ---- JSON ---------------------------------------------------------------

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "format", FormatVersion },
                { "id", Id },
                { "name", Name },
                { "seed", Seed },
                { "mode", Mode.ToString() },
                { "addons", Addons },
                { "shape", new Dictionary<string, object>
                    {
                        { "horizontalScale", HorizontalScale },
                        { "verticalExaggeration", VerticalExaggeration },
                        { "waterBias", WaterBias },
                        { "lakeSizeKm", LakeSizeKm },
                        { "rockRelief", RockRelief },
                        { "hydrology", Hydrology },
                        { "riverSize", RiverSize },
                        { "autoencoder", Autoencoder },
                        { "fineGround", FineGround },
                        { "gullies", Gullies },
                    }
                },
                { "tectonicsClimate", new Dictionary<string, object>
                    {
                        { "plateSizeKm", PlateSizeKm },
                        { "subPlateKm", SubPlateKm },
                        { "tectonicActivity", TectonicActivity },
                        { "temperatureOffsetC", TemperatureOffsetC },
                        { "humidity", Humidity },
                        { "prevailingWindDeg", PrevailingWindDeg },
                        { "climateGeography", ClimateGeography },
                        { "climateZonesKm", ClimateZonesKm },
                        { "startLatitudeDeg", StartLatitudeDeg },
                    }
                },
                { "civilization", new Dictionary<string, object>
                    {
                        { "airportDensity", AirportDensity },
                        { "roadDensity", RoadDensity },
                        { "villageDensity", VillageDensity },
                        { "farmDensity", FarmDensity },
                        { "industryDensity", IndustryDensity },
                        { "railDensity", RailDensity },
                        { "key", civilKey },
                    }
                },
                { "createdUtc", CreatedUtc },
                { "lastPlayedUtc", LastPlayedUtc },
            };
        }

        public static WorldDefinition FromJson(object json)
        {
            WorldDefinition w = new WorldDefinition();
            w.Id = MiniJson.Str(json, "id", "");
            w.Name = MiniJson.Str(json, "name", "Unnamed world");
            w.Seed = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, MiniJson.Num(json, "seed", 0)));
            WorldMode mode;
            w.Mode = Enum.TryParse(MiniJson.Str(json, "mode", "Hybrid"), out mode) ? mode : WorldMode.Hybrid;

            List<object> addons = MiniJson.Arr(json, "addons");
            if (addons != null) w.Addons = addons.OfType<string>().ToList();

            Dictionary<string, object> shape = MiniJson.Obj(json, "shape");
            w.HorizontalScale = F(shape, "horizontalScale", w.HorizontalScale);
            w.VerticalExaggeration = F(shape, "verticalExaggeration", w.VerticalExaggeration);
            w.WaterBias = F(shape, "waterBias", w.WaterBias);
            w.LakeSizeKm = F(shape, "lakeSizeKm", w.LakeSizeKm);
            w.RockRelief = F(shape, "rockRelief", w.RockRelief);
            w.Hydrology = MiniJson.Bool(shape, "hydrology", w.Hydrology);
            w.RiverSize = F(shape, "riverSize", w.RiverSize);
            w.Autoencoder = MiniJson.Bool(shape, "autoencoder", w.Autoencoder);
            w.FineGround = MiniJson.Bool(shape, "fineGround", w.FineGround);
            w.Gullies = MiniJson.Bool(shape, "gullies", w.Gullies);

            Dictionary<string, object> tc = MiniJson.Obj(json, "tectonicsClimate");
            w.PlateSizeKm = F(tc, "plateSizeKm", w.PlateSizeKm);
            w.SubPlateKm = F(tc, "subPlateKm", w.SubPlateKm);
            w.TectonicActivity = F(tc, "tectonicActivity", w.TectonicActivity);
            w.TemperatureOffsetC = F(tc, "temperatureOffsetC", w.TemperatureOffsetC);
            w.Humidity = F(tc, "humidity", w.Humidity);
            w.PrevailingWindDeg = F(tc, "prevailingWindDeg", w.PrevailingWindDeg);
            w.ClimateGeography = F(tc, "climateGeography", w.ClimateGeography);
            w.ClimateZonesKm = F(tc, "climateZonesKm", w.ClimateZonesKm);
            w.StartLatitudeDeg = F(tc, "startLatitudeDeg", w.StartLatitudeDeg);

            Dictionary<string, object> civ = MiniJson.Obj(json, "civilization");
            w.AirportDensity = F(civ, "airportDensity", w.AirportDensity);
            w.RoadDensity = F(civ, "roadDensity", w.RoadDensity);
            w.VillageDensity = F(civ, "villageDensity", w.VillageDensity);
            w.FarmDensity = F(civ, "farmDensity", w.FarmDensity);
            w.IndustryDensity = F(civ, "industryDensity", w.IndustryDensity);
            w.RailDensity = F(civ, "railDensity", w.RailDensity);

            w.CreatedUtc = MiniJson.Str(json, "createdUtc", "");
            w.LastPlayedUtc = MiniJson.Str(json, "lastPlayedUtc", "");
            w.ClampAll();
            w.civilKey = civ == null ? w.civilKey : MiniJson.Str(civ, "key", CivilKeyOf(w.AirportDensity, w.RoadDensity, w.VillageDensity));
            return w;
        }

        private static float F(Dictionary<string, object> section, string key, float fallback)
        {
            return section == null ? fallback : (float)MiniJson.Num(section, key, fallback);
        }
    }
}
