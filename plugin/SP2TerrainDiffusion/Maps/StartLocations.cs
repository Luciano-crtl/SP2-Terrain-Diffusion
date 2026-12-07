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

        // groundHeight: terrain height at the spawn point (absolute, metres). The aircraft is put on the ground by the game itself.
        public static void Register(string mapId, string worldName, float groundHeight)
        {
            LocationSettings settings = Assets.Scripts.Game.Instance.Settings.Cloud.Locations;
            List<StartLocationData> wanted = new List<StartLocationData>
            {
                new StartLocationData(GroundId, "Spawn (ground)", worldName, StartLocationType.Default,
                    new Vector3(0f, groundHeight + 2f, 0f), Vector3.zero, Vector3.zero, true),
                new StartLocationData(AirId, "Spawn (air)", worldName, StartLocationType.Default,
                    new Vector3(0f, groundHeight + TdConfig.AirStartAltitude.Value, -4000f), Vector3.zero,
                    new Vector3(0f, 0f, TdConfig.AirStartSpeed.Value), false),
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
                    old.InitialVelocity = data.InitialVelocity;
                    old.StartOnGround = data.StartOnGround;
                    updated++;
                }
            }

            MapStartingLocations map = settings.GetAvailableLocations(mapId);
            int count = map != null ? map.StartingLocations.Count : 0;
            Log.Info("[MAP] procedural-only: " + mapId + " registered " + count + " start location(s) (" + added + " new, " + updated +
                     " updated); selected: " + (map != null && map.SelectedLocationId != null ? map.SelectedLocationId : "first"));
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
