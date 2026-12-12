namespace SwitchOffsetScanner;

/// <summary>
/// Colours, fonts and the few control shapes the easy-mode screens share, so
/// every screen looks like the same app. Colours follow the mockup: a dark
/// ground, teal for working, red for needs fixing, amber for can't check.
/// </summary>
public static class UiTheme
{
    public static readonly Color Ground = Color.FromArgb(0x0E, 0x11, 0x16);
    public static readonly Color Panel = Color.FromArgb(0x15, 0x1A, 0x22);
    public static readonly Color PanelBorder = Color.FromArgb(0x26, 0x2E, 0x3A);
    public static readonly Color Text = Color.FromArgb(0xE6, 0xEA, 0xF0);
    public static readonly Color Muted = Color.FromArgb(0x9A, 0xA4, 0xB2);
    public static readonly Color Good = Color.FromArgb(0x2D, 0xD4, 0xBF);
    public static readonly Color Bad = Color.FromArgb(0xF8, 0x71, 0x71);
    public static readonly Color Unsure = Color.FromArgb(0xFB, 0xBF, 0x24);
    public static readonly Color Accent = Color.FromArgb(0x2D, 0xD4, 0xBF);

    public static Font Body { get; } = new("Segoe UI", 10f);
    public static Font Small { get; } = new("Segoe UI", 9f);
    public static Font Strong { get; } = new("Segoe UI Semibold", 10.5f);
    public static Font Title { get; } = new("Segoe UI Semibold", 16f);
    public static Font Status { get; } = new("Segoe UI Semibold", 14f);

    public static Color For(SwitchState state) => state switch
    {
        SwitchState.Working => Good,
        SwitchState.NeedsFixing => Bad,
        SwitchState.CantReach or SwitchState.CantCheck => Unsure,
        _ => Muted,
    };

    public static void Apply(Form form)
    {
        form.BackColor = Ground;
        form.ForeColor = Text;
        form.Font = Body;
        form.AutoScaleMode = AutoScaleMode.Font;
    }

    public static Label Heading(string text) => new()
    {
        Text = text,
        Font = Title,
        ForeColor = Text,
        AutoSize = true,
        Margin = new Padding(0, 0, 0, 6),
    };

    /// <summary>A paragraph that wraps at <paramref name="width"/>.</summary>
    public static Label Paragraph(string text, int width = 560, Color? color = null) => new()
    {
        Text = text,
        Font = Body,
        ForeColor = color ?? Muted,
        AutoSize = true,
        MaximumSize = new Size(width, 0),
        Margin = new Padding(0, 2, 0, 8),
    };

    public static Button Primary(string text, int width = 160) => Style(new Button
    {
        Text = text,
        Width = width,
        Height = 38,
        BackColor = Accent,
        ForeColor = Color.FromArgb(0x06, 0x1A, 0x17),
        Font = Strong,
    });

    public static Button Secondary(string text, int width = 130) => Style(new Button
    {
        Text = text,
        Width = width,
        Height = 34,
        BackColor = Panel,
        ForeColor = Text,
        Font = Body,
    });

    private static Button Style(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = PanelBorder;
        b.FlatAppearance.BorderSize = 1;
        b.Cursor = Cursors.Hand;
        b.Margin = new Padding(0, 4, 10, 4);
        b.UseVisualStyleBackColor = false;
        return b;
    }

    public static LinkLabel Link(string text) => new()
    {
        Text = text,
        AutoSize = true,
        LinkColor = Accent,
        ActiveLinkColor = Text,
        VisitedLinkColor = Accent,
        Font = Small,
        Margin = new Padding(0, 8, 14, 0),
    };

    /// <summary>A vertical stack that sizes to its content.</summary>
    public static FlowLayoutPanel Stack() => new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = new Padding(0),
        BackColor = Color.Transparent,
    };

    /// <summary>A horizontal row that sizes to its content.</summary>
    public static FlowLayoutPanel Row() => new()
    {
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = new Padding(0),
        BackColor = Color.Transparent,
    };
}
