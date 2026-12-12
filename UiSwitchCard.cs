namespace SwitchOffsetScanner;

/// <summary>
/// One Switch on the Home screen: its name, one big plain answer (Working,
/// Needs fixing, Can't reach), why, and the one button that matters next.
/// The list of what was checked sits behind "See what was checked".
/// </summary>
public sealed class UiSwitchCard : UserControl
{
    private readonly SwitchProfile _profile;

    private readonly Label _name = new() { AutoSize = true, Font = UiTheme.Strong, ForeColor = UiTheme.Text };
    private readonly Label _where = new() { AutoSize = true, Font = UiTheme.Small, ForeColor = UiTheme.Muted, Margin = new Padding(0, 0, 0, 8) };
    private readonly Label _dot = new() { AutoSize = true, Font = UiTheme.Status, Text = "●", Margin = new Padding(0, 0, 6, 0) };
    private readonly Label _headline = new() { AutoSize = true, Font = UiTheme.Status };
    private readonly Label _explain = UiTheme.Paragraph("", 620);
    private readonly Label _note = UiTheme.Paragraph("", 620, UiTheme.Unsure);
    private readonly Button _fix = UiTheme.Primary("Fix my bot", 170);
    private readonly Button _check = UiTheme.Secondary("Check now", 120);
    private readonly LinkLabel _details = UiTheme.Link("See what was checked");
    private readonly LinkLabel _remove = UiTheme.Link("Remove this Switch");
    private readonly ListView _items = new()
    {
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        Width = 640,
        Height = 200,
        Visible = false,
        BackColor = UiTheme.Ground,
        ForeColor = UiTheme.Text,
        BorderStyle = BorderStyle.FixedSingle,
        Margin = new Padding(0, 6, 0, 0),
    };

    public event Func<UiSwitchCard, Task>? CheckRequested;
    public event Action<UiSwitchCard>? FixRequested;
    public event Action<UiSwitchCard>? RemoveRequested;

    public SwitchProfile Profile => _profile;

    public UiSwitchCard(SwitchProfile profile)
    {
        _profile = profile;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = UiTheme.Panel;
        Padding = new Padding(18, 14, 18, 14);
        Margin = new Padding(0, 0, 0, 12);

        _items.Columns.Add("What the bot reads", 400);
        _items.Columns.Add("Status", 200);

        _fix.Click += (_, _) => FixRequested?.Invoke(this);
        _check.Click += async (_, _) => { if (CheckRequested is { } h) await h(this); };
        _details.LinkClicked += (_, _) =>
        {
            _items.Visible = !_items.Visible;
            _details.Text = _items.Visible ? "Hide what was checked" : "See what was checked";
        };
        _remove.LinkClicked += (_, _) => RemoveRequested?.Invoke(this);

        var status = UiTheme.Row();
        status.Controls.Add(_dot);
        status.Controls.Add(_headline);

        var buttons = UiTheme.Row();
        buttons.Controls.Add(_fix);
        buttons.Controls.Add(_check);

        var links = UiTheme.Row();
        links.Controls.Add(_details);
        links.Controls.Add(_remove);

        var stack = UiTheme.Stack();
        stack.Controls.Add(_name);
        stack.Controls.Add(_where);
        stack.Controls.Add(status);
        stack.Controls.Add(_explain);
        stack.Controls.Add(_note);
        stack.Controls.Add(buttons);
        stack.Controls.Add(links);
        stack.Controls.Add(_items);
        Controls.Add(stack);

        Show(profile.LastReport);
    }

    /// <summary>Shows "Checking…" while a check runs, with what it's doing.</summary>
    public void ShowBusy(string what)
    {
        _dot.ForeColor = UiTheme.Muted;
        _headline.ForeColor = UiTheme.Muted;
        _headline.Text = "Checking…";
        _explain.Text = what;
        _note.Visible = false;
        _fix.Visible = false;
        _check.Enabled = false;
    }

    public void Show(SwitchReport? report)
    {
        _name.Text = _profile.Name;
        _where.Text = $"Address {_profile.Ip}"
            + (_profile.LastChecked is { } t ? $"  ·  last checked {t:ddd h:mm tt}" : "");
        _check.Enabled = true;

        if (report is null)
        {
            _dot.ForeColor = _headline.ForeColor = UiTheme.Muted;
            _headline.Text = "Not checked yet";
            _explain.Text = "Press Check now to see if your bot is ready.";
            _note.Visible = false;
            _fix.Visible = false;
            _details.Visible = false;
            _items.Visible = false;
            return;
        }

        _dot.ForeColor = _headline.ForeColor = UiTheme.For(report.State);
        _headline.Text = report.Headline;
        _explain.Text = report.Explanation;

        var note = _profile.BuildChangedNote(report);
        _note.Text = note ?? "";
        _note.Visible = note is not null;

        // One obvious next step: Fix my bot only when there's something to fix.
        _fix.Visible = report.State == SwitchState.NeedsFixing;
        _check.Text = report.State == SwitchState.NeedsFixing ? "Check again" : "Check now";

        _details.Visible = report.Items.Count > 0;
        _items.BeginUpdate();
        _items.Items.Clear();
        foreach (var item in report.Items.OrderBy(i => i.State != ItemState.Moved))
        {
            var row = new ListViewItem(item.Says);
            row.SubItems.Add(item.State switch
            {
                ItemState.Working => "Working",
                ItemState.Moved => "Moved, needs fixing",
                _ => "Checked only during a trade",
            });
            row.ForeColor = item.State switch
            {
                ItemState.Working => UiTheme.Good,
                ItemState.Moved => UiTheme.Bad,
                _ => UiTheme.Muted,
            };
            _items.Items.Add(row);
        }
        _items.EndUpdate();
    }
}
