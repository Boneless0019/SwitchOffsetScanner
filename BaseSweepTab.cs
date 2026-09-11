using System.Globalization;

namespace SwitchOffsetScanner;

public sealed class BaseSweepTab : UserControl
{
    private readonly ScannerContext _ctx;

    private readonly ComboBox _offset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly TextBox _range = new() { Text = "0x20000", Width = 90 };
    private readonly TextBox _step = new() { Text = "8", Width = 50 };
    private readonly Button _sweep = new() { Text = "Sweep", Width = 90 };
    private readonly Button _cancel = new() { Text = "Cancel", Width = 80, Enabled = false };
    private readonly ProgressBar _progress = new() { Width = 240, Height = 18 };
    private readonly Label _progressText = new() { AutoSize = true, Padding = new Padding(6, 3, 0, 0), Text = "idle" };

    private readonly ListView _hits = new()
    {
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        Dock = DockStyle.Fill,
    };

    private readonly TextBox _delta = new() { Width = 110 };
    private readonly Button _apply = new() { Text = "Apply delta to all broken chains", Width = 230, Enabled = false };

    private CancellationTokenSource? _cts;

    public BaseSweepTab(ScannerContext ctx)
    {
        _ctx = ctx;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        _hits.Columns.Add("Candidate base", 130);
        _hits.Columns.Add("Delta", 110);
        _hits.Columns.Add("Resolved", 140);
        _hits.Columns.Add("What it found", 380);
        _hits.SelectedIndexChanged += (_, _) =>
        {
            if (_hits.SelectedItems.Count == 0) return;
            _delta.Text = _hits.SelectedItems[0].SubItems[1].Text;
            _apply.Enabled = true;
        };

        _sweep.Click += async (_, _) => await SweepAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();
        _apply.Click += async (_, _) => await ApplyAsync();

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        top.Controls.Add(new Label { Text = "Offset", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        top.Controls.Add(_offset);
        top.Controls.Add(new Label { Text = "±", AutoSize = true, Padding = new Padding(10, 6, 2, 0) });
        top.Controls.Add(_range);
        top.Controls.Add(new Label { Text = "step", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        top.Controls.Add(_step);
        top.Controls.Add(_sweep);
        top.Controls.Add(_cancel);

        var mid = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        mid.Controls.Add(_progress);
        mid.Controls.Add(_progressText);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false };
        bottom.Controls.Add(new Label { Text = "Delta", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        bottom.Controls.Add(_delta);
        bottom.Controls.Add(_apply);

        Controls.Add(_hits);
        Controls.Add(bottom);
        Controls.Add(mid);
        Controls.Add(top);

        _ctx.Changed += Refill;
    }

    private void Refill()
    {
        var wanted = _offset.SelectedItem as string;
        _offset.Items.Clear();

        // Offer the broken ones first — they're why you opened this tab.
        var broken = _ctx.LastHealth.Where(r => r.Health == Health.Broken).Select(r => r.Entry.Name).ToHashSet();
        foreach (var e in _ctx.Entries.Where(e => e.Kind == OffsetKind.PointerChain).OrderByDescending(e => broken.Contains(e.Name)))
            _offset.Items.Add(e.Name);

        if (wanted is not null && _offset.Items.Contains(wanted))
            _offset.SelectedItem = wanted;
        else if (_offset.Items.Count > 0)
            _offset.SelectedIndex = 0;

        _sweep.Enabled = _ctx.Connected && _offset.Items.Count > 0;
    }

    private static bool TryParseNumber(string text, out long value)
    {
        text = text.Trim();
        var negative = text.StartsWith('-');
        if (negative) text = text[1..].TrimStart();
        var ok = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        if (ok && negative) value = -value;
        return ok;
    }

    private async Task SweepAsync()
    {
        if (_offset.SelectedItem is not string name) return;
        var entry = _ctx.Entries.FirstOrDefault(e => e.Name == name);
        if (entry is null) return;

        if (!TryParseNumber(_range.Text, out var range) || range <= 0) { _ctx.Log("Range must be a positive number."); return; }
        if (!TryParseNumber(_step.Text, out var step) || step <= 0) { _ctx.Log("Step must be a positive number."); return; }

        _hits.Items.Clear();
        _sweep.Enabled = false;
        _cancel.Enabled = true;
        _cts = new CancellationTokenSource();

        var estimate = (range * 2 / step) + 1;
        _ctx.Log($"Sweeping {name}: {estimate:N0} candidate bases around 0x{entry.StaticBase:X}, keeping the trail {string.Join(", ", entry.Jumps.Skip(1).Select(j => $"0x{j:X}"))}.");
        _progress.Value = 0;
        _progress.Maximum = 100;

        var progress = new Progress<(int Done, int Total, int Found)>(p =>
        {
            _progress.Value = Math.Min(100, (int)(100L * p.Done / Math.Max(1, p.Total)));
            _progressText.Text = $"{p.Done:N0} / {p.Total:N0}   {p.Found} hit(s)";
        });

        try
        {
            var hits = await BaseSweep.SweepAsync(_ctx.Require(), entry, (int)range, (int)step, progress, _cts.Token);

            foreach (var hit in hits)
            {
                var row = new ListViewItem($"0x{hit.CandidateBase:X}");
                row.SubItems.Add((hit.Delta >= 0 ? "+" : "-") + $"0x{Math.Abs(hit.Delta):X}");
                row.SubItems.Add($"0x{hit.Resolved:X}");
                row.SubItems.Add(hit.Detail);
                row.ForeColor = Color.ForestGreen;
                _hits.Items.Add(row);
            }

            _ctx.Log(hits.Count switch
            {
                0 => "No candidate base produced sane data. Widen the range, or the trail itself may have changed — try the Recover tab.",
                1 => $"One candidate: 0x{hits[0].CandidateBase:X} (delta {(hits[0].Delta >= 0 ? "+" : "-")}0x{Math.Abs(hits[0].Delta):X}). Select it and apply the delta to the rest.",
                _ => $"{hits.Count} candidates passed. Pick the one whose data matches what you can see in-game, then apply its delta.",
            });
        }
        catch (OperationCanceledException)
        {
            _ctx.Log("Sweep cancelled.");
        }
        catch (Exception ex)
        {
            _ctx.Log($"Sweep failed: {ex.Message}");
        }
        finally
        {
            _sweep.Enabled = true;
            _cancel.Enabled = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task ApplyAsync()
    {
        if (!TryParseNumber(_delta.Text.Replace("+", ""), out var delta)) { _ctx.Log("Delta is not a number."); return; }
        if (_delta.Text.TrimStart().StartsWith('-') && delta > 0) delta = -delta;

        var broken = _ctx.LastHealth.Where(r => r.Health == Health.Broken).Select(r => r.Entry).ToList();
        if (broken.Count == 0)
        {
            _ctx.Log("No broken chains recorded — run the Health Check first.");
            return;
        }

        _ctx.Log($"Applying delta {(delta >= 0 ? "+" : "-")}0x{Math.Abs(delta):X} to {broken.Count} broken chain(s)…");
        var results = await BaseSweep.ApplyDeltaAsync(_ctx.Require(), broken, delta, CancellationToken.None);

        var fixedCount = 0;
        foreach (var (entry, hit) in results)
        {
            if (hit is { Health: Health.Good })
            {
                fixedCount++;
                _ctx.Log($"  OK    {entry.Name}: new base 0x{hit.CandidateBase:X} — {hit.Detail}");
            }
            else
            {
                _ctx.Log($"  FAIL  {entry.Name}: {(hit?.Detail ?? "did not resolve")}");
            }
        }

        _ctx.Log($"{fixedCount} of {results.Count} recovered by the same delta."
            + (fixedCount == results.Count ? " Paste the new bases into the offsets file." : " Sweep the stragglers individually."));
    }
}
