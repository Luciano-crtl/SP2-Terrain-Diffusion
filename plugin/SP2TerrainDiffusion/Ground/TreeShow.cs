using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Assets.Scripts;
using GPUInstancerPro;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // A trial, opened from the flight panel: every plant model found in the game's files stands in front of the camera. The nearest row shows
    // each at its finest level of detail, the next rows one level coarser each (held there, whatever the distance), and the last row is drawn by
    // the instancer, which picks the level itself, as in the woods. The log says what each is made of.
    internal static class TreeShow
    {
        private static readonly string[] Paths =
        {
            "Environment/Trees/cact1/cact1", "Environment/Trees/cact2/cact2", "Environment/Trees/cact3/cact3", "Environment/Trees/cact4/cact4",
            "Environment/Trees/jungle1/jungle1", "Environment/Trees/jungle2/jungle2", "Environment/Trees/jungle3/jungle3", "Environment/Trees/jungle4/jungle4",
            "Environment/Trees/palm/palm", "Environment/Trees/palm/palm (group)", "Environment/Trees/prefabs/tree1", "Environment/Trees/prefabs/tree2",
            "Environment/Trees/prefabs/tree3", "Environment/Trees/prefabs/tree4", "Environment/Trees/prefabs/tree5", "Environment/Trees/prefabs/tree6",
            "Environment/Trees/prefabs/foliagetestprefab",
        };
        private const float Ahead = 80f, RowGap = 45f;

        private static GameObject root;
        private static GPUIProfile profile;
        private static readonly List<KeyValuePair<int, Matrix4x4>> drawn = new List<KeyValuePair<int, Matrix4x4>>();   // instancer's key, where (absolute)
        private static Vector3 origin;

        public static bool IsOpen => root != null;

        public static void Toggle()
        {
            if (IsOpen)
            {
                Close();
                return;
            }
            Camera camera = Camera.main;
            if (TdFlight.Root == null || TdFlight.Field == null || camera == null) return;
            root = new GameObject("SP2TD tree show");
            root.transform.SetParent(TdFlight.Root.transform, false);   // absolute coordinates inside
            profile = GPUIProfile.CreateNewProfile("SP2TD tree show", TreeModels.Profile != null ? TreeModels.Profile : GPUIProfile.DefaultProfile);
            profile.minMaxDistance = new Vector2(0f, 5000f);
            profile.SetParameterBufferData();
            origin = GameWorld.Instance.FloatingOriginOffset;

            Vector3 at = camera.transform.position + origin, forward = camera.transform.forward;
            forward.y = 0f;
            forward = forward.sqrMagnitude > 0.01f ? forward.normalized : Vector3.forward;
            Vector3 right = new Vector3(forward.z, 0f, -forward.x);

            List<GameObject> models = new List<GameObject>();
            foreach (string path in Paths)
            {
                GameObject prefab = Resources.Load<GameObject>(path);
                if (prefab != null) models.Add(prefab);
                else Log.Warn("[SHOW] nothing to load at " + path);
            }
            // Plants of other islands: what their terrains are planted with.
            foreach (string path in new[] { "Flight/Locations/Krakabloa/JundrooAfbTerrain", "Flight/Locations/Maywar/MaywarIsland" })
            {
                GameObject island = Resources.Load<GameObject>(path);
                if (island == null) Log.Warn("[SHOW] nothing to load at " + path);
                else
                    foreach (Terrain t in island.GetComponentsInChildren<Terrain>(true))
                        if (t.terrainData != null)
                            foreach (GameObject g in t.terrainData.treePrototypes.Select(p => p.prefab).Concat(t.terrainData.detailPrototypes.Select(p => p.prototype)))
                                if (g != null && !models.Contains(g)) models.Add(g);
            }
            float width = 0f;
            List<float> sizes = models.Select(m => Mathf.Clamp(Measure(m).x, 6f, 40f) + 4f).ToList();
            float total = sizes.Sum();
            for (int i = 0; i < models.Count; i++)
            {
                Vector3 side = right * (width + sizes[i] / 2f - total / 2f);
                width += sizes[i];
                try
                {
                    Place(models[i], at + side + forward * Ahead, forward);
                }
                catch (Exception e)
                {
                    Log.Warn("[SHOW] " + models[i].name + ": " + e.Message);
                }
            }
            Log.Info("[SHOW] " + models.Count + " model(s) in rows: one for each level of detail, the last through the instancer");
        }

        // What the game's aircraft stand on (islands, buildings, our tiles with collision), else our ground or water.
        private static Vector3 OnGround(Vector3 p)
        {
            RaycastHit hit;
            Vector3 from = new Vector3(p.x - origin.x, Camera.main.transform.position.y + 3000f, p.z - origin.z);
            if (Physics.Raycast(from, Vector3.down, out hit, 12000f, 9441296, QueryTriggerInteraction.Ignore)) p.y = hit.point.y + origin.y;
            else p.y = TdFlight.Field.Height(p.x, p.z);
            p.y = Mathf.Max(p.y, TdFlight.WaterLevel(p.x, p.z));
            return p;
        }

        private static void Place(GameObject prefab, Vector3 p, Vector3 forward)
        {
            LODGroup levels = prefab.GetComponentInChildren<LODGroup>(true);
            int n = levels != null ? levels.lodCount : 1;
            for (int k = 0; k < n; k++)
            {
                GameObject go = Copy(prefab, OnGround(p + forward * (k * RowGap)));
                if (k == 0)
                {
                    Describe(prefab, Repair(go, prefab.name));
                }
                else Repair(go, prefab.name);
                LODGroup g = go.GetComponentInChildren<LODGroup>(true);
                if (g != null) g.ForceLOD(k);
                Label(prefab.name + "\nlevel " + k + (levels != null ? ", " + Triangles(levels.GetLODs()[k]) + " tri." : ""), go.transform.localPosition + Vector3.up * (Measure(prefab).y + 3f), forward);
            }
            int key;
            if (!GPUICoreAPI.RegisterRenderer(root, new GPUIPrototype(TreeModels.Prepared(prefab, false), profile), out key)) return;
            GPUICoreAPI.SetBufferSize(key, 1);
            Vector3 q = OnGround(p + forward * (4f * RowGap));   // behind the most levels a model has
            Label(prefab.name + "\nautomatic", q + Vector3.up * (Measure(prefab).y + 3f), forward);
            drawn.Add(new KeyValuePair<int, Matrix4x4>(key, Matrix4x4.TRS(q, prefab.transform.localRotation, prefab.transform.lossyScale)));
            Hand(drawn.Count - 1);
        }

        private static long Triangles(LOD lod)
        {
            long n = 0;
            foreach (Renderer r in lod.renderers)
            {
                MeshFilter f = r != null ? r.GetComponent<MeshFilter>() : null;
                if (f == null || f.sharedMesh == null) continue;
                for (int s = 0; s < f.sharedMesh.subMeshCount; s++) n += f.sharedMesh.GetIndexCount(s) / 3;
            }
            return n;
        }

        // Old materials turned into URP ones; returns how many.
        private static int Repair(GameObject go, string model)
        {
            int old = 0;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                TreeCrowns.Rebuild(r);
                Material[] m = r.sharedMaterials;
                for (int k = 0; k < m.Length; k++)
                    if (m[k] != null && !IsUrp(m[k]))
                    {
                        Material fixedOne;
                        string name = model + "/" + m[k].name;
                        if (!repaired.TryGetValue(name, out fixedOne) || fixedOne == null) repaired[name] = fixedOne = Convert(m[k], model);
                        m[k] = fixedOne;
                        old++;
                    }
                r.sharedMaterials = m;
            }
            return old;
        }

        private static readonly Dictionary<string, Material> repaired = new Dictionary<string, Material>();

        private static GameObject Copy(GameObject prefab, Vector3 p)
        {
            Vector3 scale = prefab.transform.lossyScale;
            GameObject go = UnityEngine.Object.Instantiate(prefab, root.transform);
            go.name = prefab.name;
            go.transform.localPosition = p;
            go.transform.localRotation = prefab.transform.localRotation;
            go.transform.localScale = scale;
            go.SetActive(true);
            foreach (Collider c in go.GetComponentsInChildren<Collider>(true)) c.enabled = false;
            return go;
        }

        private static void Label(string text, Vector3 p, Vector3 forward)
        {
            GameObject go = new GameObject("label");
            go.transform.SetParent(root.transform, false);
            go.transform.localPosition = p;
            go.transform.localRotation = Quaternion.LookRotation(forward);
            go.transform.localPosition += Vector3.up * 2.5f;
            TMPro.TextMeshPro t = go.AddComponent<TMPro.TextMeshPro>();
            t.text = text;
            t.fontSize = 18f;
            t.alignment = TMPro.TextAlignmentOptions.Bottom;
            t.textWrappingMode = TMPro.TextWrappingModes.NoWrap;
        }

        private static void Hand(int i)
        {
            Matrix4x4 m = Matrix4x4.Translate(-GameWorld.Instance.FloatingOriginOffset) * drawn[i].Value;
            GPUICoreAPI.SetTransformBufferData(drawn[i].Key, new[] { m }, 0, 0, 1);
            GPUICoreAPI.SetInstanceCount(drawn[i].Key, 1);
        }

        public static void Tick()
        {
            if (root == null || origin == GameWorld.Instance.FloatingOriginOffset) return;
            origin = GameWorld.Instance.FloatingOriginOffset;
            for (int i = 0; i < drawn.Count; i++) Hand(i);
        }

        internal static bool IsUrp(Material m)
        {
            // "Foliage" draws alone but the instancer has no version of it.
            return m.shader != null && m.shader.isSupported && m.shader.name != "Foliage" && m.GetTag("RenderPipeline", false, "").IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // The old material's picture, colour and bumps on URP's plain shader, cut out where the picture is transparent.
        // The lost materials coloured their pale pictures; towards the greens of the game's other trees.
        private static readonly Dictionary<string, Color> Tints = new Dictionary<string, Color>
        {
            { "Optimized Sprout Material 1.0", new Color(0.50f, 0.64f, 0.28f) },
            { "Optimized Bark Material 1", new Color(0.70f, 0.85f, 0.45f) },
        };

        // The cacti and jungle trees lost their shader and pictures in the game's files; the pictures are still there, beside them.
        internal static Material Convert(Material from, string model)
        {
            Material to = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = from.name + " (URP)" };
            foreach (string t in new[] { "_BaseMap", "_MainTex" })
                if (from.HasProperty(t) && from.GetTexture(t) != null)
                {
                    to.SetTexture("_BaseMap", from.GetTexture(t));
                    break;
                }
            if (to.GetTexture("_BaseMap") == null)
            {
                string picture = null, bumps = null;
                switch (from.name)
                {
                    case "Optimized Bark Material 1": picture = "textures/br_bark_10_albedo_2K"; bumps = "textures/br_bark_10_normal_2K"; break;
                    case "Optimized Bark Material": picture = "textures/br_bark_16_albedo_2K"; bumps = "textures/br_bark_16_normal_2K"; break;
                    case "Optimized Sprout Material 1.0 1": picture = "textures/br_flower_daisy_001"; break;
                    case "Optimized Sprout Material 1.0": picture = "textures/br_leaves_oak_05_albedo"; break;
                    case "billboard_material": picture = model + "/billboard"; break;
                }
                Texture2D t = picture != null ? Resources.Load<Texture2D>("Environment/Trees/" + picture) : null;
                if (t != null) to.SetTexture("_BaseMap", t);
                else Log.Warn("[TREES] " + model + ": no picture for the material " + from.name);
                Color tint;
                if (Tints.TryGetValue(from.name, out tint)) to.SetColor("_BaseColor", tint);
                Texture2D n = t != null && bumps != null ? Resources.Load<Texture2D>("Environment/Trees/" + bumps) : null;
                if (n != null)
                {
                    to.SetTexture("_BumpMap", n);
                    to.EnableKeyword("_NORMALMAP");
                }
            }
            // Its picture is grey: the colour is the one of the same trees' distant pictures.
            if (from.shader != null && from.shader.name == "Foliage") to.SetColor("_BaseColor", new Color(0.33f, 0.40f, 0.04f));
            if (from.HasProperty("_BumpMap") && from.GetTexture("_BumpMap") != null)
            {
                to.SetTexture("_BumpMap", from.GetTexture("_BumpMap"));
                to.EnableKeyword("_NORMALMAP");
            }
            // No mirror of the sky: the shader does not turn the normal of a leaf seen from behind, takes it as seen at a grazing angle and
            // reflects the sky there as strongly as smoothness + 0.04 allows. This makes that zero without a shader variant the game may lack.
            to.SetFloat("_Smoothness", -0.04f);
            to.SetFloat("_Metallic", 0f);
            to.SetFloat("_AlphaClip", 1f);
            to.SetFloat("_Cutoff", from.HasProperty("_Cutoff") ? Mathf.Clamp(from.GetFloat("_Cutoff"), 0.2f, 0.6f) : 0.35f);
            to.EnableKeyword("_ALPHATEST_ON");
            to.SetFloat("_Cull", 0f);
            to.renderQueue = 2450;
            return to;
        }

        // Width and height in metres.
        private static Vector2 Measure(GameObject prefab)
        {
            Vector2 s = Vector2.zero;
            foreach (MeshFilter f in prefab.GetComponentsInChildren<MeshFilter>(true))
            {
                if (f.sharedMesh == null) continue;
                Bounds b = f.sharedMesh.bounds;
                Vector3 k = f.transform.lossyScale;
                s.x = Mathf.Max(s.x, Mathf.Max(b.size.x * Mathf.Abs(k.x), b.size.z * Mathf.Abs(k.z)));
                s.y = Mathf.Max(s.y, b.max.y * Mathf.Abs(k.y));
            }
            return s;
        }

        private static void Describe(GameObject prefab, int old)
        {
            LODGroup g = prefab.GetComponentInChildren<LODGroup>(true);
            List<string> parts = new List<string>();
            foreach (MeshFilter f in prefab.GetComponentsInChildren<MeshFilter>(true))
            {
                if (f.sharedMesh == null) continue;
                long tris = 0;
                for (int s = 0; s < f.sharedMesh.subMeshCount; s++) tris += f.sharedMesh.GetIndexCount(s) / 3;
                parts.Add(f.name + " " + tris);
            }
            string materials = string.Join(", ", prefab.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null).Distinct()
                .Select(m => m.name + " <" + (m.shader != null ? m.shader.name : "none") + (IsUrp(m) ? "" : ", OLD") + ">"));
            Vector2 size = Measure(prefab);
            Log.Info("[SHOW] " + prefab.name + ": " + size.y.ToString("0.0", CultureInfo.InvariantCulture) + " m high, " + (g != null ? g.lodCount : 1) + " LOD; triangles " +
                     string.Join(", ", parts) + "; " + (old > 0 ? old + " old material(s) converted; " : "") + materials);
        }

        public static void Close()
        {
            foreach (KeyValuePair<int, Matrix4x4> d in drawn) GPUICoreAPI.DisposeRenderer(d.Key);
            drawn.Clear();
            if (root != null) UnityEngine.Object.Destroy(root);
            if (profile != null) UnityEngine.Object.Destroy(profile);
            root = null;
            profile = null;
        }
    }
}
