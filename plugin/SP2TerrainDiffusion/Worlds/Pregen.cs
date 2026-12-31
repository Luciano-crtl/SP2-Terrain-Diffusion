using System.Collections.Generic;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Addons;
using SP2TerrainDiffusion.Backend;
using UnityEngine;

namespace SP2TerrainDiffusion.Worlds
{
    public enum PregenState
    {
        Idle,          // nothing asked
        Unavailable,   // this world is not generated (yet) by the server
        Starting,      // the server is starting / loading the model / opening the world
        Running,       // generating the area around the start
        Done,
        Failed,
    }

    // Background pre-generation of a world from the Worlds menu: the area around the start is generated while the player is still in the
    // menu, with a progress bar and an "Enter now" button that works at any time. Also keeps the world open on the server, so a flight
    // that misses blocks can ask for them (WorldOpenOnServer).
    // "Procedural only" and "Vanilla + procedural" worlds. Steps: server up -> POST /world/open -> POST /pregen -> poll GET /pregen.
    internal static class Pregen
    {
        private enum Step { None, WaitServer, Opening, Starting, Polling }

        public static PregenState State { get; private set; }
        public static string WorldId { get; private set; }
        public static float Progress { get; private set; }   // 0..1
        public static string Message { get; private set; } = "";

        private static WorldDefinition world;
        private static List<ReservedZones.Zone> zones;
        private static string genKey;
        private static Step step;
        private static Task<ServerReply> call;
        private static float nextPoll;
        private static int done, total, failed;
        private static int planned, toPlan;      // the river plan the first blocks wait for, in pieces of ground
        private static bool slowMemory;          // Windows moved the generator off the graphics card
        private static bool spawnKnown, openOnServer;
        private static float startedAt;

        // The world is open on the server: blocks of it can be asked for.
        public static bool WorldOpenOnServer(string id)
        {
            return openOnServer && id == WorldId && ServerProcess.IsUp;
        }

        // The player picked a world (or a flight needs one): start generating its start area in the background.
        public static void Request(WorldDefinition target)
        {
            if (target == null)
            {
                Cancel();
                return;
            }
            if (target.Mode != WorldMode.ProceduralOnly && target.Mode != WorldMode.Hybrid)
            {
                Cancel();
                WorldId = target.Id;
                State = PregenState.Unavailable;
                Message = "nothing to pre-generate for '" + target.ModeText + "'";
                return;
            }
            // Same world with the same settings already in hand: keep going. (New settings: open it again, the server drops the blocks.)
            List<ReservedZones.Zone> targetZones = ReservedZones.For(target);
            string targetKey = ReservedZones.GenerationKey(target, targetZones);
            if (world != null && target.Id == WorldId && targetKey == genKey && (!target.FineGround || (world.FineGround && world.Gullies == target.Gullies)) &&
                world.AirportDensity == target.AirportDensity && world.RoadDensity == target.RoadDensity && world.VillageDensity == target.VillageDensity && world.FarmDensity == target.FarmDensity &&
                world.IndustryDensity == target.IndustryDensity && world.RailDensity == target.RailDensity &&
                (State == PregenState.Starting || State == PregenState.Running || State == PregenState.Done))
                return;

            if (world != null && target.Id != WorldId) CloseOnServer();
            world = target.Clone();
            zones = targetZones;
            genKey = targetKey;
            WorldId = target.Id;
            Progress = 0f;
            done = total = failed = planned = toPlan = 0;
            slowMemory = false;
            spawnKnown = false;
            openOnServer = false;
            call = null;
            startedAt = Time.unscaledTime;
            State = PregenState.Starting;
            step = Step.WaitServer;
            Message = "starting the generator...";
            ServerProcess.Want();
            Log.Info("[PREGEN] '" + target.Name + "' (seed " + target.Seed + ", key " + genKey + "): pre-generating " +
                     Blocks(TdConfig.PregenRadius.Value) + " blocks around the start");
            foreach (ReservedZones.Zone z in zones) Log.Info("[PREGEN] reserved: " + z);
        }

