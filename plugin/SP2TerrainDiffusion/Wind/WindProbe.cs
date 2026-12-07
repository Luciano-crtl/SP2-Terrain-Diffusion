using System;
using Assets.Scripts;
using Assets.Scripts.Environment.Wind;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Ground;
using UnityEngine;

namespace SP2TerrainDiffusion.Wind
{
    // P3 checks: asks the game's own wind system what it would blow at a few points, and logs it.
    internal static class WindProbe
    {
        // Slope wind: upward air on the windward side of the test ridge, compared with flat ground.
        public static void SlopeWind(TestTerrain shape)
        {
            try
            {
                WindQueryManager query = WindQueryManager.Instance;
                if (query == null || GameWorld.Instance == null || FlightSceneScript.Instance == null)
                {
                    Log.Warn("[PROBE] no wind query manager in this scene: slope wind not measured");
                    return;
                }
                Vector3 ambient = FlightSceneScript.Instance.WindManager.WindVelocity;
                Vector2 dir = new Vector2(ambient.x, ambient.z);
                // The windward side is where the wind comes from: west of the ridge for a wind blowing east, else east of it.
                float side = dir.x >= 0f ? -1f : 1f;
                float x = shape.RidgeX + side * shape.RidgeWidth * 0.8f;
                Vector3 ridge = new Vector3(x, shape.Height(x, 0f) + 100f, 0f);
                Vector3 flat = new Vector3(-1500f, shape.Height(-1500f, 0f) + 100f, 0f);
                Vector3 atRidge = query.QueryWindVelocity(ridge - GameWorld.Instance.FloatingOriginOffset);
                Vector3 atFlat = query.QueryWindVelocity(flat - GameWorld.Instance.FloatingOriginOffset);

                Log.Info("[PROBE] slope wind at ridge " + atRidge.y.ToString("0.00") + " m/s up (" + (side < 0 ? "west" : "east") +
                         " slope, 100 m above ground) vs " + atFlat.y.ToString("0.00") + " m/s over flat ground; ambient wind " +
                         dir.magnitude.ToString("0.0") + " m/s" + (dir.magnitude < 0.5f ? " (calm: set some wind in the game to see ridge lift)" : ""));
            }
            catch (Exception e)
            {
                Log.Warn("[PROBE] slope wind probe failed: " + e.Message);
            }
        }

        // Vertical wind at the centre of a thermal and its strength as the game computes it (time of day and weather fade it).
        public static void Thermal(WindZoneVolume volume, Vector3 absoluteCore)
        {
            try
            {
                WindQueryManager query = WindQueryManager.Instance;
                if (query == null || volume == null || GameWorld.Instance == null) return;
                Vector3 v = query.QueryWindVelocity(absoluteCore - GameWorld.Instance.FloatingOriginOffset);
                Log.Info("[THERMAL] 1 spawned at (" + (absoluteCore.x / 1000f).ToString("0.0") + ", " + (absoluteCore.z / 1000f).ToString("0.0") +
                         ") km: strength " + volume.GetStrength().ToString("0.00") + ", vertical wind " + v.y.ToString("0.00") + " m/s at " +
                         absoluteCore.y.ToString("0") + " m");
            }
            catch (Exception e)
            {
                Log.Warn("[THERMAL] probe failed: " + e.Message);
            }
        }
    }
}
