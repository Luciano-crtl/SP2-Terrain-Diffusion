using System.Diagnostics;

namespace TerrainSetup;

// The title and the buttons stay in place; what is between them scrolls. The window can have any size, and Ctrl with +, -, 0 or the wheel
// zooms. All sizes are kept for 100% and set again for the screen's scaling times the zoom (Rescale).
public sealed class MainForm : Form, IMessageFilter
{
    private static readonly Color Back = Color.FromArgb(0x1B, 0x1F, 0x24), Card = Color.FromArgb(0x26, 0x2C, 0x33), Ink = Color.FromArgb(0xE9, 0xED, 0xF1),
        Soft = Color.FromArgb(0xA9, 0xB4, 0xBF), Accent = Color.FromArgb(0x2B, 0x7D, 0xE0), Good = Color.FromArgb(0x6F, 0xCF, 0x97), Warn = Color.FromArgb(0xF2, 0xB8, 0x5C);

    private readonly TableLayoutPanel head = Column(new Padding(24, 14, 24, 8)), page = Column(new Padding(24, 0, 24, 10)), foot = Column(new Padding(24, 8, 24, 14));
    private readonly Panel body = new() { Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0) };
    private readonly TableLayoutPanel bottom = new() { ColumnCount = 2, RowCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly FlowLayoutPanel links = new() { AutoSize = true, Margin = new Padding(0, 8, 0, 7), WrapContents = false }, buttons = new() { AutoSize = true, Margin = new Padding(0), WrapContents = false, Anchor = AnchorStyles.Top | AnchorStyles.Right };
    private readonly LinkLabel zoomed;
    private readonly TextBox folder = new() { ReadOnly = true, TabStop = false, BorderStyle = BorderStyle.FixedSingle, BackColor = Card, ForeColor = Ink, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 8, 0) };
    private readonly Button browse = Flat("Browse...");
    private readonly Label status = Caption("", Soft);
    private readonly AddOn terrainSr, autoencoder;
    private readonly Have python = new("Python and the libraries (420 MB)"), model = new("Terrain model: the weights from Hugging Face (2.3 GB)");
    private readonly Label sizes = Caption("", Soft);
    private readonly Label result = Caption("", Soft);   // how the work ended
    private readonly Label step = Caption("", Ink), detail = Caption("", Soft);
    private readonly ProgressBar bar = new() { Dock = DockStyle.Fill, Height = 14, Maximum = 1000, Margin = new Padding(0, 4, 0, 4) };
    private readonly Button main = Flat("Install"), remove = Flat("Uninstall"), close = Flat("Close");

    private string? game;
    private Installed? now;
    private CancellationTokenSource? working;
    private bool closeAfter, cancelled;

    public MainForm(string? folderGiven)
    {
        Text = "SP2 Terrain Diffusion Setup";
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Back;
        ForeColor = Ink;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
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
        Add(head, title);
        Add(head, Caption($"Endless generated worlds for SimplePlanes 2. Version {Payload.Version} (beta)", Soft));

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

        links.Controls.Add(Link("Read me", () => ShowText("Read me", Payload.Text("README.txt"))));
        links.Controls.Add(Link("Credits and licences", () => ShowText("Credits and licences", Payload.Text("THIRD_PARTY.txt"))));
        links.Controls.Add(Link("Log", OpenLog));
        zoomed = Link("100%", () => Zoom(0));
        links.Controls.Add(zoomed);
        new ToolTip().SetToolTip(zoomed, "Zoom: Ctrl and +, - or the mouse wheel. Click, or Ctrl and 0: 100%.");
        main.BackColor = Accent;
        main.FlatAppearance.BorderColor = Accent;
        main.Font = new Font(Font, FontStyle.Bold);
        buttons.Controls.AddRange(new Control[] { remove, close, main });
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(links, 0, 0);
        bottom.Controls.Add(buttons, 1, 0);
        Add(foot, result);
        Add(foot, sizes);
        Add(foot, step);
        Add(foot, bar);
        Add(foot, detail);
        Add(foot, bottom);

        page.Dock = DockStyle.Top;
        body.Controls.Add(page);
        var all = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0) };
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        all.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        all.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        all.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        all.Controls.Add(head, 0, 0);
        all.Controls.Add(body, 0, 1);
        all.Controls.Add(foot, 0, 2);
        Controls.Add(all);
        AcceptButton = main;

        browse.Click += (_, _) => Browse();
        main.Click += async (_, _) => await InstallAsync();
        remove.Click += async (_, _) => await UninstallAsync();
        close.Click += (_, _) => { if (working != null) cancelled = true; Close(); };
        terrainSr.Box.CheckedChanged += (_, _) => ShowSizes();
        autoencoder.Box.CheckedChanged += (_, _) => ShowSizes();
        python.Box.Click += async (_, _) => await ToggleAsync(python);
        model.Box.Click += async (_, _) => await ToggleAsync(model);
        python.Box.CheckedChanged += (_, _) => ShowSizes();
        model.Box.CheckedChanged += (_, _) => ShowSizes();
        ShowWork(false);
        Pick(folderGiven ?? Game.Find());
        ActiveControl = main;

        Remember(this);
        Rescale();
        Rectangle screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min((int)(720 * DeviceDpi / 96f), screen.Width * 95 / 100), Math.Min((int)(780 * DeviceDpi / 96f), screen.Height * 95 / 100));
        Location = new Point(screen.X + (screen.Width - Width) / 2, screen.Y + (screen.Height - Height) / 2);
        Wrap();
        ClientSizeChanged += (_, _) => Wrap();
        Application.AddMessageFilter(this);
    }

    // ---- size and zoom -----------------------------------------------------------------------------------------------------

    private static readonly float[] Zooms = { 0.6f, 0.7f, 0.8f, 0.9f, 1f, 1.1f, 1.25f, 1.5f, 1.75f, 2f };
    private int zoom = 4;

    private sealed record Sizes(string Face, float Points, FontStyle Style, Padding Margin, Padding Padding, Size Smallest, int Height);
    private readonly Dictionary<Control, Sizes> at100 = new();
    private List<Font> fonts = new();

    private void Remember(Control c)
    {
        at100[c] = new Sizes(c.Font.Name, c.Font.SizeInPoints, c.Font.Style, c.Margin, c.Padding, c.MinimumSize, c.Height);
        foreach (Control child in c.Controls) Remember(child);
    }

    private void Zoom(int by)
    {
        int next = by == 0 ? 4 : Math.Clamp(zoom + by, 0, Zooms.Length - 1);
        if (next == zoom) return;
        zoom = next;
        Rescale();
    }

    private void Rescale()
    {
        float k = DeviceDpi / 96f * Zooms[zoom];
        int Px(int v) => (int)MathF.Round(v * k);
        Padding Around(Padding p) => new(Px(p.Left), Px(p.Top), Px(p.Right), Px(p.Bottom));
        var made = new Dictionary<(string, float, FontStyle), Font>();
        SuspendLayout();
        foreach ((Control c, Sizes s) in at100)
        {
            if (!made.TryGetValue((s.Face, s.Points, s.Style), out Font? font))
                made[(s.Face, s.Points, s.Style)] = font = new Font(s.Face, Math.Max(6f, s.Points * 96f / 72f * k), s.Style, GraphicsUnit.Pixel);
            c.Font = font;
            if (c == this) continue;
            c.Margin = Around(s.Margin);
            c.Padding = Around(s.Padding);
            if (c is Button) c.MinimumSize = new Size(Px(s.Smallest.Width), Px(s.Smallest.Height));
            if (c == bar) c.Height = Px(s.Height);
        }
        zoomed.Text = $"{Zooms[zoom] * 100:0}%";
        ResumeLayout(true);
        foreach (Font old in fonts) old.Dispose();
        fonts = made.Values.ToList();
        Rectangle screen = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min((int)(420 * DeviceDpi / 96f), screen.Width), Math.Min((int)(340 * DeviceDpi / 96f), screen.Height));
        Wrap();
    }

    // Texts as wide as the window lets them be; the links above the buttons where both do not fit side by side.
    private void Wrap()
    {
        if (WindowState == FormWindowState.Minimized || ClientSize.Width < 50) return;
        SuspendLayout();
        Fit(head, ClientSize.Width);
        Fit(page, ClientSize.Width - SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi));
        Fit(foot, ClientSize.Width);
        bool narrow = links.PreferredSize.Width + buttons.PreferredSize.Width + links.Margin.Horizontal > ClientSize.Width - foot.Padding.Horizontal;
        bottom.SetColumnSpan(links, narrow ? 2 : 1);
        bottom.SetCellPosition(buttons, new TableLayoutPanelCellPosition(1, narrow ? 1 : 0));
        ResumeLayout(true);
    }

    private static void Fit(Control parent, int width)
    {
        width -= parent.Padding.Horizontal;
        foreach (Control c in parent.Controls)
        {
            int room = Math.Max(40, width - c.Margin.Horizontal);
            if (c is LinkLabel or Button) continue;
            if (c is Label or CheckBox) c.MaximumSize = new Size(room, 0);
            else if (c is TableLayoutPanel) Fit(c, room);
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        BeginInvoke(Rescale);   // after Windows Forms has told all controls
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        switch (keys & ~Keys.Shift)
        {
            case Keys.Control | Keys.Oemplus or Keys.Control | Keys.Add: Zoom(1); return true;
            case Keys.Control | Keys.OemMinus or Keys.Control | Keys.Subtract: Zoom(-1); return true;
            case Keys.Control | Keys.D0 or Keys.Control | Keys.NumPad0: Zoom(0); return true;
            case Keys.PageDown: Scroll(1); return true;
            case Keys.PageUp: Scroll(-1); return true;
        }
        return base.ProcessCmdKey(ref msg, keys);
    }

    private new void Scroll(int pages) => body.AutoScrollPosition = new Point(0, -body.AutoScrollPosition.Y + pages * body.ClientSize.Height * 3 / 4);

    // Ctrl and the wheel, over any part of the window.
    public bool PreFilterMessage(ref Message m)
    {
        const int wheel = 0x020A;
        if (m.Msg != wheel || ((long)m.WParam & 0x0008) == 0 || ActiveForm is { } other && other != this) return false;
        Zoom((short)((long)m.WParam >> 16) > 0 ? 1 : -1);
        return true;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Application.RemoveMessageFilter(this);
        base.OnFormClosed(e);
    }

    // ---- what is there -----------------------------------------------------------------------------------------------------

    private void Pick(string? dir)
    {
        result.Visible = false;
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
        result.Text = end;
        result.ForeColor = colour;
        result.Visible = true;
        // The button comes up where Cancel was: a double click there must not start it all again.
        bool ready = main.Enabled;
        main.Enabled = false;
        await Task.Delay(1000);
        if (working == null && searching == null) main.Enabled = ready;
    }

    private void Later(Action action)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
    }

    private void ShowWork(bool on)
    {
        if (on) ActiveControl = close;   // the focus would jump from the hidden button into the scrolling part
        step.Visible = bar.Visible = detail.Visible = on;
        sizes.Visible = !on;
        result.Visible = false;
        browse.Visible = main.Visible = remove.Visible = !on;
        terrainSr.Box.AutoCheck = autoencoder.Box.AutoCheck = python.Box.AutoCheck = model.Box.AutoCheck = !on;   // a disabled box would have black text
        close.Text = on ? "Cancel" : "Close";
        if (!on) ActiveControl = close;
        if (on) { result.Text = "Working. You can use the computer meanwhile, but leave the game closed."; result.ForeColor = Soft; result.Visible = true; bar.Value = 0; }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (working != null)   // the Close button says Cancel now; the window's X also closes it, once the work has stopped
        {
            e.Cancel = true;
            closeAfter |= !cancelled;
            cancelled = false;
            working.Cancel();
            detail.Text = "Stopping...";
        }
        base.OnFormClosing(e);
    }

    // ---- looks -------------------------------------------------------------------------------------------------------------

    private static TableLayoutPanel Column(Padding padding)
    {
        var column = new TableLayoutPanel { ColumnCount = 1, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = padding, Margin = new Padding(0) };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return column;
    }

    private void Add(Control control) => Add(page, control);

    private static void Add(TableLayoutPanel to, Control control)
    {
        to.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        to.Controls.Add(control, 0, to.RowStyles.Count - 1);   // hidden controls keep their own row
    }

    private static Label Caption(string text, Color colour) => new()
    {
        Text = text, ForeColor = colour, AutoSize = true, Margin = new Padding(0, 2, 0, 2), UseMnemonic = false,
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
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(96, 32), FlatStyle = FlatStyle.Flat, BackColor = Card, ForeColor = Ink, Margin = new Padding(8, 0, 0, 0), Padding = new Padding(8, 0, 8, 0),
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
            status = new Label { AutoSize = true, Margin = new Padding(18, 0, 0, 0), UseMnemonic = false };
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
            label.Margin = new Padding(18, 2, 0, 0);
            return label;
        }
    }
}
