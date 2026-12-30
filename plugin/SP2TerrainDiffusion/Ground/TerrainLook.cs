using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JBooth.MicroSplat;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // SP2's own terrain look (the MicroSplat material and its texture layers), taken from one of the game's island prefabs and put on our
    // terrain tiles. Same approach as Classic Islands (Sp2Reference / Sp2Restyle): copy the MicroSplatTerrain fields by reflection,
    // then Sync(). The capture is kept for the whole game session.
    internal static class TerrainLook
    {
        private const string IslandPrefab = "Flight/Locations/SPN/SPNIsland";

        // Maps MicroSplat keeps per island: they are drawn over the whole tile, so on another terrain they are wrong.
        private static readonly HashSet<string> TerrainSpecific = new HashSet<string>
        {
            "heightMap", "normalMap", "heightMapScale", "perPixelNormal", "streamTexture", "cavityMap", "procBiomeMask", "procBiomeMask2",
            "snowMaskOverride", "tintMapOverride", "globalNormalOverride", "globalSAOMOverride", "globalEmisOverride", "scatterMapOverride",
            "clipMap", "blendMat", "blendMatInstance",
        };

        private static ResourceRequest request;
        private static Dictionary<FieldInfo, object> fields;
        private static TerrainLayer[] layers;
        private static float basemapDistance = 1000f;
        private static float pixelError = 5f;
        private static bool drawInstanced = true;
        private static bool failed;

        public static TerrainLayer[] Layers => IsValid ? layers : null;

        // The island's MicroSplat material (shared with the islands: read only).
        public static Material Template
        {
            get
            {
                if (!IsValid) return null;
                foreach (KeyValuePair<FieldInfo, object> pair in fields)
                    if (pair.Key.Name == "templateMaterial") return pair.Value as Material;
                return null;
            }
        }

        // Layers by name, as Splat paints them; -1: none.
        public static int ForestFloorLayer => LayerNamed("Mossy_Dirt_6");
        public static int SnowLayer => LayerNamed("snow");

        private static int LayerNamed(string part)
        {
            if (!IsValid) return -1;
            for (int i = 0; i < layers.Length; i++)
                if (layers[i].name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return i;
            return -1;
        }

        private static bool IsValid => fields != null && layers != null && layers.Length > 0 && layers.All(l => l != null);

        // Starts loading the island prefab in the background (no hitch). Get() finishes it if it is still loading.
        public static void BeginCapture()
        {
            if (IsValid || request != null) return;
            failed = false;
            try
            {
                request = Resources.LoadAsync<GameObject>(IslandPrefab);
            }
            catch (Exception e)
            {
                Log.Warn("[LOOK] couldn't start loading " + IslandPrefab + ": " + e.Message);
                failed = true;
            }
        }

        // True when the look is ready. Reading request.asset before the load is done makes Unity finish it at once.
        public static bool Ensure()
        {
            if (IsValid) return true;
            if (failed) return false;
            if (request == null) BeginCapture();
            if (request == null) return false;

            try
            {
                GameObject prefab = request.asset as GameObject;
                request = null;
                try
                {
                    TreeModels.Capture(prefab);
                }
                catch (Exception e)
                {
                    Log.Warn("[TREES] the game's trees can't be read: " + e);
                }
                MicroSplatTerrain source = prefab == null ? null : prefab.GetComponentsInChildren<MicroSplatTerrain>(true)
                    .Where(IsSp2Tile)
                    .OrderByDescending(m => m.terrain.terrainData.heightmapResolution)
                    .FirstOrDefault();
                if (source == null)
                {
                    failed = true;
                    Log.Warn("[LOOK] no MicroSplat terrain found in " + IslandPrefab + ": the test terrain uses a plain material");
                    return false;
                }
                Capture(source);
                return IsValid;
            }
            catch (Exception e)
            {
                failed = true;
                Log.Warn("[LOOK] SP2 terrain reference capture failed: " + e);
                return false;
            }
        }

        private static bool IsSp2Tile(MicroSplatTerrain m)
        {
            return m != null && m.terrain != null && m.terrain.terrainData != null && m.templateMaterial != null &&
                   m.terrain.terrainData.terrainLayers != null && m.terrain.terrainData.terrainLayers.Length > 0;
        }

        private static void Capture(MicroSplatTerrain source)
        {
            Dictionary<FieldInfo, object> copied = new Dictionary<FieldInfo, object>();
            List<string> perTerrain = new List<string>();
            for (Type type = typeof(MicroSplatTerrain); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (field.Name == "terrain" || field.Name == "matInstance" || field.Name.StartsWith("customControl", StringComparison.Ordinal) ||
                        field.IsInitOnly || typeof(Delegate).IsAssignableFrom(field.FieldType))
                        continue;
                    object value = field.GetValue(source);
                    if (TerrainSpecific.Contains(field.Name))
                    {
                        if (value is UnityEngine.Object o && o != null) perTerrain.Add(field.Name);
                        if (!TdConfig.CopyTerrainSpecificMaps.Value) continue;
                    }
                    copied[field] = value;
                }
            }

            fields = copied;
            layers = source.terrain.terrainData.terrainLayers;
            basemapDistance = source.terrain.basemapDistance;
            pixelError = source.terrain.heightmapPixelError;
            drawInstanced = source.terrain.drawInstanced;

            Log.Info("[LOOK] SP2 terrain reference captured: " + layers.Length + " layers from '" + source.terrain.terrainData.name +
                     "' (material '" + (source.templateMaterial != null ? source.templateMaterial.name : "?") + "')");
            Log.Info("[LOOK] layers: " + string.Join(", ", layers.Select((l, i) => i + "=" + (l != null ? l.name : "null"))));
            if (perTerrain.Count > 0)
                Log.Info("[LOOK] island-specific maps " + (TdConfig.CopyTerrainSpecificMaps.Value ? "copied" : "left out") + ": " +
                         string.Join(", ", perTerrain));
        }

        // The layer to paint the whole test terrain with.
        public static int PaintLayer()
        {
            if (!IsValid) return -1;
            string keyword = (TdConfig.PaintLayerKeyword.Value ?? "").Trim();
            if (keyword.Length > 0)
            {
                for (int i = 0; i < layers.Length; i++)
                    if (layers[i].name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return i;
            }
            return 0;
        }

        // Puts SP2's material on a tile. The tile's terrainData must already have the captured layers.
        public static void Apply(Terrain terrain)
        {
            if (!IsValid) return;
            terrain.basemapDistance = basemapDistance;
            terrain.heightmapPixelError = pixelError;
            terrain.drawInstanced = drawInstanced;
            MicroSplatTerrain microSplat = terrain.GetComponent<MicroSplatTerrain>();
            if (microSplat == null)
            {
                microSplat = terrain.gameObject.AddComponent<MicroSplatTerrain>();
                foreach (KeyValuePair<FieldInfo, object> pair in fields)
                    pair.Key.SetValue(microSplat, pair.Value);
                microSplat.terrain = terrain;
                terrain.gameObject.AddComponent<TileLook>().Follow(microSplat);
            }
            microSplat.Sync();
            GroundSheen.OnApplied(microSplat);
        }

        private static readonly int SnowRange = Shader.PropertyToID("_SnowHeightAngleRange");
        private static readonly List<TileLook> looks = new List<TileLook>();
        private static bool snowTold;

        // The island's material puts snow of its own on everything above 480 m (x; full y = 200 m higher; z and w: the cosines of the slopes
        // it lies on), whatever is painted there. On our tiles it starts at `from`, where the climate has snow that never melts, so its
        // blending with the rock, pixel by pixel, stays.
        public static void SetSnow(Terrain terrain, float from)
        {
            TileLook look = terrain != null ? terrain.GetComponent<TileLook>() : null;
            if (look == null) return;
            look.SnowFrom = TdConfig.ShaderSnow.Value ? from : Splat.NoSnow;
            MicroSplatTerrain m = terrain.GetComponent<MicroSplatTerrain>();
            if (m != null && m.matInstance != null) look.Dress(m.matInstance);
        }

        // For the log: on how many of the tiles in sight the material really has our snow height.
        public static string SnowCheck()
        {
            int n = 0, good = 0;
            looks.RemoveAll(l => l == null);
            foreach (TileLook l in looks)
            {
                if (!l.isActiveAndEnabled || float.IsNaN(l.SnowFrom)) continue;
                Terrain t = l.GetComponent<Terrain>();
                Material m = t != null ? t.materialTemplate : null;
                if (m == null || !m.HasProperty(SnowRange)) continue;
                n++;
                if (Mathf.Abs(m.GetVector(SnowRange).x - l.SnowFrom) < 0.5f) good++;
            }
            return good + "/" + n;
        }

        // Our changes to one tile's copy of the island's material. MicroSplat copies the island's values over it at every Sync: in the tile's
        // first frame (Start), each time a spare tile is shown again (OnEnable), and when the game syncs all terrains. So they are put on
        // after each one.
        private sealed class TileLook : MonoBehaviour
        {
            public float SnowFrom = float.NaN;   // not known yet: the game's

            public void Follow(MicroSplatTerrain tile)
            {
                tile.OnMaterialSync += Dress;
                looks.Add(this);
            }

            public void Dress(Material material)
            {
                GroundSheen.Dress(material);
                if (float.IsNaN(SnowFrom) || !material.HasProperty(SnowRange)) return;
                Vector4 v = material.GetVector(SnowRange);
                if (!snowTold)
                {
                    snowTold = true;
                    Log.Info("[LOOK] the game's own snow started at " + v.x.ToString("0") + " m (material '" + material.name + "'); on our ground it follows the climate" +
                             (TdConfig.ShaderSnow.Value ? "" : " (off: only painted snow)"));
                }
                v.x = SnowFrom;
                v.y = Mathf.Max(v.y, 50f);
                material.SetVector(SnowRange, v);
            }
        }
    }
}
