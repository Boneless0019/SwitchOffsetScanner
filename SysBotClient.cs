using System.Net.Sockets;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Minimal sys-botbase client. The wire format is taken from SysBot.Base's
/// SwitchCommand/SwitchSocketAsync rather than guessed:
///   - commands are ASCII terminated with \r\n
///   - a reply is the payload as ASCII hex plus one terminator byte,
///     so a successful read of N bytes comes back as (N * 2) + 1 bytes;
///     a failed read comes back shorter, often as the terminator alone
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

    /// <summary>
    /// Raised once, from whichever thread noticed, when the connection stops being
    /// usable, so a screen can stop showing "connected" and disable its buttons.
    /// </summary>
    public event Action? ConnectionLost;

    private void MarkFaulted()
    {
        if (_faulted) return;
        _faulted = true;
        ConnectionLost?.Invoke();
    }

    /// <summary>How long a connect may take before a wrong address is reported, rather than waiting ~20 s for Windows to give up.</summary>
    public const int ConnectTimeoutMs = 5_000;

    public async Task ConnectAsync(string ip, int port, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConnectTimeoutMs);
        try
        {
            await _tcp.ConnectAsync(ip, port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Nothing answered at {ip}:{port} within {ConnectTimeoutMs / 1000} seconds.");
        }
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

    /// <summary>
    /// Sends a command and returns the reply line without its terminator.
    ///
    /// sys-botbase does NOT always send a full-length reply. When it cannot read
    /// the memory it was asked for, it answers with just the terminator (peek,
    /// peekMain, peekAbsolute, pointerPeek), or with the hex it managed to read
    /// before the failure followed by the terminator (peekInfinite, which every
    /// large peek goes through). It also answers a bare terminator to
    /// getMainNsoBase/getHeapBase/getTitleID when no game is running. So a reply
    /// is read up to the terminator, never by a fixed byte count: waiting for a
    /// fixed count turned every unreadable address into a 10 s timeout that then
    /// condemned the whole connection.
    /// </summary>
    private async Task<string> ExchangeAsync(string command, int maxPayloadChars, CancellationToken token, int timeoutMs = ReadTimeoutMs)
    {
        if (_stream is null)
            throw new InvalidOperationException("Not connected.");
        if (_faulted)
            throw new InvalidOperationException(
                "This connection was abandoned mid-reply and can no longer be trusted. Reconnect before reading again.");

        var capacity = maxPayloadChars + 1;
        var buffer = new byte[capacity];
        var filled = 0;
        var terminatorAt = -1;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);

        try
        {
            await SendAsync(command, timeout.Token).ConfigureAwait(false);

            while (terminatorAt < 0)
            {
                if (filled == capacity)
                {
                    MarkFaulted();
                    throw new IOException(
                        $"Reply to '{command}' was not terminated as expected - the stream is out of sync.");
                }

                var read = await _stream.ReadAsync(buffer.AsMemory(filled, capacity - filled), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("sys-botbase closed the connection mid-reply.");

                var at = Array.IndexOf(buffer, Terminator, filled, read);
                filled += read;
                if (at < 0)
                    continue;

                // Only one command is ever in flight, so nothing may follow the
                // terminator. Bytes after it mean replies have run together and
                // the next read would start partway through someone else's.
                if (at != filled - 1)
                {
                    MarkFaulted();
                    throw new IOException(
                        $"Reply to '{command}' ran on past its terminator - the stream is out of sync.");
                }
                terminatorAt = at;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            MarkFaulted();
            throw new TimeoutException(
                $"sys-botbase did not answer '{command}' within {timeoutMs} ms.");
        }
        catch
        {
            // Cancelled by the caller, or a socket error. Either way some of the
            // reply may already be buffered, so the stream can no longer be framed.
            MarkFaulted();
            throw;
        }

        return Encoding.ASCII.GetString(buffer, 0, terminatorAt);
    }

    /// <summary>
    /// Sends a read command and decodes its hex reply into exactly <paramref name="length"/> bytes.
    /// Throws <see cref="UnreadableMemoryException"/> - without harming the connection -
    /// when sys-botbase says it could not read all of it.
    /// </summary>
    private async Task<byte[]> ReadAsync(string command, int length, CancellationToken token)
    {
        var payload = await ExchangeAsync(command, length * 2, token).ConfigureAwait(false);

        // Hex comes in pairs. An odd count is the signature of a shifted stream,
        // not of an unreadable address.
        if (payload.Length % 2 != 0)
        {
            MarkFaulted();
            throw new IOException(
                $"Reply to '{command}' had an odd number of hex digits - the stream is out of sync.");
        }

        byte[] data;
        try
        {
            data = Convert.FromHexString(payload);
        }
        catch (FormatException)
        {
            // Non-hex where hex belongs is the other signature of a shifted stream.
            MarkFaulted();
            throw new IOException(
                $"Reply to '{command}' was not valid hex - the stream is out of sync.");
        }

        if (data.Length < length)
            throw new UnreadableMemoryException(command, length, data);
        return data;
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
        // is the id itself rather than hex-encoded bytes - so take it raw.
        var id = await ExchangeAsync("getTitleID", 16, token).ConfigureAwait(false);
        if (id.Length == 0)
            throw new UnreadableMemoryException("getTitleID", 8, []);
        return id.Trim();
    }

    /// <summary>
    /// sys-botbase's own version, e.g. "2.5". SysBot.NET refuses to run on
    /// anything older than 2.5. An old or foreign server that doesn't know the
    /// command never answers, so this waits only <paramref name="timeoutMs"/>,
    /// and a timeout leaves the connection unusable (as every timeout does).
    /// </summary>
    public async Task<string> GetBotbaseVersionAsync(CancellationToken token, int timeoutMs = 3_000)
        => (await ExchangeAsync("getVersion", 32, token, timeoutMs).ConfigureAwait(false)).Trim();

    /// <summary>
    /// The running game's own version as players see it, e.g. "4.0.0" - the same
    /// "game version" command SysBot compares with SVGameVersion before it starts.
    /// Returns null when no game is running or the Switch can't say.
    /// </summary>
    public async Task<string?> GetGameDisplayVersionAsync(CancellationToken token)
    {
        // Answers the version string, or a "nsGetApplicationControlData() failed"
        // line when no game is running. Either way it is one line of text.
        var reply = (await ExchangeAsync("game version", 0x100, token).ConfigureAwait(false)).Trim();
        return reply.Length == 0 || reply.Contains("failed", StringComparison.OrdinalIgnoreCase) ? null : reply;
    }

    /// <summary>
    /// The running game's build id (16 hex digits). It changes whenever the game's
    /// code changes, so it spots an update even when the version text does not.
    /// Null when no game is running.
    /// </summary>
    public async Task<string?> GetBuildIdAsync(CancellationToken token)
    {
        var reply = (await ExchangeAsync("getBuildID", 16, token).ConfigureAwait(false)).Trim();
        return reply.Length == 0 ? null : reply.ToUpperInvariant();
    }

    /// <summary>The running game's title version number (Nintendo's internal counter). Null when no game is running.</summary>
    public async Task<ulong?> GetTitleVersionAsync(CancellationToken token)
    {
        var reply = (await ExchangeAsync("getTitleVersion", 16, token).ConfigureAwait(false)).Trim();
        return reply.Length > 0 && ulong.TryParse(reply, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : null;
    }

    public Task<byte[]> PeekAbsoluteAsync(ulong address, int count, CancellationToken token)
        => ReadAsync($"peekAbsolute 0x{address:X16} {count}", count, token);

    /// <summary>Reads at heap base + <paramref name="offset"/>, like SysBot's ReadBytesAsync.</summary>
    public Task<byte[]> PeekHeapAsync(ulong offset, int count, CancellationToken token)
        => ReadAsync($"peek 0x{offset:X16} {count}", count, token);

    /// <summary>Reads at main NSO base + <paramref name="offset"/>, like SysBot's ReadBytesMainAsync.</summary>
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

/// <summary>
/// sys-botbase answered, but could not read (all of) the memory asked for: the
/// address is unmapped, a pointer chain led nowhere, or no game is running.
/// This is information about the address, not about the link - the reply was
/// framed correctly, so the connection stays usable.
/// </summary>
public sealed class UnreadableMemoryException(string command, int requested, byte[] partial)
    : IOException(partial.Length == 0
        ? $"sys-botbase could not read memory for '{command}' (unmapped address, or no game running)."
        : $"sys-botbase read only {partial.Length} of {requested} bytes for '{command}' before reaching unreadable memory.")
{
    /// <summary>The bytes read before the failure. Empty when nothing could be read.</summary>
    public byte[] Partial { get; } = partial;
}
