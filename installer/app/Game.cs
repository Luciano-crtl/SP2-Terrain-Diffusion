using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TerrainSetup;

// The files the installer carries: mod\SP2TerrainDiffusion.dll, server\..., README.txt, THIRD_PARTY.txt.
public static class Payload
{
    public static Version Version { get; } = Trim(Assembly.GetExecutingAssembly().GetName().Version!);

    public static Version Trim(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static ZipArchive Open() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")!, ZipArchiveMode.Read);

    public static string Text(string name)
    {
        using ZipArchive zip = Open();
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    public static string LibrariesHash { get; } = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Text("server/requirements.lock.txt"))));

    public static string Generator { get; } = Game.GeneratorIn(Text("server/sp2td/settings.py"));
}

public enum Found { Nothing, Unfinished, Older, Same, Newer }

// What a game folder has of the mod.
public sealed record Installed(Found State, Version? Version, bool DeveloperCopy, bool Model, bool Python, bool Libraries, bool TerrainSr, bool Autoencoder,
                               bool GroundChanges, bool Worlds);

public static class Game
{
    public const string ModName = "SP2TerrainDiffusion";

    public static string Bep(string game) => Path.Combine(game, "BepInEx");
    public static string Data(string game) => Path.Combine(Bep(game), "TerrainDiffusion");
    public static string Server(string game) => Path.Combine(Data(game), "server");
    public static string Plugins(string game) => Path.Combine(Bep(game), "plugins");

    public static bool IsGame(string dir)
    {
        try
        {
            return File.Exists(Path.Combine(dir, "SimplePlanes 2.exe")) &&
                   Directory.EnumerateDirectories(dir, "SimplePlanes 2*_Data").Any(d => File.Exists(Path.Combine(d, "Managed", "Game.dll")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // The Steam copy, through Steam's own list of libraries.
    public static string? Find()
    {
        var steam = new List<string?>
        {
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string,
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string,
        };
        var libraries = steam.OfType<string>().ToList();
        foreach (string s in steam.OfType<string>())
        {
            try
            {
                string list = File.ReadAllText(Path.Combine(s, "steamapps", "libraryfolders.vdf"));
                libraries.AddRange(Regex.Matches(list, "\"path\"\\s+\"([^\"]+)\"").Select(m => m.Groups[1].Value.Replace(@"\\", @"\")));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (string library in libraries)
        {
            string name = "SimplePlanes 2";
            try
            {
                Match m = Regex.Match(File.ReadAllText(Path.Combine(library, "steamapps", "appmanifest_2840470.acf")), "\"installdir\"\\s+\"([^\"]+)\"");
                if (m.Success) name = m.Groups[1].Value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            string dir = Path.Combine(library, "steamapps", "common", name);
            if (IsGame(dir)) return Path.GetFullPath(dir);
        }
        return null;
    }

    public static string GeneratorIn(string settings) => Regex.Match(settings, "^GENERATOR = \"([^\"]+)\"", RegexOptions.Multiline).Groups[1].Value;

    public static List<string> Dlls(string game) => Directory.Exists(Plugins(game))
        ? Directory.EnumerateFiles(Plugins(game), ModName + ".dll", SearchOption.AllDirectories).ToList() : new List<string>();

    // The networks the installer keeps: fp16 (graphics card) or fp32 (processor).
    public static bool HasModel(string server)
    {
        string nets = Path.Combine(server, ".cache", "onnx");
        bool Net(string name) => Directory.Exists(nets) && Directory.EnumerateDirectories(nets).Any(d => File.Exists(Path.Combine(d, name)));
        return File.Exists(Path.Combine(server, ".cache", "models", "export", "world_pipeline_config.json")) && Net("coarse_model.folded.onnx") &&
               ((Net("base_model.fp16-sums.onnx") && Net("decoder_model.fp16-sums.onnx")) || (Net("base_model.folded.onnx") && Net("decoder_model.folded.onnx")));
    }

    public static Installed Look(string game)
    {
        string server = Server(game), models = Path.Combine(server, ".cache", "models");
        bool dev = File.Exists(Path.Combine(Bep(game), "scripts", ModName + ".dll"));
        string? dll = Dlls(game).FirstOrDefault();
        Version? version = null;
        if (dll != null && Version.TryParse(FileVersionInfo.GetVersionInfo(dll).FileVersion, out Version? v)) version = Payload.Trim(v);

        bool model = HasModel(server);
        string mark = Path.Combine(server, "python", "installed.txt"), settings = Path.Combine(server, "sp2td", "settings.py");
        bool python = File.Exists(Path.Combine(server, "python", "python.exe"));
        bool libraries = python && File.Exists(mark) && File.ReadAllText(mark).Trim() == Payload.LibrariesHash || python && Finder.Missing(Path.Combine(server, "python")).Length == 0;
        string worldsDir = Path.Combine(Data(game), "worlds");
        bool worlds = Directory.Exists(worldsDir) && Directory.EnumerateDirectories(worldsDir).Any();
        bool ground = File.Exists(settings) && GeneratorIn(File.ReadAllText(settings)) != Payload.Generator;

        Found state = version == null && !(dev && model) ? (Directory.Exists(server) ? Found.Unfinished : Found.Nothing)
            : version != null && version < Payload.Version ? Found.Older
            : version != null && version > Payload.Version ? Found.Newer
            : model && libraries ? Found.Same : Found.Unfinished;
        return new Installed(state, version, dev, model, python, libraries,
            File.Exists(Path.Combine(models, "terrainsr", "onnx", "step-tile.onnx")),
            File.Exists(Path.Combine(models, "autoencoder", "diffusion_pytorch_model.safetensors")), ground, worlds);
    }

    // The game, or a generator it left behind.
    public static string[] Running(string game)
    {
        string prefix = Path.GetFullPath(game).TrimEnd('\\') + "\\";
        var names = new List<string>();
        foreach (Process p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (!p.HasExited && p.MainModule?.FileName?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true) names.Add(p.ProcessName);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }   // a system process, or it just ended
            }
        }
        return names.Distinct().ToArray();
    }
}
