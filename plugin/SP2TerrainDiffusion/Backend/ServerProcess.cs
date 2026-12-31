using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Backend
{
    // The generator server's life: found already running (an earlier copy of the plugin before F6, or started by hand) or started from
    // <Server/Folder>\.venv\Scripts\python.exe. It is watched through /health. It outlives plugin reloads on purpose (the model takes
    // seconds to load); it ends with the game: --parent-pid makes it exit when the game's process is gone, a Windows job object kills it
    // if the game crashes, and a clean quit asks it to stop.
    internal static class ServerProcess
    {
        public enum Phase
        {
            Off,         // nobody asked for it yet
            Probing,     // asking whether one already runs
            Launching,   // started, not answering yet (Python imports)
            Loading,     // answering, loading the networks
            Ready,       // networks loaded
            Restarting,  // an older server was asked to stop; a new one starts in a moment
            Failed,
        }

        private const int Api = 22;   // 22: rails on /world/open; 21: industry on /world/open, changed water on /airfields (C6e); 20: farms on /airfields (C6c); 19: villages on /airfields (C6a); 17: roads on /airfields (C5); 16: /airfields (C3); 2: /lowres (P5); 3: world settings and reserved zones (P6); 4: /map/tile (world map); 5: model input layer, /map/probe; 6: hydrology (P7); 7: regions, river lines (P8); 8: w_ files, the levels with the narrow rivers; 9: /fine (TerrainSR), the decoder setting; 10: /fine with the 15 m ground, g_ files (P10); 11: gullies on /world/open; 12: riverSize, basins layer (P11); 13: activity on /health (P14); 14: /climate, biomes layer (P15); 15: civ on /world/open, /civ, civ layer (C1)
        private const float RetryAfterFailure = 15f;

        public static Phase State { get; private set; }
        public static string Message { get; private set; } = "";
        public static int ServerPid { get; private set; }

        // The server's last answer to /health (null: none yet). Asked every 5 s, or every second until WatchUntil (the flight panel is open).
        public static object Health { get; private set; }
        public static float WatchUntil;

        public static bool IsUp => State == Phase.Loading || State == Phase.Ready;

        private static Task<ServerReply> probe;
        private static float nextProbe, deadline, retryAt, launchedAt;
        private static Process launched;
        private static bool owned;          // started by this game process (reported by the server as its parent)
        private static bool quitHooked;
        private static string lastProbeError;
        private static int missedProbes;
        private static bool replacedOld;
        private static IntPtr job;          // never closed: Windows closes it when the game ends, killing the server with it

        // Someone needs the server (a procedural world was picked, or a flight misses blocks).
        public static void Want()
        {
            if (State == Phase.Off || (State == Phase.Failed && Time.unscaledTime >= retryAt))
            {
                State = Phase.Probing;
                Message = "looking for the generator...";
                probe = ServerApi.Get("/health", 2f);
            }
        }

        public static void Tick()
        {
            if (probe != null)
            {
                if (!probe.IsCompleted) return;
                ServerReply reply = probe.Result;
                probe = null;
                OnHealth(reply);
                return;
            }
            float now = Time.unscaledTime;
            if (State == Phase.Ready && now < WatchUntil && nextProbe > now + 1f) nextProbe = now;   // the panel was just opened
            if (State == Phase.Restarting)
            {
                if (now >= retryAt) State = Phase.Off;
                return;
            }
            if (now < nextProbe) return;
            switch (State)
            {
                // While it loads the model Python answers slowly (the GIL is busy): generous timeouts.
                case Phase.Launching:
                    nextProbe = now + 0.5f;
                    probe = ServerApi.Get("/health", 5f);
                    break;
                case Phase.Loading:
                    nextProbe = now + 1f;
                    probe = ServerApi.Get("/health", 8f);
                    break;
                case Phase.Ready:
                    nextProbe = now + (now < WatchUntil ? 1f : 5f);   // notice a server that died
                    probe = ServerApi.Get("/health", 8f);
                    break;
            }
        }

        private static void OnHealth(ServerReply reply)
        {
            if (!reply.Ok)
            {
                switch (State)
                {
                    case Phase.Probing:
                        Launch();
                        return;
                    case Phase.Launching:
                        if (reply.Error != lastProbeError)
                        {
                            lastProbeError = reply.Error;
                            Log.Info("[SERVER] not answering yet after " + (Time.unscaledTime - launchedAt).ToString("0.0") + " s: " + reply.Describe());
                        }
                        if (launched != null && HasExited(launched))
                        {
                            int code = SafeExitCode(launched);
                            Fail(code == 2
                                ? "port " + TdConfig.ServerPort.Value + " is taken by another program (Server/Port in the config)"
                                : "the server exited with code " + code + LastLines());
                        }
                        else if (Time.unscaledTime > deadline)
                        {
                            Fail("the server did not answer within " + TdConfig.ServerStartTimeout.Value.ToString("0") + " s" + LastLines());
                        }
                        return;
                    case Phase.Loading:
                    case Phase.Ready:
                        // A busy server can miss one probe; three in a row (or a refused connection) mean it is gone.
                        if (++missedProbes < 3 && !reply.Error.Contains("refused") && !reply.Error.Contains("recusou")) return;
                        missedProbes = 0;
                        Log.Warn("[SERVER] the generator stopped answering (" + reply.Describe() + ")");
                        State = Phase.Off;
                        Message = "the generator stopped";
                        ServerPid = 0;
                        return;
                }
                return;
            }

            missedProbes = 0;
            object health = reply.Json();
            Health = health;
            int api = (int)MiniJson.Num(health, "api", 0);
            if (api != Api && (int)MiniJson.Num(health, "parentPid", 0) == CurrentPid() && !replacedOld)
            {
                // An older server started by this same game (before a plugin update + F6): stop it and start the current one.
                replacedOld = true;
                ServerReply bye = ServerApi.Send("POST", "/shutdown", new byte[0], 2f);
                Log.Info("[SERVER] the running generator is older (API " + api + ", this plugin " + Api + "): stopping it (" +
                         (bye.Ok ? "ok" : bye.Describe()) + ") and starting the current one");
                State = Phase.Restarting;
                Message = "restarting the generator...";
                retryAt = Time.unscaledTime + 3f;   // then Off: the next Want() probes, finds the port free and launches
                return;
            }
            if (api != Api)
            {
                Fail("the server on port " + TdConfig.ServerPort.Value + " speaks API " + api + ", this plugin " + Api +
                     " (an old server? stop it, or change Server/Port)");
                return;
            }
            int pid = (int)MiniJson.Num(health, "pid", 0);
            int parent = (int)MiniJson.Num(health, "parentPid", 0);
            string state = MiniJson.Str(health, "state", "?");
            if (State == Phase.Probing)
            {
                owned = parent == CurrentPid();
                Log.Info("[SERVER] using the generator already running on port " + TdConfig.ServerPort.Value + " (pid " + pid + ", version " +
                         MiniJson.Str(health, "version", "?") + ", " + state + (owned ? ", started by this game" : ", started elsewhere") + ")");
            }
            else if (State == Phase.Launching)
            {
                Log.Info("[SERVER] the generator answers after " + (Time.unscaledTime - launchedAt).ToString("0.0") + " s (pid " + pid + ")");
                AddToJob(pid);
            }
            ServerPid = pid;
            HookQuit();

            Phase before = State;
            switch (state)
            {
                case "loading":
                    State = Phase.Loading;
                    Message = "loading the model...";
                    break;
                case "ready":
                    State = Phase.Ready;
                    Message = "ready";
                    if (before != Phase.Ready)
                    {
                        Log.Info("[PY] pipeline ready in " + MiniJson.Num(health, "loadSeconds", 0).ToString("0.0") + "s on " +
                                 MiniJson.Str(health, "device", "?") + " (profile " + MiniJson.Str(health, "profile", "?") + ")");
                    }
                    break;
                default:
                    Fail("the generator failed: " + MiniJson.Str(health, "error", state));
                    break;
            }
        }

        // Where the generator is: the setting, or the place the installer uses.
        private static string Folder
        {
            get
            {
                string set = TdConfig.ServerFolder.Value.Trim();
                return set.Length > 0 ? set : Path.Combine(BepInEx.Paths.BepInExRootPath, "TerrainDiffusion", "server");
            }
        }

        // The installer's own Python, or a developer's virtual environment (server\setup.ps1).
        private static string Python()
        {
            string own = Path.Combine(Folder, "python", "python.exe");
            return File.Exists(own) ? own : Path.Combine(Folder, ".venv", "Scripts", "python.exe");
        }

        public static bool Installed => File.Exists(Path.Combine(Folder, "run_server.py")) && File.Exists(Python());

        // The two add-ons of the installer. Looked up once: the installer refuses to run while the game is open.
        private static bool? terrainSr, autoencoder;

        public static bool HasTerrainSr => terrainSr ?? (terrainSr = HasModel("terrainsr", "onnx", "step-tile.onnx")).Value;

        public static bool HasAutoencoder => autoencoder ?? (autoencoder = HasModel("autoencoder", "diffusion_pytorch_model.safetensors")).Value;

        private static bool HasModel(string name, params string[] file)
        {
            return File.Exists(Path.Combine(Folder, ".cache", "models", name, Path.Combine(file)));
        }

        private static void Launch()
        {
            string script = Path.Combine(Folder, "run_server.py");
            string python = Python();
            if (!Installed)
            {
                Log.Warn("[SERVER] no generator in '" + Folder + "' (needs run_server.py and python\\python.exe or .venv\\Scripts\\python.exe)");
                Fail("the terrain generator is not installed: close the game and run the mod's installer");
                return;
            }
            string log = Path.Combine(WorldStore.DataRoot, "server.log");
            int pid = CurrentPid();
            string args = "-I \"" + script + "\" --port " + TdConfig.ServerPort.Value + " --parent-pid " + pid + " --profile " +
                          TdConfig.ServerProfile.Value.Trim() + " --cpu-priority " + TdConfig.ServerCpuPriority.Value.Trim() +
                          " --cpu-threads " + Mathf.Clamp(TdConfig.ServerCpuThreads.Value, 1, 16) +
                          " --finish-jobs " + Mathf.Clamp(TdConfig.ServerFinishJobs.Value, 1, 8) + " --precision " + TdConfig.Precision +
                          (TdConfig.ServerMigraphx.Value ? " --migraphx" : "") +
                          " --map-jobs " + Mathf.Clamp(TdConfig.ServerMapJobs.Value, 1, 8) + " --block-timeout " + TdConfig.BlockRequestTimeout.Value.ToString("0",
                              System.Globalization.CultureInfo.InvariantCulture) + " --log \"" + log + "\"";
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(python, args)
                {
                    WorkingDirectory = Folder,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                launched = Process.Start(info);
                if (launched == null) throw new InvalidOperationException("Process.Start returned nothing");
                AddToJob(launched);
                owned = true;
                State = Phase.Launching;
                lastProbeError = null;
                Message = "starting the generator...";
                launchedAt = Time.unscaledTime;
                deadline = launchedAt + Mathf.Max(10f, TdConfig.ServerStartTimeout.Value);
                nextProbe = launchedAt + 1f;
                Log.Info("[SERVER] started the generator: pid " + launched.Id + ", port " + TdConfig.ServerPort.Value + ", profile " +
                         TdConfig.ServerProfile.Value + "; its log: " + log);
            }
            catch (Exception e)
            {
                Fail("couldn't start '" + python + "': " + e.Message);
            }
        }

        private static void Fail(string why)
        {
            State = Phase.Failed;
            Message = why;
            retryAt = Time.unscaledTime + RetryAfterFailure;
            Log.Error("[SERVER] " + why);
        }

        private static string LastLines()
        {
            string tail = Tail(Path.Combine(WorldStore.DataRoot, "server.stderr.txt"));
            if (tail.Length == 0) tail = Tail(Path.Combine(WorldStore.DataRoot, "server.log"));
            return tail.Length > 0 ? "; last output: " + tail : "";
        }

        private static string Tail(string path)
        {
            try
            {
                if (!File.Exists(path)) return "";
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(f))
                {
                    List<string> lines = new List<string>();
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        lines.Add(line.Trim());
                        if (lines.Count > 3) lines.RemoveAt(0);
                    }
                    return string.Join(" | ", lines);
                }
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static int CurrentPid()
        {
            using (Process p = Process.GetCurrentProcess())
                return p.Id;
        }

        private static bool HasExited(Process p)
        {
            try
            {
                return p.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int SafeExitCode(Process p)
        {
            try
            {
                return p.ExitCode;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        // ---- the game is quitting -------------------------------------------------------------------------------------------

        private static void HookQuit()
        {
            if (quitHooked) return;
            quitHooked = true;
            Application.quitting += OnQuitting;
        }

        // Plugin reload (F6): the next copy takes over the server; only its quit handler must run.
        public static void Unhook()
        {
            if (!quitHooked) return;
            quitHooked = false;
            Application.quitting -= OnQuitting;
        }

        private static void OnQuitting()
        {
            if (!TdConfig.ShutdownServerOnQuit.Value || !owned || !IsUp) return;
            ServerReply reply = ServerApi.Send("POST", "/shutdown", new byte[0], 1f);
            Log.Info("[SERVER] game quitting: generator asked to stop (" + (reply.Ok ? "ok" : reply.Describe()) + ")");
        }

        // ---- job object: Windows kills the server when the game's process ends, even in a crash -----------------------------

        private const int JobObjectExtendedLimitInformation = 9;
        private const int JobObjectLimitKillOnJobClose = 0x2000;
        private const int ProcessSetQuota = 0x0100, ProcessTerminate = 0x0001;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static bool EnsureJob()
        {
            if (job != IntPtr.Zero) return true;
            if (IntPtr.Size != 8 || Application.platform != RuntimePlatform.WindowsPlayer) return false;
            IntPtr created = CreateJobObject(IntPtr.Zero, null);
            if (created == IntPtr.Zero) return false;
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on x64; LimitFlags sits at offset 16.
            IntPtr info = Marshal.AllocHGlobal(144);
            try
            {
                for (int i = 0; i < 144; i += 4) Marshal.WriteInt32(info, i, 0);
                Marshal.WriteInt32(info, 16, JobObjectLimitKillOnJobClose);
                if (!SetInformationJobObject(created, JobObjectExtendedLimitInformation, info, 144))
                {
                    Log.Warn("[SERVER] job object not set up (error " + Marshal.GetLastWin32Error() + "): the server relies on --parent-pid");
                    CloseHandle(created);
                    return false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
            job = created;
            return true;
        }

        private static void AddToJob(Process p)
        {
            try
            {
                if (EnsureJob() && !AssignProcessToJobObject(job, p.Handle))
                    Log.Warn("[SERVER] couldn't put the generator in the game's job object: it relies on --parent-pid");
            }
            catch (Exception e)
            {
                Log.Warn("[SERVER] job object: " + e.Message);
            }
        }

        // The venv's python.exe is a small launcher that starts the real interpreter as its child: add that one too.
        private static void AddToJob(int pid)
        {
            if (pid <= 0 || launched == null || pid == SafeId(launched) || job == IntPtr.Zero) return;
            IntPtr h = OpenProcess(ProcessSetQuota | ProcessTerminate, false, pid);
            if (h == IntPtr.Zero) return;
            try
            {
                AssignProcessToJobObject(job, h);   // fails harmlessly if it already inherited the job
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static int SafeId(Process p)
        {
            try
            {
                return p.Id;
            }
            catch (Exception)
            {
                return -1;
            }
        }
    }
}