        public static void Cancel()
        {
            if (world != null) CloseOnServer();
            world = null;
            WorldId = null;
            Progress = 0f;
            State = PregenState.Idle;
            step = Step.None;
            call = null;
            openOnServer = false;
            Message = "";
        }

        // Stops the server's work on the world (it may be about to be deleted). Short and blocking: the local server answers at once.
        private static void CloseOnServer()
        {
            if (!openOnServer || !ServerProcess.IsUp) return;
            openOnServer = false;
            ServerReply reply = ServerApi.Send("POST", "/world/close", System.Text.Encoding.UTF8.GetBytes("{}"), 1.5f);
            if (!reply.Ok) Log.Warn("[PREGEN] closing the world on the server: " + reply.Describe());
        }

        // Text for the menu row of a world.
        public static string StatusFor(string worldId)
        {
            if (worldId != WorldId || State == PregenState.Idle) return "not started (select the world to start)";
            switch (State)
            {
                case PregenState.Unavailable: return Message;
                case PregenState.Starting: return Message;
                case PregenState.Running:
                    return Bar(Progress) + " " + (Progress * 100f).ToString("0") + "% (" + done + "/" + total + " blocks" +
                           (toPlan > 0 ? ", planning rivers " + planned + "/" + toPlan : "") +
                           (ServerProcess.State == ServerProcess.Phase.Loading ? ", loading the model" : "") + (spawnKnown ? ", start found" : "") + ")" +
                           (slowMemory ? " SLOW: graphics memory full" : "");
                case PregenState.Done:
                    return Bar(1f) + " ready (" + total + " blocks" + (failed > 0 ? ", " + failed + " failed" : "") + ")" +
                           (spawnKnown ? "" : ", no start found");
                case PregenState.Failed: return "failed: " + Message;
                default: return "";
            }
        }

        // The same in a few words, for the flight panel.
        public static string ShortStatus(string worldId)
        {
            if (worldId == null || worldId != WorldId || State == PregenState.Idle) return "from the disk";
            switch (State)
            {
                case PregenState.Running:
                case PregenState.Done:
                    return done + " of " + total + " blocks" + (failed > 0 ? ", " + failed + " failed" : "");
                case PregenState.Failed: return "failed: " + Message;
                default: return Message;
            }
        }

        private static string Bar(float p)
        {
            int filled = (int)(p * 20f + 0.5f);
            if (filled < 0) filled = 0;
            if (filled > 20) filled = 20;
            return "[" + new string('#', filled) + new string('-', 20 - filled) + "]";
        }

        private static int Blocks(int radius)
        {
            int r = Mathf.Clamp(radius, 0, 16);
            return (2 * r + 1) * (2 * r + 1);
        }

        public static void Tick()
        {
            if (step == Step.None || world == null) return;

            if (call != null)
            {
                if (!call.IsCompleted) return;
                ServerReply reply = call.Result;
                call = null;
                OnReply(reply);
                return;
            }

            if (ServerProcess.State == ServerProcess.Phase.Failed)
            {
                Fail(ServerProcess.Message);
                return;
            }
            if (!ServerProcess.IsUp)
            {
                // Not started yet, or it went away (then start again from the top).
                if (step != Step.WaitServer)
                {
                    step = Step.WaitServer;
                    openOnServer = false;
                    State = PregenState.Starting;
                }
                ServerProcess.Want();
                Message = ServerProcess.Message;
                return;
            }

            switch (step)
            {
                case Step.WaitServer:
                    step = Step.Opening;
                    Message = "opening the world...";
                    call = ServerApi.Post("/world/open", new Dictionary<string, object>
                    {
                        { "id", world.Id }, { "seed", world.Seed }, { "folder", WorldStore.FolderOf(world.Id) },
                        { "settings", ReservedZones.SettingsJson(world, zones) }, { "genKey", genKey },
                        { "gullies", world.Gullies },
                        { "civ", new Dictionary<string, object>
                            {
                                { "airports", world.AirportDensity }, { "roads", world.RoadDensity }, { "villages", world.VillageDensity }, { "farms", world.FarmDensity },
                                { "industry", world.IndustryDensity }, { "rails", world.RailDensity },
                            }
                        },
                    }, 10f);
                    break;
                case Step.Polling:
                    if (Time.unscaledTime < nextPoll) return;
                    nextPoll = Time.unscaledTime + 0.5f;
                    call = ServerApi.Get("/pregen" + ServerApi.Query("world", world.Id), 5f);
                    break;
            }
        }

