using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TerrainSetup;

public sealed record Options(bool TerrainSr, bool Autoencoder);

// Something the player can act on: shown as it is, without a stack trace.
public sealed class SetupException(string message) : Exception(message);

// Does the work, without any window. Everything goes inside the game's folder; every download is checked against a known fingerprint;
// running it again only does what is missing.
public sealed class Engine
{
    private sealed record Download(string Name, string Url, HashAlgorithmName Algorithm, string Hash);

    private static readonly Download BepInEx = new("BepInEx 5.4.23.5",
        "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip", HashAlgorithmName.SHA256,
        "82F9878551030F54657792C0740D9D51A09500EEAE1FBA21106B0C441E6732C4");

    // The Python Software Foundation's own package; needs no installation.
    private static readonly Download Python = new("Python 3.11.9", "https://api.nuget.org/v3-flatcontainer/python/3.11.9/python.3.11.9.nupkg", HashAlgorithmName.SHA512,
        Convert.ToHexString(Convert.FromBase64String("41On79FZ75irnOEBGFSjDV13j1nZb8m7EbB87SmQs1XwMEhrBwf3mMc8RCAXOrERh2qW6tWYFxi2BMTN1xxVjQ==")));

    public Action<string> Log = _ => { };
    public Action<string> Step = _ => { };
    public Action<string> Detail = _ => { };       // one line that keeps changing
    public Action<double> Progress = _ => { };     // 0..1 of the whole; below 0: unknown

    // MB to download and GB needed on the drive while installing, for what a folder has and the add-ons picked.
    public static (int DownloadMb, double FreeGb, double StaysGb) Sizes(Installed? now, Options options, Reuse reuse)
    {
        double mb = 0, free = 0.3, stays = 0.65 + 1.35;
        Here here = reuse.Here;
        if (now?.Python != true || reuse.FreshPython) { if (here.Python == null) mb += 17; free += 0.1; }
        if (now?.Libraries != true || reuse.FreshPython)
        {
            double get = Finder.Libraries.Where(l => !here.Libraries.ContainsKey(l.Name)).Sum(l => l.Mb);
            mb += get;
            free += 1.4 + 3 * get / 1000;
        }
        double Get(string set) => Finder.Weights.Where(w => w.Set == set && !here.Files.ContainsKey(set + "/" + w.Name)).Sum(w => w.Size / 1e6);
        if (now?.Model != true || reuse.FreshModel) { if (here.Finished == null) mb += Get("export"); free += here.Finished != null ? 0.7 : 5; }
        if (options.TerrainSr) { stays += 0.02; if (now?.TerrainSr != true) mb += Get("terrainsr"); }
        if (options.Autoencoder) { stays += 0.15; if (now?.Autoencoder != true) { mb += Get("autoencoder"); free += 0.2; } }
        return ((int)Math.Round(mb), Math.Ceiling(free * 2) / 2, stays);
    }

