using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Scripts.Flight.StartLocations;
using Assets.Scripts.Settings;
using SP2TerrainDiffusion.Civil;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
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

        // ---- airports (after a flight that knew them) ------------------------------------------------------------------------------------

        private const string AirportPrefix = "td-airport-";

        // The runways of the airfields nearest to the world's start whose ground is on the disk. In memory only, straight into the map's list: the
        // game's way to register a location keeps a second list that nothing can be taken out of.
        public static void Airports(string mapId, WorldDefinition world, Airfields.Field[] fields, Vector3 start)
        {
            MapStartingLocations map = Assets.Scripts.Game.Instance.Settings.Cloud.Locations.GetAvailableLocations(mapId);
            if (map == null) return;
            int gone = map.StartingLocations.RemoveAll(l => l.Id != null && l.Id.StartsWith(AirportPrefix, System.StringComparison.Ordinal));
            int most = TdConfig.AirportsEnabled.Value ? TdConfig.AirportStartLocations.Value : 0, places = 0, n = 0;
            foreach (Airfields.Field f in fields.OrderBy(a => a.Distance(start.x, start.z)))
            {
                if (n >= most) break;
                if (!OnDisk(world, f)) continue;
                n++;
                foreach (StartLocationData l in RunwaysOf(f))
                {
                    map.StartingLocations.Add(l);
                    places++;
                }
            }
            if (places > 0 || gone > 0) Log.Info("[MAP] " + places + " runway(s) of " + n + " airport(s) among the start locations");
        }

        public static IEnumerable<StartLocationData> RunwaysOf(Airfields.Field f)
        {
            int one, other;
            AirportPlan.Numbers(f.Heading, out one, out other);
            foreach (bool along in new[] { true, false })
            {
                if ((f.Free & (along ? 1 : 2)) == 0) continue;   // no way out over that end
                Vector2 at = f.At((along ? 1f : -1f) * (WorldMap.Teleport.StartIn - 0.5f * f.Length), 0f);
                yield return new StartLocationData(AirportPrefix + f.Id + (along ? "-a" : "-b"), f.Name + ", runway " + (along ? one : other).ToString("00"),
                        f.Kind == "dirt" || f.Kind == "mountain" ? "Dirt strip, " + f.Length.ToString("0") + " m" : "Airport, " + f.Length.ToString("0") + " m", StartLocationType.Default,
                        new Vector3(at.x, f.HeightAt(at.x, at.y) + 2f, at.y), new Vector3(0f, f.Heading + (along ? 0f : 180f), 0f), Vector3.zero, true)
                    {
                        DistributionAxis = Vector3.forward,   // several aircraft: one behind the other
                        MaxDistributionAmount = 30f,
                    };
            }
        }

        public static bool OnDisk(WorldDefinition world, Airfields.Field f)
        {
            string blocks = System.IO.Path.Combine(WorldStore.FolderOf(world.Id), "blocks");
            foreach (float along in new[] { -0.5f * f.Length, 0.5f * f.Length })
            {
                int bi, bj;
                Vector2 p = f.At(along, 0f);
                for (int dx = -1; dx <= 1; dx += 2)
                for (int dz = -1; dz <= 1; dz += 2)
                {
                    BlockTerrain.BlockOf(p.x + dx * 400f, p.y + dz * 400f, out bi, out bj);
                    if (!System.IO.File.Exists(System.IO.Path.Combine(blocks, "b_" + bi + "_" + bj + ".f32"))) return false;
                }
            }
            return true;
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
