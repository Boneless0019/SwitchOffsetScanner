namespace SwitchOffsetScanner;

/// <summary>
/// Fix my bot: one guided run that finds what moved, tests the answer on the
/// Switch, and saves it with a backup. It can't restart the bot itself (the bot
/// is a separate program that has to be rebuilt to pick up the change), so the
/// last page says exactly how to do that.
/// </summary>
public sealed class FixWizardForm : Form
{
    private readonly SwitchProfile _profile;
    private readonly string? _botFolder;

    private readonly Panel _page = new() { Dock = DockStyle.Fill, Padding = new Padding(28, 22, 28, 10), AutoScroll = true };
    private readonly FlowLayoutPanel _nav = new()
    {
        Dock = DockStyle.Bottom,
        FlowDirection = FlowDirection.RightToLeft,
        Height = 62,
        Padding = new Padding(20, 12, 20, 10),
        BackColor = UiTheme.Panel,
    };
    private readonly Button _main = UiTheme.Primary("Start fixing", 170);
    private readonly Button _other = UiTheme.Secondary("Cancel", 110);

    private CancellationTokenSource? _run;
    private Action? _onMain;
    private Action? _onOther;

    /// <summary>The newest check result, for the Home screen to show when this closes.</summary>
    public SwitchReport? LatestReport { get; private set; }

    /// <summary>True when the user asked for the advanced tools for something this couldn't fix.</summary>
    public bool WantsAdvanced { get; private set; }

    public FixWizardForm(SwitchProfile profile, string? botFolder)
    {
        UiTheme.Apply(this);
        Text = $"Fix my bot: {profile.Name}";
        Width = 720;
        Height = 620;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;

        _profile = profile;
        _botFolder = botFolder;

        _main.Click += (_, _) => _onMain?.Invoke();
        _other.Click += (_, _) => _onOther?.Invoke();
        _nav.Controls.Add(_main);
        _nav.Controls.Add(_other);
        Controls.Add(_page);
        Controls.Add(_nav);

        FormClosing += (_, e) =>
        {
            if (_run is { IsCancellationRequested: false })
            {
                // Closing mid-search just stops it; nothing has been written yet.
                _run.Cancel();
            }
        };

        ShowBeforeYouStart();
    }

    private void SetPage(Control content, string? mainText, Action? onMain, string? otherText, Action? onOther)
    {
        _page.Controls.Clear();
        _page.Controls.Add(content);
        _main.Visible = mainText is not null;
        _main.Text = mainText ?? "";
        _main.Enabled = onMain is not null;
        _onMain = onMain;
        _other.Visible = otherText is not null;
        _other.Text = otherText ?? "";
        _onOther = onOther;
    }

    // ---- 1. Before we start ----------------------------------------------

    private void ShowBeforeYouStart()
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Before we start"));
        s.Controls.Add(UiTheme.Paragraph(
            "I'll find what the game update moved, test it on your Switch, and only then offer to save it. Your current files get a backup first.", 620));
        s.Controls.Add(Item("1", "Stop your bot (press Stop in SysBot), so it doesn't press buttons while I look."));
        s.Controls.Add(Item("2", "In the game, stand still in the open world with no menu open. I use that to recognise the right answer."));
        s.Controls.Add(Item("3", "Keep the Switch awake until this finishes. It usually takes a minute or two."));

        var ready = new CheckBox
        {
            Text = "My bot is stopped and I'm standing in the game",
            AutoSize = true,
            Font = UiTheme.Strong,
            ForeColor = UiTheme.Text,
            Margin = new Padding(0, 12, 0, 0),
        };
        s.Controls.Add(ready);

