using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.StartLocations;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Water;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.WorldMap
{
    // "Teleport here" of the world map: the game's own teleport (PositionUtility.TeleportPlayer), once what it needs is there.
    //   Ground: the 30 m blocks around the point (on disk, or asked of the server: seconds, or a minute or two in an area never seen),
    //           their tiles built at once, then the game drops the aircraft on them. Over water: just above its surface, which the
    //           water inputs around the point get ready for first.
    //   Air:    only the low-resolution heights around it, to start [Spawn] AirStartAltitude above the highest ground near.
    // The wait goes on with the map closed; a new request replaces it.
    internal static class Teleport
    {
        public enum Kind { Ground, Air, Runway, Approach }   // the last two: an airfield, on its runway or on the way in to it

        private const float GroundRadius = 1500f;   // the 30 m tiles this close are in place before the aircraft is
        private const float FineWait = 30f;         // seconds for the 7.5 m ground there (worlds with TerrainSR)
        private const float WaterWait = 6f;         // seconds for the water inputs at the destination

        private static bool pending;
        private static Kind kind;
        private static Civil.Airfields.Field field;   // Runway and Approach: the airfield, and whether along its heading (or against it)
        private static bool along;
        private static float x, z, since, nextLook, retryAt, waterSince, fineSince;
        private static int failures;
        private static string status = "";
        private static readonly Dictionary<long, Task<ServerReply>> asked = new Dictionary<long, Task<ServerReply>>();
        private static readonly Dictionary<long, float> lowTop = new Dictionary<long, float>();   // highest ground of a block's low grid

        public static bool Pending => pending;
        public static Vector2 Target => new Vector2(x, z);

        // What the map shows while waiting, or why the last one failed.
        public static string Status => pending ? status + " (" + (Time.unscaledTime - since).ToString("0", CultureInfo.InvariantCulture) + " s)" : status;

        // null when the player can be teleported now, else why not.
        public static string Refusal()
        {
            FlightSceneScript scene = FlightSceneScript.Instance;
            FlightScenePlayer player = scene != null ? scene.LocalPlayer : null;
            if (player == null || !TdFlight.IsActive || TdFlight.Field == null) return "no flight in a generated world";
            if (player.IsRepositioning) return "the game is already moving the player";
            if (player.Aircraft == null && player.Graphics == null) return "there is no aircraft or pilot to move";
            return null;
        }

        public static bool OnFoot
        {
            get
            {
                FlightSceneScript scene = FlightSceneScript.Instance;
                return scene != null && scene.LocalPlayer != null && scene.LocalPlayer.Aircraft == null;
            }
        }

        // Onto the start of a runway, or 5 km (3 km at the small ones) before it in the air. alongHeading: the way the aircraft looks.
        public static void Request(Civil.Airfields.Field f, bool alongHeading, Kind how)
        {
            float way = alongHeading ? 1f : -1f, half = 0.5f * f.Length;
            Vector2 at = how == Kind.Runway ? f.At(way * (StartIn - half), 0f) : f.At(-way * (half + (f.Kind == "regional" ? 5000f : 3000f)), 0f);
            Request(at.x, at.y, how);
            if (!pending) return;
            field = f;
            along = alongHeading;
        }

        public const float StartIn = 35f;   // m from the runway's end to where an aircraft is put

        public static void Request(float toX, float toZ, Kind how)
        {
            Cancel(null);
            string no = Refusal();
            if (no != null)
            {
                status = "Can't teleport: " + no;
                return;
            }
            HybridMask mask = TdFlight.Mask;
            if ((how == Kind.Ground || how == Kind.Runway) && mask != null && mask.Distance(toX, toZ) <= 0f)
            {
                status = "Over the game's own islands only \"in the air\" works";
                return;
            }
            if (how == Kind.Ground) Civil.Houses.StepOut(ref toX, ref toZ);
            x = toX;
            z = toZ;
            kind = how;
            pending = true;
            since = Time.unscaledTime;
            nextLook = retryAt = 0f;
            waterSince = fineSince = -1f;
            failures = 0;
            status = "Teleport: looking at the destination";
            Log.Info("[MAP] teleport " + (how == Kind.Air ? "in the air" : how == Kind.Runway ? "to a runway" : how == Kind.Approach ? "to an approach" : "to the ground") + " at (" + Text(x / 1000f) + ", " + Text(z / 1000f) + ") km");
        }

        public static void Cancel(string why)
        {
            if (pending && why != null) Log.Info("[MAP] teleport given up: " + why);
            pending = false;
            status = why ?? "";
            asked.Clear();
            lowTop.Clear();
            TdFlight.FocusWater(null);
            if (TdFlight.Ground != null) TdFlight.Ground.FineFocus = null;
        }

        public static void Tick()
        {
            if (!pending || Time.unscaledTime < nextLook) return;
            nextLook = Time.unscaledTime + 0.2f;
            try
            {
                string no = Refusal();
                if (no != null)
                {
                    Cancel("Can't teleport: " + no);
                    return;
                }
                if (kind == Kind.Air || kind == Kind.Approach) TickAir();
                else TickGround();
            }
            catch (Exception e)
            {
                Log.Error("[MAP] teleport failed: " + e);
                Cancel("Teleport failed: " + e.Message);
            }
        }

        // ---- ground -------------------------------------------------------------------------------------------------------------------

        private static void TickGround()
        {
            Streamer streamer = TdFlight.Ground;
            if (streamer != null)
            {
                int missing = 0;
                foreach (Vector2Int b in BlocksAround(GroundRadius))
                {
                    streamer.Full.Forget(b.x, b.y);
                    if (streamer.Full.Has(b.x, b.y)) continue;
                    missing++;
                    ServerReply r = Ask("/block", b, TdConfig.BlockRequestTimeout.Value + 5f);
                    if (r == null) continue;
                    float[] values = BlockTerrain.DecodeBytes(r.Body);
                    if (values == null) Failed("the server's block is cut short");
                    else streamer.Full.PutValues(b.x, b.y, values);
                }
                if (!pending) return;
                if (missing > 0)
                {
                    status = "Teleport: generating the ground at the destination, " + missing + " block(s) to go";
                    return;
                }
            }

            if (streamer != null && !streamer.FineReady(Target, 300f))
            {
                // Better now than later: the finer ground does not replace the 30 m tiles under an aircraft that stands on them.
                streamer.FineFocus = Target;
                if (fineSince < 0f) fineSince = Time.unscaledTime;
                if (Time.unscaledTime - fineSince < FineWait)
                {
                    status = "Teleport: refining the ground at the destination";
                    return;
                }
            }

            float ground = TdFlight.Field.Height(x, z);
            float water = TdFlight.WaterLevel(x, z);
            bool afloat = water > ground + 0.5f;
            if (afloat && water > 0.1f)
            {
                // Raised water: its input must be there or the aircraft would fall to the bed.
                TdFlight.FocusWater(Target);
                if (waterSince < 0f) waterSince = Time.unscaledTime;
                if (!TdFlight.WaterReady(x, z) && Time.unscaledTime - waterSince < WaterWait)
                {
                    status = "Teleport: filling the water at the destination";
                    return;
                }
            }
            if (streamer != null && !streamer.BuildAround(Target, GroundRadius))
            {
                Cancel("Teleport failed: the ground at the destination can't be built");
                return;
            }

            FlightScenePlayer player = FlightSceneScript.Instance.LocalPlayer;
            if (kind == Kind.Runway)
            {
                bool paved = Civil.Airports.PaveNow(streamer, x, z);
                Go(player, field.HeightAt(x, z) + 2f, Vector3.zero, player.Aircraft != null, "on " + field.Name + "'s runway" + (paved ? "" : " (not built yet)"), Heading());
                return;
            }
            float road = streamer == null ? float.NaN : Civil.Roads.StandNow(streamer, ref x, ref z, 12f);
            if (!float.IsNaN(road))
            {
                Go(player, road + 2f, Vector3.zero, player.Aircraft != null, "on a road at " + Text(road) + " m");
                return;
            }
            float y;
            bool drop = false;   // the game sets the aircraft down on the ground by itself
            if (afloat)
            {
                (Bounds bounds, Vector3 offset) = ((IRepositionable)player).GetBounds();
                y = water + 1f + Mathf.Clamp(bounds.extents.y - offset.y, 0f, 30f);
            }
            else
            {
                y = ground;
                for (int k = 0; k < 8; k++)
                {
                    float a = k * Mathf.PI / 4f;
                    y = Mathf.Max(y, TdFlight.Field.Height(x + Mathf.Cos(a) * 8f, z + Mathf.Sin(a) * 8f));
                }
                if (streamer != null) y = Mathf.Max(streamer.Full.HeightInMemory(x, z), y);   // the 30 m ground, if that is what is drawn
                y += 2f;
                drop = player.Aircraft != null;
            }
            Go(player, y, Vector3.zero, drop, afloat ? "on the water at " + Text(water) + " m" : "on the ground at " + Text(ground) + " m");
        }

        // ---- air ----------------------------------------------------------------------------------------------------------------------

        private static float Heading() => Mathf.Repeat(field.Heading + (along ? 0f : 180f), 360f);

        private static void TickAir()
        {
            float top = 0f;
            Streamer streamer = TdFlight.Ground;
            if (streamer == null)
            {
                top = Mathf.Max(0f, TdFlight.Field.Height(x, z));
            }
            else
            {
                int missing = 0;
                foreach (Vector2Int b in BlocksAround(4000f))
                {
                    long key = Key(b);
                    float t;
                    if (!lowTop.TryGetValue(key, out t))
                    {
                        streamer.Full.Forget(b.x, b.y);
                        float[] full = streamer.Full.GetIfOnDisk(b.x, b.y);
                        if (full != null)
                        {
                            t = Highest(full);
                        }
                        else
                        {
                            missing++;
                            ServerReply r = Ask("/lowres", b, 60f);
                            if (r == null) continue;
                            if (r.Body.Length < 4 || r.Body.Length % 4 != 0)
                            {
                                Failed("the server's heights are cut short");
                                continue;
                            }
                            float[] low = new float[r.Body.Length / 4];
                            Buffer.BlockCopy(r.Body, 0, low, 0, r.Body.Length);
                            t = Highest(low) + 100f;   // its samples miss the sharpest peaks
                            missing--;
                        }
                        lowTop[key] = t;
                    }
                    top = Mathf.Max(top, t);
                }
                if (!pending) return;
                if (missing > 0)
                {
                    status = "Teleport: asking how high the ground is";
                    return;
                }
            }
            FlightScenePlayer player = FlightSceneScript.Instance.LocalPlayer;
            if (kind == Kind.Approach)
            {
                // On a slope of 1:17 to the runway's end; where hills stand in the way (the airfield was chosen for its last 3 km only) up to 1:12 and
                // from closer by.
                Vector2 end = field.At((along ? -0.5f : 0.5f) * field.Length, 0f);
                float away = Vector2.Distance(end, Target), sill = field.HeightAt(end.x, end.y), slope = 0.06f;
                Vector2 back = (Target - end) / away, across = new Vector2(back.y, -back.x);
                for (float s = 1200f; s <= away + 300f; s += 60f)
                    for (int k = -2; k <= 2; k++)
                    {
                        Vector2 at = end + s * back + 100f * k * across;
                        int bi, bj;
                        BlockTerrain.BlockOf(at.x, at.y, out bi, out bj);
                        float h;
                        // Where the 30 m ground is not on the disk only the block's highest point is known.
                        if (streamer != null && streamer.Full.GetIfOnDisk(bi, bj) == null)
                        {
                            if (!lowTop.TryGetValue(Key(new Vector2Int(bi, bj)), out h)) continue;
                        }
                        else h = TdFlight.Field.Height(at.x, at.y);
                        float need = (h + 100f - sill) / s;
                        if (need > 0.08f && s > 3000f)
                        {
                            away = Mathf.Min(away, s - 300f);
                            break;
                        }
                        slope = Mathf.Max(slope, need);
                    }
                Vector2 begin = end + away * back;
                x = begin.x;
                z = begin.y;
                float high = sill + away * slope;
                Go(player, high, Quaternion.Euler(0f, Heading(), 0f) * Vector3.forward * TdConfig.AirStartSpeed.Value, false,
                   "on the approach to " + field.Name + ", " + Text(high) + " m", Heading());
                return;
            }
            Vector3 forward = Quaternion.Euler(0f, player.Rotation.y, 0f) * Vector3.forward;
            Vector3 v = player.Velocity;
            float speed = Mathf.Max(TdConfig.AirStartSpeed.Value, new Vector2(v.x, v.z).magnitude);
            float y = top + TdConfig.AirStartAltitude.Value;
            Go(player, y, forward * speed, false, "in the air at " + Text(y) + " m, " + Text(speed) + " m/s");
        }

        private static float Highest(float[] h)
        {
            float top = float.MinValue;
            foreach (float v in h)
                if (v > top) top = v;
            return top;
        }

        // On something built (a runway), whose colliders are there: the game sets the aircraft down on it. `at` = on its surface, absolute.
        public static void PutDown(Vector3 at, float heading)
        {
            Cancel(null);
            string no = Refusal();
            if (no != null)
            {
                Log.Info("[MAP] can't teleport: " + no);
                return;
            }
            x = at.x;
            z = at.z;
            since = Time.unscaledTime;
            FlightScenePlayer player = FlightSceneScript.Instance.LocalPlayer;
            Go(player, at.y + 2f, Vector3.zero, player.Aircraft != null, "on a runway", heading);
        }

        // ---- shared -------------------------------------------------------------------------------------------------------------------

        private static void Go(FlightScenePlayer player, float y, Vector3 velocity, bool drop, string what, float? heading = null)
        {
            pending = false;
            StartLocation to = new StartLocation(new Vector3(x, y, z), new Vector3(0f, heading ?? player.Rotation.y, 0f), velocity, drop);
            PositionUtility.TeleportPlayer(to);
            Vector3 at = player.GlobalPosition;
            bool there = Mathf.Abs(at.x - x) < 1000f && Mathf.Abs(at.z - z) < 1000f;
            Cancel(there ? null : "Teleport refused by the game (the spot is taken?)");
            Log.Info("[MAP] teleport " + (there ? "done: " : "REFUSED: ") + what + " after " + Text(Time.unscaledTime - since) + " s; player at (" +
                     Text(at.x / 1000f) + ", " + Text(at.z / 1000f) + ") km, " + Text(at.y) + " m");
            if (there) MapOverlay.CloseAfterTeleport();
        }

        // The answer to a request for block b, null while there is none (asked again after a failure, given up after a few).
        private static ServerReply Ask(string path, Vector2Int b, float timeout)
        {
            WorldDefinition world = TdFlight.World;
            long key = Key(b);
            Task<ServerReply> task;
            if (asked.TryGetValue(key, out task))
            {
                if (!task.IsCompleted) return null;
                asked.Remove(key);
                ServerReply r = task.IsFaulted || task.IsCanceled ? null : task.Result;
                if (r != null && r.Ok) return r;
                Failed(r != null ? r.Describe() : "no answer from the server");
                return null;
            }
            if (Time.unscaledTime < retryAt) return null;
            if (!Pregen.WorldOpenOnServer(world.Id))
            {
                Pregen.Request(world);   // starts the server and opens the world, or keeps what is running
                retryAt = Time.unscaledTime + 2f;
                return null;
            }
            asked[key] = ServerApi.Get(path + ServerApi.Query("world", world.Id, "bi", b.x, "bj", b.y, "wait", 1, "order", 0), timeout);
            return null;
        }

        private static void Failed(string why)
        {
            retryAt = Time.unscaledTime + 2f;
            Log.Warn("[MAP] teleport: " + why);
            if (++failures >= 4) Cancel("Teleport failed: " + why);
        }

        private static List<Vector2Int> BlocksAround(float radius)
        {
            int bi, bj;
            BlockTerrain.BlockOf(x, z, out bi, out bj);
            List<Vector2Int> list = new List<Vector2Int>();
            for (int di = -1; di <= 1; di++)
            for (int dj = -1; dj <= 1; dj++)
                if (WaterStreamer.Distance(bi + di, bj + dj, Target) <= radius) list.Add(new Vector2Int(bi + di, bj + dj));
            return list;
        }

        private static long Key(Vector2Int b) => ((long)b.x << 32) ^ (uint)b.y;

        private static string Text(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
