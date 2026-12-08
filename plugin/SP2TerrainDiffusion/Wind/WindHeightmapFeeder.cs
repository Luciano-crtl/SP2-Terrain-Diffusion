using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using Assets.Scripts;
using Assets.Scripts.Environment.Wind;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.Proximity;
using SP2TerrainDiffusion.Ground;
using Unity.Collections;
using UnityEngine;

namespace SP2TerrainDiffusion.Wind
{
    // The game's slope wind (ridge lift and lee turbulence) reads a heightmap that WindHeightmapSource builds once from a baked texture
    // of the vanilla islands; it never samples the terrain. For our terrain we hand it a moving window instead: N² samples around the
    // aircraft, rebuilt off the main thread when the aircraft has moved far enough, and swapped in by reflection. The arrays it replaces
    // may still be read by wind jobs of this frame, so they are freed a few frames later.
    internal static class WindHeightmapFeeder
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const int RetireFrames = 3;

        private static readonly FieldInfo DataField = typeof(WindHeightmapSource).GetField("<HeightmapData>k__BackingField", Inst);
        private static readonly FieldInfo MipsField = typeof(WindHeightmapSource).GetField("<MipLevels>k__BackingField", Inst);
        private static readonly FieldInfo OriginField = typeof(WindHeightmapSource).GetField("_worldOrigin", Inst);
        private static readonly FieldInfo SizeField = typeof(WindHeightmapSource).GetField("_worldSize", Inst);
        private static readonly FieldInfo CalculatedField = typeof(WindHeightmapSource).GetField("_hasCalculatedDimensions", Inst);
        private static readonly FieldInfo MaxMipsField = typeof(WindHeightmapSource).GetField("_maxMipLevels", Inst);

        private struct Retired
        {
            public NativeArray<float> Data;
            public NativeArray<MipLevelInfo> Mips;
            public int Frame;
        }

        private sealed class Window
        {
            public Vector2 Center;
            public Vector2 Origin;
            public Vector2 Size;
            public int Resolution;
            public float Spacing;
            public float[] Data;
            public MipLevelInfo[] Mips;
            public double BuildMs;
        }

        private static readonly List<Retired> retired = new List<Retired>();
        private static Task<Window> pending;
        private static Vector2 center;
        private static bool hasWindow;
        private static bool failed;
        private static WindHeightmapSource created;
        private static float nextCheck;
        private static float probeAt = -1f;
        private static int installs;

        // The scene's own arrays (vanilla islands), kept while ours are installed so they can be put back (Vanilla + procedural).
        private static bool haveOriginal;
        private static NativeArray<float> originalData;
        private static NativeArray<MipLevelInfo> originalMips;
        private static Vector2 originalOrigin, originalSize;
        private static bool originalCalculated;

        // Our moving window is in the slope-wind source (its arrays are not the vanilla islands' heights).
        public static bool OursInstalled => haveOriginal || created != null;

        public static bool Ready => DataField != null && MipsField != null && OriginField != null && SizeField != null && CalculatedField != null;

        public static void Tick(IHeightField shape)
        {
            if (!TdConfig.FeedWindHeightmap.Value || failed || shape == null) return;
            if (!Ready)
            {
                failed = true;
                Log.Warn("[WIND] WindHeightmapSource fields not found: slope wind is not fed (see [COMPAT])");
                return;
            }

            if (pending != null)
            {
                if (!pending.IsCompleted) return;
                Task<Window> done = pending;
                pending = null;
                if (done.IsFaulted)
                {
                    failed = true;
                    Log.Error("[WIND] building the heightmap window failed: " + done.Exception);
                    return;
                }
                Install(done.Result);
                return;
            }

            if (probeAt > 0f && Time.unscaledTime >= probeAt)
            {
                probeAt = -1f;
                if (shape is TestTerrain test) WindProbe.SlopeWind(test);
            }

            if (Time.unscaledTime < nextCheck) return;
            nextCheck = Time.unscaledTime + 0.5f;
            Vector2 here;
            if (!ViewerPosition(out here)) return;
            float recenter = Mathf.Max(1f, TdConfig.WindRecenterKm.Value) * 1000f;
            if (hasWindow && (here - center).magnitude < recenter) return;
            StartBuild(shape, here);
        }