    public async Task InstallAsync(string game, Options options, Reuse reuse, CancellationToken stop)
    {
        game = Path.GetFullPath(game).TrimEnd('\\');
        string server = Game.Server(game), temp = Path.Combine(Game.Data(game), "setup-temp");
        Installed now = Game.Look(game);
        Log($"Game: {game}");
        Log($"There: {now}");
        Log($"Add-ons: TerrainSR {options.TerrainSr}, autoencoder {options.Autoencoder}");

        Here here = reuse.Here;
        Log($"Found: Python {here.Python ?? "-"}; {here.Libraries.Count} of {Finder.Libraries.Length} libraries; finished model {here.Finished ?? "-"}; {here.Files.Count} of {Finder.Weights.Length} model files" +
            (reuse.FreshPython ? "; Python again" : "") + (reuse.FreshModel ? "; model again" : ""));

        Step("Checking this computer");
        Progress(0);
        Check(game, server, now, options, reuse);

        try
        {
            Directory.CreateDirectory(temp);
            Directory.CreateDirectory(Game.Plugins(game));
        }
        catch (UnauthorizedAccessException)
        {
            throw new SetupException("Windows does not let this program write in the game's folder. Close it, then right-click it and choose \"Run as administrator\".");
        }

        string core = Path.Combine(Game.Bep(game), "core", "BepInEx.dll");
        if (File.Exists(core))
        {
            string? version = FileVersionInfo.GetVersionInfo(core).FileVersion;
            if (version?.StartsWith("5.") != true) throw new SetupException($"BepInEx {version} is installed, and this mod needs BepInEx 5.");
            Log($"BepInEx {version} is already there");
        }
        else
        {
            Step("Installing BepInEx, the mod loader");
            string zip = Path.Combine(temp, "bepinex.zip");
            await FetchAsync(BepInEx, zip, 0, 0.01, stop);
            using ZipArchive archive = ZipFile.OpenRead(zip);
            Unpack(archive, "", game, replace: false);
        }

        Step("Copying the generator");
        Progress(0.01);
        foreach (string code in new[] { "sp2td", "third_party" }) DeleteTree(Path.Combine(server, code));   // an update leaves no old files behind
        using (ZipArchive payload = Payload.Open())
        {
            Unpack(payload, "server/", server, replace: true);
            foreach (string text in new[] { "README.txt", "THIRD_PARTY.txt" }) payload.GetEntry(text)!.ExtractToFile(Path.Combine(Game.Data(game), text), true);
        }

        if (reuse.FreshPython) DeleteTree(Path.Combine(server, "python"));
        if (reuse.FreshModel)
        {
            DeleteTree(Path.Combine(server, ".cache", "models", "export"));
            DeleteTree(Path.Combine(server, ".cache", "onnx"));
        }
        now = Game.Look(game);
        string python = Path.Combine(server, "python", "python.exe");
        if (!now.Python && reuse.Here.Python != null)
        {
            Step("Copying Python from " + reuse.Here.Python);
            await CopyPythonAsync(reuse.Here.Python, server, temp, stop);
        }
        if (!File.Exists(python))
        {
            Step("Downloading Python");
            string zip = Path.Combine(temp, "python.zip"), unpacked = Path.Combine(server, "python.new");
            await FetchAsync(Python, zip, 0.01, 0.02, stop);
            DeleteTree(unpacked);
            using (ZipArchive archive = ZipFile.OpenRead(zip)) Unpack(archive, "tools/", unpacked, replace: true);
            Directory.Move(unpacked, Path.Combine(server, "python"));
        }

        if (!Game.Look(game).Libraries) await LibrariesAsync(server, python, temp, reuse.Here, stop);
        else Log("Python and the libraries are already there");
        if (!now.Model && reuse.Here.Finished != null)
        {
            Step("Copying the terrain model from " + reuse.Here.Finished);
            CopyModel(reuse.Here.Finished, server, options, stop);
            now = Game.Look(game);
        }
        await ModelAsync(game, server, python, options, now, reuse.Here, temp, stop);

        // The mod itself goes last: until everything works the folder still counts as the old version, or as unfinished.
        Step("Installing the mod");
        if (now.DeveloperCopy) Log(@"BepInEx\scripts has the mod's DLL (a developer's copy): it is left as it is and nothing goes to plugins");
        else
        {
            List<string> old = Game.Dlls(game);
            if (old.Count > 1) throw new SetupException($@"BepInEx\plugins has {old.Count} copies of {Game.ModName}.dll. Delete them and run this again.");
            string target = old.Count == 1 ? old[0] : Path.Combine(Game.Plugins(game), Game.ModName, Game.ModName + ".dll");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using ZipArchive payload = Payload.Open();
            payload.GetEntry($"mod/{Game.ModName}.dll")!.ExtractToFile(target, true);
            Log(target);
        }
        DeleteTree(temp);
        Progress(1);
        Step("Done");
    }

