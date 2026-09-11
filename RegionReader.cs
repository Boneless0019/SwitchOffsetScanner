namespace SwitchOffsetScanner;

/// <summary>
/// Reads a span of memory in chunks. sys-botbase answers in ASCII hex, so a read
/// costs twice its size on the wire — chunking keeps a single reply from stalling
/// the socket, and lets a long read report progress and be cancelled.
/// </summary>
public static class RegionReader
{
    public const int ChunkSize = 0x8000; // 32 KB per request -> 64 KB of hex on the wire

    public static async Task<byte[]> ReadAsync(
        SysBotClient client,
        ulong start,
        int length,
        IProgress<int>? progress,
        CancellationToken token)
    {
        var buffer = new byte[length];
        var done = 0;

        while (done < length)
        {
            token.ThrowIfCancellationRequested();
            var take = Math.Min(ChunkSize, length - done);
            var chunk = await client.PeekAbsoluteAsync(start + (ulong)done, take, token).ConfigureAwait(false);
            // A short reply means we walked off mapped memory; keep what we have.
            if (chunk.Length == 0)
                break;
            chunk.CopyTo(buffer, done);
            done += chunk.Length;
            progress?.Report(done);
            if (chunk.Length < take)
                break;
        }

        return done == length ? buffer : buffer[..done];
    }
}