        SetPage(s, "Start fixing", null, "Cancel", Close);
        ready.CheckedChanged += (_, _) =>
        {
            _main.Enabled = ready.Checked;
            _onMain = ready.Checked ? () => _ = RunAsync() : null;
        };
    }

    private static Control Item(string number, string text)
    {
        var row = UiTheme.Row();
        row.Margin = new Padding(0, 4, 0, 4);
        row.Controls.Add(new Label { Text = number, Font = UiTheme.Strong, ForeColor = UiTheme.Accent, AutoSize = true, Margin = new Padding(0, 0, 10, 0) });
        row.Controls.Add(UiTheme.Paragraph(text, 560, UiTheme.Text));
        return row;
    }

    // ---- 2. Working ------------------------------------------------------

    private sealed class StepLine
    {
        public required Label Mark { get; init; }
        public required Label Text { get; init; }
        public void Set(string mark, Color color, string? text = null)
        {
            Mark.Text = mark;
            Mark.ForeColor = color;
            if (text is not null) Text.Text = text;
        }
    }

    private static (Control Row, StepLine Line) StepRow(string text)
    {
        var row = UiTheme.Row();
        row.Margin = new Padding(0, 4, 0, 4);
        var mark = new Label { Text = "○", Font = UiTheme.Strong, ForeColor = UiTheme.Muted, AutoSize = true, Margin = new Padding(0, 0, 10, 0) };
        var label = UiTheme.Paragraph(text, 560, UiTheme.Text);
        row.Controls.Add(mark);
        row.Controls.Add(label);
        return (row, new StepLine { Mark = mark, Text = label });
    }

    private async Task RunAsync()
    {
        _run = new CancellationTokenSource();
        var token = _run.Token;

        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Fixing your bot…"));
        var (r1, check) = StepRow("Check what changed on the Switch");
        var (r2, search) = StepRow("Find where things moved");
        var (r3, test) = StepRow("Test the fix on the Switch");
        var bar = new ProgressBar { Width = 600, Height = 14, Margin = new Padding(0, 10, 0, 4), Maximum = 100 };
        var detail = UiTheme.Paragraph("", 620);
        s.Controls.Add(r1);
        s.Controls.Add(r2);
        s.Controls.Add(r3);
        s.Controls.Add(bar);
        s.Controls.Add(detail);
        SetPage(s, null, null, "Stop", () => _run?.Cancel());

        try
        {
            // 1. A fresh check: the bot is stopped and the player is in the overworld now.
            check.Set("●", UiTheme.Accent);
            var progressText = new Progress<string>(t => detail.Text = t);
            var before = await Task.Run(() => BotCheck.RunAsync(
                _profile.Ip, _profile.Port, _botFolder, _profile.OffsetsPath, progressText, token), token);
            LatestReport = before;

            if (before.State == SwitchState.Working)
            {
                ShowNothingToFix(before);
                return;
            }
            if (before.State != SwitchState.NeedsFixing)
            {
                ShowCantStart(before);
                return;
            }
            check.Set("✓", UiTheme.Good, before.GameUpdated
                ? $"Your game was updated to {before.Game!.DisplayVersion}. {Plain.Count(before.MovedCount, "thing")} the bot reads moved."
                : $"{Plain.Count(before.MovedCount, "thing")} the bot reads moved.");

            // 2. Search, then 3. test, on one connection.
            using var client = new SysBotClient();
            await client.ConnectAsync(_profile.Ip, _profile.Port, token);

            search.Set("●", UiTheme.Accent);
            var progress = new Progress<FixProgress>(p =>
            {
                bar.Value = Math.Clamp(p.Percent, 0, 100);
                detail.Text = p.Step;
            });
            var plan = await Task.Run(() => Fixer.FindAsync(client, before, _profile.TrainerName, progress, token), token);
            search.Set(plan.NotFixed.Count == 0 ? "✓" : "!", plan.NotFixed.Count == 0 ? UiTheme.Good : UiTheme.Unsure);

            test.Set("●", UiTheme.Accent);
            detail.Text = "Checking every setting again with the fix in place…";
            var after = await Task.Run(() => Fixer.TestAsync(client, before, plan, token), token);
            test.Set(after.State == SwitchState.Working ? "✓" : "!", after.State == SwitchState.Working ? UiTheme.Good : UiTheme.Unsure);
            bar.Value = 100;

            ShowResult(before, plan, after);
        }
        catch (OperationCanceledException)
        {
            ShowStopped("Stopped. Nothing was changed.");
        }
        catch (Exception ex)
        {
            ShowStopped($"{ex.Message}\n\nNothing was changed.");
        }
        finally
        {
            _run.Dispose();
            _run = null;
        }
    }

    // ---- 3. Result -------------------------------------------------------

    private void ShowResult(SwitchReport before, FixPlan plan, SwitchReport after)
    {
        var s = UiTheme.Stack();
        var all = after.State == SwitchState.Working;
        s.Controls.Add(UiTheme.Heading(all ? "Found it. The fix works." : plan.HasChanges ? "Partly fixed" : "I couldn't find a safe fix"));

        foreach (var b in plan.Bases)
        {
            var names = string.Join(", ", b.Chains.Select(FriendlyNames.Describe).Distinct());
            s.Controls.Add(Line(b.TestedNow ? "✓" : "~", b.TestedNow ? UiTheme.Good : UiTheme.Muted,
                $"{names}: found again ({b.Evidence})."));
        }
        foreach (var f in plan.Flats)
            s.Controls.Add(Line("✓", UiTheme.Good, $"{FriendlyNames.Describe(f.Name)}: found again."));
        foreach (var name in plan.NotFixed.Distinct())
            s.Controls.Add(Line("✗", UiTheme.Bad, $"{FriendlyNames.Describe(name)}: couldn't find it safely."));
        if (plan.NewGameVersion is not null)
            s.Controls.Add(Line("✓", UiTheme.Good, $"Your bot's files will say game version {plan.NewGameVersion}, so the bot agrees to start."));

        if (!plan.HasChanges)
        {
            s.Controls.Add(UiTheme.Paragraph(
                "Nothing was changed. Check you're standing in the open world with no menu open, then try again. "
                + "If it still can't be found, an updated settings file may be published for your bot, or Advanced tools can search by hand.", 620));
            SetPage(s, "Try again", ShowBeforeYouStart, "Advanced tools", () => { WantsAdvanced = true; Close(); });
            return;
        }

        var files = plan.NewGameVersion is not null && before.Offsets!.GameVersionPath is { } vp && vp != before.Offsets.Path
            ? $"{before.Offsets.FileName} and {Path.GetFileName(vp)}"
            : before.Offsets!.FileName;
        s.Controls.Add(UiTheme.Paragraph(
            all
                ? $"Saving updates {files} in your bot's folder. The current version is kept as a backup next to it."
                : $"Saving what I found updates {files}, but your bot still needs the items marked ✗ before it works fully. The current version is kept as a backup.",
            620, UiTheme.Text));

        SetPage(s, all ? "Save the fix" : "Save what I found", () => Save(before, plan, after), "Don't save", Close);
    }

    private static Control Line(string mark, Color color, string text)
    {
        var row = UiTheme.Row();
        row.Margin = new Padding(0, 3, 0, 3);
        row.Controls.Add(new Label { Text = mark, Font = UiTheme.Strong, ForeColor = color, AutoSize = true, Margin = new Padding(0, 0, 10, 0) });
        row.Controls.Add(UiTheme.Paragraph(text, 580, UiTheme.Text));
        return row;
    }

    private void Save(SwitchReport before, FixPlan plan, SwitchReport after)
    {
        IReadOnlyList<string> backups;
        try
        {
            backups = Fixer.Save(before.Offsets!, plan, DateTime.Now);
        }
        catch (Exception ex)
        {
            ShowStopped($"Couldn't save the fix: {ex.Message}\n\nYour files weren't changed. If the bot folder is open in another program, close it and try again.");
            return;
        }

        LatestReport = after;

        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Saved"));
        s.Controls.Add(UiTheme.Paragraph(
            $"Your old {(backups.Count == 1 ? "file is" : "files are")} backed up next to the new one, with a name ending in \".backup\" and today's date.", 620));
        s.Controls.Add(UiTheme.Paragraph("One last step, because your bot only reads these files when it's built:", 620, UiTheme.Text));

        var project = _botFolder is null ? null : BotBuilder.FindProject(_botFolder);
        if (project is not null)
        {
            s.Controls.Add(UiTheme.Paragraph(
                "Press Build and restart bot and I'll do it for you: I close your bot if it's open, build it with the fix, and start it again. "
                + "Or do it yourself: in Visual Studio, Build, then Rebuild Solution, then start your bot.", 620));
        }
        else
        {
            s.Controls.Add(Item("1", "Rebuild your bot. In Visual Studio: Build, then Rebuild Solution."));
            s.Controls.Add(Item("2", "Start your bot again."));
        }
        if (plan.Bases.Any(b => !b.TestedNow))
            s.Controls.Add(UiTheme.Paragraph("The trade settings can only be tested during a real trade. If your first trade fails, run Fix my bot again.", 620));

        if (project is not null)
            SetPage(s, "Build and restart bot", () => _ = RebuildAsync(project), "I'll do it myself", Close);
        else
            SetPage(s, "Done", Close, null, null);
    }

    // ---- 4. Build and restart ----------------------------------------------

    private async Task RebuildAsync(BotProject project)
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Rebuilding your bot"));
        var step = UiTheme.Paragraph("Checking this PC can build your bot…", 620, UiTheme.Text);
        var bar = new ProgressBar { Style = ProgressBarStyle.Marquee, Width = 600, Height = 10, Margin = new Padding(0, 14, 0, 6) };
        s.Controls.Add(step);
        s.Controls.Add(bar);
        _run = new CancellationTokenSource();
        var token = _run.Token;
        SetPage(s, null, null, "Stop", () => _run?.Cancel());

        void Say(string text) => step.Text = text;
        var progress = new Progress<string>(Say);

        try
        {
            var sdk = await BotBuilder.CheckSdkAsync(project, token);
            if (!sdk.Ready)
            {
                ShowBuildProblem(project, sdk.Message, null, offerDownload: true);
                return;
            }

            // Close the bot the way its X button does, so it saves its settings. Never forced.
            var running = await Task.Run(() => BotBuilder.RunningBots(project), token);
            var runningPaths = running.Select(BotBuilder.PathOf).OfType<string>().ToList();
            var configuration = BotBuilder.InferConfiguration(project, runningPaths);
            if (running.Count > 0)
            {
                Say(running.Count == 1 ? "Closing your bot…" : $"Closing your {running.Count} bot windows…");
                foreach (var p in running)
                {
                    using (p)
                    {
                        if (!await BotBuilder.CloseAsync(p, token))
                        {
                            ShowBuildProblem(project,
                                "Your bot didn't close by itself, so I left it alone. Close the SysBot window yourself (stop any trades first), then press Try again.",
                                null, offerDownload: false);
                            return;
                        }
                    }
                }
            }

            var result = await Task.Run(() => BotBuilder.BuildAsync(project, configuration, progress, token), token);
            if (!result.Succeeded)
            {
                ShowBuildProblem(project, result.Message, result.Log, offerDownload: false);
                return;
            }

            Say("Starting your bot…");
            var starts = Math.Max(1, running.Count);
            for (int i = 0; i < starts; i++)
                BotBuilder.Start(result.ExePath!);

            var done = UiTheme.Stack();
            done.Controls.Add(UiTheme.Heading("Your bot is running again"));
            done.Controls.Add(UiTheme.Paragraph(
                "It was rebuilt with the fix and started. Press Start in SysBot if it doesn't start trading on its own.", 620, UiTheme.Text));
            SetPage(done, "Done", Close, null, null);
        }
        catch (OperationCanceledException)
        {
            ShowBuildProblem(project, "Stopped. Your saved fix is still there; your bot just hasn't been rebuilt yet.", null, offerDownload: false);
        }
        catch (Exception ex)
        {
            ShowBuildProblem(project, $"Something went wrong while rebuilding: {ex.Message}", null, offerDownload: false);
        }
        finally
        {
            _run?.Dispose();
            _run = null;
        }
    }

    private void ShowBuildProblem(BotProject project, string message, string? log, bool offerDownload)
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Your bot wasn't rebuilt"));
        s.Controls.Add(UiTheme.Paragraph(message, 620, UiTheme.Text));
        s.Controls.Add(UiTheme.Paragraph("Your fix is saved either way. You can also rebuild in Visual Studio: Build, then Rebuild Solution.", 620));

        if (offerDownload)
        {
            var link = UiTheme.Link("Open the .NET download page");
            link.Click += (_, _) => OpenInBrowser(BotBuilder.SdkDownloadUrl);
            s.Controls.Add(link);
        }

        if (!string.IsNullOrWhiteSpace(log))
        {
            var details = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Width = 620,
                Height = 160,
                Text = log,
                Visible = false,
                Font = new Font(FontFamily.GenericMonospace, 8.5f),
            };
            var show = UiTheme.Link("Show details");
            show.Click += (_, _) => { details.Visible = !details.Visible; show.Text = details.Visible ? "Hide details" : "Show details"; };
            s.Controls.Add(show);
            s.Controls.Add(details);
        }

        SetPage(s, "Try again", () => _ = RebuildAsync(project), "Close", Close);
    }

    private static void OpenInBrowser(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* nothing more to do; the address is on screen */ }
    }

    private void ShowNothingToFix(SwitchReport report)
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Nothing needs fixing"));
        s.Controls.Add(UiTheme.Paragraph(report.Explanation, 620, UiTheme.Text));
        s.Controls.Add(UiTheme.Paragraph("Start your bot again whenever you're ready.", 620));
        SetPage(s, "Done", Close, null, null);
    }

    private void ShowCantStart(SwitchReport report)
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading(report.Headline));
        s.Controls.Add(UiTheme.Paragraph(report.Explanation, 620, UiTheme.Text));
        SetPage(s, "Try again", ShowBeforeYouStart, "Close", Close);
    }

    private void ShowStopped(string message)
    {
        var s = UiTheme.Stack();
        s.Controls.Add(UiTheme.Heading("Stopped"));
        s.Controls.Add(UiTheme.Paragraph(message, 620, UiTheme.Text));
        SetPage(s, "Try again", ShowBeforeYouStart, "Close", Close);
    }
}
