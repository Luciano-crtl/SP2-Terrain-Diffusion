using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using SP2TerrainDiffusion.Worlds;

namespace SP2TerrainDiffusion.Addons
{
    // What the generator must keep under water in a "Vanilla + procedural" world (P6), sent with /world/open:
    //   - the vanilla islands' area, as a lake of the world's LakeSizeKm, surrounded by land;
    //   - each add-on island the world keeps, with AddonSeaKm of open sea around it.
    // Add-on islands are found from their own config files (never their code): East Island's [Placement] CenterEastMeters /
    // CenterNorthMeters and [Island] SizeScale (about 120 x 84 km at 1.0); Classic Islands' [Island] CenterX / CenterZ.
    internal static class ReservedZones
    {
        public sealed class Zone
        {
            public string Kind;   // "lake" or "island"
            public string Name;
            public float MinX, MinZ, MaxX, MaxZ;
            public float SizeKm;

            public Dictionary<string, object> ToJson()
            {
                return new Dictionary<string, object>
                {
                    { "kind", Kind }, { "name", Name },
                    { "minX", Math.Round(MinX, 1) }, { "minZ", Math.Round(MinZ, 1) },
                    { "maxX", Math.Round(MaxX, 1) }, { "maxZ", Math.Round(MaxZ, 1) },
                    { "sizeKm", Math.Round(SizeKm, 3) },
                };
            }

            public override string ToString()
            {
                return Kind + " '" + Name + "' X " + Km(MinX) + ".." + Km(MaxX) + " Z " + Km(MinZ) + ".." + Km(MaxZ) + " km, " +
                       SizeKm.ToString("0.#", CultureInfo.InvariantCulture) + " km of water";
            }
        }

        public static List<Zone> For(WorldDefinition world)
        {
            List<Zone> zones = new List<Zone>();
            if (world == null || world.Mode != WorldMode.Hybrid) return zones;

            float minX, minZ, maxX, maxZ;
            string source;
            VanillaFootprint.ReservedArea(out minX, out minZ, out maxX, out maxZ, out source);
            zones.Add(new Zone { Kind = "lake", Name = "vanilla", MinX = minX, MinZ = minZ, MaxX = maxX, MaxZ = maxZ, SizeKm = world.LakeSizeKm });

            foreach (string guid in world.Addons)
            {
                Zone z = AddonZone(guid);
                if (z != null) zones.Add(z);
            }
            return zones;
        }

