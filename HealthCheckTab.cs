namespace SwitchOffsetScanner;

public sealed class HealthCheckTab : UserControl
{
    private readonly ScannerContext _ctx;
    private readonly CheckBox _partner = new() { Text = "A trade partner is connected right now", AutoSize = true, Padding = new Padding(12, 5, 0, 0) };
    private readonly Button _run = new() { Text = "Run Health Check", Width = 150 };
    private readonly Button _cancel = new() { Text = "Cancel", Width = 80, Enabled = false };
    private CancellationTokenSource? _cts;
    private readonly ListView _results = new()
    {
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        Dock = DockStyle.Fill,
    };

    public HealthCheckTab(ScannerContext ctx)
    {
        _ctx = ctx;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        _results.Columns.Add("Offset", 230);
        _results.Columns.Add("Kind", 60);
        _results.Columns.Add("Static base", 100);
        _results.Columns.Add("Resolved", 130);
        _results.Columns.Add("Health", 100);
        _results.Columns.Add("What it found", 300);

        _run.Click += async (_, _) => await RunAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        bar.Controls.Add(_run);
        bar.Controls.Add(_cancel);
        bar.Controls.Add(_partner);

        Controls.Add(_results);
        Controls.Add(bar);

        _ctx.Changed += () => _run.Enabled = _ctx.Connected && _ctx.Entries.Count > 0 && _cts is null;
        _run.Enabled = false;
    }

    private async Task RunAsync()
    {
        _run.Enabled = false;
        _cancel.Enabled = true;
        _results.Items.Clear();
        _cts = new CancellationTokenSource();
        var all = new List<HealthResult>();

        try
        {
            var client = _ctx.Require();
            _ctx.Log($"Checking {_ctx.Entries.Count} offsets…");

            foreach (var entry in _ctx.Entries)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var result = await HealthCheck.CheckAsync(
                    client, entry, _partner.Checked, _cts.Token, _ctx.HeapBase, _ctx.MainBase);
                all.Add(result);

                var row = new ListViewItem(entry.Name);
                row.SubItems.Add(entry.Kind == OffsetKind.PointerChain ? "chain" : "flat");
                row.SubItems.Add(entry.StaticBase is { } b ? $"0x{b:X}" : entry.Display);
                row.SubItems.Add(result.Resolved == 0 ? "—" : $"0x{result.Resolved:X}");
                row.SubItems.Add(result.Health.ToString());
                row.SubItems.Add(result.Detail);
                row.ForeColor = result.Health switch
                {
                    Health.Good => Color.ForestGreen,
                    Health.Suspect => Color.DarkGoldenrod,
                    Health.Broken => Color.Firebrick,
                    _ => Color.Gray,
                };
                _results.Items.Add(row);

                // A dropped connection makes every later verdict meaningless.
                if (!client.Connected)
                {
                    _ctx.Log("The Switch stopped answering, so the check stopped here. Reconnect and run it again.");
                    return;
                }
            }

            // Mark the rows that mean "moved", using the same rule as the home screen,
            // so a chain that resolves but lands on the wrong data isn't missed.
            var moved = HealthCheck.Moved(all).Select(r => r.Entry.Name).ToHashSet();
            foreach (ListViewItem row in _results.Items)
                if (moved.Contains(row.Text) && row.SubItems[4].Text == nameof(Health.Suspect))
                    row.SubItems[4].Text = "Suspect (moved?)";

            _ctx.LastHealth = all;

            _ctx.Log($"Done. {all.Count(r => r.Health == Health.Good)} good, "
                + $"{all.Count(r => r.Health == Health.Suspect)} suspect, "
                + $"{all.Count(r => r.Health == Health.Broken)} broken, "
                + $"{all.Count(r => r.Health == Health.NeedsPartner)} need a trade partner.");

            ReportBases(all);
        }
        catch (OperationCanceledException)
        {
            _ctx.Log("Health Check cancelled.");
        }
        catch (Exception ex)
        {
            _ctx.Log($"Health Check stopped: {ex.Message}");
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _cancel.Enabled = false;
            _ctx.NotifyChanged();
        }
    }

    /// <summary>
    /// The point of the whole tab: group failures by static base. A patch moves
    /// bases, so "four chains broken, all off 0x47350D8" means one number to find.
    /// </summary>
    private void ReportBases(IReadOnlyList<HealthResult> all)
    {
        var broken = HealthCheck.Moved(all)
            .Where(r => r.Entry.StaticBase is not null)
            .GroupBy(r => r.Entry.StaticBase!.Value)
            .ToList();

        if (broken.Count == 0)
        {
            _ctx.Log("No moved pointer chains — every static base still reads right.");
            return;
        }

        foreach (var group in broken)
            _ctx.Log($"  base 0x{group.Key:X} looks moved — affects {group.Count()} chain(s): {string.Join(", ", group.Select(r => r.Entry.Name))}");

        _ctx.Log("Take one to the Base Sweep tab. Once it's found, apply the same delta to the rest.");
    }
}
