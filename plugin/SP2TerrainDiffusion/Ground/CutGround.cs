using JBooth.MicroSplat;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Ground
{
    // The opened ground of one tile (Cutter) in Unity: the quads left out of its terrain, for the eye and for the wheels, and the lid in their place,
    // drawn with a copy of the tile's own material. The terrain shader draws plain meshes as well; only its switch for holes, which reads a picture
    // the terrain alone sets, must be off.
    internal sealed class CutGround
    {
        private const string HolesSwitch = "_ALPHATEST_ON";
        private const float Fresh = 2f;               // s between copies of the material: the tile's changes now and then (GroundSheen, snow)

        private static bool told;
        private readonly Terrain terrain;
        private GameObject lid;
        private Mesh mesh;
        private Material material;
        private float next;

        public CutGround(Terrain terrain)
        {
            this.terrain = terrain;
        }

        public bool Open { get; private set; }

        public void Set(Cutter.Lid cut)
        {
            if (cut == null)
            {
                if (!Open) return;
                Open = false;
                int n = terrain.terrainData.holesResolution;
                bool[,] solid = new bool[n, n];
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++) solid[r, c] = true;
                terrain.terrainData.SetHoles(0, 0, solid);
                if (lid != null) lid.SetActive(false);
                return;
            }
            Open = true;
            terrain.terrainData.SetHoles(0, 0, cut.Solid);
            if (lid == null)
            {
                lid = new GameObject("Lid") { layer = terrain.gameObject.layer };
                lid.transform.SetParent(terrain.transform, false);
                mesh = new Mesh { name = "SP2TD lid", indexFormat = IndexFormat.UInt32 };
                lid.AddComponent<MeshFilter>();
                MeshRenderer r = lid.AddComponent<MeshRenderer>();
                r.shadowCastingMode = ShadowCastingMode.TwoSided;
                lid.AddComponent<MeshCollider>();
            }
            Vector3[] v = new Vector3[cut.Vertices.Length / 3], nv = new Vector3[v.Length];
            Vector2[] uv = new Vector2[v.Length];
            for (int k = 0; k < v.Length; k++)
            {
                v[k] = new Vector3(cut.Vertices[3 * k], cut.Vertices[3 * k + 1], cut.Vertices[3 * k + 2]);
                nv[k] = new Vector3(cut.Normals[3 * k], cut.Normals[3 * k + 1], cut.Normals[3 * k + 2]);
                uv[k] = new Vector2(cut.Uvs[2 * k], cut.Uvs[2 * k + 1]);
            }
            mesh.Clear();
            mesh.vertices = v;
            mesh.normals = nv;
            mesh.uv = uv;
            mesh.triangles = cut.Triangles;
            mesh.RecalculateBounds();
            lid.GetComponent<MeshFilter>().sharedMesh = mesh;
            MeshCollider wheels = lid.GetComponent<MeshCollider>();
            wheels.sharedMesh = null;
            wheels.sharedMesh = mesh;
            lid.SetActive(true);
            next = 0f;
            Look();
            if (told) return;
            told = true;
            Log.Info("[ROADS] ground opened for a tunnel: " + cut.Quads + " quad(s) of the terrain drawn again as " + cut.Triangles.Length / 3 + " triangles with '" +
                     (material != null ? material.shader.name : "no material") + "', holes " + (material != null && material.HasProperty("_TerrainHolesTexture") ? "known to it" : "NOT declared by it"));
        }

        // Every frame.
        public void Look()
        {
            if (!Open || Time.unscaledTime < next) return;
            next = Time.unscaledTime + Fresh;
            MicroSplatTerrain splat = terrain.GetComponent<MicroSplatTerrain>();
            Material from = splat != null && splat.matInstance != null ? splat.matInstance : terrain.materialTemplate;
            if (from == null) return;
            if (material == null || material.shader != from.shader)
            {
                if (material != null) Object.Destroy(material);
                material = new Material(from) { name = "SP2TD lid" };
                lid.GetComponent<MeshRenderer>().sharedMaterial = material;
            }
            else material.CopyPropertiesFromMaterial(from);
            material.DisableKeyword(HolesSwitch);
            material.enableInstancing = false;
        }

        public void Destroy()
        {
            if (mesh != null) Object.Destroy(mesh);
            if (material != null) Object.Destroy(material);
        }
    }
}
