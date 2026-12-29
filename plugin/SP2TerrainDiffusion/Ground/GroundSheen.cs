using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using JBooth.MicroSplat;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Ground
{
    // Less shine on our ground. URP reflects the sky on any surface seen at a low angle, by about its smoothness, and the shadow of the trees
    // does not take that away: the floor of a wood looks wet. The game's MicroSplat shader has no smoothness setting per layer (the island
    // material is compiled without it), so our tiles get their own copy of its picture array of normals, smoothness (red) and ambient
    // occlusion (blue): smoothness lowered ([Look] GroundSheen), and on the forest floor texture, painted where trees stand, nearly none and
    // less light from the sky ([Look] ForestFloorSheen and ForestFloorShade). The islands keep the game's.
    // Made once a session, one layer a frame: the GPU turns the compressed layer into plain pixels, a worker changes them, the main thread
    // compresses them again into our array.
    internal static class GroundSheen
    {
        private const string Property = "_NormalSAO";

        private static Texture2DArray made;            // ours, when done
        private static bool gaveUp;
        private static Texture2DArray source;
        private static Texture2D work;
        private static RenderTexture plain;
        private static int slice = -1, size;
        private static AsyncGPUReadbackRequest reading;
        private static bool waiting;
        private static Task<byte[]> changing;
        private static double mainMs;
        private static readonly List<MicroSplatTerrain> tiles = new List<MicroSplatTerrain>();

        // A new tile.
        public static void OnApplied(MicroSplatTerrain tile)
        {
            if (tile == null) return;
            if (tiles.Count > 256) tiles.RemoveAll(t => t == null);
            if (!tiles.Contains(tile)) tiles.Add(tile);
            if (tile.matInstance != null) Dress(tile.matInstance);
        }

        // After every Sync of a tile, which copies the game's array back onto it.
        public static void Dress(Material material)
        {
            if (made != null) material.SetTexture(Property, made);
        }

        public static void Tick()
        {
            if (made != null || gaveUp) return;
            try
            {
                Step();
            }
            catch (Exception e)
            {
                Log.Warn("[LOOK] the ground's shine stays the game's: " + e.Message);
                Stop();
            }
        }

        private static void Stop()
        {
            gaveUp = true;
            FreeWork();
        }

        private static void FreeWork()
        {
            if (work != null) UnityEngine.Object.Destroy(work);
            if (plain != null) UnityEngine.Object.Destroy(plain);
            work = null;
            plain = null;
        }

        private static void Step()
        {
            if (slice < 0)
            {
                Material template = TerrainLook.Template;
                if (template == null) return;   // not captured yet
                float sheen = Mathf.Clamp01(TdConfig.GroundSheen.Value), floor = Mathf.Clamp01(TdConfig.ForestFloorSheen.Value);
                float shade = Mathf.Clamp(TdConfig.ForestFloorShade.Value, 0.2f, 1f);
                if (sheen >= 0.999f && floor >= 0.999f && shade >= 0.999f)
                {
                    gaveUp = true;
                    return;
                }
                source = template.HasProperty(Property) ? template.GetTexture(Property) as Texture2DArray : null;
                if (source == null)
                {
                    Log.Info("[LOOK] the ground material has no " + Property + " array: its shine stays the game's");
                    gaveUp = true;
                    return;
                }
                size = Mathf.Min(source.width, Mathf.ClosestPowerOfTwo(Mathf.Clamp(TdConfig.SheenTextureSize.Value, 256, 4096)));
                work = new Texture2D(size, size, TextureFormat.RGBA32, true, true);
                slice = 0;
            }
            if (slice >= source.depth)
            {
                Finish();
                return;
            }
            if (changing != null)
            {
                if (!changing.IsCompleted) return;
                byte[] pixels = changing.Result;
                changing = null;
                Stopwatch clock = Stopwatch.StartNew();
                work.SetPixelData(pixels, 0);
                work.Apply(true);
                work.Compress(false);
                if (made == null && slice == 0) array = new Texture2DArray(size, size, source.depth, work.format, true, true)
                {
                    wrapMode = source.wrapMode, filterMode = source.filterMode, anisoLevel = source.anisoLevel, name = "SP2TD " + source.name,
                };
                for (int m = 0; m < work.mipmapCount && m < array.mipmapCount; m++) Graphics.CopyTexture(work, 0, m, array, slice, m);
                mainMs += clock.Elapsed.TotalMilliseconds;
                // A fresh one for the next layer: Compress changed its format.
                UnityEngine.Object.Destroy(work);
                work = new Texture2D(size, size, TextureFormat.RGBA32, true, true);
                slice++;
                return;
            }
            if (waiting)
            {
                if (!reading.done) return;
                waiting = false;
                if (reading.hasError) throw new Exception("reading layer " + slice + " back from the graphics card failed");
                byte[] pixels = reading.GetData<byte>().ToArray();
                bool floor = slice == TerrainLook.ForestFloorLayer, snow = slice == TerrainLook.SnowLayer;
                float sheen = snow ? 1f : floor ? Mathf.Clamp01(TdConfig.ForestFloorSheen.Value) : Mathf.Clamp01(TdConfig.GroundSheen.Value);
                float shade = floor ? Mathf.Clamp(TdConfig.ForestFloorShade.Value, 0.2f, 1f) : 1f;
                changing = Task.Run(() =>
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        pixels[i] = (byte)(pixels[i] * sheen + 0.5f);          // red: smoothness
                        pixels[i + 2] = (byte)(pixels[i + 2] * shade + 0.5f);  // blue: ambient occlusion
                    }
                    return pixels;
                });
                return;
            }
            Stopwatch c2 = Stopwatch.StartNew();
            // The compressed layer, copied out of the array and drawn into plain pixels (Graphics.ConvertTexture refuses this array).
            int mip = Mathf.Clamp(Mathf.RoundToInt(Mathf.Log((float)source.width / size, 2f)), 0, source.mipmapCount - 1);
            Texture2D one = new Texture2D(size, size, source.format, false, true) { filterMode = FilterMode.Point };
            Graphics.CopyTexture(source, slice, mip, one, 0, 0);
            if (plain == null) plain = new RenderTexture(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            RenderTexture before = RenderTexture.active;
            Graphics.Blit(one, plain);
            RenderTexture.active = before;
            UnityEngine.Object.Destroy(one);
            reading = AsyncGPUReadback.Request(plain, 0, TextureFormat.RGBA32);
            waiting = true;
            mainMs += c2.Elapsed.TotalMilliseconds;
        }

        private static Texture2DArray array;

        private static void Finish()
        {
            made = array;
            made.hideFlags = HideFlags.DontUnloadUnusedAsset;   // kept for the whole session, also between flights
            array = null;
            FreeWork();
            int n = 0;
            tiles.RemoveAll(t => t == null);
            foreach (MicroSplatTerrain t in tiles)
                if (t.matInstance != null)
                {
                    t.matInstance.SetTexture(Property, made);
                    n++;
                }
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[LOOK] ground shine: our copy of " + source.name + " (" + source.depth + " layers, " + size + " px, " + made.format + ") ready, main thread " +
                     mainMs.ToString("0", inv) + " ms in all; smoothness x" + TdConfig.GroundSheen.Value.ToString("0.##", inv) + ", forest floor x" +
                     TdConfig.ForestFloorSheen.Value.ToString("0.##", inv) + " with sky light x" + TdConfig.ForestFloorShade.Value.ToString("0.##", inv) +
                     " (layer " + TerrainLook.ForestFloorLayer + "), snow kept (layer " + TerrainLook.SnowLayer + "); on " + n + " tile(s)");
        }
    }
}
