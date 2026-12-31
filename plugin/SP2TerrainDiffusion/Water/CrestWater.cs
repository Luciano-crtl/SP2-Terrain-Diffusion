using System;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using WaveHarmonic.Crest;

namespace SP2TerrainDiffusion.Water
{
    // Raised water through Crest, the game's water (study: plugin/CREST.md). A "Water Level" input (LevelLodInput) in Texture mode sets
    // the water surface over its rectangle to its texture's values, in metres above sea level (Crest's level data is an offset from the
    // sea, cleared to 0). The game's parts and boats ask Crest for the water height every frame, so they float on it with no patch.
    //
    // Crest picks an input's mode only in the editor: LodInput._Mode and _Data (and LodInputData._Input) are internal. They are set here
    // by reflection on a new component of an inactive object; Crest reads them in Start (Initialize: Data.OnEnable, then Attach to the
    // level LOD's input list). Nothing else at run time changes the mode or the blend (InferBlend is editor-only).
    //
    // Needs the game's "Rivers and waves" water setting: without it LevelLod is off and there is no raised water at all.
    internal static class CrestWater
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static FieldInfo modeField, dataField, inputField;
        private static bool resolved, usable;

        // The reflection this needs is there (logged once when not).
        public static bool Usable
        {
            get
            {
                if (resolved) return usable;
                resolved = true;
                try
                {
                    modeField = typeof(LodInput).GetField("_Mode", Inst);
                    dataField = typeof(LodInput).GetField("_Data", Inst);
                    inputField = typeof(LodInputData).GetField("_Input", Inst);
                    usable = modeField != null && dataField != null && inputField != null;
                    if (!usable)
                        Log.Warn("[WATER] this version of Crest has no " + (modeField == null ? "LodInput._Mode " : "") + (dataField == null ? "LodInput._Data " : "") +
                                 (inputField == null ? "LodInputData._Input" : "") + ": no raised water");
                }
                catch (Exception e)
                {
                    usable = false;
                    Log.Warn("[WATER] Crest's level input can't be set up: " + e.Message);
                }
                return usable;
            }
        }

        public static bool HasWater => WaterRenderer.Instance != null;

        // The game's "Rivers and waves" setting is on (Crest's water level data exists).
        public static bool LevelsOn
        {
            get
            {
                WaterRenderer w = WaterRenderer.Instance;
                return w != null && w.LevelLod != null && w.LevelLod.Enabled;
            }
        }

        // Crest keeps heights as 16-bit floats unless its waves are set to Precision: a lake at 1500 m is then off by up to half a metre, at
        // 3000 m by a metre, so it floods or leaves its shore.
        private static AnimatedWavesLod precise;
        private static LodTextureFormatMode wasMode, wasDepthMode;

        public static void UsePrecision()
        {
            WaterRenderer w = WaterRenderer.Instance;
            AnimatedWavesLod waves = w != null ? w.AnimatedWavesLod : null;
            if (waves == null || waves.TextureFormatMode == LodTextureFormatMode.Precision) return;
            if (!ReferenceEquals(waves, precise)) wasMode = waves.TextureFormatMode;
            precise = waves;
            wasDepthMode = w.DepthLod.TextureFormatMode;
            SetMode(w, LodTextureFormatMode.Precision, LodTextureFormatMode.Precision);
            Log.Info("[WATER] Crest's water heights set to 32-bit floats (were " + wasMode + ")");
        }

        public static void RestorePrecision()
        {
            WaterRenderer w = WaterRenderer.Instance;
            if (precise != null && w != null && ReferenceEquals(w.AnimatedWavesLod, precise))
                SetMode(w, wasMode, wasDepthMode);
            precise = null;
        }

        // Off and on again, as the game's quality setting does: the waves keep two textures in turn and Crest would make only one of them
        // again, so the water would jump between two heights every frame. The levels follow the waves' format (Automatic) when made.
        // The depth data (the ground's height, which calms the waves over shallow water) likewise: rivers are only some decimetres deep.
        private static void SetMode(WaterRenderer w, LodTextureFormatMode mode, LodTextureFormatMode depthMode)
        {
            DepthLod depth = w.DepthLod;
            if (depth.TextureFormatMode != depthMode)
            {
                bool depthOn = depth.Enabled;
                if (depthOn) depth.Enabled = false;
                depth.TextureFormatMode = depthMode;
                if (depthOn) depth.Enabled = true;
            }
            AnimatedWavesLod waves = w.AnimatedWavesLod;
            LevelLod level = w.LevelLod;
            bool wavesOn = waves.Enabled, levelOn = level != null && level.Enabled;
            if (levelOn) level.Enabled = false;
            if (wavesOn) waves.Enabled = false;
            waves.TextureFormatMode = mode;
            if (wavesOn) waves.Enabled = true;
            if (levelOn) level.Enabled = true;
        }

