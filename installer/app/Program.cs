namespace TerrainSetup;

internal static class Program
{
    // Without arguments: the window. For tests and scripts:
    //   --silent --game "<folder>" [--no-terrainsr] [--no-autoencoder] [--uninstall]
    //            [--look-in "<folder>"]... [--fresh-python] [--fresh-model] [--no-search]      (the log says what happened; exit code 0 = fine)
    [STAThread]
    private static int Main(string[] args)
    {
        string? game = Value(args, "--game");
        if (args.Contains("--silent")) return Silent(args, game);

        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Dark);
        Application.Run(new MainForm(game));
        return 0;
    }

    private static string? Value(string[] args, string name)
    {
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    private static Reuse Sources(string[] args, string game)
    {
        var extra = args.Select((a, i) => a == "--look-in" && i + 1 < args.Length ? args[i + 1] : null).OfType<string>();
        Here here = args.Contains("--no-search") ? Here.Nothing : Finder.Search(game, extra, default);
        return new Reuse(here, args.Contains("--fresh-python"), args.Contains("--fresh-model"));
    }

    private static int Silent(string[] args, string? game)
    {
        using var log = new LogFile();
        var engine = new Engine { Log = log.Write, Step = s => log.Write("== " + s) };
        try
        {
            if (game == null || !Game.IsGame(game)) throw new SetupException("--game must be a SimplePlanes 2 folder.");
            if (args.Contains("--uninstall")) engine.Uninstall(game);
            else engine.InstallAsync(game, new Options(!args.Contains("--no-terrainsr"), !args.Contains("--no-autoencoder")), Sources(args, game), default).GetAwaiter().GetResult();
            log.Write("OK");
            return 0;
        }
        catch (Exception e)
        {
            log.Write(e is SetupException ? "STOPPED: " + e.Message : "FAILED: " + e);
            return 1;
        }
    }
}

// %TEMP%\SP2TerrainDiffusion-install.log, what a player sends with a problem.
public sealed class LogFile : IDisposable
{
    public static readonly string FilePath = Path.Combine(Path.GetTempPath(), "SP2TerrainDiffusion-install.log");
    private readonly StreamWriter? writer;

    public LogFile()
    {
        try { writer = new StreamWriter(FilePath, false) { AutoFlush = true }; }
        catch (IOException) { }   // another window has it
        Write($"SP2 Terrain Diffusion setup {Payload.Version}, {Environment.OSVersion.VersionString}, {DateTime.Now:yyyy-MM-dd HH:mm}");
    }

    public void Write(string line)
    {
        lock (this) writer?.WriteLine(line);
    }

    public void Dispose() => writer?.Dispose();
}
