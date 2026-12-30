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
    internal enum TreeKind { Broadleaf, Conifer, Palm, Bush, Dead, Umbrella, Cactus, Jungle, Cypress, DesertPlant, Gnarled, Banana, Fern, Rock, Tuft, Reed, Flower, Shrub, Pebble }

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
            public float Distance;           // m it is drawn to (0: as far as the trees); for models without a distant picture
            public bool Cover;               // grass, reeds and flowers: planted by TreePlanter.PlantCover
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
            for (int k = 1; k <= 4; k++) Spare("jungle" + k + "/jungle" + k, TreeKind.Jungle, 0.4f, 1f);
            Spare("palm/palm", TreeKind.Palm, 0.6f, 1.1f);
            Spare("palm/palm (group)", TreeKind.Palm, 0.6f, 1.1f);
            Spare("prefabs/tree5", TreeKind.Cypress, 0.7f, 1.1f);
            // Plants other islands' terrains are planted with: one mesh each, no distant picture, so only drawn near.
            Dictionary<string, GameObject> planted = new Dictionary<string, GameObject>();
            Dictionary<string, Texture2D> small = new Dictionary<string, Texture2D>();
            foreach (string path in new[] { "Flight/Locations/Maywar/MaywarIsland", "Flight/Locations/Krakabloa/JundrooAfbTerrain", "Flight/Locations/Breadcrumbs/Breadcrumb_Grassy1" })
            {
                UnityEngine.Object o = Resources.Load(path);
                IEnumerable<TerrainData> datas = o is TerrainData d ? new[] { d } : o is GameObject g ? g.GetComponentsInChildren<Terrain>(true).Select(t => t.terrainData) : new TerrainData[0];
                foreach (TerrainData data in datas.Where(x => x != null))
                {
                    foreach (TreePrototype p in data.treePrototypes)
                        if (p.prefab != null) planted[p.prefab.name] = p.prefab;
                    foreach (DetailPrototype p in data.detailPrototypes)
                    {
                        if (p.prototype != null) planted[p.prototype.name] = p.prototype;
                        if (p.prototypeTexture != null) small[p.prototypeTexture.name] = p.prototypeTexture;
                    }
                }
                if (o == null) Log.Warn("[TREES] nothing to load at " + path);
            }
            Planted(planted, "Desert Plant", TreeKind.DesertPlant, 0.6f, 1.2f, 0f, 900f);
            Planted(planted, "Gnarled Bush", TreeKind.Gnarled, 0.5f, 0.9f, 0f, 1200f);
            Planted(planted, "Dead Tree", TreeKind.Dead, 0.6f, 1.1f, 0f, 1500f);
            Planted(planted, "BananaPlant", TreeKind.Banana, 0.8f, 1.5f, 0f, 400f);
            Planted(planted, "FernMesh", TreeKind.Fern, 1.6f, 2.6f, 0f, 250f);
            // The fern drawn with the island trees' leaf material too (its own comes out as whole cards).
            if (Models.Count > 0 && Models[Models.Count - 1].Kind == TreeKind.Fern)
                foreach (Renderer r in Models[Models.Count - 1].Source.prefabObject.GetComponentsInChildren<Renderer>(true))
                    r.sharedMaterials = r.sharedMaterials.Select(m => Leaf(m != null ? m.mainTexture as Texture2D : null, "fern") ?? m).ToArray();
            // The small rock: only a road tool of the game points at it. Looked for once, among what is loaded.
            // The road tool's list of roadside objects (in Resources) points at it: loading the list brings it in.
            Resources.Load("ERSideObjectsLog");
            GameObject rock = Resources.FindObjectsOfTypeAll<GameObject>().FirstOrDefault(x => x.name == "rocks_prefab");
            if (rock != null)
            {
                Add(rock, TreeKind.Rock, 0.5f, 2.6f, 0.25f, 700f);
                Add(rock, TreeKind.Pebble, 0.12f, 0.45f, 0.25f, TdConfig.CoverKm.Value * 1000f);
                Models[Models.Count - 1].Cover = true;
            }
            else Log.Info("[TREES] the small rock (rocks_prefab) is not loaded: no rocks");
            // Grass, reeds and flowers near the ground: crossed cards with the pictures of the game's terrain grass.
            float grass = TdConfig.CoverKm.Value * 1000f;
            Cards(small, "grass1", TreeKind.Tuft, 0.9f, grass);
            Cards(small, "grass2", TreeKind.Tuft, 0.9f, grass);
            Cards(small, "grass5", TreeKind.Tuft, 0.8f, grass);
            Cards(small, "grass3", TreeKind.Reed, 1.8f, grass);
            Cards(small, "grass4", TreeKind.Reed, 1.5f, grass);
            Cards(small, "grass6", TreeKind.Flower, 0.6f, grass);
            Cards(small, "grass7", TreeKind.Flower, 0.6f, grass);
            Cards(small, "grass8", TreeKind.Shrub, 1.2f, grass);
            Texture2D daisy = Resources.Load<Texture2D>("Environment/Trees/textures/br_flower_daisy_001");
            if (daisy != null) small["daisy"] = daisy;
            Cards(small, "daisy", TreeKind.Flower, 0.45f, grass);
            // The other islands' terrains and pictures we did not keep.
            Resources.UnloadUnusedAssets();
        }

        // The instancer only has the shader variants the game's own instanced trees use, and URP's plain shader cut out by alpha is not one of
        // them: a material made here draws whole cards. So grass, flowers and the fern copy the leaf material of the island's trees.
        private static Material cutout;
        private static bool looked;

        // A converted leaf, flower or distant picture as the instancer can cut it out: the island leaves' material with its picture and colour.
        private static Material Instanced(Material made, Material from)
        {
            if (from.name.IndexOf("bark", StringComparison.OrdinalIgnoreCase) >= 0) return made;
            Texture2D picture = made.HasProperty("_BaseMap") ? made.GetTexture("_BaseMap") as Texture2D : null;
            Color tint = made.HasProperty("_BaseColor") ? made.GetColor("_BaseColor") : Color.white;
            tint.a = 1f;
            return Leaf(picture, made.name, tint) ?? made;
        }

        private static Material Leaf(Texture2D picture, string name) => Leaf(picture, name, new Color(0.85f, 0.88f, 0.8f, 1f));

        private static Material Leaf(Texture2D picture, string name, Color tint)
        {
            if (!looked)
            {
                looked = true;
                foreach (Model model in Models)
                {
                    if (cutout != null || model.Source == null || model.Source.prefabObject == null || !model.Name.StartsWith("AN_", StringComparison.Ordinal)) continue;
                    foreach (Renderer r in model.Source.prefabObject.GetComponentsInChildren<Renderer>(true))
                        foreach (Material m in r.sharedMaterials)
                        {
                            if (m == null) continue;
                            Log.Info("[TREES] " + model.Name + " material " + m.name + " <" + (m.shader != null ? m.shader.name : "no shader") + ">: " + string.Join(" ", m.shaderKeywords));
                            // The leaves (LitLeafShader, always cut out; no _ALPHATEST_ON keyword), broadleaf first.
                            if (cutout == null && m.shader != null && m.shader.name == "LitLeafShader") cutout = m;
                        }
                }
                if (cutout != null)
                    Log.Info("[TREES] grass and flowers drawn with a copy of " + cutout.name + " <" + (cutout.shader != null ? cutout.shader.name : "no shader") + ">; keywords " +
                             string.Join(" ", cutout.shaderKeywords) + "; textures " + string.Join(" ", cutout.GetTexturePropertyNames()));
            }
            if (cutout == null || picture == null) return null;
            Material c = new Material(cutout) { name = "SP2TD " + name };
            c.mainTexture = picture;
            foreach (string p in c.GetTexturePropertyNames())
            {
                string low = p.ToLowerInvariant();
                if (low.Contains("bump") || low.Contains("normal") || low.Contains("mask") || low.Contains("translucen") || low.Contains("subsurface")) c.SetTexture(p, null);
                else if (low.Contains("main") || low.Contains("base") || low.Contains("albedo") || low.Contains("diffuse") || low.Contains("color")) c.SetTexture(p, picture);
            }
            c.DisableKeyword("_NORMALMAP");
            foreach (string p in new[] { "_BaseColor", "_Color" })
                if (c.HasProperty(p)) c.SetColor(p, tint);
            if (c.HasProperty("_Cutoff")) c.SetFloat("_Cutoff", 0.4f);
            if (c.HasProperty("_Cull")) c.SetFloat("_Cull", 0f);
            return c;
        }

        private static void Planted(Dictionary<string, GameObject> planted, string name, TreeKind kind, float least, float most, float sink, float distance)
        {
            GameObject g;
            if (planted.TryGetValue(name, out g)) Add(g, kind, least, most, sink, distance);
            else Log.Warn("[TREES] no model " + name);
        }

        private static void Add(GameObject model, TreeKind kind, float least, float most, float sink, float distance)
        {
            model = Prepared(model, true);
            Models.Add(new Model
            {
                Name = model.name, Kind = kind, Source = new GPUIPrototype(model, null), PrefabScale = model.transform.localScale, Height = HeightOf(model),
                Width0 = least, Height0 = least, Width1 = most, Height1 = most, Sink = sink, Distance = distance,
            });
        }

        // Three crossed upright cards, height m tall, with a picture of the game's terrain grass.
        private static void Cards(Dictionary<string, Texture2D> small, string name, TreeKind kind, float height, float distance)
        {
            Texture2D picture;
            if (!small.TryGetValue(name, out picture))
            {
                Log.Warn("[TREES] no picture " + name + " for the ground cover");
                return;
            }
            float half = height * picture.width / Mathf.Max(1, picture.height) / 2f;
            List<Vector3> p = new List<Vector3>();
            List<Vector2> uv = new List<Vector2>();
            List<int> tri = new List<int>();
            for (int k = 0; k < 3; k++)
            {
                float a = k * Mathf.PI / 3f;
                Vector3 side = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * half;
                int first = p.Count;
                p.AddRange(new[] { -side, -side + Vector3.up * height, side + Vector3.up * height, side });
                uv.AddRange(new[] { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) });
                tri.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
            }
            Mesh mesh = new Mesh { name = "SP2TD " + name + " cards" };
            mesh.SetVertices(p);
            mesh.SetNormals(p.Select(x => Vector3.up).ToList());
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(tri, 0);
            mesh.RecalculateBounds();
            Material m = Leaf(picture, name);
            if (m == null)
            {
                Log.Warn("[TREES] no cut-out material to draw " + name + " with");
                return;
            }
            if (store == null)
            {
                store = new GameObject("SP2TD tree models");
                store.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(store);
            }
            GameObject g = new GameObject(name + " cards");
            g.transform.SetParent(store.transform, false);
            g.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = g.AddComponent<MeshRenderer>();
            r.sharedMaterial = m;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            Models.Add(new Model { Name = name, Kind = kind, Source = new GPUIPrototype(g, null), Height = height, Width0 = 0.7f, Height0 = 0.7f, Width1 = 1.3f, Height1 = 1.3f, Distance = distance, Cover = true });
        }

        private static GameObject store;   // inactive: copies of models whose materials had to be changed

        private static readonly Dictionary<GameObject, GameObject> prepared = new Dictionary<GameObject, GameObject>();

        // The model as the instancer can draw it: itself, or a copy with its old materials and distant pictures replaced. again: always a new
        // copy (a model used twice: the instancer knows them by the object).
        internal static GameObject Prepared(GameObject model, bool again)
        {
            GameObject made;
            if (!again && prepared.TryGetValue(model, out made) && made != null) return made;
            made = model;
            if (again || model.GetComponentsInChildren<Renderer>(true).Any(r => r.sharedMaterials.Any(m => m != null && !TreeShow.IsUrp(m))))
            {
                if (store == null)
                {
                    store = new GameObject("SP2TD tree models");
                    store.SetActive(false);
                    UnityEngine.Object.DontDestroyOnLoad(store);
                }
                made = UnityEngine.Object.Instantiate(model, store.transform);
                made.name = model.name;
                foreach (Renderer r in made.GetComponentsInChildren<Renderer>(true))
                {
                    TreeCrowns.Rebuild(r);
                    r.sharedMaterials = r.sharedMaterials.Select(m => m == null || TreeShow.IsUrp(m) ? m : Instanced(TreeShow.Convert(m, model.name), m)).ToArray();
                }
                Distant(made);
            }
            if (!again) prepared[model] = made;
            return made;
        }

        // The distant pictures of the cacti and jungle trees (eight crossed panels) come out of the instancer as black boxes. Cacti are small: they
        // keep their coarsest mesh until they are too far to see. Jungle trees (5 to 24 thousand triangles) start at their second mesh and soon
        // turn into the distant picture of Tree4, at their own size.
        private static void Distant(GameObject made)
        {
            LODGroup g = made.GetComponentInChildren<LODGroup>(true);
            string name = made.name.ToLowerInvariant();
            if (g == null || (!name.StartsWith("cact") && !name.StartsWith("jungle"))) return;
            LOD[] lods = g.GetLODs();
            int last = lods.Length - 1;
            if (last < 1) return;
            foreach (Renderer r in lods[last].renderers)
                if (r != null) r.enabled = false;
            if (name.StartsWith("cact"))
            {
                LOD[] kept = lods.Take(last).ToArray();
                kept[last - 1].screenRelativeTransitionHeight = 0.004f;
                g.SetLODs(kept);
                return;
            }
            GameObject other = Resources.Load<GameObject>("Environment/Trees/prefabs/tree4");
            Renderer picture = other == null ? null : other.GetComponentsInChildren<Renderer>(true)
                .FirstOrDefault(r => r.sharedMaterial != null && r.sharedMaterial.name.EndsWith("Impostor", StringComparison.Ordinal));
            if (picture == null)
            {
                Log.Warn("[TREES] no distant picture for " + made.name);
                return;
            }
            GameObject far = UnityEngine.Object.Instantiate(picture.gameObject, g.transform);
            far.name = "distant picture";
            far.transform.localPosition = Vector3.zero;
            far.transform.localRotation = Quaternion.identity;
            far.transform.localScale = Vector3.one * (30f / 10.3f);
            g.SetLODs(new[] { new LOD(0.3f, lods[1].renderers), new LOD(0.006f, far.GetComponentsInChildren<Renderer>(true)) });
        }

        private static void Spare(string path, TreeKind kind, float least, float most, float sink = 0f)
        {
            GameObject model = Resources.Load<GameObject>("Environment/Trees/" + path);
            if (model == null)
            {
                Log.Warn("[TREES] no model at " + path);
                return;
            }
            model = Prepared(model, sink > 0f);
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
