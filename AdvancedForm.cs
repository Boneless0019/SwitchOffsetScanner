namespace SwitchOffsetScanner;

public sealed class AdvancedForm : Form
{
    private readonly ScannerContext _ctx = new();

    private readonly TextBox _ip = new() { Text = "192.168.1.", Width = 130 };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 6000, Width = 70 };
    private readonly Button _connect = new() { Text = "Connect", Width = 90 };
    private readonly Button _disconnect = new() { Text = "Disconnect", Width = 90, Enabled = false };
    private readonly Label _status = new() { Text = "not connected", AutoSize = true, ForeColor = Color.Gray, Padding = new Padding(8, 6, 0, 0) };

    private readonly TextBox _offsetsPath = new() { Width = 340, ReadOnly = true };
    private readonly Button _browse = new() { Text = "Browse…", Width = 80 };

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };

    public AdvancedForm()
    {
        Text = "Switch Offset Scanner: Advanced tools";
        Width = 1060;
        Height = 800;
        MinimumSize = new Size(900, 620);

        _ctx.Log = Log;

        _connect.Click += async (_, _) => await ConnectAsync();
        _disconnect.Click += (_, _) => Disconnect("Disconnected.");
        _browse.Click += (_, _) => Browse();

        _tabs.TabPages.Add(Wrap("Health Check", new HealthCheckTab(_ctx)));
        _tabs.TabPages.Add(Wrap("Base Sweep", new BaseSweepTab(_ctx)));
        _tabs.TabPages.Add(Wrap("Recover", new RecoverTab(_ctx)));

        Controls.Add(BuildLayout());
        TryAutoDiscover();
    }

    /// <summary>Opens the advanced tools already pointed at a Switch and its offsets file.</summary>
    public AdvancedForm(string? ip, string? offsetsPath) : this()
    {
        if (!string.IsNullOrWhiteSpace(ip))
            _ip.Text = ip;
        if (!string.IsNullOrWhiteSpace(offsetsPath) && File.Exists(offsetsPath))
            LoadOffsets(offsetsPath);
    }

    private static TabPage Wrap(string title, Control content)
    {
        var page = new TabPage(title);
        page.Controls.Add(content);
        return page;
    }

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 72));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 28));

        var conn = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        conn.Controls.Add(new Label { Text = "IP", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        conn.Controls.Add(_ip);
        conn.Controls.Add(new Label { Text = "Port", AutoSize = true, Padding = new Padding(8, 6, 4, 0) });
        conn.Controls.Add(_port);
        conn.Controls.Add(_connect);
        conn.Controls.Add(_disconnect);
        conn.Controls.Add(_status);

        var file = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        file.Controls.Add(new Label { Text = "Offsets", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        file.Controls.Add(_offsetsPath);
        file.Controls.Add(_browse);

        root.Controls.Add(conn, 0, 0);
        root.Controls.Add(file, 0, 1);
        root.Controls.Add(_tabs, 0, 2);
        root.Controls.Add(_log, 0, 3);
        return root;
    }

    private void Log(string message)
    {
        if (_log.InvokeRequired) { _log.BeginInvoke(() => Log(message)); return; }
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }

    /// <summary>Looks for a SysBot checkout so the common case needs no clicking.</summary>
    private void TryAutoDiscover()
    {
        foreach (var root in OffsetSet.LikelyBotFolders())
        {
            var first = OffsetFile.Discover(root).FirstOrDefault();
            if (first is null) continue;
            LoadOffsets(first);
            Log("Once you connect, the file for the game that's running is picked automatically.");
            return;
        }
        Log("No SysBot checkout found automatically — use Browse to pick a PokeDataOffsets file.");
    }

    /// <summary>
    /// After connecting, switch to the offsets file for the game the Switch is
    /// actually running, when one sits in the same bot folder.
    /// </summary>
    private void PickFileForRunningGame(string titleId)
    {
        if (_ctx.OffsetsPath is not { } current) return;
        foreach (var folder in OffsetSet.LikelyBotFolders().Where(f => current.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
        {
            var match = OffsetSet.FindForGame(folder, titleId);
            if (match is null || string.Equals(match, current, StringComparison.OrdinalIgnoreCase)) return;
            Log($"The Switch is running {GameCatalog.NameOf(titleId)}, so switching to {Path.GetFileName(match)}.");
            LoadOffsets(match);
            return;
        }
    }

    private void Disconnect(string message)
    {
        if (InvokeRequired) { BeginInvoke(() => Disconnect(message)); return; }
        _ctx.Client?.Dispose();
        _ctx.Client = null;
        _status.Text = "not connected";
        _status.ForeColor = Color.Gray;
        _disconnect.Enabled = false;
        Log(message);
        _ctx.NotifyChanged();
    }

    private void OnConnectionLost()
    {
        if (InvokeRequired) { BeginInvoke(OnConnectionLost); return; }
        _status.Text = "connection lost";
        _status.ForeColor = Color.Firebrick;
        _disconnect.Enabled = false;
        Log("The connection to the Switch was lost. Press Connect to start again.");
        _ctx.NotifyChanged();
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
            _ctx.Entries = OffsetFile.Parse(source);
            _ctx.OffsetsPath = path;
            _offsetsPath.Text = path;

            var version = OffsetFile.ParseGameVersion(source);
            var chains = _ctx.Entries.Count(e => e.Kind == OffsetKind.PointerChain);
            var flats = _ctx.Entries.Count - chains;
            var bases = _ctx.Entries.Where(e => e.StaticBase is not null).Select(e => e.StaticBase!.Value).Distinct().Count();

            Log($"Loaded {Path.GetFileName(path)}: {chains} pointer chains, {flats} flat addresses"
                + (version is null ? "" : $", game version {version}"));
            if (flats > 0)
                Log($"Flat addresses are read relative to the {(OffsetFile.FlatBaseFor(source) == FlatBase.Main ? "main" : "heap")} base, as SysBot reads them.");
            if (chains > 0)
                Log($"Those {chains} chains share only {bases} static bases — a patch moves the bases, not the trails.");

            _ctx.NotifyChanged();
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
            _ctx.Client?.Dispose();
            var client = new SysBotClient();
            client.ConnectionLost += OnConnectionLost;
            _ctx.Client = client;

            Log($"Connecting to {_ip.Text}:{(int)_port.Value} …");
            await client.ConnectAsync(_ip.Text.Trim(), (int)_port.Value, CancellationToken.None);

            _ctx.MainBase = await client.GetMainNsoBaseAsync(CancellationToken.None);
            _ctx.HeapBase = await client.GetHeapBaseAsync(CancellationToken.None);
            var title = await client.GetTitleIdAsync(CancellationToken.None);

            _status.Text = $"connected — main 0x{_ctx.MainBase:X}  heap 0x{_ctx.HeapBase:X}";
            _status.ForeColor = Color.ForestGreen;
            Log($"Connected. Title {title}, main base 0x{_ctx.MainBase:X}, heap base 0x{_ctx.HeapBase:X}.");
            _disconnect.Enabled = true;
            PickFileForRunningGame(title);
        }
        catch (Exception ex)
        {
            _status.Text = "not connected";
            _status.ForeColor = Color.Firebrick;
            Log($"Connect failed: {ex.Message}");
            Log(Plain.CantConnect(_ip.Text.Trim(), ex));
        }
        finally
        {
            _connect.Enabled = true;
            _ctx.NotifyChanged();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _ctx.Client?.Dispose();
        base.Dispose(disposing);
    }
}
