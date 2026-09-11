namespace SwitchOffsetScanner;

/// <summary>Connection and loaded offsets, shared by every tab.</summary>
public sealed class ScannerContext
{
    public SysBotClient? Client { get; set; }
    public IReadOnlyList<OffsetEntry> Entries { get; set; } = [];
    public string? OffsetsPath { get; set; }
    public ulong MainBase { get; set; }
    public ulong HeapBase { get; set; }

    public bool Connected => Client?.Connected == true;

    public Action<string> Log { get; set; } = _ => { };

    /// <summary>Health Check publishes what it found so Base Sweep can offer the broken ones.</summary>
    public IReadOnlyList<HealthResult> LastHealth { get; set; } = [];

    public event Action? Changed;

    public void NotifyChanged() => Changed?.Invoke();

    public SysBotClient Require()
        => Client is { Connected: true } c ? c : throw new InvalidOperationException("Not connected.");
}
