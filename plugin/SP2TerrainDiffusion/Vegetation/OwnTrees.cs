using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Assets.Scripts;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Vegetation
{
    // Our own trees, drawn by us (not by the game's GPU Instancer): one species for now (the proof of the way, [Vegetation]).
    // - The model (TreeGrower: full and simpler) and its pictures (TreeTextures) are made here at the start of a flight; a picture of the tree
    //   from 8 x 8 directions (the impostor) is drawn once on the graphics card.
    // - TreeStreamer hands the trees (Set: 8 floats each, positions from an anchor). One buffer on the card.
    // - Each frame, just before the frame is drawn (beginContextRendering, the camera has moved by then), TdCull.compute sorts the trees
    //   seen into the three levels; RenderMeshIndirect draws each level with the counts it wrote. Moving the floating origin only changes
    //   _TdOffset.
    internal sealed class OwnTrees : IDisposable
    {
        private const int Floats = 8;

        private readonly Species species;
        private readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();
        private Mesh lod0, lod1, quad;
        private Material bark, leaves, impostor;
        private RenderTexture impAlbedo, impNormals, impDepth;
        private readonly ComputeShader cull;
        private readonly int kernel;
        private GraphicsBuffer trees, out0, out1, out2, args;
        private readonly MaterialPropertyBlock[] blocks = new MaterialPropertyBlock[3];
        private readonly CommandBuffer cmd = new CommandBuffer { name = "SP2TD trees: culling" };
        private readonly Plane[] planes = new Plane[6];
        private readonly Vector4[] planeData = new Vector4[6];
        private readonly Vector4[] sh = new Vector4[7];
        private int capacity, count;
        private Vector3 anchor;             // the game's absolute coordinates of the trees' origin
        private float radius, centreY, nextSky, maxDistance = 3000f;
        private bool flipChecked, disposed, firstDrawn, ready;
        private float bakeMs;

        // Model and pictures, made on a worker (painting takes seconds in the game's Mono).
        private sealed class Prepared
        {
            public TreeMesh[] Meshes;
            public TreeTextures.Picture BarkA, BarkN, Leaves;
            public double GrowMs, PaintMs;
        }

        private Task<Prepared> preparing;
        private float[] pending;
        private int pendingCount;
        private Vector3 pendingAnchor;

        public int Count => count;
        public string Name => species.Name;

        public static OwnTrees Create()
        {
            if (!SystemInfo.supportsComputeShaders)
            {
                Log.Warn("[VEG] no compute shaders on this graphics card: our own trees are off");
                return null;
            }
            if (!VegetationBundle.Load()) return null;
            try
            {
                return new OwnTrees(Species.Named(TdConfig.OwnSpecies.Value));
            }
            catch (Exception e)
            {
                Log.Warn("[VEG] making our trees: " + e);
                return null;
            }
        }

        private OwnTrees(Species s)
        {
            species = s;
            cull = VegetationBundle.Cull;
            kernel = cull.FindKernel("Cull");
            for (int i = 0; i < 3; i++) blocks[i] = new MaterialPropertyBlock();
            preparing = Task.Run(() =>
            {
                Prepared p = new Prepared();
                Stopwatch clock = Stopwatch.StartNew();
                p.Meshes = TreeGrower.Grow(s);
                p.GrowMs = clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                TreeTextures.Bark(s, 512, 1024, out p.BarkA, out p.BarkN);
                p.Leaves = TreeTextures.Leaves(s, 1024, 0.45f);
                p.PaintMs = clock.Elapsed.TotalMilliseconds;
                return p;
            });
        }

        // On the main thread, once the worker is done: the Unity objects and the far picture.
        private void Finish(Prepared p)
        {
            Species s = species;
            TreeMesh[] m = p.Meshes;
            double growMs = p.GrowMs, paintMs = p.PaintMs;
            Stopwatch clock = Stopwatch.StartNew();
            lod0 = ToMesh(m[0], s.Name + " 0");
            lod1 = ToMesh(m[1], s.Name + " 1");
            quad = Quad();
            radius = m[0].Radius * 1.02f;
            centreY = m[0].Centre.y;

            Texture2D barkTex = ToTexture(p.BarkA, false, s.Name + " bark", TextureWrapMode.Repeat);
            Texture2D barkNormal = ToTexture(p.BarkN, true, s.Name + " bark normal", TextureWrapMode.Repeat);
            Texture2D leafTex = ToTexture(p.Leaves, false, s.Name + " leaves", TextureWrapMode.Clamp);
            double unityMs = clock.Elapsed.TotalMilliseconds;

            bark = Make(VegetationBundle.Tree, s.Name + " bark");
            bark.SetTexture("_BaseMap", barkTex);
            bark.SetTexture("_NormalMap", barkNormal);
            bark.SetFloat("_Smoothness", 0.12f);
            bark.SetFloat("_NormalStrength", 1f);
            bark.SetFloat("_Cull", (float)CullMode.Back);
            leaves = Make(VegetationBundle.Tree, s.Name + " leaves");
            leaves.EnableKeyword("_TD_LEAVES");
            leaves.SetTexture("_BaseMap", leafTex);
            leaves.SetFloat("_Cutoff", 0.45f);
            leaves.SetFloat("_Smoothness", 0.25f);
            leaves.SetFloat("_Cull", (float)CullMode.Off);
            foreach (Material mat in new[] { bark, leaves })
            {
                mat.SetFloat("_Height", s.Height);
                mat.SetFloat("_Bend", 0.035f * s.Height);
                Tints(mat, s);
            }

            clock.Restart();
            Bake();
            bakeMs = (float)clock.Elapsed.TotalMilliseconds;
            impostor = Make(VegetationBundle.Impostor, s.Name + " impostor");
            impostor.SetTexture("_TdAlbedo", impAlbedo);
            impostor.SetTexture("_TdNormals", impNormals);
            impostor.SetFloat("_Radius", radius);
            impostor.SetFloat("_CentreY", centreY);
            impostor.SetFloat("_Frames", Frames);
            impostor.SetFloat("_Cutoff", 0.35f);
            impostor.SetFloat("_Height", s.Height);
            Tints(impostor, s);

            RenderPipelineManager.beginContextRendering += OnBeginContext;
            ready = true;
            if (pending != null)
            {
                Set(pending, pendingCount, pendingAnchor);
                pending = null;
            }
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[VEG] our " + s.Name + ": model " + m[0].Triangles + " triangles (" + m[0].Leaves.Length / 6 + " leaf pictures), simpler " + m[1].Triangles +
                     ", picture " + Frames + "x" + Frames + " of " + FramePixels + " px; grown " + growMs.ToString("0", inv) + " ms, painted " + paintMs.ToString("0", inv) +
                     " ms (worker); main thread: meshes and textures " + unityMs.ToString("0", inv) + " ms, far picture " + bakeMs.ToString("0", inv) + " ms; height " + s.Height.ToString("0", inv) + " m, radius " + radius.ToString("0.0", inv) + " m");
        }

        private static int Frames => Mathf.Clamp(TdConfig.ImpostorFrames.Value, 4, 16);
        private static int FramePixels => Mathf.ClosestPowerOfTwo(Mathf.Clamp(TdConfig.ImpostorPixels.Value, 64, 512));

        private void Tints(Material m, Species s)
        {
            m.SetColor("_TintA", new Color(0.92f, 0.95f, 0.88f));
            m.SetColor("_TintB", new Color(1.08f, 1.04f, 0.9f));
            m.SetColor("_Translucent", s.Translucent);
        }

        private Material Make(Shader shader, string name)
        {
            Material m = new Material(shader) { name = "SP2TD " + name, enableInstancing = false };
            made.Add(m);
            return m;
        }

        private Mesh ToMesh(TreeMesh t, string name)
        {
            Mesh mesh = new Mesh { name = "SP2TD " + name, indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(t.Positions);
            mesh.SetNormals(t.Normals);
            mesh.SetTangents(t.Tangents);
            mesh.SetUVs(0, t.Uv);
            mesh.SetColors(t.Colours);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(t.Bark, 0, false);
            mesh.SetTriangles(t.Leaves, 1, false);
            mesh.bounds = new Bounds(t.Centre, Vector3.one * (2f * t.Radius));
            mesh.UploadMeshData(false);   // the bake draws it once more from the CPU copy
            made.Add(mesh);
            return mesh;
        }

        private Mesh Quad()
        {
            Mesh mesh = new Mesh { name = "SP2TD impostor square" };
            mesh.SetVertices(new[] { new Vector3(-1, -1, 0), new Vector3(1, -1, 0), new Vector3(-1, 1, 0), new Vector3(1, 1, 0) });
            mesh.SetTriangles(new[] { 0, 2, 1, 1, 2, 3 }, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 2f);
            made.Add(mesh);
            return mesh;
        }

        private Texture2D ToTexture(TreeTextures.Picture p, bool linear, string name, TextureWrapMode wrap)
        {
            Texture2D t = new Texture2D(p.Width, p.Height, TextureFormat.RGBA32, p.Mips.Length, linear)
            {
                name = "SP2TD " + name, wrapMode = wrap, filterMode = FilterMode.Trilinear, anisoLevel = 4,
            };
            for (int m = 0; m < p.Mips.Length && m < t.mipmapCount; m++) t.SetPixelData(p.Mips[m], m);
            t.Apply(false, true);
            made.Add(t);
            return t;
        }

        // ---- the picture from afar ----

        private static Vector3 OctDecode(float u, float v)
        {
            float fx = u * 2f - 1f, fy = v * 2f - 1f;
            float px = (fx + fy) * 0.5f, py = (fx - fy) * 0.5f;
            return new Vector3(px, 1f - Mathf.Abs(px) - Mathf.Abs(py), py).normalized;
        }

        private static void Basis(Vector3 d, out Vector3 r, out Vector3 u)
        {
            r = Mathf.Abs(d.y) > 0.999f ? Vector3.right : Vector3.Cross(Vector3.up, d).normalized;
            u = Vector3.Cross(d, r);
        }

        private void Bake()
        {
            int n = Frames, px = FramePixels;
            RenderTextureDescriptor colour = new RenderTextureDescriptor(px, px, RenderTextureFormat.ARGB32, 0)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = n * n, useMipMap = true, autoGenerateMips = false, sRGB = true, msaaSamples = 1,
            };
            impAlbedo = new RenderTexture(colour) { name = "SP2TD impostor albedo", filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp };
            colour.sRGB = false;
            impNormals = new RenderTexture(colour) { name = "SP2TD impostor normals", filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp };
            RenderTextureDescriptor depth = new RenderTextureDescriptor(px, px, RenderTextureFormat.Depth, 24)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = n * n, msaaSamples = 1,
            };
            impDepth = new RenderTexture(depth) { name = "SP2TD impostor depth" };
            impAlbedo.Create();
            impNormals.Create();
            impDepth.Create();
            made.Add(impAlbedo);
            made.Add(impNormals);
            made.Add(impDepth);

            int barkPass = bark.FindPass("TdBake"), leafPass = leaves.FindPass("TdBake");
            if (barkPass < 0 || leafPass < 0) throw new Exception("the tree shader has no TdBake pass");
            CommandBuffer b = new CommandBuffer { name = "SP2TD trees: impostor" };
            RenderTargetIdentifier[] targets = { new RenderTargetIdentifier(impAlbedo), new RenderTargetIdentifier(impNormals) };
            Vector4 centre = new Vector4(0f, centreY, 0f, radius);
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                Vector3 d = OctDecode((i + 0.5f) / n, (j + 0.5f) / n), r, u;
                Basis(d, out r, out u);
                b.SetRenderTarget(targets, new RenderTargetIdentifier(impDepth), 0, CubemapFace.Unknown, j * n + i);
                b.ClearRenderTarget(true, true, Color.clear);
                b.SetGlobalVector("_TdBakeRight", r);
                b.SetGlobalVector("_TdBakeUp", u);
                b.SetGlobalVector("_TdBakeDir", d);
                b.SetGlobalVector("_TdBakeCentre", centre);
                b.DrawMesh(lod0, Matrix4x4.identity, bark, 0, barkPass);
                b.DrawMesh(lod0, Matrix4x4.identity, leaves, 1, leafPass);
            }
            b.GenerateMips(impAlbedo);
            b.GenerateMips(impNormals);
            Graphics.ExecuteCommandBuffer(b);
            b.Release();
        }

        // The picture's up must be the tree's up: read back a side view and look where the low parts of the tree are.
        private void CheckFlip()
        {
            flipChecked = true;
            int n = Frames, best = 0;
            float low = 2f;
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float y = OctDecode((i + 0.5f) / n, (j + 0.5f) / n).y;
                if (y < low)
                {
                    low = y;
                    best = j * n + i;
                }
            }
            int px = FramePixels;
            AsyncGPUReadback.Request(impNormals, 0, 0, px, 0, px, best, 1, TextureFormat.RGBA32, request =>
            {
                if (disposed) return;
                if (request.hasError)
                {
                    Log.Warn("[VEG] reading the impostor picture back failed: its up is not checked");
                    return;
                }
                var data = request.GetData<byte>();
                double bottom = 0, top = 0, nb = 0, nt = 0;
                for (int y = 0; y < px; y++)
                for (int x = 0; x < px; x++)
                {
                    int k = (y * px + x) * 4;
                    byte a = data[k + 3];
                    if (data[k] == 0 && data[k + 1] == 0 && data[k + 2] == 0) continue;   // empty
                    float h = (a / 255f % 0.5f) / 0.49f;
                    if (y < px / 3) { bottom += h; nb++; }
                    else if (y >= px * 2 / 3) { top += h; nt++; }
                }
                bool flip = nb > 0 && nt > 0 && bottom / nb > top / nt;
                impostor.SetFloat("_FlipV", flip ? 1f : 0f);
                Log.Info("[VEG] impostor picture: height " + (nb > 0 ? bottom / nb : 0).ToString("0.00", CultureInfo.InvariantCulture) + " in the bottom rows, " +
                         (nt > 0 ? top / nt : 0).ToString("0.00", CultureInfo.InvariantCulture) + " in the top rows: " + (flip ? "upside down, flipped" : "upright"));
            });
        }

        // ---- the trees ----

        // data: Floats a tree, (x, y, z, scale) from the anchor and (cos, sin, tint, phase). Main thread.
        public void Set(float[] data, int n, Vector3 anchorAbsolute)
        {
            if (disposed) return;
            if (!ready)
            {
                pending = new float[n * Floats];
                Array.Copy(data, pending, n * Floats);
                pendingCount = n;
                pendingAnchor = anchorAbsolute;
                return;
            }
            if (n > capacity)
            {
                ReleaseBuffers();
                capacity = Mathf.NextPowerOfTwo(Mathf.Max(n, 4096));
                trees = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity * 2, 16) { name = "SP2TD trees" };
                out0 = new GraphicsBuffer(GraphicsBuffer.Target.Append, capacity, 4) { name = "SP2TD trees near" };
                out1 = new GraphicsBuffer(GraphicsBuffer.Target.Append, capacity, 4) { name = "SP2TD trees middle" };
                out2 = new GraphicsBuffer(GraphicsBuffer.Target.Append, capacity, 4) { name = "SP2TD trees far" };
                args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 5, GraphicsBuffer.IndirectDrawIndexedArgs.size) { name = "SP2TD tree draws" };
                GraphicsBuffer.IndirectDrawIndexedArgs[] a = new GraphicsBuffer.IndirectDrawIndexedArgs[5];
                Fill(ref a[0], lod0, 0);
                Fill(ref a[1], lod0, 1);
                Fill(ref a[2], lod1, 0);
                Fill(ref a[3], lod1, 1);
                Fill(ref a[4], quad, 0);
                args.SetData(a);
                GraphicsBuffer[] lists = { out0, out1, out2 };
                for (int i = 0; i < 3; i++)
                {
                    blocks[i].SetBuffer("_TdTrees", trees);
                    blocks[i].SetBuffer("_TdVisible", lists[i]);
                }
            }
            if (n > 0) trees.SetData(data, 0, 0, n * Floats);
            count = n;
            anchor = anchorAbsolute;
        }

        private static void Fill(ref GraphicsBuffer.IndirectDrawIndexedArgs a, Mesh m, int sub)
        {
            a.indexCountPerInstance = m.GetIndexCount(sub);
            a.startIndex = m.GetIndexStart(sub);
            a.baseVertexIndex = m.GetBaseVertex(sub);
            a.instanceCount = 0;
            a.startInstance = 0;
        }

        private Vector3 Offset()
        {
            return anchor - (GameWorld.Instance != null ? GameWorld.Instance.FloatingOriginOffset : Vector3.zero);
        }

        // Every frame, main thread: the globals and the draws (the counts come later, from the culling).
        public void Tick(float distance)
        {
            if (disposed) return;
            if (!ready)
            {
                if (preparing == null || !preparing.IsCompleted) return;
                Task<Prepared> job = preparing;
                preparing = null;
                if (job.IsFaulted)
                {
                    Log.Warn("[VEG] making our " + species.Name + ": " + job.Exception.GetBaseException());
                    disposed = true;
                    return;
                }
                try
                {
                    Finish(job.Result);
                }
                catch (Exception e)
                {
                    Log.Warn("[VEG] making our " + species.Name + " in Unity: " + e);
                    Dispose();
                    return;
                }
            }
            maxDistance = distance;
            if (!flipChecked && Time.frameCount > 2) CheckFlip();
            float now = Time.unscaledTime;
            if (now >= nextSky)
            {
                nextSky = now + 0.5f;
                SphericalHarmonicsL2 a = RenderSettings.ambientProbe;
                float k = Mathf.Max(TdConfig.OwnSkyLight.Value, 0f);
                for (int i = 0; i < 3; i++)
                {
                    sh[i] = new Vector4(a[i, 3], a[i, 1], a[i, 2], a[i, 0] - a[i, 6]) * k;
                    sh[3 + i] = new Vector4(a[i, 4], a[i, 5], a[i, 6] * 3f, a[i, 7]) * k;
                }
                sh[6] = new Vector4(a[0, 8], a[1, 8], a[2, 8], 1f) * k;
                Shader.SetGlobalVectorArray("_TdSH", sh);
                Shader.SetGlobalVector("_TdSun", new Vector4(TdConfig.OwnTranslucency.Value, 1f, 1f, 0f));
            }
            Vector3 offset = Offset();
            Shader.SetGlobalVector("_TdOffset", offset);
            float wind = Mathf.Clamp01(TdConfig.OwnWind.Value);
            float angle = TdConfig.OwnWindFrom.Value * Mathf.Deg2Rad;
            Shader.SetGlobalVector("_TdWind", new Vector4(-Mathf.Sin(angle), wind, -Mathf.Cos(angle), Time.time));
            if (count == 0 || trees == null) return;

            Camera cam = Camera.main;
            Vector3 c = cam != null ? cam.transform.position : offset;
            Bounds bounds = new Bounds(c, Vector3.one * (2f * maxDistance + 400f));
            ShadowCastingMode shadows = TdConfig.OwnShadows.Value ? ShadowCastingMode.On : ShadowCastingMode.Off;
            Draw(bark, lod0, 0, 0, bounds, shadows);
            Draw(leaves, lod0, 1, 0, bounds, shadows);
            Draw(bark, lod1, 2, 1, bounds, shadows);
            Draw(leaves, lod1, 3, 1, bounds, shadows);
            Draw(impostor, quad, 4, 2, bounds, shadows);
            if (!firstDrawn)
            {
                firstDrawn = true;
                Log.Info("[VEG] first " + count + " of our trees drawn (" + species.Name + ")");
            }
        }

        private void Draw(Material m, Mesh mesh, int command, int level, Bounds bounds, ShadowCastingMode shadows)
        {
            RenderParams rp = new RenderParams(m)
            {
                worldBounds = bounds, matProps = blocks[level], shadowCastingMode = shadows, receiveShadows = true, layer = 0,
                lightProbeUsage = LightProbeUsage.Off, reflectionProbeUsage = ReflectionProbeUsage.Off, motionVectorMode = MotionVectorGenerationMode.Camera,
            };
            Graphics.RenderMeshIndirect(rp, mesh, args, 1, command);
        }

        // Just before the frame: the camera is where it will be drawn from.
        private void OnBeginContext(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (disposed || count == 0 || trees == null) return;
            Camera cam = Camera.main;
            if (cam == null) return;
            try
            {
                Vector3 offset = Offset();
                GeometryUtility.CalculateFrustumPlanes(cam, planes);
                for (int k = 0; k < 6; k++)
                {
                    Vector3 nrm = planes[k].normal;
                    planeData[k] = new Vector4(nrm.x, nrm.y, nrm.z, planes[k].distance + Vector3.Dot(nrm, offset));
                }
                Vector3 camera = cam.transform.position - offset;
                cmd.Clear();
                cmd.SetBufferCounterValue(out0, 0);
                cmd.SetBufferCounterValue(out1, 0);
                cmd.SetBufferCounterValue(out2, 0);
                cmd.SetComputeBufferParam(cull, kernel, "_TdTrees", trees);
                cmd.SetComputeBufferParam(cull, kernel, "_Out0", out0);
                cmd.SetComputeBufferParam(cull, kernel, "_Out1", out1);
                cmd.SetComputeBufferParam(cull, kernel, "_Out2", out2);
                cmd.SetComputeIntParam(cull, "_Count", count);
                cmd.SetComputeVectorArrayParam(cull, "_Planes", planeData);
                cmd.SetComputeVectorParam(cull, "_Camera", camera);
                float s = species.Height / 18f;
                cmd.SetComputeVectorParam(cull, "_Lods", new Vector4(TdConfig.OwnNearMetres.Value * s, TdConfig.OwnMiddleMetres.Value * s,
                                                                      maxDistance, Mathf.Clamp(TdConfig.OwnFadeBand.Value, 0.02f, 0.5f)));
                cmd.SetComputeVectorParam(cull, "_Shape", new Vector4(radius, centreY, Mathf.Max(TdConfig.OwnShadowMargin.Value, 0f), 0f));
                cmd.DispatchCompute(cull, kernel, (count + 63) / 64, 1, 1);
                int size = GraphicsBuffer.IndirectDrawIndexedArgs.size;
                cmd.CopyCounterValue(out0, args, (uint)(0 * size + 4));
                cmd.CopyCounterValue(out0, args, (uint)(1 * size + 4));
                cmd.CopyCounterValue(out1, args, (uint)(2 * size + 4));
                cmd.CopyCounterValue(out1, args, (uint)(3 * size + 4));
                cmd.CopyCounterValue(out2, args, (uint)(4 * size + 4));
                context.ExecuteCommandBuffer(cmd);
            }
            catch (Exception e)
            {
                Log.Warn("[VEG] culling our trees: " + e.Message + "; they are off");
                count = 0;
            }
        }

        private void ReleaseBuffers()
        {
            foreach (GraphicsBuffer b in new[] { trees, out0, out1, out2, args }) b?.Release();
            trees = out0 = out1 = out2 = args = null;
            capacity = 0;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (ready) RenderPipelineManager.beginContextRendering -= OnBeginContext;
            ReleaseBuffers();
            cmd.Release();
            foreach (UnityEngine.Object o in made)
            {
                if (o is RenderTexture rt) rt.Release();
                if (o != null) UnityEngine.Object.Destroy(o);
            }
            made.Clear();
        }
    }
}
