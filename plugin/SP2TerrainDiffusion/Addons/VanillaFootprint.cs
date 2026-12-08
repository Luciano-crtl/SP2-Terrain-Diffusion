using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Unity.Collections;
using Assets.Scripts;
using Assets.Scripts.Environment.Wind;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.Proximity;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Addons
{
    // Where the vanilla islands are, for "Vanilla + procedural" worlds: the generator keeps them in a lake (P6). Recorded once from a
    // flight on the default map: each island's proximity placeholder (name, position) and, for the islands loaded at that moment, the
    // real extent of their terrain tiles. Later flights add what earlier ones did not see. File: <data>\vanilla_footprint.json.
    internal static class VanillaFootprint
    {
        private const string FileName = "vanilla_footprint.json";
        private const string HeightmapFile = "vanilla_heightmap.f32";
        private static readonly FieldInfo ItemsField =
            typeof(ProximityLoader).GetField("_proximityLoadedObjects", BindingFlags.Instance | BindingFlags.NonPublic);

        private static float bakeAt = -1f;

        public static string FilePath => Path.Combine(WorldStore.DataRoot, FileName);

        // The flight scene of the default map is loading: record the islands once they have had time to load.
        public static void ScheduleBake()
        {
            bakeAt = Time.unscaledTime + Mathf.Max(1f, TdConfig.FootprintBakeDelay.Value);
        }

        public static void Cancel()
        {
            bakeAt = -1f;
        }

        public static void Tick()
        {
            if (bakeAt < 0f || Time.unscaledTime < bakeAt) return;
            bakeAt = -1f;
            try
            {
                Bake();
            }
            catch (Exception e)
            {
                Log.Warn("[FOOTPRINT] recording the vanilla islands failed: " + e);
            }
        }

        private sealed class Island
        {
            public string Name;
            public Vector3 Position;
            public bool HasBounds;
            public Vector2 Min, Max;
            public float Top;
        }

        private static void Bake()
        {
            ProximityLoader loader = ProximityLoader.Instance;
            if (loader == null || GameWorld.Instance == null || ItemsField == null) return;
            Vector3 offset = GameWorld.Instance.FloatingOriginOffset;

            Dictionary<string, Island> islands = Read();
            int seen = 0;
            IList items = ItemsField.GetValue(loader) as IList;
            if (items != null)
            {
                foreach (object item in items)
                {
                    ProximityLoader.ProximityLoaderItem entry = item as ProximityLoader.ProximityLoaderItem;
                    ProximityLoadedTerrain placeholder = entry != null ? entry.Placeholder as ProximityLoadedTerrain : null;
                    if (placeholder == null) continue;
                    seen++;
                    Island island;
                    if (!islands.TryGetValue(placeholder.Name, out island))
                        islands[placeholder.Name] = island = new Island { Name = placeholder.Name };
                    island.Position = placeholder.Position + offset;

                    List<Terrain> terrains = placeholder.Terrains.Where(t => t != null && t.terrainData != null).ToList();
                    if (terrains.Count == 0) continue;
                    Vector2 min = new Vector2(float.MaxValue, float.MaxValue), max = new Vector2(float.MinValue, float.MinValue);
                    float top = float.MinValue;
                    foreach (Terrain t in terrains)
                    {
                        Vector3 p = t.transform.position + offset;
                        Vector3 s = t.terrainData.size;
                        min = Vector2.Min(min, new Vector2(p.x, p.z));
                        max = Vector2.Max(max, new Vector2(p.x + s.x, p.z + s.z));
                        top = Mathf.Max(top, p.y + s.y);
                    }
                    island.HasBounds = true;
                    island.Min = min;
                    island.Max = max;
                    island.Top = top;
                }
            }

            // The slope-wind heightmap's area covers all the islands' terrain (measured by the game at the first island load). Only kept
            // when it does cover the islands seen: if a tile of ours was the first terrain the wind source saw, it measured that instead.
            Dictionary<string, object> region = null;
            WindHeightmapSource wind = WindHeightmapSource.Instance;
            if (wind != null && wind.HeightmapTexture != null)
            {
                Vector2 wMin = wind.WorldOrigin, wMax = wind.WorldOrigin + wind.WorldSize;
                bool covers = islands.Values.Where(i => i.HasBounds)
                    .All(i => i.Min.x >= wMin.x - 100f && i.Min.y >= wMin.y - 100f && i.Max.x <= wMax.x + 100f && i.Max.y <= wMax.y + 100f);
                if (covers) region = Rect(wMin, wMax);
                else Log.Warn("[FOOTPRINT] the slope-wind area " + Fmt(wind.WorldSize.x / 1000f) + " x " + Fmt(wind.WorldSize.y / 1000f) +
                              " km does not cover the islands: not recorded");
            }

            if (region == null)
            {
                // Keep an earlier one if it is plausible (an earlier bake may have recorded one of our 7.7 km tiles).
                Dictionary<string, object> old = ReadRegion();
                if (old != null && MiniJson.Num(old, "maxX") - MiniJson.Num(old, "minX") >= 10000.0 &&
                    MiniJson.Num(old, "maxZ") - MiniJson.Num(old, "minZ") >= 10000.0)
                    region = old;
            }
            Dictionary<string, object> heightmap = region != null ? ExportHeightmap(wind) : null;
            if (heightmap == null) heightmap = ReadSection("heightmap");
            Write(islands.Values, region, heightmap);
            int withBounds = islands.Values.Count(i => i.HasBounds);
            Log.Info("[FOOTPRINT] " + islands.Count + " islands baked (" + withBounds + " with terrain bounds, " + seen + " in this flight)" +
                     (region != null ? "; heightmap area " + Fmt(wind.WorldSize.x / 1000f) + " x " + Fmt(wind.WorldSize.y / 1000f) + " km" : "") +
                     " -> " + FilePath);
        }

        // The rectangle "Vanilla + procedural" keeps for the vanilla islands (absolute metres): the union of the islands' terrain bounds;
        // else the slope-wind area if it is plausible; else the built-in area of SimplePlanes 2's islands (game 0.1.100).
        public static void ReservedArea(out float minX, out float minZ, out float maxX, out float maxZ, out string source)
        {
            minX = 0f; minZ = -40500f; maxX = 16200f; maxZ = 8100f;
            source = "built-in area (no vanilla_footprint.json yet)";
            try
            {
                List<Island> withBounds = Read().Values.Where(i => i.HasBounds).ToList();
                if (withBounds.Count > 0)
                {
                    minX = withBounds.Min(i => i.Min.x);
                    minZ = withBounds.Min(i => i.Min.y);
                    maxX = withBounds.Max(i => i.Max.x);
                    maxZ = withBounds.Max(i => i.Max.y);
                    source = "vanilla_footprint.json, " + withBounds.Count + " island(s)";
                    return;
                }
                Dictionary<string, object> area = ReadRegion();
                if (area != null && MiniJson.Num(area, "maxX") - MiniJson.Num(area, "minX") >= 10000.0 &&
                    MiniJson.Num(area, "maxZ") - MiniJson.Num(area, "minZ") >= 10000.0)
                {
                    minX = (float)MiniJson.Num(area, "minX");
                    minZ = (float)MiniJson.Num(area, "minZ");
                    maxX = (float)MiniJson.Num(area, "maxX");
                    maxZ = (float)MiniJson.Num(area, "maxZ");
                    source = "vanilla_footprint.json heightmap area";
                }
            }
            catch (Exception e)
            {
                Log.Warn("[FOOTPRINT] reading " + FilePath + ": " + e.Message);
            }
        }

        private static Dictionary<string, object> ReadRegion()
        {
            return ReadSection("heightmapArea");
        }

        private static Dictionary<string, object> ReadSection(string name)
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                return MiniJson.Obj(MiniJson.Parse(File.ReadAllText(FilePath)), name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The vanilla islands' heights for the map (key M): mip 0 of the slope-wind heightmap (metres, sea level where there is no
        // island, row 0 = north), written as raw float32 next to the footprint. Only while the scene's own arrays are in the source.
        private static Dictionary<string, object> ExportHeightmap(WindHeightmapSource wind)
        {
            if (Wind.WindHeightmapFeeder.OursInstalled) return null;
            try
            {
                if (!wind.MipLevels.IsCreated || wind.MipLevels.Length == 0 || !wind.HeightmapData.IsCreated) return null;
                MipLevelInfo mip = wind.MipLevels[0];
                int n = mip.Width * mip.Height;
                if (mip.Width < 2 || mip.Height < 2 || mip.Offset < 0 || mip.Offset + n > wind.HeightmapData.Length) return null;
                float[] heights = new float[n];
                NativeArray<float>.Copy(wind.HeightmapData, mip.Offset, heights, 0, n);
                byte[] bytes = new byte[n * 4];
                Buffer.BlockCopy(heights, 0, bytes, 0, bytes.Length);
                string path = Path.Combine(WorldStore.DataRoot, HeightmapFile);
                Directory.CreateDirectory(WorldStore.DataRoot);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                Vector2 min = wind.WorldOrigin, max = wind.WorldOrigin + wind.WorldSize;
                Dictionary<string, object> meta = Rect(min, max);
                meta["file"] = HeightmapFile;
                meta["width"] = mip.Width;
                meta["height"] = mip.Height;
                Log.Info("[FOOTPRINT] vanilla heightmap " + mip.Width + "x" + mip.Height + " written for the map -> " + path);
                return meta;
            }
            catch (Exception e)
            {
                Log.Warn("[FOOTPRINT] writing the vanilla heightmap failed: " + e.Message);
                return null;
            }
        }

        private static Dictionary<string, Island> Read()
        {
            Dictionary<string, Island> result = new Dictionary<string, Island>();
            try
            {
                if (!File.Exists(FilePath)) return result;
                object root = MiniJson.Parse(File.ReadAllText(FilePath));
                List<object> list = MiniJson.Arr(root, "islands");
                if (list == null) return result;
                foreach (object o in list)
                {
                    Island island = new Island
                    {
                        Name = MiniJson.Str(o, "name"),
                        Position = new Vector3((float)MiniJson.Num(o, "x"), (float)MiniJson.Num(o, "y"), (float)MiniJson.Num(o, "z")),
                    };
                    Dictionary<string, object> b = MiniJson.Obj(o, "bounds");
                    if (b != null)
                    {
                        island.HasBounds = true;
                        island.Min = new Vector2((float)MiniJson.Num(b, "minX"), (float)MiniJson.Num(b, "minZ"));
                        island.Max = new Vector2((float)MiniJson.Num(b, "maxX"), (float)MiniJson.Num(b, "maxZ"));
                        island.Top = (float)MiniJson.Num(b, "top");
                    }
                    if (!string.IsNullOrEmpty(island.Name)) result[island.Name] = island;
                }
            }
            catch (Exception e)
            {
                Log.Warn("[FOOTPRINT] couldn't read " + FilePath + " (it is rewritten): " + e.Message);
            }
            return result;
        }

        private static void Write(IEnumerable<Island> islands, Dictionary<string, object> region, Dictionary<string, object> heightmap)
        {
            List<object> list = new List<object>();
            foreach (Island i in islands.OrderBy(i => i.Name, StringComparer.Ordinal))
            {
                Dictionary<string, object> o = new Dictionary<string, object>
                {
                    { "name", i.Name },
                    { "x", Math.Round(i.Position.x, 1) },
                    { "y", Math.Round(i.Position.y, 1) },
                    { "z", Math.Round(i.Position.z, 1) },
                };
                if (i.HasBounds)
                {
                    Dictionary<string, object> b = Rect(i.Min, i.Max);
                    b["top"] = Math.Round(i.Top, 1);
                    o["bounds"] = b;
                }
                list.Add(o);
            }
            Dictionary<string, object> root = new Dictionary<string, object>
            {
                { "version", 1 },
                { "game", Application.version },
                { "bakedUtc", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) },
                { "islands", list },
            };
            if (region != null) root["heightmapArea"] = region;
            if (heightmap != null) root["heightmap"] = heightmap;
            Directory.CreateDirectory(WorldStore.DataRoot);
            WorldStore.WriteAtomic(FilePath, Json.Write(root));
        }

        private static Dictionary<string, object> Rect(Vector2 min, Vector2 max)
        {
            return new Dictionary<string, object>
            {
                { "minX", Math.Round(min.x, 1) }, { "minZ", Math.Round(min.y, 1) },
                { "maxX", Math.Round(max.x, 1) }, { "maxZ", Math.Round(max.y, 1) },
            };
        }

        private static string Fmt(float v)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}