        // Waves are calmed where the water is shallow, by Crest's depth data. The game has its islands' own ground in them and leaves other terrains out, so waves as
        // high as at sea ran over rivers of half a metre and out on the fields. Shallow water also gets the shore's foam: over a brook that would be all of it, so
        // near raised water the foam keeps to depths under foamDepth and to foamPart of its strength.
        private static DepthLod grounded;
        private static bool wasGrounded;
        private static FoamLodSettings foamed;
        private static float wasFoamDepth, wasFoamStrength;

        public static void UseGround(bool on, float foamDepth, float foamPart)
        {
            WaterRenderer w = WaterRenderer.Instance;
            if (w == null) return;
            DepthLod depth = w.DepthLod;
            if (on && depth != null && !ReferenceEquals(depth, grounded))
            {
                grounded = depth;
                wasGrounded = depth.IncludeTerrainHeight;
                depth.IncludeTerrainHeight = true;
                if (!wasGrounded) Log.Info("[WATER] the ground calms the waves in shallow water");
            }
            else if (!on && grounded != null)
            {
                if (ReferenceEquals(depth, grounded)) depth.IncludeTerrainHeight = wasGrounded;
                grounded = null;
            }
            FoamLodSettings foam = w.FoamLod != null ? w.FoamLod.Settings : null;
            if (!ReferenceEquals(foam, foamed))
            {
                if (foamed != null)
                {
                    foamed.ShorelineFoamMaximumDepth = wasFoamDepth;
                    foamed.ShorelineFoamStrength = wasFoamStrength;
                }
                foamed = foam;
                if (foam != null)
                {
                    wasFoamDepth = foam.ShorelineFoamMaximumDepth;
                    wasFoamStrength = foam.ShorelineFoamStrength;
                }
            }
            if (foam == null) return;
            float want = on ? Mathf.Min(wasFoamDepth, foamDepth) : wasFoamDepth;
            if (foam.ShorelineFoamMaximumDepth != want) foam.ShorelineFoamMaximumDepth = want;
            want = on ? wasFoamStrength * foamPart : wasFoamStrength;
            if (foam.ShorelineFoamStrength != want) foam.ShorelineFoamStrength = want;
            if (!on) foamed = null;
        }

        // Height of the sea in Unity coordinates (the floating origin can move it).
        public static float SeaLevelY
        {
            get
            {
                WaterRenderer w = WaterRenderer.Instance;
                return w != null ? w.SeaLevel : 0f;
            }
        }

        public static LodInputBlend ParseBlend(string text)
        {
            LodInputBlend blend;
            return Enum.TryParse(text ?? "", true, out blend) ? blend : LodInputBlend.Off;
        }

        // A level input whose texture covers the rectangle centred at (x, z) of sx by sz metres, in the parent's coordinates (our terrain
        // root: absolute coordinates under the floating origin, so the input moves with it). The texture's u runs east, v north.
        // heightMin/Max: the levels it holds (m above sea level), for Crest's culling of the water's chunks (Texture inputs have no
        // bounds of their own; UpdateHeights keeps them in Unity coordinates).
        public static LevelLodInput Create(Transform parent, string name, Texture texture, float x, float z, float sx, float sz,
                                           float heightMin, float heightMax, LodInputBlend blend, int queue)
        {
            LevelLodInput input = Make<LevelLodInput>(parent, name, new LevelTextureLodInputData(), texture, x, z, sx, sz, blend, queue);
            if (input == null) return null;
            input.OverrideHeight = true;
            UpdateHeights(input, heightMin, heightMax);
            input.gameObject.SetActive(true);
            return input;
        }

        // A texture input of any of Crest's data, on an object that is still off.
        private static T Make<T>(Transform parent, string name, TextureLodInputData data, Texture texture, float x, float z, float sx, float sz,
                                 LodInputBlend blend, int queue) where T : LodInput
        {
            if (!Usable) return null;
            GameObject go = new GameObject(name);
            go.SetActive(false);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(x, 0f, z);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = new Vector3(sx, 1f, sz);
            T input = go.AddComponent<T>();
            inputField.SetValue(data, input);
            data.Texture = texture;
            modeField.SetValue(input, LodInputMode.Texture);
            dataField.SetValue(input, data);
            input.Blend = blend;
            input.FeatherWidth = 0f;
            input.Weight = 1f;
            input.Queue = queue;
            return input;
        }

