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
    private readonly ComboBox _centreOn = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly Button _useChain = new() { Text = "Centre on this chain", Width = 150 };
    private readonly Button _chainBack = new() { Text = "Find a chain SysBot can use", Width = 200, Enabled = false };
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
        _useChain.Click += async (_, _) => await CentreOnChainAsync();
        _chainBack.Click += async (_, _) => await FindChainBackAsync();
        _results.SelectedIndexChanged += (_, _) => _chainBack.Enabled = _ctx.Connected && _results.SelectedItems.Count == 1;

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

        var near = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        near.Controls.Add(new Label { Text = "Look near", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        near.Controls.Add(_centreOn);
        near.Controls.Add(_useChain);
        near.Controls.Add(new Label
        {
            Text = "The data a chain points at lives where the chain ends, not in the game's pointer table.",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Padding = new Padding(8, 6, 0, 0),
        });

        var search = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        search.Controls.Add(new Label { Text = "States", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        search.Controls.Add(_expected);
        search.Controls.Add(_intersect);

        var content = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        content.Controls.Add(new Label { Text = "Content", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        content.Controls.Add(_content);
        content.Controls.Add(_contentKind);
        content.Controls.Add(_find);
        content.Controls.Add(_chainBack);

        var split = new Panel { Dock = DockStyle.Fill };
        split.Controls.Add(_results);
        split.Controls.Add(_frames);

        Controls.Add(split);
        Controls.Add(content);
        Controls.Add(search);
        Controls.Add(near);
        Controls.Add(region);

        _ctx.Changed += OnContextChanged;
    }

    private void OnContextChanged()
    {
        var enabled = _ctx.Connected;
        _snapshot.Enabled = enabled;
        _record.Enabled = enabled;
        _useChain.Enabled = enabled;
        _chainBack.Enabled = enabled && _results.SelectedItems.Count == 1;

        // Chains that still read right first: those are the ones whose objects are real.
        var moved = HealthCheck.Moved(_ctx.LastHealth).Select(r => r.Entry.Name).ToHashSet();
        var wanted = _centreOn.SelectedItem as string;
        _centreOn.Items.Clear();
        foreach (var e in _ctx.Entries.Where(e => e.Kind == OffsetKind.PointerChain).OrderBy(e => moved.Contains(e.Name)))
            _centreOn.Items.Add(e.Name);
        if (wanted is not null && _centreOn.Items.Contains(wanted))
            _centreOn.SelectedItem = wanted;
        else if (_centreOn.Items.Count > 0)
            _centreOn.SelectedIndex = 0;

        if (_centre.Text.Length == 0)
        {
            // Default to where a chain that still reads right ends: state bytes and
            // trainer data live there, on the heap, not in the static pointer table.
            var good = _ctx.LastHealth.FirstOrDefault(r => r.Health == Health.Good && r.Entry.Kind == OffsetKind.PointerChain && r.Resolved != 0);
            if (good is not null)
                _centre.Text = $"0x{good.Resolved:X}";
        }
    }

    private async Task CentreOnChainAsync()
    {
        if (_centreOn.SelectedItem is not string name) return;
        var entry = _ctx.Entries.FirstOrDefault(e => e.Name == name);
        if (entry is null) return;
        try
        {
            var at = await _ctx.Require().PointerAllAsync(entry.Jumps, CancellationToken.None);
            if (at == 0) { _ctx.Log($"{name} doesn't lead anywhere right now. Fix its base first (Base Sweep), or pick another chain."); return; }
            _centre.Text = $"0x{at:X}";
            _ctx.Log($"Centred on where {name} ends: 0x{at:X}. Take a snapshot to start.");
        }
        catch (UnreadableMemoryException)
        {
            _ctx.Log($"{name} doesn't lead anywhere right now. Fix its base first (Base Sweep), or pick another chain.");
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not follow {name}: {ex.Message}");
        }
    }

    /// <summary>
    /// A heap address changes every boot, so SysBot can't use it as it is. This
    /// finds a chain to it through an object the loaded chains already reach.
    /// </summary>
    private async Task FindChainBackAsync()
    {
        if (_results.SelectedItems.Count != 1 || _results.SelectedItems[0].Tag is not ulong target) return;
        _chainBack.Enabled = false;
        try
        {
            _ctx.Log($"Looking for a chain SysBot can follow to 0x{target:X}…");
            var chains = await ChainFinder.FindAsync(_ctx.Require(), _ctx.Entries, target, CancellationToken.None);
            if (chains.Count == 0)
            {
                _ctx.Log(_ctx.MainBase != 0 && target >= _ctx.MainBase && target < _ctx.HeapBase
                    ? $"No chain needed: 0x{target:X} is in the game's own data, at main + 0x{target - _ctx.MainBase:X}, which stays put between boots until the next update."
                    : $"None of the loaded chains pass through an object that holds 0x{target:X}. This address will change next time the game starts, so it can't go in the offsets file as it is.");
                return;
            }

            foreach (var c in chains.Take(5))
                _ctx.Log($"  {c.Display}   through the object {c.Via} reaches, +0x{c.Offset:X} into it");
            Clipboard.SetText(chains[0].Display);
            _ctx.Log("The first chain is copied. Check it reads the right value after restarting the game before putting it in your offsets file.");
        }
        catch (Exception ex)
        {
            _ctx.Log($"Couldn't search for a chain: {ex.Message}");
        }
        finally
        {
            _chainBack.Enabled = _ctx.Connected && _results.SelectedItems.Count == 1;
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
        var row = new ListViewItem($"0x{address:X}") { Tag = address };
        row.SubItems.Add($"+0x{index:X}");
        row.SubItems.Add(_recorder.Frames.Count > 0 ? $"0x{_recorder.ValueAt(_recorder.Frames[^1], index):X2}" : "—");
        row.SubItems.Add(_ctx.MainBase != 0 && address > _ctx.MainBase
            ? $"{note} — main + 0x{address - _ctx.MainBase:X}"
            : note);
        _results.Items.Add(row);
    }
}
