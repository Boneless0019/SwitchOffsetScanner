namespace SwitchOffsetScanner;

/// <summary>
/// Guided first-time setup: finds the Switch on the network by itself, finds
/// the bot's folder by itself, and explains anything that stops either in
/// plain words. Typing an address is the fallback, not the first step.
/// </summary>
public sealed class SetupWizardForm : Form
{
    public SwitchProfile? Result { get; private set; }
    public string? BotFolder { get; private set; }

    private readonly int _number;
    private readonly Panel _page = new() { Dock = DockStyle.Fill, Padding = new Padding(28, 22, 28, 10), AutoScroll = true };
    private readonly FlowLayoutPanel _nav = new()
    {
        Dock = DockStyle.Bottom,
        FlowDirection = FlowDirection.RightToLeft,
        Height = 62,
        Padding = new Padding(20, 12, 20, 10),
        BackColor = UiTheme.Panel,
    };
    private readonly Button _next = UiTheme.Primary("Next", 150);
    private readonly Button _back = UiTheme.Secondary("Back", 100);

    private FoundSwitch? _chosen;
    private CancellationTokenSource? _scan;
    private Action? _onNext;
    private Action? _onBack;

    public SetupWizardForm(string? botFolder, int number)
    {
        UiTheme.Apply(this);
        Text = "Set up a Switch";
        Width = 720;
        Height = 600;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;

        BotFolder = botFolder;
        _number = number;

        _next.Click += (_, _) => _onNext?.Invoke();
        _back.Click += (_, _) => _onBack?.Invoke();
        _nav.Controls.Add(_next);
        _nav.Controls.Add(_back);

        Controls.Add(_page);
        Controls.Add(_nav);

        FormClosing += (_, _) => _scan?.Cancel();
        ShowWelcome();
    }

    private void SetPage(Control content, string nextText, Action? onNext, Action? onBack)
    {
        _page.Controls.Clear();
        _page.Controls.Add(content);
        _next.Text = nextText;
        _next.Enabled = onNext is not null;
        _onNext = onNext;
        _onBack = onBack;
        _back.Visible = onBack is not null;
    }

    // ---- 1. Before you start ---------------------------------------------

