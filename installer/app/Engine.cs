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
    public static (int DownloadMb, double FreeGb, double StaysGb) Sizes(Installed? now, Options options)
    {
        double mb = 0, free = 0.3, stays = 0.65 + 1.35;
        if (now?.Python != true) { mb += 17; free += 0.1; }
        if (now?.Libraries != true) { mb += 405; free += 2.6; }
        if (now?.Model != true) { mb += 2276; free += 5; }
        if (options.TerrainSr) { stays += 0.02; if (now?.TerrainSr != true) mb += 19; }
        if (options.Autoencoder) { stays += 0.15; if (now?.Autoencoder != true) { mb += 82; free += 0.2; } }
        return ((int)Math.Round(mb), Math.Ceiling(free * 2) / 2, stays);
    }

    public async Task InstallAsync(string game, Options options, CancellationToken stop)
    {
        game = Path.GetFullPath(game).TrimEnd('\\');
        string server = Game.Server(game), temp = Path.Combine(Game.Data(game), "setup-temp");
        Installed now = Game.Look(game);
        Log($"Game: {game}");
        Log($"There: {now}");
        Log($"Add-ons: TerrainSR {options.TerrainSr}, autoencoder {options.Autoencoder}");

        Step("Checking this computer");
        Progress(0);
        Check(game, server, now, options);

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

        string python = Path.Combine(server, "python", "python.exe");
        if (!File.Exists(python))
        {
            Step("Downloading Python");
            string zip = Path.Combine(temp, "python.zip"), unpacked = Path.Combine(server, "python.new");
            await FetchAsync(Python, zip, 0.01, 0.02, stop);
            DeleteTree(unpacked);
            using (ZipArchive archive = ZipFile.OpenRead(zip)) Unpack(archive, "tools/", unpacked, replace: true);
            Directory.Move(unpacked, Path.Combine(server, "python"));
        }

        if (!now.Libraries || !now.Python) await LibrariesAsync(server, python, temp, stop);
        await ModelAsync(game, server, python, options, now, stop);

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

    private void Check(string game, string server, Installed now, Options options)
    {
        RefuseIfRunning(game);
        if (Environment.OSVersion.Version.Build < 18362) throw new SetupException("This needs Windows 10 version 1903 or newer, or Windows 11.");
        foreach (string dll in new[] { "msvcp140.dll", "vcruntime140_1.dll" })
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, dll)))
                throw new SetupException($"Microsoft's Visual C++ runtime is missing ({dll}). Install https://aka.ms/vs/17/release/vc_redist.x64.exe and run this again.");
        if (!File.Exists(Path.Combine(Game.Bep(game), "core", "BepInEx.dll")) && File.Exists(Path.Combine(game, "winhttp.dll")))
            throw new SetupException("The game's folder has a winhttp.dll from another tool, and BepInEx needs that name. Install BepInEx 5 yourself, then run this again.");
        if (server.Length + 135 > 259) throw new SetupException("The game's folder path is too long for some of the generator's files. Move the game to a shorter path.");
        double free = new DriveInfo(Path.GetPathRoot(game)!).AvailableFreeSpace / 1e9, need = Sizes(now, options).FreeGb;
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

    private async Task LibrariesAsync(string server, string python, string temp, CancellationToken stop)
    {
        const double from = 0.02, to = 0.2;
        Step("Downloading the generator's libraries (405 MB)");
        string list = Path.Combine(server, "requirements.lock.txt");
        int total = File.ReadLines(list).Count(l => l.Contains("==")), done = 0;
        bool ok = await RunAsync(python, server, new[]
        {
            "-I", "-u", "-X", "utf8", "-m", "pip", "--isolated", "install", "--no-deps", "--require-hashes", "--only-binary", ":all:", "--no-compile", "--no-cache-dir",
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
        File.WriteAllText(Path.Combine(server, "python", "installed.txt"), Payload.LibrariesHash);
    }

    private async Task ModelAsync(string game, string server, string python, Options options, Installed now, CancellationToken stop)
    {
        const double from = 0.2, to = 0.98, download = 0.7;
        Step(now.Model ? "Checking the terrain model and the add-ons" : "Downloading the terrain model (2.3 GB)");
        var args = new List<string> { "-I", "-u", "-X", "utf8", Path.Combine(server, "install.py") };
        var without = new List<string>();
        if (!options.TerrainSr) without.Add("terrainsr");
        if (!options.Autoencoder) without.Add("autoencoder");
        if (without.Count > 0) args.AddRange(new[] { "--without", string.Join(",", without) });
        if (WantsFp32(game)) args.Add("--fp32");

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
