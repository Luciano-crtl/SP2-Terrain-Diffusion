using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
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

            // The slope-wind heightmap's area covers all the islands' terrain (measured by the game at the first island load).
            Dictionary<string, object> region = null;
            WindHeightmapSource wind = WindHeightmapSource.Instance;
            if (wind != null && wind.HeightmapTexture != null)
                region = Rect(wind.WorldOrigin, wind.WorldOrigin + wind.WorldSize);

            Write(islands.Values, region);
            int withBounds = islands.Values.Count(i => i.HasBounds);
            Log.Info("[FOOTPRINT] " + islands.Count + " islands baked (" + withBounds + " with terrain bounds, " + seen + " in this flight)" +
                     (region != null ? "; heightmap area " + Fmt(wind.WorldSize.x / 1000f) + " x " + Fmt(wind.WorldSize.y / 1000f) + " km" : "") +
                     " -> " + FilePath);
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

        private static void Write(IEnumerable<Island> islands, Dictionary<string, object> region)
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
