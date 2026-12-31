using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Ground;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Water
{
    // The rivers when Crest can't show them (the game's "Rivers and waves" water setting or [Water] Enabled is off): ribbons laid in the
    // channels the server carved. Only seen, not felt: no collider, nothing floats on them. Otherwise the rivers are Crest water
    // (WaterStreamer) and nothing here is drawn.
    //
    // The server writes each block's rivers (blocks\r_bi_bj.bin, valleys.pack_lines) before the block itself: int32 count, then per
    // line int32 n and n points of 4 float32 going downstream: native row and column in the block, water level (m), width (m).
    // A ribbon is a little wider than its river and ends inside the banks. It only fits the ground at full detail, so a
    // block's rivers are split in the 4 quadrants its finest tiles cover, and each is seen only while that tile is.
    internal sealed class RiverStreamer
    {
        private const int Block = BlockTerrain.Block;
        private const int Half = Block / 2;

        private sealed class Part
        {
            public Vector3[] Vertices;
            public int[] Triangles;
            public GameObject Go;
            public Mesh Mesh;
        }

        private sealed class Entry
        {
            public int Bi, Bj;
            public Task<Loaded> Reading;
            public Part[] Parts;     // by quadrant (north-west, north-east, south-west, south-east); null until read
            public float RetryAt;
            public bool Warned;
        }

        private sealed class Loaded
        {
            public Part[] Parts;
            public int Lines, Points;
            public bool Missing;
            public string Error;
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();
        private readonly List<long> drop = new List<long>();
        private readonly string folder;
        private readonly Streamer ground;
        private readonly HybridMask mask;
        private readonly Transform parent;
        private readonly Material material;
        private bool wasNeeded;
        private float nextSelect, nextLog;
        private int lines, points, meshes;

        public RiverStreamer(string worldFolder, Streamer ground, HybridMask mask, Transform parent)
        {
            folder = Path.Combine(worldFolder, "blocks");
            this.ground = ground;
            this.mask = mask;
            this.parent = parent;
            string shader;
            material = MakeMaterial(out shader);
            Log.Info("[RIVERS] rivers are the game's water; plain ribbons (" + shader + ") only while its \"Rivers and waves\" setting is off");
        }

        private static Material MakeMaterial(out string used)
        {
            Shader shader = Shader.Find(used = "Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find(used = "Universal Render Pipeline/Particles/Simple Lit");
            if (shader == null) throw new InvalidOperationException("no URP shader for the rivers");
            Material m = new Material(shader) { name = "SP2TD river" };
            Color c = TdConfig.RiversColor.Value;
            c.a = Mathf.Clamp01(TdConfig.RiversOpacity.Value);
            m.SetColor("_BaseColor", c);
            m.SetFloat("_Smoothness", Mathf.Clamp01(TdConfig.RiversSmoothness.Value));
            m.SetFloat("_Metallic", 0f);
            m.SetFloat("_Cull", (float)CullMode.Off);
            if (c.a < 0.995f)
            {
                m.SetFloat("_Surface", 1f);
                m.SetFloat("_Blend", 0f);
                m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                m.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
                m.SetFloat("_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
                m.SetFloat("_ZWrite", 0f);
                m.SetOverrideTag("RenderType", "Transparent");
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.renderQueue = (int)RenderQueue.Transparent - 50;   // under Crest's water
            }
            return m;
        }

        public void Tick(Vector2 camera, bool needed)
        {
            float now = Time.unscaledTime;
            if (needed != wasNeeded)
            {
                wasNeeded = needed;
                Log.Info("[RIVERS] ribbons " + (needed ? "on" : "off"));
                if (!needed)
                {
                    foreach (Entry e in entries.Values) Free(e);
                    entries.Clear();
                    lines = points = 0;
                }
            }
            if (!needed) return;
            foreach (Entry e in entries.Values)
            {
                if (e.Reading == null || !e.Reading.IsCompleted) continue;
                Collect(e, now);
                break;   // one block's meshes a frame
            }
            if (now < nextSelect) return;
            nextSelect = now + 0.25f;
            Select(camera, now);
            Show(camera);
            float every = TdConfig.WaterLogSeconds.Value;
            if (every > 0f && now >= nextLog)
            {
                if (nextLog > 0f) Log.Info("[RIVERS] " + lines + " river(s), " + points + " points in " + meshes + " meshes near (" + entries.Count + " blocks)");
                nextLog = now + every;
            }
        }

        private static long Key(int bi, int bj) => ((long)bi << 32) ^ (uint)bj;

        // Their files on the disk are others now.
        public void Again(IEnumerable<Vector2Int> blocks)
        {
            foreach (Vector2Int k in blocks)
                if (entries.TryGetValue(Key(k.x, k.y), out Entry e))
                {
                    Free(e);
                    entries.Remove(Key(k.x, k.y));
                }
        }

        private void Select(Vector2 camera, float now)
        {
            float radius = TdConfig.RiversRadiusKm.Value * 1000f;
            bool diskOk = ground.Full.DiskOk();
            drop.Clear();
            foreach (KeyValuePair<long, Entry> kv in entries)
                if (!diskOk || WaterStreamer.Distance(kv.Value.Bi, kv.Value.Bj, camera) > radius + 3000f) drop.Add(kv.Key);
            foreach (long k in drop)
            {
                Free(entries[k]);
                entries.Remove(k);
            }
            if (!diskOk) return;

            int cbi, cbj;
            BlockTerrain.BlockOf(camera.x, camera.y, out cbi, out cbj);
            int n = Mathf.CeilToInt(radius / (Block * BlockTerrain.Spacing)) + 1;
            for (int di = -n; di <= n; di++)
            for (int dj = -n; dj <= n; dj++)
            {
                int bi = cbi + di, bj = cbj + dj;
                if (WaterStreamer.Distance(bi, bj, camera) > radius) continue;
                long key = Key(bi, bj);
                Entry e;
                if (!entries.TryGetValue(key, out e))
                {
                    if (WaterStreamer.NearVanilla(mask, bi, bj)) continue;
                    entries[key] = e = new Entry { Bi = bi, Bj = bj };
                }
                if (e.Reading != null || e.Parts != null || now < e.RetryAt) continue;
                string dir = folder;
                float spacing = BlockTerrain.Spacing;
                e.Reading = Task.Run(() => Read(dir, bi, bj, spacing));
            }
        }

        // Each quadrant is seen only with the ground it was carved in. Far ground is simplified by some metres: the ribbons rise a
        // little with the distance so it does not swallow them.
        private void Show(Vector2 camera)
        {
            float lift = TdConfig.RiversLift.Value, perKm = TdConfig.RiversLiftPerKm.Value;
            float size = Half * BlockTerrain.Spacing;
            foreach (Entry e in entries.Values)
            {
                if (e.Parts == null) continue;
                for (int k = 0; k < 4; k++)
                {
                    Part p = e.Parts[k];
                    if (p == null || p.Go == null) continue;
                    bool on = ground.IsFinestShown(e.Bi * 2 + k / 2, e.Bj * 2 + k % 2);
                    if (p.Go.activeSelf != on) p.Go.SetActive(on);
                    if (!on) continue;
                    Vector3 at = p.Go.transform.localPosition;
                    float dx = Mathf.Max(0f, Mathf.Abs(camera.x - at.x) - size / 2f), dz = Mathf.Max(0f, Mathf.Abs(camera.y - at.z) - size / 2f);
                    float y = lift + perKm * Mathf.Sqrt(dx * dx + dz * dz) / 1000f;
                    if (Mathf.Abs(y - at.y) > 0.05f) p.Go.transform.localPosition = new Vector3(at.x, y, at.z);
                }
            }
        }

        // Centre of a quadrant in our terrain root's coordinates (absolute).
        private static Vector3 Centre(int bi, int bj, int k, float spacing)
        {
            float row = bi * Block - Half + (k / 2 + 0.5f) * Half, col = bj * Block - Half + (k % 2 + 0.5f) * Half;
            return new Vector3(col * spacing, 0f, -row * spacing);
        }

        // ---- reading and meshing (worker threads) ---------------------------------------------------------------------------------------

        private static Loaded Read(string dir, int bi, int bj, float spacing)
        {
            try
            {
                string name = bi + "_" + bj;
                if (!File.Exists(Path.Combine(dir, "b_" + name + ".f32"))) return new Loaded { Missing = true };   // not generated yet
                string path = Path.Combine(dir, "r_" + name + ".bin");
                Loaded r = new Loaded { Parts = new Part[4] };
                if (!File.Exists(path)) return r;   // no rivers there
                byte[] d = File.ReadAllBytes(path);
                if (d.Length < 4) return new Loaded { Error = "is cut short" };
                List<Vector3>[] v = new List<Vector3>[4];
                List<int>[] t = new List<int>[4];
                Vector3[] centre = new Vector3[4];
                for (int k = 0; k < 4; k++)
                {
                    v[k] = new List<Vector3>();
                    t[k] = new List<int>();
                    centre[k] = Centre(bi, bj, k, spacing);
                }
                int count = BitConverter.ToInt32(d, 0), at = 4;
                for (int line = 0; line < count; line++)
                {
                    if (at + 4 > d.Length) return new Loaded { Error = "is cut short" };
                    int n = BitConverter.ToInt32(d, at);
                    at += 4;
                    if (n < 0 || n > (d.Length - at) / 16) return new Loaded { Error = "is cut short" };
                    Vector4[] p = new Vector4[n];
                    for (int i = 0; i < n; i++, at += 16)
                        p[i] = new Vector4(BitConverter.ToSingle(d, at), BitConverter.ToSingle(d, at + 4), BitConverter.ToSingle(d, at + 8),
                                           BitConverter.ToSingle(d, at + 12));
                    if (n < 2) continue;
                    r.Lines++;
                    r.Points += n;
                    Ribbon(p, bi, bj, spacing, centre, v, t);
                }
                for (int k = 0; k < 4; k++)
                    if (t[k].Count > 0) r.Parts[k] = new Part { Vertices = v[k].ToArray(), Triangles = t[k].ToArray() };
                return r;
            }
            catch (Exception e)
            {
                return new Loaded { Error = e.Message };
            }
        }

        private static void Ribbon(Vector4[] p, int bi, int bj, float spacing, Vector3[] centre, List<Vector3>[] v, List<int>[] t)
        {
            int n = p.Length;
            Vector3[] left = new Vector3[n], right = new Vector3[n];
            Vector3[] mid = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                // The points sit on the samples: rounded once so the ribbon does not zigzag. The ends stay (the next river or block goes on).
                float row = p[i].x, col = p[i].y;
                if (i > 0 && i < n - 1)
                {
                    row = (p[i - 1].x + 2f * row + p[i + 1].x) / 4f;
                    col = (p[i - 1].y + 2f * col + p[i + 1].y) / 4f;
                }
                mid[i] = new Vector3((bj * Block - Half + col) * spacing, p[i].z, -(bi * Block - Half + row) * spacing);
            }
            for (int i = 0; i < n; i++)
            {
                Vector3 along = mid[Math.Min(i + 1, n - 1)] - mid[Math.Max(i - 1, 0)];
                float length = (float)Math.Sqrt(along.x * along.x + along.z * along.z);
                float half = p[i].w * 0.5f + 2f + 15f * Mathf.Clamp01((p[i].w - 30f) / 60f);   // the banks cut the wide ones
                Vector3 side = length > 0.01f ? new Vector3(along.z / length * half, 0f, -along.x / length * half) : new Vector3(half, 0f, 0f);
                left[i] = mid[i] - side;
                right[i] = mid[i] + side;
            }
            int last = -1;   // quadrant the strip is in
            for (int i = 0; i + 1 < n; i++)
            {
                int k = ((p[i].x + p[i + 1].x) * 0.5f >= Half ? 2 : 0) + ((p[i].y + p[i + 1].y) * 0.5f >= Half ? 1 : 0);
                if (k != last)
                {
                    v[k].Add(left[i] - centre[k]);
                    v[k].Add(right[i] - centre[k]);
                    last = k;
                }
                int a = v[k].Count - 2;
                v[k].Add(left[i + 1] - centre[k]);
                v[k].Add(right[i + 1] - centre[k]);
                t[k].Add(a);
                t[k].Add(a + 2);
                t[k].Add(a + 1);
                t[k].Add(a + 1);
                t[k].Add(a + 2);
                t[k].Add(a + 3);
            }
        }

        // ---- main thread -----------------------------------------------------------------------------------------------------------------

        private void Collect(Entry e, float now)
        {
            Loaded r = e.Reading.IsFaulted || e.Reading.IsCanceled ? new Loaded { Error = "could not be read" } : e.Reading.Result;
            e.Reading = null;
            if (r.Missing)
            {
                e.RetryAt = now + 3f;
                return;
            }
            if (r.Error != null)
            {
                e.RetryAt = now + 10f;
                if (!e.Warned) Log.Warn("[RIVERS] rivers of block (" + e.Bi + "," + e.Bj + "): the file " + r.Error + "; trying again");
                e.Warned = true;
                return;
            }
            e.Parts = r.Parts;
            lines += r.Lines;
            points += r.Points;
            for (int k = 0; k < 4; k++)
            {
                Part p = e.Parts[k];
                if (p == null) continue;
                p.Mesh = new Mesh { name = "SP2TD river" };
                if (p.Vertices.Length > 65000) p.Mesh.indexFormat = IndexFormat.UInt32;
                p.Mesh.vertices = p.Vertices;
                p.Mesh.triangles = p.Triangles;
                Vector3[] up = new Vector3[p.Vertices.Length];
                for (int i = 0; i < up.Length; i++) up[i] = Vector3.up;
                p.Mesh.normals = up;
                p.Mesh.RecalculateBounds();
                p.Vertices = null;
                p.Triangles = null;
                p.Go = new GameObject("SP2TD Rivers " + e.Bi + "," + e.Bj + " " + k);
                p.Go.SetActive(false);   // Show turns it on with its ground
                p.Go.transform.SetParent(parent, false);
                p.Go.transform.localPosition = Centre(e.Bi, e.Bj, k, BlockTerrain.Spacing);
                p.Go.AddComponent<MeshFilter>().sharedMesh = p.Mesh;
                MeshRenderer mr = p.Go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = material;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                meshes++;
            }
        }

        private void Free(Entry e)
        {
            if (e.Parts == null) return;
            foreach (Part p in e.Parts)
            {
                if (p == null) continue;
                if (p.Go != null) UnityEngine.Object.Destroy(p.Go);
                if (p.Mesh != null) UnityEngine.Object.Destroy(p.Mesh);
                meshes--;
            }
        }

        public void Dispose()
        {
            foreach (Entry e in entries.Values) Free(e);
            entries.Clear();
            if (material != null) UnityEngine.Object.Destroy(material);
        }
    }
}
