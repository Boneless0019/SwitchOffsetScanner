using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// A tiny stand-in for sys-botbase on a loopback port, used only by the
/// self-tests. It copies the replies of sys-botbase 2.5 (commands.c / main.c),
/// including the ones that matter most here: a read it can't complete answers
/// with just the terminator, and a large read that fails partway answers with
/// the hex it got before the gap, then the terminator.
/// </summary>
public sealed class FakeSysBotBase : IDisposable
{
    // sys-botbase's peekInfinite reads in chunks of MAX_LINE_LENGTH (344 * 32 * 2).
    private const int PeekChunk = 344 * 32 * 2;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<(ulong Start, byte[] Data)> _regions = [];
    private readonly CancellationTokenSource _stop = new();

    public ulong MainBase { get; init; } = 0x8000_0000;
    public ulong HeapBase { get; init; } = 0x2_0000_0000;
    public string TitleId { get; set; } = "0100A3D008C5C000";
    public string GameVersion { get; set; } = "4.0.0";
    public string BuildId { get; set; } = "0123456789ABCDEF";
    public ulong TitleVersion { get; set; } = 0x0004_0000;
    public string BotbaseVersion { get; set; } = "2.5";

    /// <summary>When true, getVersion is ignored, like a server that isn't sys-botbase (or a very old one).</summary>
    public bool SilentOnGetVersion { get; set; }

    /// <summary>When false, base and title queries answer a bare terminator, as with no game running.</summary>
    public bool GameRunning { get; set; } = true;

    /// <summary>Every command received, in order.</summary>
    public List<string> Commands { get; } = [];

    /// <summary>When set, the next command is answered with exactly this text instead.</summary>
    public string? NextRawReply { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeSysBotBase()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Maps memory at an absolute address.</summary>
    public void Map(ulong start, byte[] data) => _regions.Add((start, data));

    /// <summary>Writes bytes into memory that is already mapped.</summary>
    public void Poke(ulong address, byte[] bytes)
    {
        var (start, data) = _regions.First(r => address >= r.Start && address + (ulong)bytes.Length <= r.Start + (ulong)r.Data.Length);
        bytes.CopyTo(data, (int)(address - start));
    }

    /// <summary>Writes a little-endian pointer into mapped memory.</summary>
    public void WritePointer(ulong address, ulong value) => Poke(address, BitConverter.GetBytes(value));

    private bool TryRead(ulong address, int count, out byte[] result)
    {
        foreach (var (start, data) in _regions)
        {
            if (address >= start && address + (ulong)count <= start + (ulong)data.Length)
            {
                result = data.AsSpan((int)(address - start), count).ToArray();
                return true;
            }
        }
        result = [];
        return false;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(_stop.Token)) is not null)
            {
                lock (Commands) Commands.Add(line);
                var reply = NextRawReply ?? Answer(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                NextRawReply = null;
                if (reply.Length > 0)
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), _stop.Token);
            }
        }
        catch
        {
            // Client went away or the fake is shutting down.
        }
    }

    private string Answer(string[] a)
    {
        switch (a[0])
        {
            case "getMainNsoBase": return GameRunning ? $"{MainBase:X16}\n" : "\n";
            case "getHeapBase": return GameRunning ? $"{HeapBase:X16}\n" : "\n";
            case "getTitleID": return GameRunning ? $"{TitleId}\n" : "\n";
            case "getTitleVersion": return GameRunning ? $"{TitleVersion:X16}\n" : "\n";
            case "getBuildID": return GameRunning ? $"{BuildId.ToLowerInvariant()}\n" : "\n";
            case "getVersion": return SilentOnGetVersion ? "" : $"{BotbaseVersion}\n";
            case "game" when a.Length == 2 && a[1] == "version":
                return GameRunning ? $"{GameVersion}\n" : "nsGetApplicationControlData() failed: 0x7f\n";
            case "peek": return PeekInfinite(HeapBase + Num(a[1]), (int)Num(a[2]));
            case "peekMain": return PeekInfinite(MainBase + Num(a[1]), (int)Num(a[2]));
            case "peekAbsolute": return PeekInfinite(Num(a[1]), (int)Num(a[2]));
            case "pointerAll":
            {
                var jumps = a.Skip(1).Select(long.Parse).ToArray();
                var solved = Follow(jumps[..^1]);
                if (solved != 0) solved = (ulong)((long)solved + jumps[^1]);
                return $"{solved:X16}\n";
            }
            case "pointerPeek":
            {
                // No validation, like the real one: a failed chain peeks near 0.
                var size = (int)Num(a[1]);
                var jumps = a.Skip(2).Select(long.Parse).ToArray();
                var solved = (ulong)((long)Follow(jumps[..^1]) + jumps[^1]);
                return TryRead(solved, size, out var d) ? Convert.ToHexString(d) + "\n" : "\n";
            }
            default:
                // Unknown or malformed commands get no reply at all.
                return "";
        }
    }

    // followMainPointer: main + j0 is read as a pointer, then each later jump is
    // added and dereferenced. 0 means the chain failed.
    private ulong Follow(long[] jumps)
    {
        if (!TryRead((ulong)((long)MainBase + jumps[0]), 8, out var d))
            return 0;
        var offset = BitConverter.ToUInt64(d);
        for (int i = 1; i < jumps.Length; i++)
        {
            if (!TryRead((ulong)((long)offset + jumps[i]), 8, out d))
                return 0;
            offset = BitConverter.ToUInt64(d);
            if (offset == 0)
                break;
        }
        return offset;
    }

    private string PeekInfinite(ulong address, int size)
    {
        var sb = new StringBuilder();
        var fetched = 0;
        while (fetched < size)
        {
            var take = Math.Min(PeekChunk, size - fetched);
            if (!TryRead(address + (ulong)fetched, take, out var d))
                break; // prints what it has, then the terminator
            sb.Append(Convert.ToHexString(d));
            fetched += take;
        }
        return sb.Append('\n').ToString();
    }

    private static ulong Num(string s)
        => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(s, CultureInfo.InvariantCulture);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
