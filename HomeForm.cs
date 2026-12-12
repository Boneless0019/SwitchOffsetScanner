namespace SwitchOffsetScanner;

/// <summary>
/// The first screen. Each Switch says Working, Needs fixing or Can't reach in
/// plain words, with one Fix my bot button when it needs one. Nothing here
/// shows an address in memory; that all lives under Advanced tools.
/// </summary>
public sealed class HomeForm : Form
{
    private readonly string _settingsPath = AppSettings.DefaultPath;
    private readonly AppSettings _settings;

    private readonly FlowLayoutPanel _cards = new()
    {
        Dock = DockStyle.Fill,
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoScroll = true,
        Padding = new Padding(24, 8, 24, 8),
        BackColor = UiTheme.Ground,
    };

    private readonly Label _botFolder = UiTheme.Paragraph("", 520);
    private readonly Button _checkAll = UiTheme.Secondary("Check all", 120);

    public HomeForm()
    {
        UiTheme.Apply(this);
        Text = "Switch Offset Scanner";
        Width = 760;
        Height = 720;
        MinimumSize = new Size(640, 480);
        StartPosition = FormStartPosition.CenterScreen;

        _settings = AppSettings.Load(_settingsPath);

        var header = UiTheme.Stack();
        header.Padding = new Padding(24, 20, 24, 4);
        header.Controls.Add(UiTheme.Heading("Your Switches"));
        header.Controls.Add(UiTheme.Paragraph(
            "Check whether your bot is ready to run. After a game update, press Fix my bot and follow the steps.", 640));
        var topButtons = UiTheme.Row();
        var add = UiTheme.Primary("Add a Switch", 150);
        add.Click += (_, _) => RunSetup();
        _checkAll.Click += async (_, _) => await CheckAllAsync();
        topButtons.Controls.Add(add);
        topButtons.Controls.Add(_checkAll);
        header.Controls.Add(topButtons);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Padding = new Padding(24, 6, 24, 14),
            BackColor = UiTheme.Panel,
        };
        var changeFolder = UiTheme.Link("Change bot folder");
        changeFolder.LinkClicked += (_, _) => ChangeBotFolder();
        var advanced = UiTheme.Link("Advanced tools");
        advanced.LinkClicked += (_, _) => OpenAdvanced(null);
        footer.Controls.Add(_botFolder);
        footer.Controls.Add(changeFolder);
        footer.Controls.Add(advanced);

        var headerHost = new Panel { Dock = DockStyle.Top, AutoSize = true, BackColor = UiTheme.Ground };
        headerHost.Controls.Add(header);

        Controls.Add(_cards);
        Controls.Add(footer);
        Controls.Add(headerHost);

        Rebuild();

        // First run: go straight into setup rather than show an empty screen.
        Shown += async (_, _) =>
        {
            if (_settings.Switches.Count == 0)
                RunSetup();
            else
                await CheckAllAsync();
        };
    }

    private void Rebuild()
    {
        _botFolder.Text = string.IsNullOrEmpty(_settings.BotFolder)
            ? "Bot folder: not chosen yet."
            : $"Bot folder: {_settings.BotFolder}";

        _cards.SuspendLayout();
        _cards.Controls.Clear();
        if (_settings.Switches.Count == 0)
        {
            _cards.Controls.Add(UiTheme.Paragraph("No Switches yet. Press Add a Switch to set one up. It takes about a minute.", 600));
        }
        foreach (var profile in _settings.Switches)
        {
            var card = new UiSwitchCard(profile);
            card.CheckRequested += CheckAsync;
            card.FixRequested += c => RunFix(c);
            card.RemoveRequested += Remove;
            _cards.Controls.Add(card);
        }
        _cards.ResumeLayout();
        _checkAll.Visible = _settings.Switches.Count > 1;
    }

    private async Task CheckAllAsync()
    {
        foreach (var card in _cards.Controls.OfType<UiSwitchCard>().ToList())
            await CheckAsync(card);
    }

    private async Task CheckAsync(UiSwitchCard card)
    {
        var profile = card.Profile;
        try
        {
            var progress = new Progress<string>(card.ShowBusy);
            var report = await Task.Run(() => BotCheck.RunAsync(
                profile.Ip, profile.Port, _settings.BotFolder, profile.OffsetsPath, progress, CancellationToken.None));
            profile.Remember(report, DateTime.Now);
            SaveSettings();
            card.Show(report);
        }
        catch (Exception ex)
        {
            card.Show(SwitchReport.Problem(SwitchState.CantReach, "Can't reach", $"Something went wrong while checking: {ex.Message}"));
        }
    }

    private void RunSetup()
    {
        using var setup = new SetupWizardForm(_settings.BotFolder, _settings.Switches.Count + 1);
        if (setup.ShowDialog(this) != DialogResult.OK || setup.Result is null)
            return;

        if (!string.IsNullOrEmpty(setup.BotFolder))
            _settings.BotFolder = setup.BotFolder;
        _settings.Switches.RemoveAll(s => s.Ip == setup.Result.Ip && s.Port == setup.Result.Port);
        _settings.Switches.Add(setup.Result);
        SaveSettings();
        Rebuild();

        var card = _cards.Controls.OfType<UiSwitchCard>().FirstOrDefault(c => c.Profile == setup.Result);
        if (card is not null)
            _ = CheckAsync(card);
    }

    private void RunFix(UiSwitchCard card)
    {
        using var fix = new FixWizardForm(card.Profile, _settings.BotFolder);
        fix.ShowDialog(this);
        if (fix.LatestReport is { } report)
        {
            card.Profile.Remember(report, DateTime.Now);
            SaveSettings();
            card.Show(report);
        }
        if (fix.WantsAdvanced)
            OpenAdvanced(card.Profile);
    }

    private void Remove(UiSwitchCard card)
    {
        var answer = MessageBox.Show(this,
            $"Remove {card.Profile.Name} from this list? This doesn't change anything on the Switch or in your bot.",
            "Remove Switch", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
            return;
        _settings.Switches.Remove(card.Profile);
        SaveSettings();
        Rebuild();
    }

    private void ChangeBotFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Pick the folder your bot (SysBot.NET) is in",
            UseDescriptionForTitle = true,
            InitialDirectory = _settings.BotFolder ?? "",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        if (!OffsetFile.Discover(dialog.SelectedPath).Any())
        {
            MessageBox.Show(this,
                "That folder doesn't look like a bot folder: it has no PokeDataOffsets files in it. Pick the folder you downloaded SysBot.NET into.",
                "Not a bot folder", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _settings.BotFolder = dialog.SelectedPath;
        SaveSettings();
        Rebuild();
    }

    private void OpenAdvanced(SwitchProfile? profile)
    {
        var offsets = profile?.LastReport?.Offsets?.Path ?? profile?.OffsetsPath;
        var form = new AdvancedForm(profile?.Ip, offsets);
        form.Show(this);
    }

    private void SaveSettings()
    {
        try { _settings.Save(_settingsPath); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't save your settings: {ex.Message}", "Settings not saved",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