        // The current over a square of `size` m centred at (x, z): its texture's two channels are m/s eastwards and northwards. It replaces what
        // other inputs before it say there. Crest moves its ripples and its foam with it (no part of the game drifts).
        public static FlowLodInput CreateFlow(Transform parent, string name, Texture texture, float x, float z, float size, int queue)
        {
            FlowTextureLodInputData data = new FlowTextureLodInputData { NegativeValues = true };   // else 0..1 would stand for -1..1
            FlowLodInput input = Make<FlowLodInput>(parent, name, data, texture, x, z, size, size, LodInputBlend.Off, queue);
            if (input != null) input.gameObject.SetActive(true);
            return input;
        }

        // Foam made every second over the square (Crest multiplies the texture by the time step and lets foam fade by itself).
        public static FoamLodInput CreateFoam(Transform parent, string name, Texture texture, float x, float z, float size, int queue, float perSecond)
        {
            FoamLodInput input = Make<FoamLodInput>(parent, name, new FoamTextureLodInputData(), texture, x, z, size, size, LodInputBlend.Additive, queue);
            if (input == null) return null;
            input.Weight = perSecond;
            input.FollowHorizontalWaveMotion = true;   // the square stays where it is; no wave query for its centre
            input.gameObject.SetActive(true);
            return input;
        }

        public static string DescribeFlow()
        {
            WaterRenderer w = WaterRenderer.Instance;
            if (w == null) return "no water";
            return "flow " + (w.FlowLod == null ? "none" : w.FlowLod.Enabled ? "on (" + w.FlowLod.Resolution + "²)" : "OFF (water quality below Medium)") +
                   ", foam " + (w.FoamLod == null ? "none" : w.FoamLod.Enabled ? "on (" + w.FoamLod.Resolution + "², fades " +
                   w.FoamLod.Settings.FoamFadeRate.ToString("0.##", CultureInfo.InvariantCulture) + "/s)" : "OFF (the game's foam setting)");
        }

        // A texture of n x n texels from half floats (rows south to north), clamped, bilinear.
        public static Texture2D DataTexture(int n, ushort[] data, TextureFormat format, string name)
        {
            Texture2D t = new Texture2D(n, n, format, false, true);
            t.name = name;
            t.wrapMode = TextureWrapMode.Clamp;
            t.filterMode = FilterMode.Bilinear;
            t.anisoLevel = 0;
            t.SetPixelData(data, 0);
            t.Apply(false, true);
            return t;
        }

        public static void UpdateHeights(LevelLodInput input, float heightMin, float heightMax)
        {
            if (input == null) return;
            float sea = SeaLevelY;
            Vector2 range = new Vector2(sea + heightMin - 1f, sea + heightMax + 1f);
            if (input.HeightRange != range) input.HeightRange = range;
        }

        // A 32-bit float texture of n x n values (rows south to north, as raw little-endian bytes), clamped, bilinear.
        public static Texture2D LevelTexture(int n, byte[] rawRows, string name)
        {
            Texture2D t = new Texture2D(n, n, TextureFormat.RFloat, false, true);
            t.name = name;
            t.wrapMode = TextureWrapMode.Clamp;
            t.filterMode = FilterMode.Bilinear;
            t.anisoLevel = 0;
            t.SetPixelData(rawRows, 0);
            t.Apply(false, true);
            return t;
        }

        // One line about Crest's water as it is now.
        public static string Describe()
        {
            WaterRenderer w = WaterRenderer.Instance;
            if (w == null) return "no Crest water in this scene";
            CultureInfo inv = CultureInfo.InvariantCulture;
            LevelLod level = w.LevelLod;
            AnimatedWavesLod waves = w.AnimatedWavesLod;
            string levels = level == null ? "none"
                : level.Enabled ? "on (" + level.Resolution + "², " + level.CompatibleTextureFormat + ")"
                : "OFF (the game's \"Rivers and waves\" water setting)";
            return "sea level y " + w.SeaLevel.ToString("0.0", inv) + ", scale " + w.Scale.ToString("0.#", inv) + " (range " +
                   w.ScaleRange.x.ToString("0.#", inv) + ".." + w.ScaleRange.y.ToString("0.#", inv) + "), " + w.LodLevels + " LODs, water levels " +
                   levels + ", waves " + (waves == null ? "none" : waves.Enabled ? waves.CompatibleTextureFormat.ToString() : "off") +
                   ", depth " + (w.DepthLod == null ? "none" : w.DepthLod.Enabled ? w.DepthLod.CompatibleTextureFormat + (w.DepthLod.IncludeTerrainHeight ? " with the terrain" : " WITHOUT the terrain") : "off");
        }
    }
}
