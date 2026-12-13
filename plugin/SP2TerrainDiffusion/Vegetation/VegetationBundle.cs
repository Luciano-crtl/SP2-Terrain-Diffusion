using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SP2TerrainDiffusion.Vegetation
{
    // Our shaders for the trees, built by the Unity project unity/TdVegetation (BuildVegetationBundle) for the game's Unity and URP, read
    // from BepInEx/TerrainDiffusion/tdvegetation. Loaded once a session: an AssetBundle stays loaded across F6, so a second load would fail.
    internal static class VegetationBundle
    {
        public const string FileName = "tdvegetation";
        private static AssetBundle bundle;
        private static bool tried;

        public static Shader Tree { get; private set; }
        public static Shader Impostor { get; private set; }
        public static ComputeShader Cull { get; private set; }

        public static string FilePath => Path.Combine(Path.Combine(BepInEx.Paths.BepInExRootPath, "TerrainDiffusion"), FileName);

        // False with the reason in the log.
        public static bool Load()
        {
            if (Tree != null && Impostor != null && Cull != null) return true;
            if (tried) return false;
            tried = true;
            try
            {
                bundle = AssetBundle.GetAllLoadedAssetBundles().FirstOrDefault(b => b != null && b.name == FileName);
                if (bundle == null)
                {
                    if (!File.Exists(FilePath))
                    {
                        Log.Warn("[VEG] no " + FilePath + ": our own trees are off (build it with unity/TdVegetation, BuildVegetationBundle)");
                        return false;
                    }
                    bundle = AssetBundle.LoadFromFile(FilePath);
                }
                if (bundle == null)
                {
                    Log.Warn("[VEG] " + FilePath + " is not an asset bundle of this Unity: our own trees are off");
                    return false;
                }
                Tree = bundle.LoadAsset<Shader>("assets/vegetation/tdtree.shader");
                Impostor = bundle.LoadAsset<Shader>("assets/vegetation/tdimpostor.shader");
                Cull = bundle.LoadAsset<ComputeShader>("assets/vegetation/tdcull.compute");
                string missing = (Tree == null ? " tree shader" : "") + (Impostor == null ? " impostor shader" : "") + (Cull == null ? " culling" : "");
                if (missing.Length > 0)
                {
                    Log.Warn("[VEG] the bundle lacks:" + missing + "; our own trees are off");
                    return false;
                }
                if (!Tree.isSupported || !Impostor.isSupported)
                {
                    Log.Warn("[VEG] the graphics card can't run our tree shaders (tree " + Tree.isSupported + ", impostor " + Impostor.isSupported + ")");
                    return false;
                }
                Log.Info("[VEG] shaders loaded from " + FilePath + " (" + new FileInfo(FilePath).Length / 1024 + " KB)");
                return true;
            }
            catch (Exception e)
            {
                Log.Warn("[VEG] reading " + FilePath + ": " + e.Message);
                return false;
            }
        }
    }
}