    private void ShowWelcome()
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Let's find your Switch"));
        s.Controls.Add(UiTheme.Paragraph("Get these ready first. It's the same setup your bot already uses.", 620));
        s.Controls.Add(Step("1", "Turn on the Switch and start it the way you do for your bot (custom firmware with sys-botbase)."));
        s.Controls.Add(Step("2", "Connect the Switch to the same Wi-Fi as this PC."));
        s.Controls.Add(Step("3", "Open your Pokémon game."));
        s.Controls.Add(UiTheme.Paragraph("Your bot can stay running. This only looks, it doesn't change anything.", 620));
        SetPage(s, "Find my Switch", ShowFinding, null);
    }

    private static Control Step(string number, string text)
    {
        var row = UiTheme.Row();
        row.Margin = new Padding(0, 4, 0, 4);
        row.Controls.Add(new Label { Text = number, Font = UiTheme.Strong, ForeColor = UiTheme.Accent, AutoSize = true, Margin = new Padding(0, 0, 10, 0) });
        row.Controls.Add(UiTheme.Paragraph(text, 560, UiTheme.Text));
        return row;
    }

    // ---- 2. Find the Switch ----------------------------------------------

    private void ShowFinding()
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Looking for your Switch…"));
        var status = UiTheme.Paragraph("Searching this PC's network.", 620);
        var bar = new ProgressBar { Width = 600, Height = 14, Margin = new Padding(0, 4, 0, 12) };
        var list = new ListBox
        {
            Width = 620,
            Height = 150,
            BackColor = UiTheme.Panel,
            ForeColor = UiTheme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Font = UiTheme.Body,
            Visible = false,
        };
        var problem = UiTheme.Paragraph("", 620, UiTheme.Unsure);
        problem.Visible = false;

        var manualRow = UiTheme.Row();
        var manual = new TextBox { Width = 180, Font = UiTheme.Body, PlaceholderText = "e.g. 192.168.1.42" };
        var tryManual = UiTheme.Secondary("Check this address", 170);
        manualRow.Controls.Add(manual);
        manualRow.Controls.Add(tryManual);
        var help = UiTheme.Link("Where do I find my Switch's address?");
        help.LinkClicked += (_, _) => MessageBox.Show(this,
            "On the Switch, open System Settings, then Internet, then Connection Status. The line called IP Address is the one to type here, for example 192.168.1.42.",
            "Finding the address", MessageBoxButtons.OK, MessageBoxIcon.Information);
        var again = UiTheme.Link("Search again");
        again.LinkClicked += (_, _) => ShowFinding();
        var links = UiTheme.Row();
        links.Controls.Add(help);
        links.Controls.Add(again);

        s.Controls.Add(status);
        s.Controls.Add(bar);
        s.Controls.Add(list);
        s.Controls.Add(problem);
        s.Controls.Add(UiTheme.Paragraph("Or type its address:", 620, UiTheme.Text));
        s.Controls.Add(manualRow);
        s.Controls.Add(links);

        SetPage(s, "Next", null, ShowWelcome);
        _chosen = null;

        var found = new List<FoundSwitch>();
        list.SelectedIndexChanged += (_, _) =>
        {
            _chosen = list.SelectedIndex >= 0 ? found[list.SelectedIndex] : null;
            ShowChoice(_chosen, problem);
        };

        tryManual.Click += async (_, _) =>
        {
            tryManual.Enabled = false;
            problem.Visible = true;
            problem.ForeColor = UiTheme.Muted;
            problem.Text = $"Checking {manual.Text.Trim()}…";
            var result = await Discovery.ProbeAsync(manual.Text, Discovery.DefaultPort, CancellationToken.None);
            tryManual.Enabled = true;
            _chosen = result;
            ShowChoice(result, problem);
        };

        _ = ScanAsync(status, bar, list, problem, found);
    }

    private async Task ScanAsync(Label status, ProgressBar bar, ListBox list, Label problem, List<FoundSwitch> found)
    {
        _scan?.Cancel();
        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        try
        {
            var addresses = await Task.Run(Discovery.LocalAddresses, token);
            if (addresses.Count == 0)
            {
                status.Text = "This PC isn't connected to a network I can search. Connect it to the same Wi-Fi as the Switch, or type the Switch's address below.";
                bar.Visible = false;
                return;
            }

            bar.Maximum = addresses.Count;
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                if (IsDisposed) return;
                bar.Value = Math.Min(p.Done, bar.Maximum);
                status.Text = $"Searching this PC's network… {p.Done} of {p.Total} addresses checked.";
            });
            var results = await Task.Run(() => Discovery.ScanAsync(addresses, Discovery.DefaultPort, progress, token), token);
            if (IsDisposed) return;

            bar.Visible = false;
            found.AddRange(results);
            if (found.Count == 0)
            {
                status.Text = "I couldn't find a Switch running sys-botbase on this network.";
                problem.Visible = true;
                problem.Text = "Check the Switch is awake, started with custom firmware, and on the same Wi-Fi as this PC. Some routers keep devices apart (a \"guest\" network does this). You can also type the address below.";
                return;
            }

            status.Text = found.Count == 1 ? "Found 1 Switch. Select it to continue." : $"Found {found.Count} Switches. Select the one to set up.";
            list.Visible = true;
            foreach (var f in found)
                list.Items.Add($"{f.Ip}    {f.Summary}");
            if (found.Count == 1)
                list.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            status.Text = $"The search stopped: {ex.Message}. You can type the address below instead.";
            bar.Visible = false;
        }
    }

    private void ShowChoice(FoundSwitch? choice, Label problem)
    {
        if (choice is null)
        {
            problem.Visible = false;
            _next.Enabled = false;
            return;
        }

        problem.Visible = true;
        if (!choice.Usable)
        {
            problem.ForeColor = UiTheme.Unsure;
            problem.Text = choice.Problem;
            _next.Enabled = false;
            return;
        }

        problem.ForeColor = UiTheme.Good;
        problem.Text = choice.Info is { GameRunning: false }
            ? $"Found the Switch at {choice.Ip}. No game is open right now, which is fine for setup."
            : $"Found the Switch at {choice.Ip}. {choice.Summary}.";
        _next.Enabled = true;
        _onNext = ShowBotFolder;
    }

    // ---- 3. Find the bot -------------------------------------------------

    private void ShowBotFolder()
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Where's your bot?"));
        var info = UiTheme.Paragraph("", 620, UiTheme.Text);
        var games = UiTheme.Paragraph("", 620);
        var browse = UiTheme.Secondary("Pick a different folder", 200);
        var build = UiTheme.Paragraph("", 620);
        var download = UiTheme.Link("Open the .NET download page");
        download.Visible = false;
        download.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BotBuilder.SdkDownloadUrl) { UseShellExecute = true }); }
            catch { /* the address is on screen */ }
        };
        s.Controls.Add(info);
        s.Controls.Add(games);
        s.Controls.Add(browse);
        s.Controls.Add(build);
        s.Controls.Add(download);
        var sdkCheck = 0;

        // Fix my bot can rebuild and restart the bot, which needs the .NET SDK.
        // Missing it doesn't stop setup: it only means rebuilding by hand.
        async void CheckBuild(string folder)
        {
            try
            {
                var mine = ++sdkCheck;
                build.ForeColor = UiTheme.Muted;
                build.Text = "Checking this PC can rebuild your bot…";
                download.Visible = false;
                var project = await Task.Run(() => BotBuilder.FindProject(folder));
                if (project is null)
                {
                    if (mine == sdkCheck) build.Text = "";
                    return;
                }
                var sdk = await BotBuilder.CheckSdkAsync(project, CancellationToken.None);
                if (mine != sdkCheck || IsDisposed) return;
                build.Text = sdk.Message;
                build.ForeColor = sdk.Ready ? UiTheme.Muted : UiTheme.Unsure;
                download.Visible = !sdk.Ready;
            }
            catch
            {
                // Only a hint; setup goes on without it.
                if (!IsDisposed) build.Text = "";
            }
        }

        void Describe(string? folder)
        {
            if (folder is null)
            {
                info.Text = "I couldn't find your bot on its own. Pick the folder you downloaded SysBot.NET (or your copy of it) into.";
                games.Text = "";
                _next.Enabled = false;
                return;
            }

            var files = OffsetFile.Discover(folder).Select(System.IO.Path.GetFileNameWithoutExtension).Distinct().ToList();
            var names = GameCatalog.All
                .Where(g => files.Contains(g.OffsetsClass))
                .Select(g => g.Name.Replace("Pokémon ", ""))
                .Distinct()
                .ToList();
            info.Text = $"Using your bot in {folder}";
            games.Text = names.Count > 0 ? $"It has settings for: {string.Join(", ", names)}." : "";

            if (_chosen?.Info?.Game is { } game && OffsetSet.FindForGame(folder, game.TitleId) is null)
            {
                games.ForeColor = UiTheme.Unsure;
                games.Text += $" It has nothing for {game.Name}, which the Switch is running. Pick another folder if you have one.";
            }
            BotFolder = folder;
            _next.Enabled = true;
            CheckBuild(folder);
        }

        browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Pick the folder your bot (SysBot.NET) is in",
                UseDescriptionForTitle = true,
                InitialDirectory = BotFolder ?? "",
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (!OffsetFile.Discover(dialog.SelectedPath).Any())
            {
                info.Text = "That folder has no bot settings files in it (they're called PokeDataOffsets). Pick the folder SysBot.NET is in.";
                return;
            }
            Describe(dialog.SelectedPath);
        };

        SetPage(s, "Next", ShowName, ShowFinding);
        Describe(BotFolder is not null && OffsetFile.Discover(BotFolder).Any() ? BotFolder : GuessBotFolder());
    }

    /// <summary>Prefers a folder that has the running game's file, then any bot folder.</summary>
    private string? GuessBotFolder()
    {
        var candidates = OffsetSet.LikelyBotFolders().Where(f => OffsetFile.Discover(f).Any()).ToList();
        var title = _chosen?.Info?.TitleId;
        return candidates.FirstOrDefault(f => OffsetSet.FindForGame(f, title) is not null) ?? candidates.FirstOrDefault();
    }

    // ---- 4. Name it ------------------------------------------------------

    private void ShowName()
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Give this Switch a name"));
        s.Controls.Add(UiTheme.Paragraph("Anything that helps you tell your Switches apart, like \"Trade bot\" or \"Living room\".", 620));
        var name = new TextBox { Width = 300, Font = UiTheme.Body, Text = $"Switch {_number}" };
        s.Controls.Add(name);
        s.Controls.Add(UiTheme.Paragraph("When you press Finish, I'll check your bot straight away.", 620));

        SetPage(s, "Finish", () =>
        {
            Result = new SwitchProfile
            {
                Name = string.IsNullOrWhiteSpace(name.Text) ? $"Switch {_number}" : name.Text.Trim(),
                Ip = _chosen!.Ip,
                Port = _chosen.Port,
            };
            DialogResult = DialogResult.OK;
            Close();
        }, ShowBotFolder);
    }
}
