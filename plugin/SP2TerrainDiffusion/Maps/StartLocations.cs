using System;
using System.Collections.Generic;
using Assets.Scripts.Flight.StartLocations;
using Assets.Scripts.Settings;
using UnityEngine;

namespace SP2TerrainDiffusion.Maps
{
    // Start locations of a procedural map. The game asks for the map's locations when the flight scene starts
    // (StartLocationManagerScript.Initialize -> LocationSettings.GetAvailableLocations(mapId)) and fails with an unknown map id, so they
    // are registered before the scene loads. Registering is in memory only; the game's settings file then remembers which one was
    // picked for "TD_<id>".
    internal static class StartLocations
    {
        public const string GroundId = "td-spawn";
        public const string AirId = "td-air";

        // ground: the spawn point on the terrain (absolute, metres); heading in degrees, 0 = north (+Z), 90 = east. The aircraft is put on
        // the ground by the game itself. The air start is 4 km before it on the same heading, flying towards it.
        public static void Register(string mapId, string worldName, Vector3 ground, float heading)
        {
            LocationSettings settings = Assets.Scripts.Game.Instance.Settings.Cloud.Locations;
            Vector3 forward = Quaternion.Euler(0f, heading, 0f) * Vector3.forward;
            Vector3 rotation = new Vector3(0f, heading, 0f);
            List<StartLocationData> wanted = new List<StartLocationData>
            {
                new StartLocationData(GroundId, "Spawn (ground)", worldName, StartLocationType.Default,
                    ground + Vector3.up * 2f, rotation, Vector3.zero, true),
                new StartLocationData(AirId, "Spawn (air)", worldName, StartLocationType.Default,
                    ground + Vector3.up * TdConfig.AirStartAltitude.Value - forward * 4000f, rotation,
                    forward * TdConfig.AirStartSpeed.Value, false),
            };

            foreach (StartLocationData data in wanted)
            {
                // Several aircraft at one spot are spread along this axis (the constructor leaves both at zero).
                data.DistributionAxis = Vector3.right;
                data.MaxDistributionAmount = StartLocationData.DefaultMaxDistributionAmount;
            }

            int added = 0, updated = 0;
            MapStartingLocations existing = settings.GetAvailableLocations(mapId);
            foreach (StartLocationData data in wanted)
            {
                StartLocationData old = Find(existing, data.Id);
                if (old == null)
                {
                    settings.RegisterDefaultLocation(mapId, data);
                    added++;
                }
                else
                {
                    // Already registered earlier in this game session (an earlier flight, or before F6): only the place can change.
                    old.Position = data.Position;
                    old.Rotation = data.Rotation;
                    old.InitialVelocity = data.InitialVelocity;
                    old.StartOnGround = data.StartOnGround;
                    updated++;
                }
            }

            MapStartingLocations map = settings.GetAvailableLocations(mapId);
            int count = map != null ? map.StartingLocations.Count : 0;
            Log.Info("[MAP] procedural-only: " + mapId + " registered " + count + " start location(s) (" + added + " new, " + updated +
                     " updated) at (" + (ground.x / 1000f).ToString("0.0") + ", " + (ground.z / 1000f).ToString("0.0") + ") km, " +
                     ground.y.ToString("0") + " m, heading " + heading.ToString("0") + "; selected: " + (map != null && map.SelectedLocationId != null ? map.SelectedLocationId : "first"));
        }

        private static StartLocationData Find(MapStartingLocations map, string id)
        {
            if (map == null) return null;
            foreach (StartLocationData data in map.StartingLocations)
                if (data.Id == id) return data;
            return null;
        }
    }
}