        // Absolute x/z of the camera (the aircraft in normal flight).
        private static bool ViewerPosition(out Vector2 xz)
        {
            xz = Vector2.zero;
            Camera camera = Camera.main;
            if (camera == null || GameWorld.Instance == null) return false;
            Vector3 p = camera.transform.position + GameWorld.Instance.FloatingOriginOffset;
            xz = new Vector2(p.x, p.z);
            return true;
        }

        private static void StartBuild(IHeightField shape, Vector2 around)
        {
            int res = TdConfig.WindWindowResolution.Value;
            float spacing = TdConfig.WindWindowSpacing.Value;
            // Snap to the sample grid so successive windows sample the same points.
            Vector2 c = new Vector2(Mathf.Round(around.x / spacing) * spacing, Mathf.Round(around.y / spacing) * spacing);
            int maxMips = 8;
            WindHeightmapSource source = WindHeightmapSource.Instance;
            if (source != null && MaxMipsField != null) maxMips = Mathf.Max(1, (int)MaxMipsField.GetValue(source));
            float sea = GameWorld.Instance != null ? GameWorld.Instance.SeaLevel.GetValueOrDefault() : 0f;
            center = c;
            hasWindow = true;
            pending = Task.Run(() => Build(shape, c, res, spacing, maxMips, sea));
        }

        // Off the main thread. Row 0 is the north edge: the game samples with v = 1 - (z - originZ) / sizeZ.
        private static Window Build(IHeightField shape, Vector2 c, int res, float spacing, int maxMips, float sea)
        {
            Stopwatch clock = Stopwatch.StartNew();
            float span = (res - 1) * spacing;
            Vector2 origin = c - new Vector2(span, span) * 0.5f;
            float[] level = new float[res * res];
            for (int r = 0; r < res; r++)
            {
                float z = origin.y + span * (1f - r / (float)(res - 1));
                for (int col = 0; col < res; col++)
                    level[r * res + col] = Mathf.Max(shape.Height(origin.x + col * spacing, z), sea);
            }

            List<MipLevelInfo> mips = new List<MipLevelInfo>();
            List<float> all = new List<float>(level.Length * 4 / 3 + 4);
            int w = res, h = res;
            float[] current = level;
            while (true)
            {
                mips.Add(new MipLevelInfo { Offset = all.Count, Width = w, Height = h });
                all.AddRange(current);
                if (mips.Count >= maxMips || (w <= 1 && h <= 1)) break;
                current = Downsample(current, w, h, out w, out h);
            }

            return new Window
            {
                Center = c,
                Origin = origin,
                Size = new Vector2(span, span),
                Resolution = res,
                Spacing = spacing,
                Data = all.ToArray(),
                Mips = mips.ToArray(),
                BuildMs = clock.Elapsed.TotalMilliseconds,
            };
        }

        // Same 2x2 average as the game's own pyramid.
        private static float[] Downsample(float[] source, int width, int height, out int newWidth, out int newHeight)
        {
            newWidth = Mathf.Max(1, width / 2);
            newHeight = Mathf.Max(1, height / 2);
            float[] result = new float[newWidth * newHeight];
            for (int y = 0; y < newHeight; y++)
            for (int x = 0; x < newWidth; x++)
            {
                float sum = 0f;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                    sum += source[Mathf.Min(y * 2 + dy, height - 1) * width + Mathf.Min(x * 2 + dx, width - 1)];
                result[y * newWidth + x] = sum / 4f;
            }
            return result;
        }

