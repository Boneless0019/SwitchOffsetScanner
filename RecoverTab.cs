using System.Globalization;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Finds an address from scratch, for when the trail itself changed or you're
/// after an offset nobody has written down — like a distinct "surprise trade is
/// searching" state byte.
///
/// Two ways in: record the region through a sequence of game states and keep the
/// addresses that matched each one, or search for content you already know (your
/// trainer name, a Pokémon you injected).
/// </summary>
public sealed class RecoverTab : UserControl
{
    private readonly ScannerContext _ctx;
    private readonly Recorder _recorder = new();

    private readonly TextBox _centre = new() { Width = 130 };
    private readonly TextBox _size = new() { Text = "0x100000", Width = 90 };
    private readonly TextBox _label = new() { Width = 130, Text = "overworld" };
    private readonly Button _snapshot = new() { Text = "Snapshot", Width = 90 };
    private readonly Button _record = new() { Text = "Record", Width = 80 };
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = 60, Value = 1, Width = 50 };

    private readonly ListBox _frames = new() { Width = 300, Dock = DockStyle.Left, SelectionMode = SelectionMode.MultiExtended };
    private readonly TextBox _expected = new() { Width = 260, Text = "0x11, 0x10, 0x14" };
    private readonly Button _intersect = new() { Text = "Find by state sequence", Width = 180 };

    private readonly TextBox _content = new() { Width = 200 };
    private readonly ComboBox _contentKind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly Button _find = new() { Text = "Find by content", Width = 130 };

    private readonly ListView _results = new()
    {
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        Dock = DockStyle.Fill,
    };

    private CancellationTokenSource? _recordCts;

    public RecoverTab(ScannerContext ctx)
    {
        _ctx = ctx;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        _contentKind.Items.AddRange(["Text (UTF-16)", "Text (ASCII)", "Hex bytes"]);
        _contentKind.SelectedIndex = 0;

        _results.Columns.Add("Address", 150);
        _results.Columns.Add("Offset in region", 130);
        _results.Columns.Add("Value now", 100);
        _results.Columns.Add("Note", 320);

        _snapshot.Click += async (_, _) => await SnapshotAsync(_label.Text.Trim());
        _record.Click += async (_, _) => await ToggleRecordAsync();
        _intersect.Click += Intersect;
        _find.Click += FindContent;

        var region = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        region.Controls.Add(new Label { Text = "Centre", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        region.Controls.Add(_centre);
        region.Controls.Add(new Label { Text = "size", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        region.Controls.Add(_size);
        region.Controls.Add(new Label { Text = "label", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        region.Controls.Add(_label);
        region.Controls.Add(_snapshot);
        region.Controls.Add(_record);
        region.Controls.Add(new Label { Text = "every", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        region.Controls.Add(_interval);
        region.Controls.Add(new Label { Text = "s", AutoSize = true, Padding = new Padding(2, 6, 0, 0) });

        var search = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        search.Controls.Add(new Label { Text = "States", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        search.Controls.Add(_expected);
        search.Controls.Add(_intersect);

        var content = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        content.Controls.Add(new Label { Text = "Content", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        content.Controls.Add(_content);
        content.Controls.Add(_contentKind);
        content.Controls.Add(_find);

        var split = new Panel { Dock = DockStyle.Fill };
        split.Controls.Add(_results);
        split.Controls.Add(_frames);

        Controls.Add(split);
        Controls.Add(content);
        Controls.Add(search);
        Controls.Add(region);

        _ctx.Changed += OnContextChanged;
    }

    private void OnContextChanged()
    {
        var enabled = _ctx.Connected;
        _snapshot.Enabled = enabled;
        _record.Enabled = enabled;

        if (_centre.Text.Length == 0)
        {
            // Default to the first static base in the loaded file — after a patch
            // that's the neighbourhood everything moved within.
            var first = _ctx.Entries.FirstOrDefault(e => e.StaticBase is not null)?.StaticBase;
            if (first is { } b && _ctx.MainBase != 0)
                _centre.Text = $"0x{_ctx.MainBase + (ulong)b:X}";
        }
    }

    private static bool TryParseNumber(string text, out long value)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private bool EnsureRegion()
    {
        if (!TryParseNumber(_centre.Text, out var centre) || centre <= 0) { _ctx.Log("Centre must be an address."); return false; }
        if (!TryParseNumber(_size.Text, out var size) || size <= 0) { _ctx.Log("Size must be positive."); return false; }

        var start = (ulong)Math.Max(0, centre - (size / 2));
        if (_recorder.Start != start || _recorder.Length != (int)size)
        {
            _recorder.Reset(start, (int)size);
            _frames.Items.Clear();
            _results.Items.Clear();
            _ctx.Log($"Watching 0x{start:X}–0x{start + (ulong)size:X} ({size / 1024} KB). Frames cleared.");
        }
        return true;
    }

    private async Task SnapshotAsync(string label)
    {
        if (!EnsureRegion()) return;
        try
        {
            var frame = await _recorder.CaptureAsync(_ctx.Require(), label, CancellationToken.None);
            _frames.Items.Add(frame);
            _ctx.Log($"Captured {frame}");
        }
        catch (Exception ex)
        {
            _ctx.Log($"Snapshot failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Continuous capture, because you can't click at the right instant during a
    /// surprise trade — it matches when it matches. Record through the whole thing
    /// and pick the interesting frames afterwards.
    /// </summary>
    private async Task ToggleRecordAsync()
    {
        if (_recordCts is not null)
        {
            _recordCts.Cancel();
            return;
        }
        if (!EnsureRegion()) return;

        _recordCts = new CancellationTokenSource();
        _record.Text = "Stop";
        _snapshot.Enabled = false;
        _ctx.Log($"Recording every {(int)_interval.Value}s. Do the trade, then press Stop.");

        try
        {
            var n = 0;
            while (!_recordCts.IsCancellationRequested)
            {
                var frame = await _recorder.CaptureAsync(_ctx.Require(), $"rec{n++}", _recordCts.Token);
                _frames.Items.Add(frame);
                _frames.TopIndex = _frames.Items.Count - 1;
                await Task.Delay(TimeSpan.FromSeconds((int)_interval.Value), _recordCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _ctx.Log($"Recording stopped: {ex.Message}");
        }
        finally
        {
            _recordCts.Dispose();
            _recordCts = null;
            _record.Text = "Record";
            _snapshot.Enabled = true;
            _ctx.Log($"Recording stopped at {_recorder.Frames.Count} frames.");
        }
    }

    private void Intersect(object? sender, EventArgs e)
    {
        var selected = _frames.SelectedItems.Cast<Frame>().OrderBy(f => f.Index).ToList();
        var values = _expected.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => TryParseNumber(v, out var b) ? (byte?)(byte)b : null)
            .ToList();

        if (selected.Count == 0 || values.Any(v => v is null) || selected.Count != values.Count)
        {
            _ctx.Log($"Select {values.Count} frame(s) in order to match the {values.Count} expected value(s).");
            return;
        }

        var conditions = selected.Zip(values, (f, v) => (f, v!.Value)).ToList();
        var survivors = _recorder.Intersect(conditions);

        _results.Items.Clear();
        foreach (var index in survivors.Take(500))
            AddResult(index, $"matched {string.Join(" → ", conditions.Select(c => $"0x{c.Item2:X2}"))}");

        _ctx.Log($"{survivors.Count} address(es) matched the sequence"
            + (survivors.Count > 500 ? " (showing first 500 — add another state to narrow it)" : "")
            + ".");
    }

    private void FindContent(object? sender, EventArgs e)
    {
        if (!_recorder.HasBaseline) { _ctx.Log("Take a snapshot first."); return; }

        byte[] pattern;
        try
        {
            pattern = _contentKind.SelectedIndex switch
            {
                0 => Encoding.Unicode.GetBytes(_content.Text),
                1 => Encoding.ASCII.GetBytes(_content.Text),
                _ => Convert.FromHexString(_content.Text.Replace(" ", "").Replace("0x", "")),
            };
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not read that pattern: {ex.Message}");
            return;
        }

        if (pattern.Length == 0) { _ctx.Log("Nothing to search for."); return; }

        var hits = _recorder.FindPattern(pattern);
        _results.Items.Clear();
        foreach (var index in hits.Take(500))
            AddResult(index, $"{pattern.Length}-byte match");

        _ctx.Log($"{hits.Count} match(es) for {pattern.Length} bytes.");
    }

    private void AddResult(int index, string note)
    {
        var address = _recorder.AddressOf(index);
        var row = new ListViewItem($"0x{address:X}");
        row.SubItems.Add($"+0x{index:X}");
        row.SubItems.Add(_recorder.Frames.Count > 0 ? $"0x{_recorder.ValueAt(_recorder.Frames[^1], index):X2}" : "—");
        row.SubItems.Add(_ctx.MainBase != 0 && address > _ctx.MainBase
            ? $"{note} — main + 0x{address - _ctx.MainBase:X}"
            : note);
        _results.Items.Add(row);
    }
}
