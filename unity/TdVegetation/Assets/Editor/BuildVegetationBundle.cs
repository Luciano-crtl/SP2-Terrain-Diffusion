using System.IO;
using UnityEditor;
using UnityEngine;

// Packs the shaders of our own trees into one AssetBundle, "tdvegetation", for SP2 Terrain Diffusion (Ground/Vegetation in the plugin).
// From the command line (the editor must not have the project open):
//   Unity.exe -batchmode -nographics -quit -projectPath unity/TdVegetation -executeMethod BuildVegetationBundle.Build [-deployTo <folder>]
// The bundle is written to unity/TdVegetation/AssetBundles/tdvegetation and, with -deployTo, copied there too
// (the plugin reads BepInEx/TerrainDiffusion/tdvegetation).
public static class BuildVegetationBundle
{
    private const string BundleName = "tdvegetation";
    private static readonly string[] Assets =
    {
        "Assets/Vegetation/TdTree.shader",
        "Assets/Vegetation/TdImpostor.shader",
        "Assets/Vegetation/TdCull.compute",
    };

    [MenuItem("SP2 Terrain Diffusion/Build vegetation bundle")]
    public static void Build()
    {
        foreach (string a in Assets)
            if (!File.Exists(a))
            {
                Fail("missing " + a);
                return;
            }
        string output = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "AssetBundles");
        Directory.CreateDirectory(output);
        AssetBundleBuild bundle = new AssetBundleBuild { assetBundleName = BundleName, assetNames = Assets };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(output, new[] { bundle }, BuildAssetBundleOptions.ChunkBasedCompression,
                                                                       BuildTarget.StandaloneWindows64);
        if (manifest == null)
        {
            Fail("the build failed; the errors are above");
            return;
        }
        string file = Path.Combine(output, BundleName);
        Debug.Log("[TDVEG] bundle built: " + file + " (" + new FileInfo(file).Length / 1024 + " KB)");
        string[] args = System.Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "-deployTo")
            {
                string to = args[i + 1];
                if (to.ToLowerInvariant().Contains("steamapps"))
                {
                    Fail("refusing to copy into a Steam install: " + to);
                    return;
                }
                Directory.CreateDirectory(to);
                File.Copy(file, Path.Combine(to, BundleName), true);
                Debug.Log("[TDVEG] copied to " + to);
            }
    }

    private static void Fail(string why)
    {
        Debug.LogError("[TDVEG] " + why);
        if (Application.isBatchMode) EditorApplication.Exit(1);
    }
}
