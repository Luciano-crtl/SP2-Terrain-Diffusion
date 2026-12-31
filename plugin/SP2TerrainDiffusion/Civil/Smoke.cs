using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts.Environment.Wind;
using SP2TerrainDiffusion.Ground;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // Smoke over chimneys near the camera: one particle system for all, in the game's own smoke material, carried away by the game's wind.
    internal static class Smoke
    {
        private const string Source = "ParticleEffects/EnvironmentParticles/EFX-Smoke";
        private const int Most = 70;                 // chimneys at once
        private const float Puff = 0.45f;            // s between two of a chimney

        private struct Chimney
        {
            public Vector4 Place;
            public float Next;
        }

        private static GameObject root;
        private static ParticleSystem system, steam;       // steam: over cooling towers
        private static ResourceRequest request;
        private static bool stopped, failed;
        private static readonly List<Vector4> vents = new List<Vector4>();
        private static readonly List<Chimney> chimneys = new List<Chimney>();
        private static readonly Dictionary<Vector4, float> due = new Dictionary<Vector4, float>();
        private static float nextLook;
        private static Vector3 wind;

        public static int Count => chimneys.Count;

        public static void Tick(Vector2 camera)
        {
            if (stopped || failed) return;
            try
            {
                if (!TdConfig.SmokeEnabled.Value || !TdConfig.BuildingsEnabled.Value)
                {
                    if (root != null) Drop();
                    return;
                }
                if (root == null && !Make()) return;
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + 1f;
                    Survey(camera);
                }
                bool dark = StreetLights.Dark;
                for (int k = 0; k < chimneys.Count; k++)
                {
                    Chimney c = chimneys[k];
                    if (Time.time < c.Next) continue;
                    c.Next = Time.time + (c.Place.w < 0f ? 1.1f : c.Place.w >= Spray ? 0.25f : Puff) * UnityEngine.Random.Range(0.8f, 1.2f);
                    chimneys[k] = c;
                    Emit(c.Place, dark);
                }
            }
            catch (Exception e)
            {
                Log.Error("[SMOKE] the smoke stopped: " + e);
                Drop();
                stopped = true;
            }
        }

        private static void Survey(Vector2 camera)
        {
            due.Clear();
            foreach (Chimney c in chimneys) due[c.Place] = c.Next;
            vents.Clear();
            float range = TdConfig.SmokeKm.Value * 1000f;
            Houses.Vents(camera, range, vents);
            Things.Vents(camera, range * 2f, vents);
            chimneys.Clear();
            foreach (Vector4 v in vents.OrderBy(v => ((v.x - camera.x) * (v.x - camera.x) + (v.z - camera.y) * (v.z - camera.y)) / Mathf.Abs(v.w)).Take(Most))
                chimneys.Add(new Chimney { Place = v, Next = due.TryGetValue(v, out float t) ? t : Time.time + UnityEngine.Random.Range(0f, Puff) });
            WindQueryManager air = WindQueryManager.Instance;
            wind = air != null && Camera.main != null ? air.QueryWindVelocity(Camera.main.transform.position) : Vector3.zero;
            wind.y = 0f;
            wind = Vector3.ClampMagnitude(wind, 12f);
        }

        public const float Spray = 100f;     // from this size on it is water thrown up, of the size over it (m): low, white, soon gone

        // A bigger chimney has bigger puffs that last longer.
        private static void Emit(Vector4 at, bool dark)
        {
            if (at.w < 0f)
            {
                float white = (dark ? 0.06f : 0.9f) * UnityEngine.Random.Range(0.94f, 1.06f), across = -at.w;
                Vector2 off = 0.25f * across * UnityEngine.Random.insideUnitCircle;
                steam.Emit(new ParticleSystem.EmitParams
                {
                    position = new Vector3(at.x + off.x, at.y, at.z + off.y), applyShapeToPosition = false,
                    velocity = 0.75f * wind + new Vector3(UnityEngine.Random.Range(-0.6f, 0.6f), UnityEngine.Random.Range(5f, 7f), UnityEngine.Random.Range(-0.6f, 0.6f)),
                    startSize = across * UnityEngine.Random.Range(0.85f, 1.15f), startLifetime = 42f * UnityEngine.Random.Range(0.8f, 1.2f), rotation = UnityEngine.Random.Range(0f, 360f),
                    startColor = new Color(white, white, white, 0.5f),
                }, 1);
                return;
            }
            if (at.w >= Spray)
            {
                float white = (dark ? 0.05f : 0.95f) * UnityEngine.Random.Range(0.94f, 1.06f), wide = at.w - Spray;
                Vector2 off = wide * UnityEngine.Random.insideUnitCircle;
                system.Emit(new ParticleSystem.EmitParams
                {
                    position = new Vector3(at.x + off.x, at.y, at.z + off.y), applyShapeToPosition = false,
                    velocity = 0.3f * wind + new Vector3(UnityEngine.Random.Range(-1f, 1f), UnityEngine.Random.Range(0.8f, 2f), UnityEngine.Random.Range(-1f, 1f)),
                    startSize = 0.45f * wide * UnityEngine.Random.Range(0.8f, 1.2f), startLifetime = 2.5f * UnityEngine.Random.Range(0.8f, 1.2f), rotation = UnityEngine.Random.Range(0f, 360f),
                    startColor = new Color(white, white, white, 0.35f),
                }, 1);
                return;
            }
            float size = at.w, big = Mathf.Sqrt(size);
            float shade = (dark ? 0.05f : 0.72f) * UnityEngine.Random.Range(0.9f, 1.1f);
            ParticleSystem.EmitParams p = new ParticleSystem.EmitParams
            {
                position = new Vector3(at.x, at.y, at.z), applyShapeToPosition = false,
                velocity = 0.75f * wind + new Vector3(UnityEngine.Random.Range(-0.25f, 0.25f), UnityEngine.Random.Range(1f, 1.5f), UnityEngine.Random.Range(-0.25f, 0.25f)) * big,
                startSize = 0.8f * size * UnityEngine.Random.Range(0.8f, 1.2f), startLifetime = 7f * big * UnityEngine.Random.Range(0.8f, 1.2f), rotation = UnityEngine.Random.Range(0f, 360f),
                startColor = new Color(shade, shade, shade * 1.03f, 0.55f),
            };
            system.Emit(p, 1);
        }

        private static bool Make()
        {
            if (request == null)
            {
                request = Resources.LoadAsync<GameObject>(Source);
                return false;
            }
            if (!request.isDone) return false;
            GameObject prefab = request.asset as GameObject;
            ParticleSystemRenderer from = prefab == null ? null : prefab.GetComponentsInChildren<ParticleSystemRenderer>(true).FirstOrDefault(r => GamePieces.Draws(r.sharedMaterial));
            if (from == null)
            {
                failed = true;
                Log.Warn("[SMOKE] the game's smoke was not found at " + Source + ": chimneys go without");
                return false;
            }
            root = new GameObject("SP2TD smoke");
            root.SetActive(false);
            root.transform.SetParent(TdFlight.Root.transform, false);
            system = Cloud(root, from, 4000, new Keyframe(0f, 0.5f, 0f, 9f), new Keyframe(0.35f, 2.6f), new Keyframe(1f, 6.5f));
            GameObject second = new GameObject("Steam");
            second.transform.SetParent(root.transform, false);
            steam = Cloud(second, from, 1500, new Keyframe(0f, 0.9f, 0f, 1.6f), new Keyframe(0.4f, 1.5f), new Keyframe(1f, 2.9f));
            ParticleSystem.TextureSheetAnimationModule theirs = from.GetComponent<ParticleSystem>().textureSheetAnimation;
            root.SetActive(true);
            system.Play();
            steam.Play();
            Log.Info("[SMOKE] smoke drawn with " + from.sharedMaterial.name + " <" + from.sharedMaterial.shader.name + ">" + (theirs.enabled ? ", " + theirs.numTilesX + " x " + theirs.numTilesY + " pictures" : ""));
            return true;
        }

        private static ParticleSystem Cloud(GameObject go, ParticleSystemRenderer from, int most, params Keyframe[] sizes)
        {
            ParticleSystem system = go.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = system.main;
            main.playOnAwake = true;
            main.loop = true;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;      // the world's origin moves with the root
            main.maxParticles = most;
            main.startSpeed = 0f;
            main.gravityModifier = 0f;
            ParticleSystem.EmissionModule emission = system.emission;
            emission.enabled = false;
            ParticleSystem.ShapeModule shape = system.shape;
            shape.enabled = false;
            ParticleSystem.SizeOverLifetimeModule grow = system.sizeOverLifetime;
            grow.enabled = true;
            grow.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(sizes));
            ParticleSystem.ColorOverLifetimeModule fade = system.colorOverLifetime;
            fade.enabled = true;
            Gradient g = new Gradient();
            g.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.04f), new GradientAlphaKey(0.45f, 0.4f), new GradientAlphaKey(0f, 1f) });
            fade.color = g;
            ParticleSystem.RotationOverLifetimeModule turn = system.rotationOverLifetime;
            turn.enabled = true;
            turn.z = new ParticleSystem.MinMaxCurve(-0.25f, 0.25f);
            ParticleSystem.TextureSheetAnimationModule theirs = from.GetComponent<ParticleSystem>().textureSheetAnimation;
            if (theirs.enabled)
            {
                ParticleSystem.TextureSheetAnimationModule sheet = system.textureSheetAnimation;
                sheet.enabled = true;
                sheet.numTilesX = theirs.numTilesX;
                sheet.numTilesY = theirs.numTilesY;
                sheet.animation = theirs.animation;
                sheet.startFrame = new ParticleSystem.MinMaxCurve(0f, 1f);
                sheet.frameOverTime = new ParticleSystem.MinMaxCurve(0f);
            }
            ParticleSystemRenderer r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = from.sharedMaterial;
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.sortMode = ParticleSystemSortMode.Distance;
            r.maxParticleSize = 3f;
            return system;
        }

        private static void Drop()
        {
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            system = steam = null;
            chimneys.Clear();
            nextLook = 0f;
        }

        public static void Clear()
        {
            Drop();
            request = null;
            stopped = failed = false;
        }
    }
}
