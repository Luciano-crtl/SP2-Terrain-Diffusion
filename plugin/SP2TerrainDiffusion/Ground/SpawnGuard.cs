using System;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.StartLocations;
using HarmonyLib;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // Every placement of an aircraft (flight start, restart, teleport to a start location) goes through
    // PositionUtility.PositionAtLocationInternal, which then drops the aircraft onto the ground with a raycast. Our terrain around that
    // spot must exist first, so it is built here, synchronously (the same trick East Island uses).
    [HarmonyPatch(typeof(PositionUtility), "PositionAtLocationInternal")]
    internal static class SpawnGuard
    {
        // floatOriginToLocation: the world is centred there, so this is the player (not another aircraft).
        private static void Prefix(StartLocation startLocation, bool floatOriginToLocation)
        {
            try
            {
                if (startLocation == null || !TdFlight.IsActive) return;
                bool onGround = startLocation.StartOnGround ?? (startLocation.Flags.HasFlag(StartLocationFlags.IsRunwayTakeoff) || startLocation.Velocity == Vector3.zero);
                TdFlight.EnsureAround(startLocation.Position, TdConfig.SpawnGuardRadius.Value, onGround && floatOriginToLocation);
                Log.Debug("[SPAWN] terrain ensured around " + startLocation.Position);
            }
            catch (Exception e)
            {
                Log.Warn("[SPAWN] building terrain before the spawn failed: " + e.Message);
            }
        }
    }
}