        private static void Install(Window window)
        {
            Stopwatch clock = Stopwatch.StartNew();
            WindHeightmapSource source = WindHeightmapSource.Instance;
            if (source == null)
            {
                // No source in this scene (it lives with the vanilla islands): make one on our terrain root.
                if (ProximityLoader.Instance == null || TdFlight.Root == null) return;
                GameObject go = new GameObject("SP2TD WindHeightmapSource");
                go.SetActive(false);
                go.transform.SetParent(TdFlight.Root.transform, false);
                created = go.AddComponent<WindHeightmapSource>();
                CalculatedField.SetValue(created, true);   // its own first-terrain measurement must not replace ours
                go.SetActive(true);                         // Awake: becomes WindHeightmapSource.Instance
                source = created;
                Log.Info("[WIND] the scene had no slope-wind source: one was created for our terrain");
            }

            NativeArray<float> oldData = source.HeightmapData;
            NativeArray<MipLevelInfo> oldMips = source.MipLevels;
            bool keepOld = false;
            if (!haveOriginal && source != created)
            {
                haveOriginal = true;
                keepOld = true;
                originalData = oldData;
                originalMips = oldMips;
                originalOrigin = (Vector2)OriginField.GetValue(source);
                originalSize = (Vector2)SizeField.GetValue(source);
                originalCalculated = (bool)CalculatedField.GetValue(source);
            }

            CalculatedField.SetValue(source, true);
            DataField.SetValue(source, new NativeArray<float>(window.Data, Allocator.Persistent));
            MipsField.SetValue(source, new NativeArray<MipLevelInfo>(window.Mips, Allocator.Persistent));
            OriginField.SetValue(source, window.Origin);
            SizeField.SetValue(source, window.Size);

            if (!keepOld && (oldData.IsCreated || oldMips.IsCreated))
                retired.Add(new Retired { Data = oldData, Mips = oldMips, Frame = Time.frameCount });

            installs++;
            Log.Info("[WIND] heightmap window " + window.Resolution + "² @" + window.Spacing.ToString("0") + " m set around (" +
                     (window.Center.x / 1000f).ToString("0.0") + ", " + (window.Center.y / 1000f).ToString("0.0") + ") km, " +
                     window.Mips.Length + " mips; built in " + window.BuildMs.ToString("0") + " ms off the main thread, installed in " +
                     clock.Elapsed.TotalMilliseconds.ToString("0.0") + " ms");
            if (installs == 1) probeAt = Time.unscaledTime + 2f;
        }

        // Frees replaced arrays once no wind job can still be reading them. Runs every frame, also outside our flights.
        public static void FlushRetired(bool all)
        {
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                Retired r = retired[i];
                if (!all && Time.frameCount - r.Frame < RetireFrames) continue;
                if (r.Data.IsCreated) r.Data.Dispose();
                if (r.Mips.IsCreated) r.Mips.Dispose();
                retired.RemoveAt(i);
            }
        }

        // Puts the scene's own slope-wind map back (near the vanilla islands). Ours is freed a few frames later.
        public static void RestoreVanilla()
        {
            pending = null;
            if (!haveOriginal) return;
            haveOriginal = false;
            hasWindow = false;
            WindHeightmapSource source = WindHeightmapSource.Instance;
            if (source == null || source == created)
            {
                if (originalData.IsCreated || originalMips.IsCreated)
                    retired.Add(new Retired { Data = originalData, Mips = originalMips, Frame = Time.frameCount });
                return;
            }
            NativeArray<float> ours = source.HeightmapData;
            NativeArray<MipLevelInfo> oursMips = source.MipLevels;
            DataField.SetValue(source, originalData);
            MipsField.SetValue(source, originalMips);
            OriginField.SetValue(source, originalOrigin);
            SizeField.SetValue(source, originalSize);
            CalculatedField.SetValue(source, originalCalculated);
            if (ours.IsCreated || oursMips.IsCreated)
                retired.Add(new Retired { Data = ours, Mips = oursMips, Frame = Time.frameCount });
            Log.Info("[WIND] the islands' own slope-wind map is back (near the vanilla area)");
        }

        // The flight ended. A source we created goes with our terrain root (its OnDestroy frees the current arrays); a scene source
        // gets its own arrays back.
        public static void End()
        {
            RestoreVanilla();
            pending = null;
            hasWindow = false;
            failed = false;
            probeAt = -1f;
            installs = 0;
            if (created != null) UnityEngine.Object.Destroy(created.gameObject);
            created = null;
        }
    }
}
