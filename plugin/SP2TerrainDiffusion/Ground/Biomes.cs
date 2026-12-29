using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Water;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // What grows at a place (server/sp2td/biomes.py has the sources).
    internal struct Growth
    {
        public float Trees, Grass, Snow;   // 0..1
        public float Dry;                  // Holdridge's ratio of evaporation to rain: under 1 humid, over 6 desert
        public float Temp;                 // yearly mean at the place's height (C)
    }

    // The climate of the world's coarse map (units of 48² cells of 7.68 km at scale 1, from worlds\<id>\map\<digest>\c_<u>_<v>.npy or the
    // server's /climate) and what grows in it. The rules are those of server/sp2td/biomes.py: change them together.
    internal sealed class Biomes
    {
        public const int Unit = 48;
        private const int Cell = 256;      // native px per cell
        private const float Lapse = 0.0065f;
        private const int Fields = 4;      // per cell: temperature at sea level (C), standard deviation of the months (C), rain (mm), its variability (%)

        private readonly string worldId, folder;
        private readonly BlockTerrain full;
        private readonly ConcurrentDictionary<long, float[]> units = new ConcurrentDictionary<long, float[]>();
        private readonly Dictionary<long, Task<float[]>> reading = new Dictionary<long, Task<float[]>>();
        private readonly Dictionary<long, Task<ServerReply>> asked = new Dictionary<long, Task<ServerReply>>();
        private readonly Dictionary<long, float> notBefore = new Dictionary<long, float>();
        private float nextLook;
        private bool told;

        // Goes up when a unit arrives: ground painted without its climate can be painted again.
        public int Version { get; private set; }

        public Biomes(WorldDefinition world, BlockTerrain full)
        {
            zonesKm = world.ClimateZonesKm;
            startLatitude = world.StartLatitudeDeg;
            worldId = world.Id;
            folder = Path.Combine(WorldStore.FolderOf(world.Id), "map");
            this.full = full;
        }

        // For the checks outside the game.
        internal Biomes(string mapFolder)
        {
            folder = mapFolder;
        }

        private static long Key(int u, int v) => ((long)u << 32) ^ (uint)v;

        // ---- the sun on a slope ----

        private readonly float zonesKm;                 // 0: no latitude zones
        private readonly float startLatitude = 40f;     // degrees at Z = 0 (the server's climate.latitude)

        // The climate of a slope (dh/dx, dh/dz) at (x, z): slopes facing the sun (towards the equator, a little to the west where the
        // afternoon is warm) get more of it over the year and are warmer, the others colder. The yearly sun on a slope is about that of flat
        // ground at a latitude lower by the slope's tilt towards the equator; the temperature moves by 4 C a 100 % change of it (at most
        // -3..+2 C). Dryness, snow and the tree line follow the temperature in Grow. strength: [Splat] SlopeSun.
        public Climate OnSlope(Climate c, float x, float z, float gx, float gz, float strength)
        {
            float g2 = gx * gx + gz * gz;
            if (strength <= 0f || g2 < 1e-4f) return c;
            float lat = startLatitude, south = 1f;   // the equator lies to the south (-Z)
            if (zonesKm > 0f)
            {
                double p = (z / 1000.0 / zonesKm + startLatitude / 60.0) % 2.0;
                if (p < 0) p += 2.0;
                lat = (float)(60.0 * (1.0 - Math.Abs(p - 1.0)));
                if (p >= 1.0) south = -1f;   // latitude falls northward: the equator is to the north
            }
            float g = (float)Math.Sqrt(g2), tilt = (float)(Math.Atan(g) * 180.0 / Math.PI);
            // The slope faces downhill (-gradient). Towards the equator, turned 22.5 degrees west.
            float ex = -0.38268343f, ez = -0.92387953f * south;
            float facing = (-gx * ex - gz * ez) / g;
            float eff = Clamp(lat - tilt * facing, -80f, 89f);
            float r = (float)(Math.Cos(eff * Math.PI / 180.0) / Math.Cos(Math.Min(lat, 89f) * Math.PI / 180.0));
            c.Sea += strength * Clamp(4f * (r - 1f), -3f, 2f);
            return c;
        }

        // ---- units ----

        // Main thread, every frame: the units within radius of p are read from the disk, or asked of the server.
        public void Tick(Vector2 p, float radius, float now)
        {
            foreach (KeyValuePair<long, Task<float[]>> kv in reading.Where(x => x.Value.IsCompleted).ToList0())
            {
                reading.Remove(kv.Key);
                if (kv.Value.IsFaulted || kv.Value.Result == null) notBefore[kv.Key] = now;   // the server makes it
                else Keep(kv.Key, kv.Value.Result, "disk");
            }
            foreach (KeyValuePair<long, Task<ServerReply>> kv in asked.Where(x => x.Value.IsCompleted).ToList0())
            {
                asked.Remove(kv.Key);
                ServerReply r = kv.Value.IsFaulted ? null : kv.Value.Result;
                float[] unit = r != null && r.Ok ? Decode(r.Body, 0) : null;
                if (unit != null) Keep(kv.Key, unit, "generator");
                else notBefore[kv.Key] = now + 4f;
            }
            if (now < nextLook) return;
            nextLook = now + 0.5f;
            foreach (long key in Around(p, radius))
            {
                float at;
                if (units.ContainsKey(key) || reading.ContainsKey(key) || asked.ContainsKey(key)) continue;
                int u = (int)(key >> 32), v = (int)(uint)key;
                if (!notBefore.TryGetValue(key, out at))
                {
                    reading[key] = Task.Run(() => FromDisk(u, v));
                    continue;
                }
                if (now < at || asked.Count > 0 || !Pregen.WorldOpenOnServer(worldId)) continue;
                asked[key] = ServerApi.Get("/climate" + ServerApi.Query("world", worldId, "u", u, "v", v), 8f);
            }
        }

        // What the disk has around p, now (any thread; the flight is about to start there).
        public void LoadNow(Vector2 p, float radius)
        {
            foreach (long key in Around(p, radius))
            {
                if (units.ContainsKey(key)) continue;
                float[] unit = FromDisk((int)(key >> 32), (int)(uint)key);
                if (unit != null) Keep(key, unit, "disk");
            }
        }

        private void Keep(long key, float[] unit, string from)
        {
            units[key] = unit;
            notBefore.Remove(key);
            Version++;
            if (told) return;
            told = true;
            Log.Info("[BIOME] climate of the ground: first unit (" + (int)(key >> 32) + "," + (int)(uint)key + ") from the " + from);
        }

        private static List<long> Around(Vector2 p, float radius)
        {
            float size = Cell * BlockTerrain.Spacing * Unit, margin = Cell * BlockTerrain.Spacing;
            List<long> keys = new List<long>();
            int u0 = Mathf.FloorToInt((-p.y - radius - margin) / size), u1 = Mathf.FloorToInt((-p.y + radius + margin) / size);
            int v0 = Mathf.FloorToInt((p.x - radius - margin) / size), v1 = Mathf.FloorToInt((p.x + radius + margin) / size);
            for (int u = u0; u <= u1; u++)
            for (int v = v0; v <= v1; v++) keys.Add(Key(u, v));
            return keys;
        }

        private float[] FromDisk(int u, int v)
        {
            if (full != null && !full.DiskOk()) return null;   // other settings: another climate
            try
            {
                if (!Directory.Exists(folder)) return null;
                string path = null;
                DateTime newest = DateTime.MinValue;
                foreach (string d in Directory.GetDirectories(folder))   // one a digest; the server leaves only the world's
                {
                    string f = Path.Combine(d, "c_" + u + "_" + v + ".npy");
                    if (!File.Exists(f) || Directory.GetLastWriteTimeUtc(d) <= newest) continue;
                    newest = Directory.GetLastWriteTimeUtc(d);
                    path = f;
                }
                if (path == null) return null;
                byte[] data = File.ReadAllBytes(path);
                if (data.Length < 10 || data[0] != 0x93 || data[6] != 1) return null;   // NumPy's format, version 1
                int head = 10 + data[8] + (data[9] << 8);
                string text = Encoding.ASCII.GetString(data, 10, Math.Min(head, data.Length) - 10);
                return text.Contains("'<f4'") && text.Contains("(6, 48, 48)") && text.Contains("'fortran_order': False") ? Decode(data, head) : null;
            }
            catch (Exception e)
            {
                Log.Warn("[BIOME] reading the climate unit (" + u + "," + v + "): " + e.Message);
                return null;
            }
        }

        // elevation, temperature, rain, p5, seasonality x 100, rain variability -> our four fields.
        private static float[] Decode(byte[] data, int from)
        {
            int n = Unit * Unit;
            if (data == null || data.Length - from != 6 * n * 4) return null;
            float[] raw = new float[6 * n], unit = new float[Fields * n];
            Buffer.BlockCopy(data, from, raw, 0, raw.Length * 4);
            for (int k = 0; k < n; k++)
            {
                unit[k * Fields] = raw[n + k] + Lapse * Math.Max(raw[k], 0f);
                unit[k * Fields + 1] = raw[4 * n + k] / 100f;
                unit[k * Fields + 2] = raw[2 * n + k];
                unit[k * Fields + 3] = raw[5 * n + k];
                if (float.IsNaN(unit[k * Fields]) || float.IsNaN(unit[k * Fields + 2])) return null;
            }
            return unit;
        }

        // ---- the climate at a place (any thread) ----

        public struct Climate
        {
            public float Sea, Season, Rain, Vary;
        }

        // Looks at the same four cells again and again: one for each worker's loop.
        public sealed class Reader
        {
            private readonly Biomes biomes;
            private int ci = int.MinValue, cj;
            private readonly float[] c = new float[4 * Fields];
            private bool known;

            public Reader(Biomes biomes)
            {
                this.biomes = biomes;
            }

            // At() and the slope's sun (Biomes.OnSlope) with the setting [Splat] SlopeSun.
            public bool At(float x, float z, float gx, float gz, out Climate climate)
            {
                if (!At(x, z, out climate)) return false;
                climate = biomes.OnSlope(climate, x, z, gx, gz, TdConfig.SlopeSun != null ? TdConfig.SlopeSun.Value : 1f);
                return true;
            }

            // False where the climate is not there (yet). natural: with the small irregularities that keep the limits of the biomes from
            // following the coarse cells.
            public bool At(float x, float z, out Climate climate, bool natural = true)
            {
                float cell = Cell * BlockTerrain.Spacing;
                float fi = -z / cell - 0.5f, fj = x / cell - 0.5f;
                int i = Mathf.FloorToInt(fi), j = Mathf.FloorToInt(fj);
                if (i != ci || j != cj) Load(i, j);
                climate = new Climate();
                if (!known) return false;
                float a = fi - i, b = fj - j;
                climate.Sea = Mix(0, a, b);
                climate.Season = Mix(1, a, b);
                climate.Rain = Mix(2, a, b);
                climate.Vary = Mix(3, a, b);
                if (!natural) return true;
                float n = 0.6f * RiverCurrent.Noise(x / 3100.0, z / 3100.0, 51) + 0.4f * RiverCurrent.Noise(x / 900.0, z / 900.0, 52) - 0.5f;
                float m = 0.6f * RiverCurrent.Noise(x / 3700.0, z / 3700.0, 53) + 0.4f * RiverCurrent.Noise(x / 1100.0, z / 1100.0, 54) - 0.5f;
                climate.Sea += 3f * n;
                climate.Rain *= 1f + 0.7f * m;
                return true;
            }

            private float Mix(int f, float a, float b)
            {
                float top = c[f] + (c[Fields + f] - c[f]) * b, low = c[2 * Fields + f] + (c[3 * Fields + f] - c[2 * Fields + f]) * b;
                return top + (low - top) * a;
            }

            private void Load(int i, int j)
            {
                ci = i;
                cj = j;
                known = true;
                for (int k = 0; k < 4; k++)
                {
                    int r = i + k / 2, q = j + k % 2, u = LowGridStore.FloorDiv(r, Unit), v = LowGridStore.FloorDiv(q, Unit);
                    float[] unit;
                    if (!biomes.units.TryGetValue(Key(u, v), out unit))
                    {
                        known = false;
                        ci = int.MinValue;   // look again next time
                        return;
                    }
                    Array.Copy(unit, ((r - u * Unit) * Unit + q - v * Unit) * Fields, c, k * Fields, Fields);
                }
            }
        }

        // ---- the rules (biomes.growth) ----

        public static Growth Grow(Climate c, float height)
        {
            float t = c.Sea - Lapse * Math.Max(height, 0f), amp = Math.Max(1.41421356f * c.Season, 0.1f), rain = Math.Max(c.Rain, 1f), warm = t + 0.9f * amp;
            double a = Math.Acos(-Clamp((t - 0.9f) / amp, -1f, 1f));
            float season = (float)(a / Math.PI * 365.0), mean = t + amp * (float)(Math.Sin(a) / Math.Max(a, 1e-3));
            double a0 = Math.Acos(-Clamp(t / amp, -1f, 1f));
            float bio = Clamp((float)((t * a0 + amp * Math.Sin(a0)) / Math.PI), 0f, 30f), dry = 58.93f * bio / rain;
            float cold = Smooth(5.4f, 7.4f, mean) * Smooth(75f, 110f, season);
            float d = dry / 1.2f, g = dry / 6f;
            float line = (-296f + (float)Math.Sqrt(64396f + 36f * Math.Min(rain, 4000f))) / 18f;
            float snow = 1f - Smooth(line - 0.5f, line + 1.5f, warm);
            return new Growth
            {
                Trees = cold / (1f + d * d * d) * (1f - 0.35f * Smooth(50f, 110f, c.Vary)) * (1f - snow),
                Grass = Smooth(1f, 5f, warm) / (1f + g * g * g) * (1f - snow),
                Snow = snow, Dry = dry, Temp = t,
            };
        }

        // Height (m) where the permanent snow of a climate starts (Grow's Snow is a half there); below 0: at the sea already.
        public static float SnowHeight(Climate c)
        {
            float line = (-296f + (float)Math.Sqrt(64396f + 36f * Math.Min(Math.Max(c.Rain, 1f), 4000f))) / 18f;
            return (c.Sea + 0.9f * Math.Max(1.41421356f * c.Season, 0.1f) - line - 0.5f) / Lapse;
        }

        // How wooded the very place is: woods and clearings, so that about `trees` of the land is under trees. 0..1.
        public static float Wooded(float x, float z, float trees)
        {
            float n = 0.5f * RiverCurrent.Noise(x / 640.0, z / 640.0, 61) + 0.3f * RiverCurrent.Noise(x / 230.0, z / 230.0, 62) + 0.2f * RiverCurrent.Noise(x / 80.0, z / 80.0, 63);
            n = Smooth(0.22f, 0.78f, n);   // spread out: the sum stays near the middle
            return Smooth(n - 0.12f, n + 0.12f, trees * 1.2f - 0.1f);
        }

        private static float Clamp(float v, float a, float b) => v < a ? a : v > b ? b : v;

        internal static float Smooth(float a, float b, float x)
        {
            float t = Clamp((x - a) / (b - a), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }

    internal static class SmallLists
    {
        private static class Empty<T>
        {
            public static readonly List<T> List = new List<T>();
        }

        // ToList without a new list when there is nothing in it (asked every frame).
        public static List<T> ToList0<T>(this IEnumerable<T> items)
        {
            List<T> list = null;
            foreach (T item in items) (list ?? (list = new List<T>())).Add(item);
            return list ?? Empty<T>.List;
        }
    }
}
