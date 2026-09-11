namespace SwitchOffsetScanner;

/// <summary>One capture of the watched region.</summary>
public sealed class Frame
{
    public required int Index { get; init; }
    public required DateTime Taken { get; init; }
    public string Label { get; set; } = "";

    /// <summary>Only the addresses whose value differs from the baseline. See <see cref="Recorder"/>.</summary>
    public required Dictionary<int, byte> Changes { get; init; }

    public override string ToString()
        => $"#{Index}  {Taken:HH:mm:ss}  {Changes.Count} changed" + (Label.Length > 0 ? $"  \"{Label}\"" : "");
}

/// <summary>
/// Captures a region repeatedly so you can do a trade and pick the interesting
/// moments afterwards, instead of trying to click at the exact instant a surprise
/// trade matches.
///
/// Frames are stored as deltas against the first capture. Almost nothing in a
/// memory region changes between ticks, so a full frame per tick would be
/// gigabytes while the deltas are kilobytes.
/// </summary>
public sealed class Recorder
{
    private byte[] _baseline = [];

    public ulong Start { get; private set; }
    public int Length { get; private set; }
    public List<Frame> Frames { get; } = [];
    public bool HasBaseline => _baseline.Length > 0;

    public byte ValueAt(Frame frame, int index)
        => frame.Changes.TryGetValue(index, out var v) ? v : _baseline[index];

    public ulong AddressOf(int index) => Start + (ulong)index;

    public void Reset(ulong start, int length)
    {
        Start = start;
        Length = length;
        _baseline = [];
        Frames.Clear();
    }

    /// <summary>Captures one frame. The first becomes the baseline every later frame diffs against.</summary>
    public async Task<Frame> CaptureAsync(SysBotClient client, string label, CancellationToken token)
    {
        var data = await RegionReader.ReadAsync(client, Start, Length, null, token).ConfigureAwait(false);
        return CaptureFrom(data, label);
    }

    /// <summary>The diff half of a capture, split out so it can be tested without a console.</summary>
    public Frame CaptureFrom(byte[] data, string label)
    {
        if (_baseline.Length == 0)
        {
            _baseline = data;
            var first = new Frame { Index = 0, Taken = DateTime.Now, Changes = [] , Label = label };
            Frames.Add(first);
            return first;
        }

        var changes = new Dictionary<int, byte>();
        var shared = Math.Min(data.Length, _baseline.Length);
        for (int i = 0; i < shared; i++)
        {
            if (data[i] != _baseline[i])
                changes[i] = data[i];
        }

        var frame = new Frame { Index = Frames.Count, Taken = DateTime.Now, Changes = changes, Label = label };
        Frames.Add(frame);
        return frame;
    }

    /// <summary>
    /// Keeps only the indices whose value matches every (frame, expected byte) pair.
    /// Three states is usually enough to go from millions of candidates to a handful.
    /// </summary>
    public IReadOnlyList<int> Intersect(IReadOnlyList<(Frame Frame, byte Expected)> conditions)
    {
        if (conditions.Count == 0 || !HasBaseline)
            return [];

        var survivors = new List<int>();
        for (int i = 0; i < _baseline.Length; i++)
        {
            var ok = true;
            foreach (var (frame, expected) in conditions)
            {
                if (ValueAt(frame, i) != expected) { ok = false; break; }
            }
            if (ok) survivors.Add(i);
        }
        return survivors;
    }

    /// <summary>Finds a literal byte pattern in the baseline — for a trainer name or a known PK blob.</summary>
    public IReadOnlyList<int> FindPattern(ReadOnlySpan<byte> pattern)
    {
        var hits = new List<int>();
        if (pattern.Length == 0 || _baseline.Length < pattern.Length)
            return hits;

        for (int i = 0; i <= _baseline.Length - pattern.Length; i++)
        {
            var match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (_baseline[i + j] != pattern[j]) { match = false; break; }
            }
            if (match) hits.Add(i);
        }
        return hits;
    }
}