        // Everything that shapes this world's terrain, hashed: the server keeps it in blocks\key.json and drops the cached blocks when it
        // changes; the plugin compares it before trusting blocks on disk.
        public static string GenerationKey(WorldDefinition world, List<Zone> zones)
        {
            StringBuilder sb = new StringBuilder(world.GenerationKey());
            // The generator options of the config shape every world's terrain too.
            sb.Append("|g:").Append(TdConfig.ReliefFromTectonics.Value.ToString("R", CultureInfo.InvariantCulture))
              .Append('|').Append(TdConfig.ElevationConditioningNoise.Value.ToString("R", CultureInfo.InvariantCulture));
            if (TdConfig.Precision != "fp32") sb.Append("|p:").Append(TdConfig.Precision); // fp32 keeps the keys from before the option
            foreach (Zone z in zones) sb.Append("|z:").Append(Json.Write(z.ToJson()));
            using (SHA1 sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                StringBuilder hex = new StringBuilder();
                for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        public static string GenerationKey(WorldDefinition world)
        {
            return GenerationKey(world, For(world));
        }

        // The settings block of /world/open.
        public static Dictionary<string, object> SettingsJson(WorldDefinition w, List<Zone> zones)
        {
            return new Dictionary<string, object>
            {
                { "mode", w.Mode.ToString() },
                { "horizontalScale", w.HorizontalScale },
                { "verticalExaggeration", w.VerticalExaggeration },
                { "waterBias", w.WaterBias },
                { "lakeSizeKm", w.LakeSizeKm },
                { "plateSizeKm", w.PlateSizeKm },
                { "subPlateKm", w.SubPlateKm },
                { "reliefStrength", TdConfig.ReliefFromTectonics.Value },
                { "elevationCondNoise", TdConfig.ElevationConditioningNoise.Value },
                { "precision", TdConfig.Precision },
                { "decoder", w.Autoencoder ? "autoencoder" : "diffusion" },
                { "tectonicActivity", w.TectonicActivity },
                { "temperatureOffsetC", w.TemperatureOffsetC },
                { "humidity", w.Humidity },
                { "prevailingWindDeg", w.PrevailingWindDeg },
                { "climateGeography", w.ClimateGeography },
                { "climateZonesKm", w.ClimateZonesKm },
                { "startLatitudeDeg", w.StartLatitudeDeg },
                { "rockRelief", w.RockRelief },
                { "hydrology", w.Hydrology ? 1f : 0f },
                { "riverSize", w.RiverSize },
                { "zones", zones.Select(z => (object)z.ToJson()).ToList() },
            };
        }

        private static Zone AddonZone(string guid)
        {
            AddonInfo info = AddonRegistry.Find(guid);
            string name = info != null ? info.Name : guid;
            Dictionary<string, string> cfg = ReadConfig(Path.Combine(Paths.ConfigPath, guid + ".cfg"));
            float sea = TdConfig.AddonSeaKm.Value;
            float x, z;
            if (guid == "com.user.sp2.eastisland")
            {
                x = Num(cfg, "Placement", "CenterEastMeters", 200000f);
                z = Num(cfg, "Placement", "CenterNorthMeters", 0f);
                float scale = Math.Max(0.4f, Math.Min(3f, Num(cfg, "Island", "SizeScale", 1f)));
                float hx = 60000f * scale + 4000f, hz = 42000f * scale + 4000f;
                return new Zone { Kind = "island", Name = name, MinX = x - hx, MaxX = x + hx, MinZ = z - hz, MaxZ = z + hz, SizeKm = sea };
            }
            if (guid.StartsWith("rygar.sp2.island.", StringComparison.Ordinal))
            {
                if (!Has(cfg, "Island", "CenterX") || !Has(cfg, "Island", "CenterZ"))
                {
                    Log.Warn("[ADDON] " + name + ": no CenterX / CenterZ in its config yet (fly once with it on): no sea reserved for it");
                    return null;
                }
                x = Num(cfg, "Island", "CenterX", 0f);
                z = Num(cfg, "Island", "CenterZ", 0f);
                float h = TdConfig.ClassicIslandHalfKm.Value * 1000f;
                return new Zone { Kind = "island", Name = name, MinX = x - h, MaxX = x + h, MinZ = z - h, MaxZ = z + h, SizeKm = sea };
            }
            return null;
        }

        // A BepInEx .cfg: "[Section]" lines and "Key = Value" lines. Keys are "Section/Key".
        private static Dictionary<string, string> ReadConfig(string path)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return result;
                string section = "";
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    if (line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        section = line.Substring(1, line.Length - 2).Trim();
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    result[section + "/" + line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch (Exception e)
            {
                Log.Warn("[ADDON] reading " + path + ": " + e.Message);
            }
            return result;
        }

        private static bool Has(Dictionary<string, string> cfg, string section, string key)
        {
            return cfg.ContainsKey(section + "/" + key);
        }

        private static float Num(Dictionary<string, string> cfg, string section, string key, float fallback)
        {
            string text;
            float v;
            if (cfg.TryGetValue(section + "/" + key, out text) &&
                float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !float.IsNaN(v) && !float.IsInfinity(v))
                return v;
            return fallback;
        }

        private static string Km(float m)
        {
            return (m / 1000f).ToString("0.#", CultureInfo.InvariantCulture);
        }
    }
}
