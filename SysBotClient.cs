using System.Net.Sockets;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Minimal sys-botbase client. The wire format is taken from SysBot.Base's
/// SwitchCommand/SwitchSocketAsync rather than guessed:
///   - commands are ASCII terminated with \r\n
///   - a reply is the payload as ASCII hex plus one terminator byte,
///     so a read of N bytes comes back as (N * 2) + 1 bytes
///   - pointer jumps are encoded in DECIMAL, space separated
///   - pointerAll returns 8 big-endian bytes
/// </summary>
public sealed class SysBotClient : IDisposable
{
    private readonly TcpClient _tcp = new();
    private NetworkStream? _stream;

    public bool Connected => _tcp.Connected;

    public async Task ConnectAsync(string ip, int port, CancellationToken token)
    {
        await _tcp.ConnectAsync(ip, port, token).ConfigureAwait(false);
        _stream = _tcp.GetStream();
        // sys-botbase drops idle sockets; the bot sets these too.
        _tcp.NoDelay = true;
        _tcp.ReceiveTimeout = 10_000;
        _tcp.SendTimeout = 10_000;
    }

    private async Task SendAsync(string command, CancellationToken token)
    {
        if (_stream is null)
            throw new InvalidOperationException("Not connected.");
        var bytes = Encoding.ASCII.GetBytes(command + "\r\n");
        await _stream.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    /// <summary>Sends a command and decodes the hex reply into <paramref name="length"/> bytes.</summary>
    private async Task<byte[]> ReadAsync(string command, int length, CancellationToken token)
    {
        if (_stream is null)
            throw new InvalidOperationException("Not connected.");

        await SendAsync(command, token).ConfigureAwait(false);

        var expected = (length * 2) + 1;
        var buffer = new byte[expected];
        var filled = 0;
        while (filled < expected)
        {
            var read = await _stream.ReadAsync(buffer.AsMemory(filled, expected - filled), token).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("sys-botbase closed the connection mid-reply.");
            filled += read;
        }

        var result = new byte[length];
        for (int i = 0; i < length; i++)
        {
            var hex = Encoding.ASCII.GetString(buffer, i * 2, 2);
            result[i] = Convert.ToByte(hex, 16);
        }
        return result;
    }

    private static ulong ToUInt64BigEndian(byte[] data)
    {
        Array.Reverse(data, 0, sizeof(ulong));
        return BitConverter.ToUInt64(data, 0);
    }

    public async Task<ulong> GetMainNsoBaseAsync(CancellationToken token)
        => ToUInt64BigEndian(await ReadAsync("getMainNsoBase", sizeof(ulong), token).ConfigureAwait(false));

    public async Task<ulong> GetHeapBaseAsync(CancellationToken token)
        => ToUInt64BigEndian(await ReadAsync("getHeapBase", sizeof(ulong), token).ConfigureAwait(false));

    public async Task<string> GetTitleIdAsync(CancellationToken token)
    {
        // getTitleID answers with 16 ASCII hex characters and a terminator, which
        // is the id itself rather than hex-encoded bytes — so read it raw.
        if (_stream is null)
            throw new InvalidOperationException("Not connected.");
        await SendAsync("getTitleID", token).ConfigureAwait(false);
        var buffer = new byte[17];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await _stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), token).ConfigureAwait(false);
            if (read == 0) break;
            filled += read;
        }
        return Encoding.ASCII.GetString(buffer, 0, Math.Max(0, filled - 1)).Trim();
    }

    public Task<byte[]> PeekAbsoluteAsync(ulong address, int count, CancellationToken token)
        => ReadAsync($"peekAbsolute 0x{address:X16} {count}", count, token);

    public Task<byte[]> PeekMainAsync(ulong offset, int count, CancellationToken token)
        => ReadAsync($"peekMain 0x{offset:X16} {count}", count, token);

    /// <summary>Resolves a pointer chain to its final absolute address. Returns 0 when it fails.</summary>
    public async Task<ulong> PointerAllAsync(IEnumerable<long> jumps, CancellationToken token)
    {
        var encoded = string.Concat(jumps.Select(j => $" {j}"));
        var data = await ReadAsync($"pointerAll{encoded}", sizeof(ulong), token).ConfigureAwait(false);
        return ToUInt64BigEndian(data);
    }

    /// <summary>Reads bytes from the end of a pointer chain in one round trip.</summary>
    public Task<byte[]> PointerPeekAsync(IEnumerable<long> jumps, int count, CancellationToken token)
    {
        var encoded = string.Concat(jumps.Select(j => $" {j}"));
        return ReadAsync($"pointerPeek {count}{encoded}", count, token);
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _tcp.Dispose();
    }
}
