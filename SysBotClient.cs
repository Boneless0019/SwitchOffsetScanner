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
    // sys-botbase terminates every reply with a single '\n'. Checking it is the
    // only way to know a reply was framed as expected: the payload is ASCII hex,
    // so a stream that has slipped by an even number of characters still decodes
    // cleanly and hands back a plausible value for the wrong address.
    private const byte Terminator = (byte)'\n';

    // Socket.ReceiveTimeout governs SYNCHRONOUS reads only - NetworkStream.ReadAsync
    // ignores it entirely - so every async read needs its own linked timeout or a
    // sleeping console hangs the caller forever.
    private const int ReadTimeoutMs = 10_000;

    private readonly TcpClient _tcp = new();
    private NetworkStream? _stream;

    // Latched whenever a read is abandoned for any reason: cancelled, timed out,
    // or badly framed. The unread tail of that reply is still sitting in the
    // socket buffer, so every later read would be shifted by an unknown amount.
    // This protocol carries no request ids, so there is nothing to resync
    // against - the only honest option is to refuse the connection from then on.
    private bool _faulted;

    // Deliberately includes the fault latch: callers use this to enable buttons,
    // and a desynchronised socket must not look usable.
    public bool Connected => _tcp.Connected && !_faulted;

    public async Task ConnectAsync(string ip, int port, CancellationToken token)
    {
        await _tcp.ConnectAsync(ip, port, token).ConfigureAwait(false);
        _stream = _tcp.GetStream();
        // sys-botbase drops idle sockets; the bot sets these too. Note that the
        // two timeouts below apply to synchronous I/O only and do NOT bound the
        // ReadAsync calls in this class - ReadTimeoutMs is what actually does.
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
        if (_faulted)
            throw new InvalidOperationException(
                "This connection was abandoned mid-reply and can no longer be trusted. Reconnect before reading again.");

        var expected = (length * 2) + 1;
        var buffer = new byte[expected];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadTimeoutMs);

        try
        {
            await SendAsync(command, timeout.Token).ConfigureAwait(false);

            var filled = 0;
            while (filled < expected)
            {
                var read = await _stream.ReadAsync(buffer.AsMemory(filled, expected - filled), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("sys-botbase closed the connection mid-reply.");
                filled += read;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _faulted = true;
            throw new TimeoutException(
                $"sys-botbase did not answer '{command}' within {ReadTimeoutMs} ms.");
        }
        catch
        {
            // Cancelled by the caller, or a socket error. Either way some of the
            // reply may already be buffered, so the stream can no longer be framed.
            _faulted = true;
            throw;
        }

        if (buffer[expected - 1] != Terminator)
        {
            _faulted = true;
            throw new IOException(
                $"Reply to '{command}' was not terminated as expected - the stream is out of sync.");
        }

        var result = new byte[length];
        try
        {
            for (int i = 0; i < length; i++)
            {
                var hex = Encoding.ASCII.GetString(buffer, i * 2, 2);
                result[i] = Convert.ToByte(hex, 16);
            }
        }
        catch (FormatException)
        {
            // Non-hex where hex belongs is the other signature of a shifted stream.
            _faulted = true;
            throw new IOException(
                $"Reply to '{command}' was not valid hex - the stream is out of sync.");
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
        if (_faulted)
            throw new InvalidOperationException(
                "This connection was abandoned mid-reply and can no longer be trusted. Reconnect before reading again.");

        var buffer = new byte[17];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadTimeoutMs);

        try
        {
            await SendAsync("getTitleID", timeout.Token).ConfigureAwait(false);
            var filled = 0;
            while (filled < buffer.Length)
            {
                var read = await _stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), timeout.Token).ConfigureAwait(false);
                // Every other read path throws on a mid-reply close; this one used
                // to break and hand back a truncated id that looked genuine.
                if (read == 0)
                    throw new IOException("sys-botbase closed the connection mid-reply.");
                filled += read;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _faulted = true;
            throw new TimeoutException($"sys-botbase did not answer 'getTitleID' within {ReadTimeoutMs} ms.");
        }
        catch
        {
            _faulted = true;
            throw;
        }

        if (buffer[^1] != Terminator)
        {
            _faulted = true;
            throw new IOException("Reply to 'getTitleID' was not terminated as expected - the stream is out of sync.");
        }

        return Encoding.ASCII.GetString(buffer, 0, buffer.Length - 1).Trim();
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
