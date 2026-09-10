namespace SwitchOffsetScanner;

public sealed class MainForm : Form
{
    private readonly TextBox _ip = new() { Text = "192.168.1.", Width = 130 };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 6000, Width = 70 };
    private readonly Button _connect = new() { Text = "Connect", Width = 90 };
    private readonly Label _status = new() { Text = "not connected", AutoSize = true, ForeColor = Color.Gray };

    private readonly TextBox _offsetsPath = new() { Width = 380, ReadOnly = true };
    private readonly Button _browse = new() { Text = "Browse…", Width = 80 };
    private readonly CheckBox _partner = new() { Text = "A trade partner is connected right now", AutoSize = true };
    private readonly Button _run = new() { Text = "Run Health Check", Width = 150, Enabled = false };

    private readonly ListView _results = new()
    {
        View = View.Details,
        FullRowSelect = true,
        GridLines = true,
        Dock = DockStyle.Fill,
    };

    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };

    private SysBotClient? _client;
    private IReadOnlyList<OffsetEntry> _entries = [];

    public MainForm()
    {
        Text = "Switch Offset Scanner";
        Width = 980;
        Height = 720;
        MinimumSize = new Size(820, 560);

        _connect.Click += async (_, _) => await ConnectAsync();
        _browse.Click += (_, _) => Browse();
        _run.Click += async (_, _) => await RunHealthCheckAsync();

        _results.Columns.Add("Offset", 250);
        _results.Columns.Add("Kind", 90);
        _results.Columns.Add("Static base", 100);
        _results.Columns.Add("Resolved", 140);
        _results.Columns.Add("Health", 90);
        _results.Columns.Add("What it found", 280);

        Controls.Add(BuildLayout());
        TryAutoDiscover();
    }

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 30));

        var conn = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        conn.Controls.Add(new Label { Text = "IP", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        conn.Controls.Add(_ip);
        conn.Controls.Add(new Label { Text = "Port", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        conn.Controls.Add(_port);
        conn.Controls.Add(_connect);
        conn.Controls.Add(_status);

        var file = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        file.Controls.Add(new Label { Text = "Offsets", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        file.Controls.Add(_offsetsPath);
        file.Controls.Add(_browse);
        file.Controls.Add(_run);
        file.Controls.Add(_partner);

        root.Controls.Add(conn, 0, 0);
        root.Controls.Add(file, 0, 1);
        root.Controls.Add(_results, 0, 2);
        root.Controls.Add(_log, 0, 3);
        return root;
    }

    private void Log(string message)
    {
        if (_log.InvokeRequired) { _log.BeginInvoke(() => Log(message)); return; }
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }

    /// <summary>Looks for a SysBot checkout next to this tool so the common case needs no clicking.</summary>
    private void TryAutoDiscover()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        foreach (var candidate in new[] { "BonesBot", "SysBot.NET" })
        {
            var root = Path.Combine(desktop, candidate);
            var first = OffsetFile.Discover(root).FirstOrDefault(p => p.Contains("SV", StringComparison.Ordinal));
            if (first is null) continue;
            LoadOffsets(first);
            return;
        }
        Log("No SysBot checkout found automatically — use Browse to pick a PokeDataOffsets file.");
    }

    private void Browse()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "Offset files (PokeDataOffsets*.cs)|PokeDataOffsets*.cs|C# files (*.cs)|*.cs",
            Title = "Pick a PokeDataOffsets file",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            LoadOffsets(dialog.FileName);
    }

    private void LoadOffsets(string path)
    {
        try
        {
            var source = File.ReadAllText(path);
            _entries = OffsetFile.Parse(source);
            _offsetsPath.Text = path;

            var version = OffsetFile.ParseGameVersion(source);
            var chains = _entries.Count(e => e.Kind == OffsetKind.PointerChain);
            var flats = _entries.Count - chains;
            var bases = _entries.Where(e => e.StaticBase is not null).Select(e => e.StaticBase!.Value).Distinct().Count();

            Log($"Loaded {Path.GetFileName(path)}: {chains} pointer chains, {flats} flat addresses"
                + (version is null ? "" : $", game version {version}"));
            if (chains > 0)
                Log($"Those {chains} chains share only {bases} static bases — a patch usually moves the bases, not the trails.");

            _run.Enabled = _client?.Connected == true && _entries.Count > 0;
        }
        catch (Exception ex)
        {
            Log($"Could not read {path}: {ex.Message}");
        }
    }

    private async Task ConnectAsync()
    {
        _connect.Enabled = false;
        try
        {
            _client?.Dispose();
            _client = new SysBotClient();
            Log($"Connecting to {_ip.Text}:{(int)_port.Value} …");
            await _client.ConnectAsync(_ip.Text.Trim(), (int)_port.Value, CancellationToken.None);

            var main = await _client.GetMainNsoBaseAsync(CancellationToken.None);
            var heap = await _client.GetHeapBaseAsync(CancellationToken.None);
            var title = await _client.GetTitleIdAsync(CancellationToken.None);

            _status.Text = $"connected — main 0x{main:X}  heap 0x{heap:X}";
            _status.ForeColor = Color.ForestGreen;
            Log($"Connected. Title {title}, main base 0x{main:X}, heap base 0x{heap:X}.");
            _run.Enabled = _entries.Count > 0;
        }
        catch (Exception ex)
        {
            _status.Text = "not connected";
            _status.ForeColor = Color.Firebrick;
            Log($"Connect failed: {ex.Message}");
            Log("Check the bot is stopped — sys-botbase accepts one connection at a time.");
        }
        finally
        {
            _connect.Enabled = true;
        }
    }

    private async Task RunHealthCheckAsync()
    {
        if (_client is null || !_client.Connected) return;

        _run.Enabled = false;
        _results.Items.Clear();
        Log($"Checking {_entries.Count} offsets…");

        var counts = new Dictionary<Health, int>();
        foreach (var entry in _entries)
        {
            var result = await HealthCheck.CheckAsync(_client, entry, _partner.Checked, CancellationToken.None);
            counts[result.Health] = counts.GetValueOrDefault(result.Health) + 1;

            var row = new ListViewItem(entry.Name);
            row.SubItems.Add(entry.Kind == OffsetKind.PointerChain ? "chain" : "flat");
            row.SubItems.Add(entry.StaticBase is { } b ? $"0x{b:X}" : "—");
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
        }

        Log($"Done. {counts.GetValueOrDefault(Health.Good)} good, "
            + $"{counts.GetValueOrDefault(Health.Suspect)} suspect, "
            + $"{counts.GetValueOrDefault(Health.Broken)} broken, "
            + $"{counts.GetValueOrDefault(Health.NeedsPartner)} need a trade partner.");

        ReportBrokenBases();
        _run.Enabled = true;
    }

    /// <summary>
    /// The useful part after a patch: group failures by their static base. If every
    /// chain from one base is broken and others are fine, only that base moved.
    /// </summary>
    private void ReportBrokenBases()
    {
        var broken = new List<long>();
        foreach (ListViewItem row in _results.Items)
        {
            if (row.SubItems[4].Text != nameof(Health.Broken)) continue;
            if (row.SubItems[2].Text == "—") continue;
            var value = Convert.ToInt64(row.SubItems[2].Text[2..], 16);
            if (!broken.Contains(value)) broken.Add(value);
        }

        if (broken.Count == 0)
        {
            Log("No broken pointer chains — every static base still resolves.");
            return;
        }

        Log($"{broken.Count} static base(s) look moved: {string.Join(", ", broken.Select(b => $"0x{b:X}"))}");
        Log("Find one of them with the Recover tab, then try the same delta on the others before searching again.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _client?.Dispose();
        base.Dispose(disposing);
    }
}