        private static void OnReply(ServerReply reply)
        {
            if (world == null) return;
            switch (step)
            {
                case Step.Opening:
                    if (!reply.Ok)
                    {
                        Fail("opening the world: " + reply.Describe());
                        return;
                    }
                    openOnServer = true;
                    int removed = (int)MiniJson.Num(reply.Json(), "removed", 0);
                    if (removed > 0) Log.Info("[PREGEN] '" + world.Name + "': the server removed " + removed + " file(s) of older settings");
                    step = Step.Starting;
                    call = ServerApi.Post("/pregen", new Dictionary<string, object>
                    {
                        { "world", world.Id }, { "radius", Mathf.Clamp(TdConfig.PregenRadius.Value, 0, 16) },
                        { "fineKm", world.UsesFineGround ? TdConfig.FineKm(0) : 0f },
                    }, 10f);
                    return;
                case Step.Starting:
                case Step.Polling:
                    if (reply.Status == 409)
                    {
                        // The server no longer has the world (restarted, or another client opened another one): open it again.
                        Log.Warn("[PREGEN] '" + world.Name + "' is not open on the server any more: opening it again");
                        openOnServer = false;
                        step = Step.WaitServer;
                        return;
                    }
                    if (!reply.Ok)
                    {
                        if (reply.Status == 0 && step == Step.Polling) return;   // a missed poll; the server watch decides if it is gone
                        Fail("pre-generation: " + reply.Describe());
                        return;
                    }
                    Read(reply.Json());
                    if (step == Step.Starting)
                    {
                        step = Step.Polling;
                        State = PregenState.Running;
                    }
                    return;
            }
        }

        private static void Read(object status)
        {
            string state = MiniJson.Str(status, "state", "?");
            total = (int)MiniJson.Num(status, "total", 0);
            done = (int)MiniJson.Num(status, "done", 0);
            failed = (int)MiniJson.Num(status, "failed", 0);
            List<object> planning = MiniJson.Arr(status, "planning");
            planned = planning != null && planning.Count == 2 ? System.Convert.ToInt32(planning[0]) : 0;
            toPlan = planning != null && planning.Count == 2 ? System.Convert.ToInt32(planning[1]) : 0;
            bool slow = MiniJson.Bool(status, "slowMemory", false);
            if (slow && !slowMemory)
                Log.Warn("[PREGEN] the graphics card's memory is full: Windows moved the generator to system memory and it is about 10 times " +
                         "slower. Close other programs that use the GPU (browser, Discord...), then restart the game");
            slowMemory = slow;
            bool spawn = MiniJson.Bool(status, "spawn", false);
            if (spawn && !spawnKnown) Log.Info("[PREGEN] '" + world.Name + "': start point found (" + done + "/" + total + " blocks done)");
            spawnKnown = spawn;
            Progress = total > 0 ? Mathf.Clamp01((done + failed) / (float)total) : 0f;
            if (state == "done" && State != PregenState.Done)
            {
                State = PregenState.Done;
                Progress = 1f;
                Log.Info("[PREGEN] '" + world.Name + "' ready: " + done + "/" + total + " blocks" + (failed > 0 ? ", " + failed + " failed" : "") +
                         " in " + MiniJson.Num(status, "seconds", 0).ToString("0.0") + " s on the server (" +
                         (Time.unscaledTime - startedAt).ToString("0") + " s since asked)" + (spawnKnown ? "" : "; no start point found"));
            }
        }

        private static void Fail(string why)
        {
            State = PregenState.Failed;
            Message = why;
            step = Step.None;
            Log.Warn("[PREGEN] " + (world != null ? "'" + world.Name + "' " : "") + "failed: " + why);
        }

        public static void Shutdown()
        {
            // Plugin reload: leave the world open on the server (a flight in progress keeps using it); only forget our side.
            world = null;
            WorldId = null;
            State = PregenState.Idle;
            step = Step.None;
            call = null;
            openOnServer = false;
        }
    }
}