    public void Uninstall(string game)
    {
        Step("Removing the mod");
        RefuseIfRunning(game);
        foreach (string dll in Game.Dlls(game))
        {
            File.Delete(dll);
            string folder = Path.GetDirectoryName(dll)!;
            if (Path.GetFileName(folder) == Game.ModName && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        foreach (string dir in new[] { "server", "setup-temp" }) DeleteTree(Path.Combine(Game.Data(game), dir));
        foreach (string text in new[] { "README.txt", "THIRD_PARTY.txt" }) File.Delete(Path.Combine(Game.Data(game), text));
        Log($@"Removed. Worlds stay in {Game.Data(game)}\worlds; BepInEx and other mods were not touched.");
        Progress(1);
        Step("Removed");
    }

    // ---- the steps ---------------------------------------------------------------------------------------------------------

    private void Check(string game, string server, Installed now, Options options, Reuse reuse)
    {
        RefuseIfRunning(game);
        if (Environment.OSVersion.Version.Build < 18362) throw new SetupException("This needs Windows 10 version 1903 or newer, or Windows 11.");
        foreach (string dll in new[] { "msvcp140.dll", "vcruntime140_1.dll" })
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, dll)))
                throw new SetupException($"Microsoft's Visual C++ runtime is missing ({dll}). Install https://aka.ms/vs/17/release/vc_redist.x64.exe and run this again.");
        if (!File.Exists(Path.Combine(Game.Bep(game), "core", "BepInEx.dll")) && File.Exists(Path.Combine(game, "winhttp.dll")))
            throw new SetupException("The game's folder has a winhttp.dll from another tool, and BepInEx needs that name. Install BepInEx 5 yourself, then run this again.");
        if (server.Length + 135 > 259) throw new SetupException("The game's folder path is too long for some of the generator's files. Move the game to a shorter path.");
        double free = new DriveInfo(Path.GetPathRoot(game)!).AvailableFreeSpace / 1e9, need = Sizes(now, options, reuse).FreeGb;
        if (free < need) throw new SetupException($"The game's drive has {free:0.0} GB free and this needs {need:0.#} GB for a while.");
        double ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        Log($"{free:0} GB free, {ram:0} GB of RAM");
        if (ram < 14) Log("WARNING: 16 GB of RAM is the recommended minimum; the game and the generator run together.");
    }

    private static void RefuseIfRunning(string game)
    {
        string[] running = Game.Running(game);
        if (running.Length > 0) throw new SetupException($"Close the game first (still running: {string.Join(", ", running)}).");
    }

    // A copy, so nothing of the player's own Python is changed. Without its libraries: LibrariesAsync picks the ones that are ours.
    private async Task CopyPythonAsync(string from, string server, string temp, CancellationToken stop)
    {
        string fresh = Path.Combine(server, "python.new"), packages = Path.Combine(from, "Lib", "site-packages");
        DeleteTree(fresh);
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "__pycache__" };
        var skipPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string d in new[] { "Doc", "tcl", "Scripts", "share", @"Lib\test", @"Lib\idlelib" }) skipPaths.Add(Path.Combine(from, d));
        skipPaths.Add(packages);
        await Task.Run(() => CopyTree(from, fresh, d => skip.Contains(Path.GetFileName(d)) || skipPaths.Contains(d), stop), stop);
        File.Delete(Path.Combine(fresh, "installed.txt"));   // 0.9.1 and older took this mark for "the libraries are there"
        DeleteTree(Path.Combine(server, "python"));
        Directory.Move(fresh, Path.Combine(server, "python"));
        // pip, from the copy Python carries: no download.
        Directory.CreateDirectory(Path.Combine(server, "python", "Lib", "site-packages"));
        string python = Path.Combine(server, "python", "python.exe");
        if (await RunAsync(python, server, new[] { "-I", "-m", "ensurepip", "--default-pip" }, Log, stop, temp)) return;
        Log("that Python has no pip: downloading ours");
        DeleteTree(Path.Combine(server, "python"));
    }

    // The finished networks of another installation; install.py tries them afterwards.
    private static void CopyModel(string from, string server, Options options, CancellationToken stop)
    {
        string source = Path.Combine(from, ".cache"), target = Path.Combine(server, ".cache");
        void Copy(string dir, Func<string, bool> wanted)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => wanted(Path.GetFileName(f))))
            {
                stop.ThrowIfCancellationRequested();
                string to = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to + ".part", true);
                File.Move(to + ".part", to, true);
            }
        }
        foreach (string nets in Directory.EnumerateDirectories(Path.Combine(source, "onnx")).Where(d => File.Exists(Path.Combine(d, "coarse_model.folded.onnx"))))
        {
            bool half = File.Exists(Path.Combine(nets, "base_model.fp16-sums.onnx")) && File.Exists(Path.Combine(nets, "decoder_model.fp16-sums.onnx"));
            Copy(nets, n => n == "coarse_model.folded.onnx" || n is "base_model.fp16-sums.onnx" or "decoder_model.fp16-sums.onnx" || (!half && (n is "base_model.folded.onnx" or "decoder_model.folded.onnx")));
        }
        foreach ((string name, bool on) in new[] { ("terrainsr", options.TerrainSr), ("autoencoder", options.Autoencoder) })
            if (on && !Directory.Exists(Path.Combine(target, "models", name))) Copy(Path.Combine(source, "models", name), n => !n.EndsWith(".part"));
        Copy(Path.Combine(source, "models", "export"), n => n.EndsWith(".json"));   // last: with it the model counts as there
    }

    private static void CopyTree(string from, string to, Func<string, bool> skip, CancellationToken stop)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (string dir in Directory.EnumerateDirectories(from))
        {
            stop.ThrowIfCancellationRequested();
            if (!skip(dir)) CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)), skip, stop);
        }
    }

    private async Task LibrariesAsync(string server, string python, string temp, Here here, CancellationToken stop)
    {
        const double from = 0.02, to = 0.2;
        string home = Path.Combine(server, "python"), site = Path.Combine(home, "Lib", "site-packages");
        Library[] missing = Finder.Missing(home), found = missing.Where(l => here.Libraries.ContainsKey(l.Name)).ToArray();
        if (found.Length > 0)
        {
            Step("Copying the libraries that are already on this computer");
            int copied = 0;
            var many = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop };   // thousands of small files, each read by the antivirus
            await Task.Run(() => Parallel.ForEach(found.OrderByDescending(l => l.Mb), many, library =>
            {
                foreach (string source in here.Libraries[library.Name])
                {
                    bool good = false;
                    try { good = Finder.CopyLibrary(library, source, site, stop); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(e.Message); }
                    Log(good ? $"  {library.Name} {library.Version}: copied from {source}" : $"  {library.Name}: the copy in {source} was changed or is not complete, so it is not used");
                    if (good) break;
                }
                int n = Interlocked.Increment(ref copied);
                Detail($"{library.Name}, {n} of {found.Length}");
                Progress(from + (to - from) * n / found.Length);
            }), stop);
            missing = Finder.Missing(home);
        }
        if (missing.Length == 0) return;
        Step($"Downloading {missing.Length} of the generator's libraries (about {Math.Max(1, missing.Sum(l => l.Mb)):0} MB)");
        string list = Path.Combine(server, "requirements.lock.txt");
        int total = missing.Length, done = 0;
        bool ok = await RunAsync(python, server, new[]
        {
            "-I", "-u", "-X", "utf8", "-m", "pip", "--isolated", "install", "--no-deps", "--require-hashes", "--only-binary", ":all:", "--no-compile", "--cache-dir", Path.Combine(temp, "pip"),   // kept until all is done: after a failure nothing is downloaded twice
            "--no-warn-script-location", "--disable-pip-version-check", "--progress-bar", "off", "--retries", "8", "-r", list,
        }, line =>
        {
            Match m = Regex.Match(line, @"^Collecting ([^=\s]+)");
            if (m.Success) Progress(from + (to - from) * 0.8 * done++ / total);
            m = Regex.Match(line, @"^\s*Downloading ([^-\s]+)\S* \((.+)\)");
            if (m.Success) Detail($"{m.Groups[1].Value} ({m.Groups[2].Value}), {done} of {total}");
            if (line.StartsWith("Installing collected")) Detail("unpacking, a few minutes");
            Log(line);
        }, stop, temp);
        if (!ok) throw new SetupException("The libraries could not be installed. Check the internet connection and run this again.");
        // 800 MB of PyTorch are only for compiling C++ programs with it.
        foreach (string lib in Directory.EnumerateFiles(Path.Combine(server, "python", "Lib", "site-packages", "torch", "lib"), "*.lib").ToList()) File.Delete(lib);
        missing = Finder.Missing(home);
        if (missing.Length > 0) throw new SetupException("Some libraries are still missing: " + string.Join(", ", missing.Select(l => l.Name)) + ". Run this again.");
    }

    private async Task ModelAsync(string game, string server, string python, Options options, Installed now, Here here, string temp, CancellationToken stop)
    {
        const double from = 0.2, to = 0.98, download = 0.7;
        Step(now.Model ? "Checking the terrain model and the add-ons" : Finder.Weights.Where(w => w.Set == "export").All(w => here.Files.ContainsKey("export/" + w.Name)) ? "Checking the terrain model that is already on this computer" : "Downloading the terrain model (2.3 GB)");
        var args = new List<string> { "-I", "-u", "-X", "utf8", Path.Combine(server, "install.py") };
        var without = new List<string>();
        if (!options.TerrainSr) without.Add("terrainsr");
        if (!options.Autoencoder) without.Add("autoencoder");
        if (without.Count > 0) args.AddRange(new[] { "--without", string.Join(",", without) });
        if (WantsFp32(game)) args.Add("--fp32");
        if (here.Files.Count > 0)
        {
            string found = Path.Combine(temp, "found.json");
            File.WriteAllText(found, System.Text.Json.JsonSerializer.Serialize(here.Files));
            args.AddRange(new[] { "--found", found });
        }

        string failure = "";
        var sizes = new Dictionary<string, double>();   // MB so far of each file
        Progress(from);
        bool ok = await RunAsync(python, server, args, line =>
        {
            Match m = Regex.Match(line, @"^\s*(\S+): (\d+) of (\d+) MB");
            if (m.Success)
            {
                sizes[m.Groups[1].Value] = double.Parse(m.Groups[2].Value);
                if (!now.Model) Progress(from + (to - from) * download * Math.Min(1, sizes.Values.Sum() / 2376));
                Detail(line.Trim());
                return;   // once a second: not for the log
            }
            Log(line);
            if (line.StartsWith("FAILED: ")) failure = line[8..];
            else if (line.StartsWith("Add-on") || line.StartsWith("Removed")) Detail(line);
            else if (line.StartsWith("Preparing")) { Step("Preparing the networks for this computer"); Detail(line); Progress(from + (to - from) * (download + 0.1)); }
            else if (line.StartsWith("Trying")) { Step("Trying the networks on the graphics card"); Detail(""); Progress(from + (to - from) * 0.9); }
        }, stop);
        if (!ok) throw new SetupException("The terrain model is not ready" + (failure.Length > 0 ? ": " + failure : "") + "\nRun this again: it goes on where it stopped.");
    }

    // Players who chose [Server] Precision = fp32 in the mod's settings keep those networks.
    private static bool WantsFp32(string game)
    {
        try { return Regex.IsMatch(File.ReadAllText(Path.Combine(Game.Bep(game), "config", "com.luciano.sp2terraindiffusion.cfg")), @"^Precision\s*=\s*fp32", RegexOptions.Multiline); }
        catch (IOException) { return false; }
    }

    // ---- tools -------------------------------------------------------------------------------------------------------------

    private async Task FetchAsync(Download what, string target, double from, double to, CancellationToken stop)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("terrain-setup");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Log(what.Url);
                using HttpResponseMessage reply = await http.GetAsync(what.Url, HttpCompletionOption.ResponseHeadersRead, stop);
                reply.EnsureSuccessStatusCode();
                double size = reply.Content.Headers.ContentLength ?? 0, have = 0;
                await using Stream source = await reply.Content.ReadAsStreamAsync(stop);
                await using FileStream file = File.Create(target);
                byte[] block = new byte[1 << 17];
                for (int n; (n = await source.ReadAsync(block, stop)) > 0;)
                {
                    await file.WriteAsync(block.AsMemory(0, n), stop);
                    have += n;
                    if (size > 0) Progress(from + (to - from) * have / size);
                    Detail($"{what.Name}: {have / 1e6:0.0} of {size / 1e6:0.0} MB");
                }
                break;
            }
            catch (Exception e) when (!stop.IsCancellationRequested && (e is HttpRequestException or IOException or OperationCanceledException))
            {
                if (attempt == 4) throw new SetupException($"Could not download {what.Name}: {e.Message}\nCheck the internet connection and run this again.");
                Log($"{e.Message} Trying again.");
                await Task.Delay(3000 * attempt, stop);
            }
        }
        await using (FileStream file = File.OpenRead(target))
        {
            using var hash = IncrementalHash.CreateHash(what.Algorithm);
            byte[] all = new byte[file.Length];
            await file.ReadExactlyAsync(all, stop);
            hash.AppendData(all);
            if (Convert.ToHexString(hash.GetHashAndReset()) == what.Hash) return;
        }
        File.Delete(target);
        throw new SetupException($"The downloaded {what.Name} is not the expected file. Nothing of it was used.");
    }

    // The entries under prefix, without it, into folder.
    public static void Unpack(ZipArchive archive, string prefix, string folder, bool replace)
    {
        string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.EndsWith('/')) continue;
            string target = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(name[prefix.Length..])));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new SetupException($"Unexpected path in the package: {name}");
            if (!replace && File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
    }

    private static void DeleteTree(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static async Task<bool> RunAsync(string program, string folder, IEnumerable<string> args, Action<string> line, CancellationToken stop, string? temp = null)
    {
        var info = new ProcessStartInfo(program, args)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (temp != null) info.Environment["TEMP"] = info.Environment["TMP"] = temp;   // the game's drive has the space
        object gate = new();
        void Read(object _, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) lock (gate) line(e.Data);
        }
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += Read;
        process.ErrorDataReceived += Read;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(stop); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return process.ExitCode == 0;
    }
}
