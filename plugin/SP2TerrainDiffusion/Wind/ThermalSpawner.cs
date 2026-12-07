using System;
using System.Reflection;
using Assets.Scripts;
using Assets.Scripts.Environment.Wind;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Ground;
using UnityEngine;

namespace SP2TerrainDiffusion.Wind
{
    // Thermals are the game's own WindZoneVolume components with type Thermal: a box standing on the ground that the game stretches up to
    // the cloud base. P3 puts one probe thermal on the test island; P8 places them from the climate (sunny, dry, dark ground).
    internal static class ThermalSpawner
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo TypeField = typeof(WindZoneVolume).GetField("_type", Inst);
        private static readonly FieldInfo ShapeField = typeof(WindZoneVolume).GetField("_shape", Inst);
        private static readonly FieldInfo CoreField = typeof(WindZoneVolume).GetField("_thermalCoreStrength", Inst);

        private static WindZoneVolume probe;
        private static Vector3 probeCore;
        private static bool done;
        private static float reportAt = -1f;

        public static void Tick(TestTerrain shape)
        {
            if (reportAt > 0f && Time.unscaledTime >= reportAt)
            {
                reportAt = -1f;
                WindProbe.Thermal(probe, probeCore);
            }
            if (done || !TdConfig.ThermalProbe.Value || shape == null || TdFlight.Root == null) return;
            if (WindQueryManager.Instance == null || FlightSceneScript.Instance == null || FlightSceneScript.Instance.Environment == null) return;
            done = true;
            if (TypeField == null || ShapeField == null)
            {
                Log.Warn("[THERMAL] WindZoneVolume fields not found: no thermal (see [COMPAT])");
                return;
            }

            try
            {
                float x = 0f, z = 3000f;
                float ground = shape.Height(x, z);
                float diameter = Mathf.Max(20f, TdConfig.ThermalDiameter.Value);
                GameObject go = new GameObject("SP2TD Thermal probe");
                go.SetActive(false);
                go.transform.SetParent(TdFlight.Root.transform, false);
                // A 100 m box standing on the ground; when it registers, the game stretches it up to the cloud base.
                go.transform.localPosition = new Vector3(x, ground + 50f, z);
                go.transform.localScale = new Vector3(diameter, 100f, diameter);
                WindZoneVolume volume = go.AddComponent<WindZoneVolume>();
                TypeField.SetValue(volume, WindZoneType.Thermal);
                ShapeField.SetValue(volume, WindZoneShape.Box);
                if (CoreField != null) CoreField.SetValue(volume, TdConfig.ThermalCoreStrength.Value);
                go.SetActive(true);
                probe = volume;
                probeCore = new Vector3(x, ground + 300f, z);
                reportAt = Time.unscaledTime + 3f;
            }
            catch (Exception e)
            {
                Log.Warn("[THERMAL] couldn't create the probe thermal: " + e.Message);
            }
        }

        public static void End()
        {
            probe = null;   // destroyed with the terrain root
            done = false;
            reportAt = -1f;
        }
    }
}
