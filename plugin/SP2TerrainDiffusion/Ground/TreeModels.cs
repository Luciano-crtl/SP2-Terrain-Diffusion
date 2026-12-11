using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Assets.Scripts.Environment.Vegetation;
using GPUInstancerPro;
using GPUInstancerPro.TerrainModule;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    internal enum TreeKind { Broadleaf, Conifer, Palm, Bush, Dead, Umbrella, Cactus }

    // The game's own trees, from the island prefab TerrainLook also uses: each model with the settings its GPU Instancer manager draws it with
    // (distant billboards included) and the sizes it is planted in there. Kept for the whole session.
    internal static class TreeModels
    {
        internal sealed class Model
        {
            public string Name;
            public TreeKind Kind;
            public GPUIPrototype Source;     // the game's; never changed
            public Vector3 PrefabScale = Vector3.one;
            public float Height;             // m, at scale 1
            public float Width0 = 0.9f, Width1 = 1.1f, Height0 = 0.9f, Height1 = 1.1f;
            public float Sink;               // m of it under the ground, at scale 1
            public int Planted;              // how many the island has
        }

        public static readonly List<Model> Models = new List<Model>();
        public static GPUIProfile Profile;

        public static void Capture(GameObject prefab)
        {
            if (Models.Count > 0 || prefab == null) return;
            foreach (GPUITreeManager manager in prefab.GetComponentsInChildren<GPUITreeManager>(true))
            {
                if (Profile == null) Profile = manager.defaultProfile;
                for (int i = 0; i < manager.GetPrototypeCount(); i++)
                {
                    GPUIPrototype p = manager.GetPrototype(i);
                    if (p != null && p.isEnabled && p.prefabObject != null) Add(p);
                }
            }
            string from = "the island's tree manager";
            if (Models.Count == 0)
            {
                from = "the island's terrains";
                foreach (Terrain t in prefab.GetComponentsInChildren<Terrain>(true))
                    if (t.terrainData != null)
                        foreach (TreePrototype p in t.terrainData.treePrototypes)
                            if (p.prefab != null) Add(new GPUIPrototype(p.prefab, null));
            }
            if (Models.Count == 0)
            {
                Log.Warn("[TREES] no tree models in the game's island prefab: no trees");
                return;
            }
            Sizes(prefab);
            try
            {
                AddSpare();
            }
            catch (Exception e)
            {
                Log.Warn("[TREES] palms, bushes and flat-topped trees: " + e.Message);
            }
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[TREES] " + Models.Count + " tree model(s) from " + from + ": " + string.Join("; ", Models.Select(m => m.Name + " (" + m.Kind + ", " +
                     m.Height.ToString("0.#", inv) + " m, x" + m.Height0.ToString("0.0", inv) + ".." + m.Height1.ToString("0.0", inv) + ", " + m.Planted + " planted, " +
                     LodText(m.Source.prefabObject) + (m.Source.isGenerateBillboard ? ", billboard" + (m.Source.billboardAsset != null ? "" : " made in game") : "") + ")")));
        }

        // Models in the game's files that its islands don't plant with the instancer (seen working in the game with TreeShow).
        private static void AddSpare()
        {
            // Small trees with a flat crown on a thin trunk (6 to 10 m), and one of 20 m.
            for (int k = 1; k <= 3; k++) Spare("prefabs/tree" + k, TreeKind.Umbrella, 0.7f, 1.3f);
            Spare("prefabs/tree4", TreeKind.Umbrella, 0.6f, 1.1f);
            Spare("prefabs/tree6", TreeKind.Umbrella, 0.4f, 0.8f);
            // Bushes: the same crowns with the trunk in the ground.
            for (int k = 1; k <= 3; k++) Spare("prefabs/tree" + k, TreeKind.Bush, 0.3f, 0.75f, 2.2f + 0.3f * k);
            Spare("prefabs/foliagetestprefab", TreeKind.Bush, 0.6f, 1.3f);
            for (int k = 1; k <= 4; k++) Spare("cact" + k + "/cact" + k, TreeKind.Cactus, 0.7f, 1.6f);
            Spare("palm/palm", TreeKind.Palm, 0.6f, 1.1f);
            Spare("palm/palm (group)", TreeKind.Palm, 0.6f, 1.1f);
        }

        private static GameObject store;   // inactive: copies of models whose materials had to be changed

        private static void Spare(string path, TreeKind kind, float least, float most, float sink = 0f)
        {
            GameObject model = Resources.Load<GameObject>("Environment/Trees/" + path);
            if (model == null)
            {
                Log.Warn("[TREES] no model at " + path);
                return;
            }
            // A copy too for a model used twice: the instancer knows them by the object.
            if (sink > 0f || model.GetComponentsInChildren<Renderer>(true).Any(r => r.sharedMaterials.Any(m => m != null && !TreeShow.IsUrp(m))))
            {
                if (store == null)
                {
                    store = new GameObject("SP2TD tree models");
                    store.SetActive(false);
                    UnityEngine.Object.DontDestroyOnLoad(store);
                }
                string name = model.name;
                model = UnityEngine.Object.Instantiate(model, store.transform);
                model.name = name;
                foreach (Renderer r in model.GetComponentsInChildren<Renderer>(true))
                    r.sharedMaterials = r.sharedMaterials.Select(m => m == null || TreeShow.IsUrp(m) ? m : TreeShow.Convert(m, name)).ToArray();
            }
            Models.Add(new Model
            {
                Name = model.name, Kind = kind, Source = new GPUIPrototype(model, null), PrefabScale = model.transform.localScale, Height = HeightOf(model),
                Width0 = least, Height0 = least, Width1 = most, Height1 = most, Sink = sink,
            });
        }

        private static void Add(GPUIPrototype p)
        {
            if (Models.Any(m => m.Source.prefabObject == p.prefabObject)) return;
            string name = p.prefabObject.name;
            Models.Add(new Model { Name = name, Kind = KindOf(name), Source = p, PrefabScale = p.prefabObject.transform.localScale, Height = HeightOf(p.prefabObject) });
        }

        private static TreeKind KindOf(string name)
        {
            string n = name.ToLowerInvariant();
            if (n.Contains("dead") || n.Contains("stump")) return TreeKind.Dead;
            if (n.Contains("bush") || n.Contains("shrub") || n.Contains("fern")) return TreeKind.Bush;
            if (n.Contains("palm")) return TreeKind.Palm;
            foreach (string k in new[] { "conifer", "pine", "spruce", "fir", "cedar", "larch", "cypress" })
                if (n.Contains(k)) return TreeKind.Conifer;
            return TreeKind.Broadleaf;
        }

        private static float HeightOf(GameObject prefab)
        {
            TreeColliderData c = prefab.GetComponent<TreeColliderData>();
            float h = 0f;
            foreach (MeshFilter f in prefab.GetComponentsInChildren<MeshFilter>(true))
                if (f.sharedMesh != null) h = Mathf.Max(h, f.sharedMesh.bounds.max.y * f.transform.lossyScale.y);
            return h > 0f ? h : c != null ? c.Height : 0f;
        }

        private static string LodText(GameObject prefab)
        {
            LODGroup g = prefab.GetComponent<LODGroup>();
            int tris = 0;
            foreach (MeshFilter f in prefab.GetComponentsInChildren<MeshFilter>(true))
                if (f.sharedMesh != null)
                    for (int s = 0; s < f.sharedMesh.subMeshCount; s++) tris = Mathf.Max(tris, (int)(f.sharedMesh.GetIndexCount(s) / 3));
            return (g != null ? g.lodCount : 1) + " LOD, up to " + tris + " triangles";
        }

        // The sizes and numbers the game plants them in.
        private static void Sizes(GameObject prefab)
        {
            Dictionary<GameObject, Model> by = Models.ToDictionary(m => m.Source.prefabObject);
            foreach (Terrain t in prefab.GetComponentsInChildren<Terrain>(true))
            {
                if (t.terrainData == null) continue;
                TreePrototype[] kinds = t.terrainData.treePrototypes;
                if (kinds.Length == 0) continue;
                TreeInstance[] trees = t.terrainData.treeInstances;
                foreach (TreeInstance tree in trees)
                {
                    Model m;
                    if (tree.prototypeIndex >= kinds.Length || kinds[tree.prototypeIndex].prefab == null || !by.TryGetValue(kinds[tree.prototypeIndex].prefab, out m)) continue;
                    if (m.Planted++ == 0)
                    {
                        m.Width0 = m.Width1 = tree.widthScale;
                        m.Height0 = m.Height1 = tree.heightScale;
                    }
                    m.Width0 = Mathf.Min(m.Width0, tree.widthScale);
                    m.Width1 = Mathf.Max(m.Width1, tree.widthScale);
                    m.Height0 = Mathf.Min(m.Height0, tree.heightScale);
                    m.Height1 = Mathf.Max(m.Height1, tree.heightScale);
                }
            }
        }
    }
}
