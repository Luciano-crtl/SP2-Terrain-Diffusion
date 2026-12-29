using System.Diagnostics;

namespace TerrainSetup;

public sealed class MainForm : Form
{
    private static readonly Color Back = Color.FromArgb(0x1B, 0x1F, 0x24), Card = Color.FromArgb(0x26, 0x2C, 0x33), Ink = Color.FromArgb(0xE9, 0xED, 0xF1),
        Soft = Color.FromArgb(0xA9, 0xB4, 0xBF), Accent = Color.FromArgb(0x2B, 0x7D, 0xE0), Good = Color.FromArgb(0x6F, 0xCF, 0x97), Warn = Color.FromArgb(0xF2, 0xB8, 0x5C);

    private readonly TableLayoutPanel page = new() { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(24, 18, 24, 18) };
    private readonly TextBox folder = new() { ReadOnly = true, TabStop = false, BorderStyle = BorderStyle.FixedSingle, BackColor = Card, ForeColor = Ink, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 8, 0) };
    private readonly Button browse = Flat("Browse...");
    private readonly Label status = Caption("", Soft);
    private readonly AddOn terrainSr, autoencoder;
    private readonly Have python = new("Python and the libraries (420 MB)"), model = new("Terrain model: the weights from Hugging Face (2.3 GB)");
    private readonly Label sizes = Caption("", Soft);
    private readonly Label step = Caption("", Ink), detail = Caption("", Soft);
    private readonly ProgressBar bar = new() { Dock = DockStyle.Fill, Height = 14, Maximum = 1000, Margin = new Padding(0, 4, 0, 4) };
    private readonly Button main = Flat("Install"), remove = Flat("Uninstall"), close = Flat("Close");

    private string? game;
    private Installed? now;
    private CancellationTokenSource? working;
    private bool closeAfter;

    public MainForm(string? folderGiven)
    {
        Text = "SP2 Terrain Diffusion Setup";
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Back;
        ForeColor = Ink;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(700, Math.Min(715, (int)((Screen.PrimaryScreen?.WorkingArea.Height ?? 900) * 96f / DeviceDpi) - 40));
        page.AutoScroll = true;   // on low screens
        using (Stream? icon = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico")) if (icon != null) Icon = new Icon(icon);

        terrainSr = new AddOn("TerrainSR: finer ground", "19 MB",
            "Adds detail near you: a ground point every 7.5 m instead of 30 m, with ledges, gullies and rough slopes, and rivers with curves, banks and rapids.",
            "The best look at low altitude. Costs graphics card time and some frame rate; 8 GB cards recommended.",
            "Will be removed: worlds that use it go back to the 30 m ground.");
        autoencoder = new AddOn("Autoencoder: faster ground", "82 MB",
            "Another network for the 30 m detail. That step takes about 40% less graphics card time, so new land arrives sooner.",
            "The same mountains and valleys, but smoother up close, mostly on plains. Good for slower cards and fast aircraft.",
            "Will be removed: worlds that use it cannot make new ground until it is back.");

        Label title = Caption("SP2 Terrain Diffusion", Ink);
        title.Font = new Font("Segoe UI Semibold", 18f);
        title.Margin = new Padding(-4, 0, 0, 0);
        Add(title);
        Add(Caption($"Endless generated worlds for SimplePlanes 2. Version {Payload.Version} (beta)", Soft));

        Add(Heading("Game folder"));
        var row = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.Controls.Add(folder);
        row.Controls.Add(browse);
        Add(row);
        Add(status);

        Add(Heading("Terrain add-ons"));
        Add(Caption("Installed add-ons are switched on world by world, in the world's settings under Ground detail.", Soft));
        Add(terrainSr);
        Add(autoencoder);
        Add(Heading("Already on this computer"));
        Add(python);
        Add(model);
        Add(sizes);
        Add(step);
        Add(bar);
        Add(detail);
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var foot = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foot.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var links = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0), WrapContents = false };
        links.Controls.Add(Link("Read me", () => ShowText("Read me", Payload.Text("README.txt"))));
        links.Controls.Add(Link("Credits and licences", () => ShowText("Credits and licences", Payload.Text("THIRD_PARTY.txt"))));
        links.Controls.Add(Link("Log", OpenLog));
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0), WrapContents = false };
        main.BackColor = Accent;
        main.FlatAppearance.BorderColor = Accent;
        main.Font = new Font(Font, FontStyle.Bold);
        buttons.Controls.AddRange(new Control[] { remove, close, main });
        foot.Controls.Add(links, 0, 0);
        foot.Controls.Add(buttons, 2, 0);
        Add(foot);
        Controls.Add(page);
        AcceptButton = main;

        browse.Click += (_, _) => Browse();
        main.Click += async (_, _) => await InstallAsync();
        remove.Click += async (_, _) => await UninstallAsync();
        close.Click += (_, _) => Close();
        terrainSr.Box.CheckedChanged += (_, _) => ShowSizes();
        autoencoder.Box.CheckedChanged += (_, _) => ShowSizes();
        python.Box.Click += async (_, _) => await ToggleAsync(python);
        model.Box.Click += async (_, _) => await ToggleAsync(model);
        python.Box.CheckedChanged += (_, _) => ShowSizes();
        model.Box.CheckedChanged += (_, _) => ShowSizes();
        ShowWork(false);
        Pick(folderGiven ?? Game.Find());
        ActiveControl = main;
    }

    // ---- what is there -----------------------------------------------------------------------------------------------------

    private void Pick(string? dir)
    {
        game = dir != null && Game.IsGame(dir) ? Path.GetFullPath(dir) : null;
        folder.Text = game ?? dir ?? "";
        now = game != null ? Game.Look(game) : null;
        here = Here.Nothing;
        python.Box.Checked = HasPython;
        model.Box.Checked = HasModel;
        // A first installation comes with both add-ons; later the boxes show what is there.
        bool first = now == null || !now.Model;
        terrainSr.Box.Checked = first || now!.TerrainSr;
        autoencoder.Box.Checked = first || now!.Autoencoder;
        ShowState();
        if (game != null) _ = SearchAsync();
    }

    private Here here = Here.Nothing;
    private readonly List<string> shown = new();      // folders the player pointed at
    private CancellationTokenSource? searching;

    private bool HasPython => now is { Python: true, Libraries: true };
    private bool HasModel => now?.Model == true;
    private bool FoundPython => here.Python != null || here.Libraries.Count > 0;
    private bool FoundModel => here.Finished != null || here.Files.Keys.Any(k => k.StartsWith("export/") && k.EndsWith(".onnx"));

    // What this computer already has. The install button waits for it: a few seconds against gigabytes.
    private async Task SearchAsync()
    {
        searching?.Cancel();
        var mine = searching = new CancellationTokenSource();
        string there = game!;
        string[] extra = shown.ToArray();
        main.Enabled = false;
        ShowSizes();
        Here found = Here.Nothing;
        try { found = await Task.Run(() => Finder.Search(there, extra, mine.Token)); }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException) { }
        if (searching != mine) return;   // another folder was chosen meanwhile
        searching = null;
        here = found;
        python.Box.Checked = HasPython || FoundPython;
        model.Box.Checked = HasModel || FoundModel;
        main.Enabled = game != null && working == null;
        ShowSizes();
    }

    // The player's own ticks. Ticking what was not found asks where it is and looks there.
    private async Task ToggleAsync(Have have)
    {
        bool Found() => have == python ? HasPython || FoundPython : HasModel || FoundModel;
        if (working == null && searching == null && have.Box.Checked && !Found())
        {
            have.Box.Checked = false;
            using var dialog = new FolderBrowserDialog
            {
                Description = have == python ? "Choose a folder with Python 3.11, or another copy of the game with this mod" : "Choose a folder with the terrain model's files, or another copy of the game with this mod",
                UseDescriptionForTitle = true, ShowNewFolderButton = false,
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            shown.Add(dialog.SelectedPath);
            await SearchAsync();
            if (!Found())
                MessageBox.Show(this, have == python ? "There is no 64-bit Python 3.11 in that folder, nor a copy of this mod's." :
                    "The terrain model is not in that folder: base_model.onnx, coarse_model.onnx and decoder_model.onnx, complete.", base.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        ShowSizes();
    }

    // The add-ons' files are used wherever they are: they are small and checked.
    private Reuse Sources()
    {
        bool usePython = python.Box.Checked, useModel = model.Box.Checked;
        var none = Here.Nothing;
        return new Reuse(new Here(usePython ? here.Python : null, usePython ? here.Libraries : none.Libraries, useModel ? here.Finished : null,
                here.Files.Where(f => useModel || !f.Key.StartsWith("export/")).ToDictionary(f => f.Key, f => f.Value)),
            FreshPython: HasPython && !usePython, FreshModel: HasModel && !useModel);
    }

    private void ShowState()
    {
        string keeps = " Your worlds and settings stay.";
        if (now?.GroundChanges == true && now.Worlds) keeps = " Worlds and settings stay, but the new version makes the ground again, so places can look different.";
        (string text, Color colour, string button) = now switch
        {
            null when folder.Text.Length > 0 => ("This is not a SimplePlanes 2 folder: choose the one with \"SimplePlanes 2.exe\".", Warn, "Install"),
            null => ("SimplePlanes 2 was not found through Steam: choose its folder.", Warn, "Install"),
            { State: Found.Older } => ($"Version {now.Version} is installed. This updates it to {Payload.Version}.{keeps}", Good, "Update"),
            { State: Found.Same } => ("This version is already installed. You can change the add-ons, or repair it.", Good, "Apply"),
            { State: Found.Newer } => ($"A newer version ({now.Version}) is installed. This would go back to {Payload.Version}.", Warn, "Go back"),
            { State: Found.Unfinished } => ("An unfinished installation is here. It goes on where it stopped.", Warn, "Continue"),
            _ => ("Ready to install. Other mods are not touched.", Soft, "Install"),
        };
        if (now?.DeveloperCopy == true) text += @" The DLL in BepInEx\scripts is left as it is.";
        status.Text = text;
        status.ForeColor = colour;
        main.Text = button;
        main.Enabled = game != null && searching == null;
        remove.Visible = now != null && now.State != Found.Nothing;
        ShowSizes();
    }

    private void ShowSizes()
    {
        terrainSr.Removing = now?.TerrainSr == true;
        autoencoder.Removing = now?.Autoencoder == true;
        const string ask = "Not found, so it will be downloaded. If you have it, tick this and show the folder.";
        bool look = searching != null;
        int libraries = here.Libraries.Count, all = Finder.Libraries.Length, get = Finder.Weights.Count(w => w.Set == "export"), have = here.Files.Keys.Count(k => k.StartsWith("export/"));
        python.Say(HasPython, look, HasPython || FoundPython, HasPython ? "Installed: this step is skipped." : look ? "Looking for it on this computer..." :
            !FoundPython ? ask : $"Found{(here.Python != null ? ": Python" : "")}{(libraries > 0 ? $"{(here.Python != null ? " and" : ":")} {(libraries == all ? "all" : libraries + " of " + all)} libraries" : "")}. " +
            (here.Python != null && libraries == all ? "Nothing to download." : "Only the rest is downloaded."));
        model.Say(HasModel, look, HasModel || FoundModel, HasModel ? "Installed: this step is skipped." : look ? "Looking for it on this computer..." :
            !FoundModel ? ask : here.Finished != null ? "Found, ready to use: " + here.Finished : have == get ? "Found: all its files. Nothing to download." : $"Found: {have} of its {get} files. Only the rest is downloaded.");
        (int mb, double free, double stays) = Engine.Sizes(now, new Options(terrainSr.Box.Checked, autoencoder.Box.Checked), Sources());
        sizes.Text = look ? "" : (mb == 0 ? "Nothing to download." : $"Download: {(mb >= 1000 ? $"{mb / 1000.0:0.0} GB" : $"{mb} MB")}. Needs {free:0.#} GB free while installing.") +
                     $" Uses about {stays:0.0} GB in the end.";
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose the SimplePlanes 2 folder", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (game != null) dialog.InitialDirectory = game;
        if (dialog.ShowDialog(this) == DialogResult.OK) Pick(dialog.SelectedPath);
    }

    // ---- the work ----------------------------------------------------------------------------------------------------------

    private async Task InstallAsync()
    {
        if (game == null) return;
        if (now?.State == Found.Newer && !Ask($"Replace version {now.Version} with the older {Payload.Version}?")) return;
        var options = new Options(terrainSr.Box.Checked, autoencoder.Box.Checked);
        string there = game;
        Reuse reuse = Sources();
        await WorkAsync((engine, stop) => engine.InstallAsync(there, options, reuse, stop),
            "Done. Start the game, then FLY > WORLDS > New world. A new world takes one to three minutes to make its first area.");
    }

    private async Task UninstallAsync()
    {
        if (game == null || !Ask("Remove the mod and its generator?\n\nYour worlds, BepInEx and other mods stay.")) return;
        string there = game;
        await WorkAsync((engine, _) => { engine.Uninstall(there); return Task.CompletedTask; }, "Removed. Your worlds are still in BepInEx\\TerrainDiffusion\\worlds.");
    }

    private bool Ask(string question) => MessageBox.Show(this, question, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    private async Task WorkAsync(Func<Engine, CancellationToken, Task> work, string success)
    {
        working = new CancellationTokenSource();
        ShowWork(true);
        string end;
        Color colour = Good;
        using (var log = new LogFile())
        {
            var engine = new Engine
            {
                Log = log.Write,
                Step = s => { log.Write("== " + s); Later(() => { step.Text = s; detail.Text = ""; }); },
                Detail = s => Later(() => detail.Text = s),
                Progress = p => Later(() => bar.Value = Math.Clamp((int)(p * 1000), 0, 1000)),
            };
            try
            {
                CancellationToken stop = working.Token;
                await Task.Run(() => work(engine, stop));
                end = success;
            }
            catch (OperationCanceledException)
            {
                log.Write("cancelled");
                (end, colour) = ("Cancelled. Run it again to go on where it stopped.", Warn);
            }
            catch (Exception e)
            {
                log.Write(e.ToString());
                string text = e is SetupException ? e.Message : "Something went wrong: " + e.Message + "\nTo report it, send the file behind the Log link.";
                (end, colour) = (text, Warn);
            }
        }
        working = null;
        if (closeAfter) { Close(); return; }
        ShowWork(false);
        now = Game.Look(game!);
        if (colour == Good)
        {
            terrainSr.Box.Checked = !now.Model || now.TerrainSr;
            autoencoder.Box.Checked = !now.Model || now.Autoencoder;
        }
        python.Box.Checked = HasPython || FoundPython;
        model.Box.Checked = HasModel || FoundModel;
        ShowState();
        status.Text = end;
        status.ForeColor = colour;
    }

    private void Later(Action action)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
    }

    private void ShowWork(bool on)
    {
        step.Visible = bar.Visible = detail.Visible = on;
        sizes.Visible = !on;
        browse.Visible = main.Visible = remove.Visible = !on;
        terrainSr.Box.AutoCheck = autoencoder.Box.AutoCheck = python.Box.AutoCheck = model.Box.AutoCheck = !on;   // a disabled box would have black text
        close.Text = on ? "Cancel" : "Close";
        if (on) { status.Text = "Working. You can use the computer meanwhile, but leave the game closed."; status.ForeColor = Soft; bar.Value = 0; }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (working != null)   // the Close button says Cancel now; the window's X also closes it, once the work has stopped
        {
            e.Cancel = true;
            closeAfter |= ActiveControl != close;
            working.Cancel();
            detail.Text = "Stopping...";
        }
        base.OnFormClosing(e);
    }

    // ---- looks -------------------------------------------------------------------------------------------------------------

    private void Add(Control control)
    {
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.Controls.Add(control, 0, page.RowStyles.Count - 1);   // hidden controls keep their own row
    }

    private static Label Caption(string text, Color colour) => new()
    {
        Text = text, ForeColor = colour, AutoSize = true, MaximumSize = new Size(650, 0), Margin = new Padding(0, 2, 0, 2), UseMnemonic = false,
    };

    private static Label Heading(string text)
    {
        Label label = Caption(text, Ink);
        label.Font = new Font("Segoe UI Semibold", 11f);
        label.Margin = new Padding(0, 14, 0, 2);
        return label;
    }

    private static Button Flat(string text)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, MinimumSize = new Size(96, 32), FlatStyle = FlatStyle.Flat, BackColor = Card, ForeColor = Ink, Margin = new Padding(8, 0, 0, 0), Padding = new Padding(8, 0, 8, 0),
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(0x4A, 0x54, 0x5E);
        return button;
    }

    private static LinkLabel Link(string text, Action open)
    {
        var link = new LinkLabel { Text = text, AutoSize = true, LinkColor = Color.FromArgb(0x7F, 0xB4, 0xF5), ActiveLinkColor = Ink, LinkBehavior = LinkBehavior.HoverUnderline, Margin = new Padding(0, 0, 16, 0) };
        link.LinkClicked += (_, _) => open();
        return link;
    }

    private void ShowText(string title, string text)
    {
        using var window = new Form { Text = title, ClientSize = LogicalToDeviceUnits(new Size(860, 600)), StartPosition = FormStartPosition.CenterParent, BackColor = Back, Icon = Icon, MinimizeBox = false, ShowInTaskbar = false };
        var box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Text = text, BackColor = Back, ForeColor = Ink, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 10f) };
        box.Select(0, 0);
        window.Controls.Add(box);
        window.ShowDialog(this);
    }

    private void OpenLog()
    {
        if (File.Exists(LogFile.FilePath)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{LogFile.FilePath}\""));
        else MessageBox.Show(this, "There is no log yet: it is written while installing.", Text);
    }

    // Something big that may be here already: ticked, it is used; not ticked, it is downloaded.
    private sealed class Have : TableLayoutPanel
    {
        public readonly CheckBox Box;
        private readonly Label status;

        public Have(string name)
        {
            AutoSize = true;
            Dock = DockStyle.Fill;
            Margin = new Padding(0, 2, 0, 2);
            Box = new CheckBox { Text = name, AutoSize = true, Margin = new Padding(0) };
            status = new Label { AutoSize = false, AutoEllipsis = true, Width = 630, Height = 19, Margin = new Padding(18, 0, 0, 0), UseMnemonic = false };
            Controls.Add(Box);
            Controls.Add(status);
        }

        public void Say(bool installed, bool looking, bool there, string text)
        {
            bool again = there && !looking && !Box.Checked;
            status.Text = again ? installed ? "Will be removed and downloaded again." : "Will be downloaded, although it was found on this computer." : text;
            status.ForeColor = again ? Warn : there ? Good : Soft;
        }
    }

    // A box with a tick, what the add-on is, and what it costs.
    private sealed class AddOn : TableLayoutPanel
    {
        public readonly CheckBox Box;
        private readonly Label effect;
        private readonly string effectText, removeText;
        private bool removing;

        public AddOn(string name, string size, string what, string effectText, string removeText)
        {
            this.effectText = effectText;
            this.removeText = removeText;
            AutoSize = true;
            Dock = DockStyle.Fill;
            BackColor = Card;
            Padding = new Padding(12, 8, 12, 8);
            Margin = new Padding(0, 6, 0, 2);
            Box = new CheckBox { Text = $"{name}  ({size})", Checked = true, AutoSize = true, Font = new Font("Segoe UI Semibold", 10f), Margin = new Padding(0) };
            Box.CheckedChanged += (_, _) => Refill();
            Controls.Add(Box);
            Label about = Line(what, Ink);
            effect = Line(effectText, Soft);
            Controls.Add(about);
            Controls.Add(effect);
        }

        // It is installed now, so leaving the box empty takes it out.
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Removing { set { removing = value; Refill(); } }

        private void Refill()
        {
            bool goes = removing && !Box.Checked;
            effect.Text = goes ? removeText : effectText;
            effect.ForeColor = goes ? Warn : Soft;
        }

        private static Label Line(string text, Color colour)
        {
            Label label = Caption(text, colour);
            label.MaximumSize = new Size(605, 0);
            label.Margin = new Padding(18, 2, 0, 0);
            return label;
        }
    }
}
