using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TerrainSetup;

// What was found on this computer, outside the generator's own folder, of the things the installer would download.
public sealed record Here(string? Python, IReadOnlyDictionary<string, List<string>> Libraries, string? Finished, IReadOnlyDictionary<string, List<string>> Files)
{
    public static readonly Here Nothing = new(null, new Dictionary<string, List<string>>(), null, new Dictionary<string, List<string>>());
}

// What the player agreed to use of it. Fresh: also make again what the game's folder has.
public sealed record Reuse(Here Here, bool FreshPython = false, bool FreshModel = false);

public sealed record Library(string Name, string Version, double Mb);
public sealed record Weight(string Set, string Name, long Size);   // Set: export, autoencoder or terrainsr; Size 0: not known, a small text

// Looks for every file the installer needs. Nothing found is trusted by its name: libraries are checked against their own lists of
// fingerprints when copied, the networks by server/sp2td/models.py against the published ones.
public static class Finder
{
    public static readonly Library[] Libraries = ReadLibraries();
    public static readonly Weight[] Weights = ReadWeights();

    private static Library[] ReadLibraries()
    {
        using var reader = new StreamReader(typeof(Finder).Assembly.GetManifestResourceStream("library_sizes.txt")!);
        var mb = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(' '))
            .ToDictionary(p => Plain(p[0]), p => double.Parse(p[1], CultureInfo.InvariantCulture));
        return Regex.Matches(Payload.Text("server/requirements.lock.txt"), @"^([\w.-]+)==([^\s;]+)", RegexOptions.Multiline)
            .Select(m => new Library(Plain(m.Groups[1].Value), m.Groups[2].Value, mb.GetValueOrDefault(Plain(m.Groups[1].Value), 1))).ToArray();
    }

    private static Weight[] ReadWeights()
    {
        string code = Payload.Text("server/sp2td/models.py"), set = "";
        var list = new List<Weight>();
        foreach (Match m in Regex.Matches(code, "^ONNX_FILES = |^    \"(\\w+)\": \\(\"[\\w./-]+\", \\{|^ +\"([\\w./-]+)\": \\((\\d+|None), ", RegexOptions.Multiline))
        {
            if (m.Value.StartsWith("ONNX")) set = "export";
            else if (m.Groups[1].Success) set = m.Groups[1].Value;
            else list.Add(new Weight(set, m.Groups[2].Value, long.TryParse(m.Groups[3].Value, out long size) ? size : 0));
        }
        return list.ToArray();
    }

    // ---- the search --------------------------------------------------------------------------------------------------------

    // extra: folders the player showed. Takes a few seconds.
    public static Here Search(string game, IEnumerable<string> extra, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        string own = Full(Game.Server(game)), user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] shown = extra.ToArray();

        // Generators: in other copies of the game, or where their settings say.
        var games = shown.Append(Game.Find()).Concat(PlayedCopies()).Append(game).OfType<string>().Select(Full).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var servers = games.SelectMany(g => new[] { g, Path.Combine(g, "server"), Path.Combine(g, "TerrainDiffusion", "server"), Game.Server(g), Setting(g) }).OfType<string>()
            .Select(Full).Distinct(StringComparer.OrdinalIgnoreCase).Where(s => !s.Equals(own, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.Combine(s, "sp2td"))).ToArray();

        var pythons = shown.Concat(servers.Select(s => Path.Combine(s, "python"))).Concat(InstalledPythons()).Where(IsPython).Select(Full).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var sites = shown.Where(IsEnvironment).Concat(pythons).Concat(servers.Select(s => Path.Combine(s, ".venv")).Where(IsEnvironment)).Select(p => Path.Combine(p, "Lib", "site-packages"))
            .Append(Path.Combine(roaming, "Python", "Python311", "site-packages")).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        var libraries = new Dictionary<string, List<string>>();   // where each one is, best first
        foreach (string site in sites)
            foreach ((string name, string version) in Unpacked(site))
            {
                if (!Libraries.Any(l => l.Name == name && l.Version == version)) continue;
                if (!libraries.TryGetValue(name, out List<string>? at)) libraries[name] = at = new List<string>();
                at.Add(site);
            }

        string? hub = Environment.GetEnvironmentVariable("HF_HUB_CACHE");
        hub ??= Path.Combine(Environment.GetEnvironmentVariable("HF_HOME") ?? Path.Combine(user, ".cache", "huggingface"), "hub");
        var files = new Dictionary<string, List<string>>();
        foreach (string root in shown.Concat(servers.Select(s => Path.Combine(s, ".cache", "models"))).Append(Path.Combine(own, ".cache", "models")).Append(hub)
                     .Append(Path.Combine(user, "Downloads")).Append(Path.Combine(user, "Documents")).Append(Path.Combine(user, "Desktop")).Distinct(StringComparer.OrdinalIgnoreCase))
            LookForWeights(root, files, clock, stop);
        return new Here(pythons.FirstOrDefault(), libraries, servers.FirstOrDefault(Game.HasModel), files);
    }

    // Copies of the game that were played, wherever they are: the game's own logs begin with their folder.
    private static IEnumerable<string> PlayedCopies()
    {
        string logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Jundroo", "SimplePlanes 2");
        foreach (string log in new[] { "Player.log", "Player-prev.log" })
        {
            string? folder = null;
            try
            {
                using var reader = new StreamReader(new FileStream(Path.Combine(logs, log), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                for (int i = 0; i < 40 && reader.ReadLine() is { } line; i++)
                {
                    Match m = Regex.Match(line, @"^Mono path\[0\] = '(.+)[/\\][^/\\]+_Data[/\\]Managed'");
                    if (m.Success) { folder = m.Groups[1].Value; break; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (folder != null && Game.IsGame(folder)) yield return folder;
        }
    }

    // [Server] Folder in the mod's settings: a generator kept somewhere else.
    private static string? Setting(string game)
    {
        try
        {
            Match m = Regex.Match(File.ReadAllText(Path.Combine(Game.Bep(game), "config", "com.luciano.sp2terraindiffusion.cfg")), @"^Folder *= *(\S.*?)\s*$", RegexOptions.Multiline);
            return m.Success && Path.IsPathFullyQualified(m.Groups[1].Value) ? m.Groups[1].Value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<string> InstalledPythons() => new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" }
        .Select(root => Registry.GetValue(root + @"\Software\Python\PythonCore\3.11\InstallPath", null, null) as string).OfType<string>();

    // A 64-bit Python 3.11 of its own (a virtual environment has no Lib\os.py).
    private static bool IsPython(string dir)
    {
        try
        {
            string exe = Path.Combine(dir, "python.exe");
            if (!File.Exists(exe) || !File.Exists(Path.Combine(dir, "python311.dll")) || !File.Exists(Path.Combine(dir, "Lib", "os.py"))) return false;
            using var reader = new BinaryReader(File.OpenRead(exe));
            reader.BaseStream.Position = 0x3C;
            reader.BaseStream.Position = reader.ReadInt32() + 4;
            return reader.ReadUInt16() == 0x8664;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static bool IsEnvironment(string dir)
    {
        try { return Regex.IsMatch(File.ReadAllText(Path.Combine(dir, "pyvenv.cfg")), @"^version(_info)? *= *3\.11\.", RegexOptions.Multiline); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void LookForWeights(string root, Dictionary<string, List<string>> files, Stopwatch clock, CancellationToken stop)
    {
        if (!Directory.Exists(root)) return;
        ILookup<string, Weight> byName = Weights.ToLookup(w => Path.GetFileName(w.Name), StringComparer.OrdinalIgnoreCase);
        // Neither hidden folders nor files that are only in the cloud: opening those would download them.
        const FileAttributes cloud = FileAttributes.Offline | (FileAttributes)0x00440000;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 7, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | cloud };
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "*", options))
            {
                stop.ThrowIfCancellationRequested();
                if (clock.Elapsed.TotalSeconds > 25) return;
                foreach (Weight w in byName[Path.GetFileName(file)])
                {
                    // The small texts have common names: only beside the networks they belong to.
                    if (w.Size < 100000 && !file.Contains(w.Set == "export" ? "terrain-diffusion-30m-onnx" : w.Set, StringComparison.OrdinalIgnoreCase)) continue;
                    if (w.Size > 0 && Size(file) != w.Size) continue;
                    string key = w.Set + "/" + w.Name;
                    if (!files.TryGetValue(key, out List<string>? at)) files[key] = at = new List<string>();
                    if (at.Count < 4) at.Add(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // The Hugging Face cache can hold links to its files.
    private static long Size(string file)
    {
        var info = new FileInfo(file);
        return info.LinkTarget == null ? info.Length : info.ResolveLinkTarget(true) is FileInfo { Exists: true } real ? real.Length : -1;
    }

    // ---- libraries ---------------------------------------------------------------------------------------------------------

    // The libraries of a site-packages folder that are completely there (RECORD is the last file pip writes).
    private static IEnumerable<(string Name, string Version)> Unpacked(string site) => !Directory.Exists(site) ? Array.Empty<(string, string)>()
        : Directory.EnumerateDirectories(site, "*.dist-info").Where(d => File.Exists(Path.Combine(d, "RECORD")))
            .Select(d => Path.GetFileName(d)[..^".dist-info".Length].Split('-', 2)).Where(p => p.Length == 2).Select(p => (Plain(p[0]), p[1]));

    public static Library[] Missing(string python)
    {
        var there = Unpacked(Path.Combine(python, "Lib", "site-packages")).ToHashSet();
        return Libraries.Where(l => !there.Contains((l.Name, l.Version))).ToArray();
    }

    // Copies one library, every file checked against the fingerprints pip kept of it. False: something is missing or was changed, and pip gets it.
    public static bool CopyLibrary(Library library, string from, string to, CancellationToken stop)
    {
        string info = Directory.EnumerateDirectories(from, "*.dist-info").First(d => Path.GetFileName(d)[..^".dist-info".Length].Split('-', 2) is { Length: 2 } p &&
                                                                                     Plain(p[0]) == library.Name && p[1] == library.Version);
        string root = Path.GetFullPath(to).TrimEnd('\\') + "\\", record = Path.GetFileName(info) + "/RECORD";
        foreach (string line in File.ReadLines(Path.Combine(from, record)))
        {
            stop.ThrowIfCancellationRequested();
            Match m = Regex.Match(line, "^(?:\"(?<f>[^\"]+)\"|(?<f>[^,]+)),(?:sha256=(?<h>[\\w-]+))?,\\d*$");
            if (!m.Success) return false;
            string name = m.Groups["f"].Value;
            string target = Path.GetFullPath(Path.Combine(root, name)), source = Path.Combine(from, name);
            // Outside: the commands in Scripts, not used. Compiled files are made again. torch's .lib are removed by this installer.
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pyc") || name == record || name.StartsWith("torch/lib/") && name.EndsWith(".lib")) continue;
            if (!m.Groups["h"].Success)
            {
                if (!name.Contains(".dist-info/")) return false;
                if (!File.Exists(source)) continue;
            }
            if (!File.Exists(source)) return false;
            byte[] data = File.ReadAllBytes(source);
            if (m.Groups["h"].Success && Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=').Replace('+', '-').Replace('/', '_') != m.Groups["h"].Value) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }
        File.Copy(Path.Combine(from, record), Path.Combine(root, record), true);   // last: with it the library counts as there
        return true;
    }

    private static string Full(string dir) => Path.GetFullPath(dir).TrimEnd('\\');

    private static string Plain(string name) => Regex.Replace(name, "[-_.]+", "-").ToLowerInvariant();
}
