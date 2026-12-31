using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Assets.Scripts.Flight;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // The lights of the towns after dark. The game's renderer has only a few real lights for each object, so a lamp is a glow (a particle in the game's
    // own lamp material) and a patch on the ground under it (RoadMesh.Pool) or on a wall (HouseMesh.Wash) that multiplies what is drawn there: what the
    // surface shows of the sky's light, it shows as much more of as the lamp is brighter. Roads, Houses and Things hold theirs; what they share is here.
    internal static class StreetLights
    {
        public static readonly Color32 Sodium = new Color32(255, 236, 206, 255), Pale = new Color32(255, 243, 226, 255), Cool = new Color32(214, 230, 255, 255), Red = new Color32(255, 40, 24, 255);

        private static Material pool, front, panes;
        private static Texture2D round, windows;
        private static readonly Vector3[] up = { Vector3.up };
        private static readonly Color[] sky = new Color[1];
        private static float nextTint;
        private static bool told;

        public static bool Dark { get; private set; }

        // Each night is another one: which windows are lit, when people begin to go to bed, how long that takes, how many never do, when the first get up.
        public static int Tonight { get; private set; } = Random.Range(1, 1 << 24);
        private static float bed = 20.4f, sleep = 5f, few = 0.16f, rise = 4.6f;

        // The part of the evening's windows that are lit now.
        public static float Awake { get; private set; } = 1f;

        private static void Fall()
        {
            Tonight = Random.Range(1, 1 << 24);
            bed = Random.Range(19.3f, 21.8f);
            sleep = Random.Range(3.6f, 6.2f);
            few = Random.Range(0.1f, 0.24f);
            rise = Random.Range(4.1f, 5.3f);
            Log.Info("[LIGHTS] night falls: windows go dark one by one from " + Clock(bed) + " to " + Clock((bed + sleep) % 24f) + ", " + (100f * few).ToString("0", CultureInfo.InvariantCulture) + " % of them stay lit, the first light in the morning at " + Clock(rise));
        }

        private static string Clock(float h) => ((int)h).ToString("00", CultureInfo.InvariantCulture) + ":" + ((int)(h % 1f * 60f)).ToString("00", CultureInfo.InvariantCulture);

        private static float Lit(float hour)
        {
            float h = Mathf.Repeat(hour - 12f, 24f);       // since noon
            float night = Mathf.Lerp(1f, few, Mathf.SmoothStep(0f, 1f, (h - (bed - 12f)) / sleep));
            return Mathf.Max(night, 0.5f * Mathf.SmoothStep(0f, 1f, (h - (rise + 12f)) / 2.2f));
        }

        // The lamps' light: a disc in the left half of its picture, the same but fainter in the right one. Null when the game has no shader for it.
        public static Material Pool
        {
            get
            {
                if (pool != null) return pool;
                Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (shader == null) return null;
                const int size = 64;
                round = new Texture2D(2 * size, size, TextureFormat.RGBA32, true, true) { name = "SP2TD lamplight", wrapMode = TextureWrapMode.Clamp };
                for (int i = 0; i < 2 * size; i++)
                for (int j = 0; j < size; j++)
                {
                    float u = (i % size + 0.5f) / size * 2f - 1f, v = (j + 0.5f) / size * 2f - 1f, r = Mathf.Sqrt(u * u + v * v), d = Mathf.Clamp01(1f - r);
                    // As of a lamp some way over the ground, and nothing at the rim.
                    float light = Mathf.Pow(1f / (1f + 5f * r * r), 1.5f) * Mathf.SmoothStep(0f, 1f, 2.5f * d) * (i < size ? 1f : 0.35f);
                    round.SetPixel(i, j, new Color(light, light, light, 1f));
                }
                round.Apply(true, true);
                pool = new Material(shader) { name = "SP2TD lamplight", renderQueue = 2950 };     // after all that is solid, before the glows
                pool.SetTexture("_BaseMap", round);
                pool.SetFloat("_SrcBlend", (float)BlendMode.DstColor);
                pool.SetFloat("_DstBlend", (float)BlendMode.One);
                pool.SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
                pool.SetFloat("_DstBlendAlpha", (float)BlendMode.One);
                pool.SetFloat("_ZWrite", 0f);
                pool.SetShaderPassEnabled("DepthOnly", false);
                pool.SetShaderPassEnabled("DepthNormalsOnly", false);
                pool.SetShaderPassEnabled("DepthNormals", false);
                front = new Material(pool) { name = "SP2TD lamplight on walls" };
                Tint();
                return pool;
            }
        }

        // The same on walls: they have less of the sky's light, so it takes more to make them as bright.
        public static Material Front => Pool != null ? front : null;

        // The lit windows.
        public static Material Panes
        {
            get
            {
                if (panes != null) return panes;
                Vegetation.TreeTextures.Picture p = CropArt.Panes(128);
                windows = new Texture2D(p.Width, p.Height, TextureFormat.RGBA32, p.Mips.Length, false) { name = "SP2TD lit windows", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear, anisoLevel = 4 };
                for (int m = 0; m < p.Mips.Length && m < windows.mipmapCount; m++) windows.SetPixelData(p.Mips[m], m);
                windows.Apply(false, true);
                panes = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { name = "SP2TD lit windows" };
                panes.SetTexture("_BaseMap", windows);
                panes.SetColor("_BaseColor", new Color(0.8f, 0.8f, 0.8f, 1f));
                return panes;
            }
        }

        // How much brighter the lamps are than the sky and the moon, colour by colour.
        public static void Tint()
        {
            nextTint = Time.unscaledTime + 0.5f;
            if (pool == null) return;
            RenderSettings.ambientProbe.Evaluate(up, sky);
            Color around = sky[0];
            Light moon = RenderSettings.sun;
            if (moon != null && moon.isActiveAndEnabled) around += moon.color.linear * (moon.intensity * Mathf.Max(0f, -moon.transform.forward.y));
            float bright = TdConfig.LightsBright.Value;
            Color lamp = new Color(0.15f, 0.122f, 0.09f);
            Color by = new Color(Times(lamp.r * bright, around.r), Times(lamp.g * bright, around.g), Times(lamp.b * bright, around.b), 1f);
            pool.SetColor("_BaseColor", by);
            front.SetColor("_BaseColor", new Color(1.7f * by.r, 1.7f * by.g, 1.7f * by.b, 1f));
            if (told || !Dark) return;
            told = true;
            Log.Info("[LIGHTS] at night the ground has " + Three(around) + " (r, g, b) of light, " + (moon != null ? "a moon or sun of " + moon.intensity.ToString("0.###", CultureInfo.InvariantCulture) : "no moon") + "; lamps make it " + Three(by) + " times brighter");
        }

        private static float Times(float lamp, float around) => Mathf.Min(lamp / Mathf.Max(around, 0.001f), 400f);

        private static string Three(Color c) => c.r.ToString("0.####", CultureInfo.InvariantCulture) + ", " + c.g.ToString("0.####", CultureInfo.InvariantCulture) + ", " + c.b.ToString("0.####", CultureInfo.InvariantCulture);

        public static void Tick()
        {
            bool was = Dark;
            Dark = FlightSceneScript.Instance != null && FlightSceneScript.Instance.Environment != null && FlightSceneScript.Instance.Environment.IsDarkOutside;
            if (Dark && !was) Fall();
            if (Dark) Awake = Lit(FlightSceneScript.Instance.Environment.TimeOfDay);
            if (Dark && Time.unscaledTime >= nextTint) Tint();
        }

        // Lit windows of a square of buildings seen from afar, and some lamps beside doors: where, from the square's middle. `turns`: when each goes dark (HouseMesh.Turn).
        public static List<KeyValuePair<Vector3, Color32>> Windows(Villages.Square q, List<HouseMesh.Stood> stands, bool near, List<float> turns)
        {
            List<KeyValuePair<Vector3, Color32>> all = new List<KeyValuePair<Vector3, Color32>>();
            foreach (HouseMesh.Stood s in stands)
            {
                Villages.House h = q.Houses[s.House];
                if (s.Out != null || !h.Building) continue;
                float a0 = 0.5f * h.Width, b0 = 0.5f * h.Depth + 0.35f;
                int own = (int)(h.Luck * 1e6f);
                void Put(float a, float y, float b, Color32 c, HouseMesh.Habit habit, int k)
                {
                    turns.Add(HouseMesh.Turn(habit, own + 7919 * k, Tonight));
                    all.Add(new KeyValuePair<Vector3, Color32>(new Vector3(h.X - q.X + a * h.CosH + b * h.SinH, s.Floor - q.Y + y, h.Z - q.Z - a * h.SinH + b * h.CosH), c));
                }
                float Rand(int k) => Water.RiverCurrent.Hash(own, k, 470);
                if (h.Kind == Villages.What.Work || h.Kind == Villages.What.Depot)
                {
                    if (Rand(0) < 0.7f) Put(0f, 4.6f, b0, Cool, HouseMesh.Habit.Always, 0);      // over the gate
                    continue;
                }
                if (h.Kind == Villages.What.Barn) continue;
                if (near)
                {
                    if (h.Kind != Villages.What.Block && Rand(0) < 0.5f) Put(Mathf.Min(1.6f, a0 - 0.4f), 2.3f, b0, Pale, HouseMesh.Habit.Home, 0);
                    continue;
                }
                HouseMesh.Tier[] tiers = HouseMesh.Tiers(h);
                int storeys = Mathf.Max(1, h.Floors), across = h.Kind == Villages.What.Block ? Mathf.Clamp((int)(h.Width / 7f), 1, 4) : 1, k = 0;
                for (int f = 0; f < storeys; f++)
                for (int c = 0; c < across; c++)
                {
                    HouseMesh.Tier t = tiers.First(i => f < i.To);
                    k++;
                    if (Rand(k) > (f == 0 ? 0.9f : 0.57f)) continue;
                    float side = Rand(k + 100) < 0.5f ? 1f : -1f;      // the street's side and the yard's
                    Put((t.A + ((c + 0.5f) / across * 2f - 1f) * t.Wide) * a0, 1.9f + HouseMesh.TownStorey * f, side * (0.5f * h.Depth * t.Deep + 0.35f), Rand(k + 200) < 0.8f ? Pale : Cool, f == 0 && h.Kind == Villages.What.Block ? HouseMesh.Habit.Work : HouseMesh.Habit.Home, k);
                }
            }
            return all;
        }

        // Red lamps on the highest roofs, for those who fly.
        public static List<KeyValuePair<Vector3, Color32>> Beacons(Villages.Square q, IEnumerable<HouseMesh.Stood> stands)
        {
            List<KeyValuePair<Vector3, Color32>> all = new List<KeyValuePair<Vector3, Color32>>();
            foreach (HouseMesh.Stood s in stands)
            {
                Villages.House h = q.Houses[s.House];
                if (s.Out != null || h.Kind != Villages.What.Block || h.Floors < 13) continue;
                HouseMesh.Tier t = HouseMesh.Tiers(h).Last();
                float y = s.Eaves - q.Y + 1.6f;
                foreach (float e in new[] { -1f, 1f })
                {
                    float a = (t.A + e * t.Wide * 0.96f) * 0.5f * h.Width, b = e * t.Deep * 0.48f * h.Depth;
                    all.Add(new KeyValuePair<Vector3, Color32>(new Vector3(h.X - q.X + a * h.CosH + b * h.SinH, y, h.Z - q.Z - a * h.SinH + b * h.CosH), Red));
                }
            }
            return all;
        }

        public static void Clear()
        {
            foreach (Object o in new Object[] { pool, front, panes, round, windows })
                if (o != null) Object.Destroy(o);
            pool = front = panes = null;
            round = windows = null;
            told = false;
            Dark = false;
        }
    }
}
