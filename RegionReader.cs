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
            byte[] chunk;
            try
            {
                chunk = await client.PeekAbsoluteAsync(start + (ulong)done, take, token).ConfigureAwait(false);
            }
            catch (UnreadableMemoryException ex) when (done > 0 || ex.Partial.Length > 0)
            {
                // We walked off the end of mapped memory. sys-botbase hands back
                // whatever it read before the gap, so keep that and stop here.
                // (If nothing at all was readable, the exception goes to the caller.)
                ex.Partial.CopyTo(buffer, done);
                done += ex.Partial.Length;
                progress?.Report(done);
                break;
            }
            chunk.CopyTo(buffer, done);
            done += chunk.Length;
            progress?.Report(done);
        }

        return done == length ? buffer : buffer[..done];
    }
}
