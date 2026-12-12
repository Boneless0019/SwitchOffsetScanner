using System.Globalization;

namespace SwitchOffsetScanner;

public sealed class BaseSweepTab : UserControl
{
    private readonly ScannerContext _ctx;

    private readonly ComboBox _offset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly TextBox _range = new() { Text = "0x20000", Width = 90 };
    private readonly TextBox _step = new() { Text = "8", Width = 50 };
    private readonly TextBox _trainer = new() { Width = 120, PlaceholderText = "optional" };
    private readonly CheckBox _quick = new()
    {
        Text = "Only try slots that hold a pointer (much faster)",
        Checked = true,
        AutoSize = true,
        Padding = new Padding(4, 5, 0, 0),
    };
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
    private readonly Button _apply = new() { Text = "Apply delta to all moved chains", Width = 230, Enabled = false };
    private readonly Button _save = new() { Text = "Save fixed bases to the offsets file…", Width = 250, Enabled = false };

    private CancellationTokenSource? _cts;
    private readonly List<BaseChange> _found = [];

    public BaseSweepTab(ScannerContext ctx)
    {
        _ctx = ctx;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        _hits.Columns.Add("Candidate base", 130);
        _hits.Columns.Add("Delta", 110);
        _hits.Columns.Add("Resolved", 140);
        _hits.Columns.Add("What it found", 480);
        _hits.SelectedIndexChanged += (_, _) =>
        {
            if (_hits.SelectedItems.Count == 0) return;
            _delta.Text = _hits.SelectedItems[0].SubItems[1].Text;
            _apply.Enabled = _ctx.Connected;
        };

        _sweep.Click += async (_, _) => await SweepAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();
        _apply.Click += async (_, _) => await ApplyAsync();
        _save.Click += (_, _) => Save();

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        top.Controls.Add(new Label { Text = "Offset", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        top.Controls.Add(_offset);
        top.Controls.Add(new Label { Text = "±", AutoSize = true, Padding = new Padding(10, 6, 2, 0) });
        top.Controls.Add(_range);
        top.Controls.Add(new Label { Text = "step", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        top.Controls.Add(_step);
        top.Controls.Add(_sweep);
        top.Controls.Add(_cancel);

        var hints = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        hints.Controls.Add(new Label { Text = "Your trainer name", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        hints.Controls.Add(_trainer);
        hints.Controls.Add(_quick);
        hints.Controls.Add(new Label
        {
            Text = "Stand in the overworld with no menu open while sweeping.",
            AutoSize = true,
            ForeColor = Color.DimGray,
            Padding = new Padding(12, 6, 0, 0),
        });

        var mid = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        mid.Controls.Add(_progress);
        mid.Controls.Add(_progressText);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false };
        bottom.Controls.Add(new Label { Text = "Delta", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        bottom.Controls.Add(_delta);
        bottom.Controls.Add(_apply);
        bottom.Controls.Add(_save);

        Controls.Add(_hits);
        Controls.Add(bottom);
        Controls.Add(mid);
        Controls.Add(hints);
        Controls.Add(top);

        _ctx.Changed += Refill;
    }

    private string? Trainer => string.IsNullOrWhiteSpace(_trainer.Text) ? null : _trainer.Text.Trim();

    private void Refill()
    {
        var wanted = _offset.SelectedItem as string;
        _offset.Items.Clear();

        // Offer the moved ones first — they're why you opened this tab. "Moved"
        // includes chains that still resolve but land on the wrong data, which is
        // what a patch usually looks like.
        var moved = HealthCheck.Moved(_ctx.LastHealth).Select(r => r.Entry.Name).ToHashSet();
        foreach (var e in _ctx.Entries.Where(e => e.Kind == OffsetKind.PointerChain).OrderByDescending(e => moved.Contains(e.Name)))
            _offset.Items.Add(e.Name);

        if (wanted is not null && _offset.Items.Contains(wanted))
            _offset.SelectedItem = wanted;
        else if (_offset.Items.Count > 0)
            _offset.SelectedIndex = 0;

        _sweep.Enabled = _ctx.Connected && _offset.Items.Count > 0 && _cts is null;
        _apply.Enabled = _ctx.Connected && _hits.SelectedItems.Count > 0;
        _save.Enabled = _found.Count > 0 && _ctx.OffsetsPath is not null;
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
        if (!TryParseNumber(_step.Text, out var step) || !BaseSweep.IsValidStep(step))
        {
            _ctx.Log("Step must be a multiple of 8 (8, 16, 0x10 …), because pointers sit on 8-byte boundaries.");
            return;
        }

        _hits.Items.Clear();
        _sweep.Enabled = false;
        _cancel.Enabled = true;
        _cts = new CancellationTokenSource();

        var siblings = Fixer.SiblingsOf(entry, _ctx.Entries);
        _ctx.Log($"Sweeping {name} around 0x{entry.StaticBase:X}, keeping the trail {string.Join(", ", entry.Jumps.Skip(1).Select(j => $"0x{j:X}"))}."
            + (siblings.Count > 1 ? $" A candidate must also work for the {siblings.Count - 1} other chain(s) on this base." : "")
            + (_quick.Checked ? " Only slots that hold a pointer are tried." : $" Trying every {step} bytes; this can take a long time over Wi-Fi."));
        _progress.Value = 0;
        _progress.Maximum = 100;

        var progress = new Progress<(int Done, int Total, int Found)>(p =>
        {
            _progress.Value = Math.Min(100, (int)(100L * p.Done / Math.Max(1, p.Total)));
            _progressText.Text = $"{p.Done:N0} / {p.Total:N0}   {p.Found} hit(s)";
        });

        try
        {
            var hits = await BaseSweep.SweepAsync(_ctx.Require(), entry, _ctx.Entries, (int)range, (int)step, _quick.Checked, Trainer, progress, _cts.Token);

            foreach (var hit in hits)
            {
                var row = new ListViewItem($"0x{hit.CandidateBase:X}");
                row.SubItems.Add((hit.Delta >= 0 ? "+" : "-") + $"0x{Math.Abs(hit.Delta):X}");
                row.SubItems.Add($"0x{hit.Resolved:X}");
                row.SubItems.Add(hit.Detail);
                row.ForeColor = hit.Health == Health.Good ? Color.ForestGreen : Color.DarkGoldenrod;
                row.Tag = hit;
                _hits.Items.Add(row);
            }

            _ctx.Log(hits.Count switch
            {
                0 => _quick.Checked
                    ? "No candidate held up. Untick \"Only try slots that hold a pointer\" or widen the range; if that fails too, the trail itself may have changed — try the Recover tab."
                    : "No candidate held up. Widen the range, or the trail itself may have changed — try the Recover tab.",
                1 => $"One candidate: 0x{hits[0].CandidateBase:X} (delta {(hits[0].Delta >= 0 ? "+" : "-")}0x{Math.Abs(hits[0].Delta):X}). Select it and apply the delta to the rest.",
                _ => $"{hits.Count} candidates passed. Pick the one whose data matches what you can see in-game, then apply its delta.",
            });

            if (hits.Count == 1 && hits[0].Health == Health.Good)
                Remember(entry.StaticBase!.Value, hits[0].CandidateBase);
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
            _cancel.Enabled = false;
            _cts?.Dispose();
            _cts = null;
            Refill();
        }
    }

    private void Remember(long oldBase, long newBase)
    {
        _found.RemoveAll(c => c.OldBase == oldBase);
        _found.Add(new BaseChange(oldBase, newBase));
        _save.Enabled = _ctx.OffsetsPath is not null;
    }

    private async Task ApplyAsync()
    {
        if (!TryParseNumber(_delta.Text.Replace("+", ""), out var delta)) { _ctx.Log("Delta is not a number."); return; }
        if (_delta.Text.TrimStart().StartsWith('-') && delta > 0) delta = -delta;

        var moved = HealthCheck.Moved(_ctx.LastHealth).Select(r => r.Entry).Where(e => e.Kind == OffsetKind.PointerChain).ToList();
        if (moved.Count == 0)
        {
            _ctx.Log("No moved chains recorded — run the Health Check first.");
            return;
        }

        _apply.Enabled = false;
        try
        {
            var bases = moved.Select(e => e.StaticBase).Distinct().Count();
            _ctx.Log($"Applying delta {(delta >= 0 ? "+" : "-")}0x{Math.Abs(delta):X} to {bases} moved base(s)…");
            var results = await BaseSweep.ApplyDeltaAsync(_ctx.Require(), moved, _ctx.Entries, delta, Trainer, CancellationToken.None);

            foreach (var r in results)
            {
                if (r.Fixed)
                {
                    Remember(r.OldBase, r.OldBase + delta);
                    _ctx.Log($"  OK    base 0x{r.OldBase:X} → 0x{r.OldBase + delta:X} ({string.Join(", ", r.Chains)}): {r.Detail}");
                }
                else
                {
                    _ctx.Log($"  FAIL  base 0x{r.OldBase:X} ({string.Join(", ", r.Chains)}): {r.Detail}");
                }
            }

            var fixedCount = results.Count(r => r.Fixed);
            _ctx.Log($"{fixedCount} of {results.Count} moved base(s) recovered by the same delta."
                + (fixedCount > 0 ? " Use \"Save fixed bases to the offsets file\" to write them." : "")
                + (fixedCount < results.Count ? " Sweep the rest individually." : ""));
        }
        catch (Exception ex)
        {
            _ctx.Log($"Apply failed: {ex.Message}");
        }
        finally
        {
            Refill();
        }
    }

    private void Save()
    {
        if (_ctx.OffsetsPath is not { } path || _found.Count == 0) return;

        var summary = string.Join(Environment.NewLine, _found.Select(c => $"  0x{c.OldBase:X}  →  0x{c.NewBase:X}"));
        var answer = MessageBox.Show(this,
            $"Write these new bases into {Path.GetFileName(path)}?{Environment.NewLine}{Environment.NewLine}{summary}{Environment.NewLine}{Environment.NewLine}"
            + "The current file is kept as a backup next to it.",
            "Save fixed bases", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        try
        {
            var source = File.ReadAllText(path);
            var updated = OffsetRewriter.ApplyBases(source, _found);
            var backup = OffsetRewriter.SaveWithBackup(path, updated, DateTime.Now);
            _ctx.Log($"Saved {_found.Count} base(s) to {Path.GetFileName(path)}. Backup: {Path.GetFileName(backup)}.");
            _ctx.Log("If the game was updated, its version line also needs the new version; Fix my bot on the home screen does both. Then rebuild your bot.");
            _found.Clear();
            _ctx.Entries = OffsetFile.Parse(updated);
            _ctx.NotifyChanged();
        }
        catch (Exception ex)
        {
            _ctx.Log($"Could not save: {ex.Message}");
        }
    }
}
