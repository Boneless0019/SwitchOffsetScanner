namespace SwitchOffsetScanner;

/// <summary>A pointer chain SysBot can use to reach an address, found through an object a known chain already reaches.</summary>
public sealed record ChainBack(string Via, IReadOnlyList<long> Jumps, ulong Object, long Offset)
{
    /// <summary>The chain written the way PokeDataOffsets files write it.</summary>
    public string Display => $"[{string.Join(", ", Jumps.Select(j => j < 0 ? $"-0x{-j:X}" : $"0x{j:X}"))}]";
}

/// <summary>
/// Turns an address found by Recover into something SysBot can use.
///
/// A heap address changes every time the game starts, so on its own it can't go
/// in a PokeDataOffsets file: it needs a chain of pointers that starts in the
/// game's own data. Rather than a full RAM-dump pointer search, this follows the
/// chains the offsets file already has, one hop at a time, and notes every game
/// object they pass through. When the found address sits inside one of those
/// objects, the chain to that object plus the distance into it is a chain SysBot
/// can follow on every boot.
/// </summary>
public static class ChainFinder
{
    /// <summary>How far into an object a field may be. Game objects are rarely bigger than this.</summary>
    public const long MaxObjectSize = 0x10000;

    /// <summary>A game object some known chain passes through, and the chain prefix that reaches it.</summary>
    public sealed record KnownObject(string Via, IReadOnlyList<long> Prefix, ulong Address);

    /// <summary>
    /// Follows every pointer chain in <paramref name="entries"/> one hop at a time
    /// and returns the objects passed through, without repeats.
    /// </summary>
    public static async Task<IReadOnlyList<KnownObject>> ObjectsAsync(
        SysBotClient client, IEnumerable<OffsetEntry> entries, CancellationToken token)
    {
        var seen = new HashSet<string>();
        var found = new List<KnownObject>();

        foreach (var entry in entries.Where(e => e.Kind == OffsetKind.PointerChain && e.Jumps.Count >= 2))
        {
            // Prefix of k jumps (all but the field offset at the end): the object it reaches
            // is pointerAll(prefix + [0]).
            for (int k = 1; k < entry.Jumps.Count; k++)
            {
                token.ThrowIfCancellationRequested();
                var prefix = entry.Jumps.Take(k).ToArray();
                if (!seen.Add(string.Join(",", prefix)))
                    continue;

                ulong address;
                try
                {
                    address = await client.PointerAllAsync([.. prefix, 0], token).ConfigureAwait(false);
                }
                catch (UnreadableMemoryException)
                {
                    break; // the rest of this chain can't be followed either
                }
                catch (Exception) when (!client.Connected)
                {
                    throw new IOException("The Switch stopped answering while following the known chains. Reconnect and try again.");
                }

                if (address == 0)
                    break;
                found.Add(new KnownObject(entry.Name, prefix, address));
            }
        }
        return found;
    }

    /// <summary>
    /// The chains that reach <paramref name="target"/> through a known object,
    /// shortest distance into the object first, and longest prefix first among
    /// equals (a deeper object is a tighter fit).
    /// </summary>
    public static IReadOnlyList<ChainBack> Match(IEnumerable<KnownObject> objects, ulong target)
        => objects
            .Where(o => target >= o.Address && target - o.Address < (ulong)MaxObjectSize)
            .Select(o => new ChainBack(o.Via, [.. o.Prefix, (long)(target - o.Address)], o.Address, (long)(target - o.Address)))
            .OrderBy(c => c.Offset)
            .ThenByDescending(c => c.Jumps.Count)
            .ToList();

    /// <summary>Finds chains to <paramref name="target"/> and keeps only those the Switch confirms really lead there.</summary>
    public static async Task<IReadOnlyList<ChainBack>> FindAsync(
        SysBotClient client, IEnumerable<OffsetEntry> entries, ulong target, CancellationToken token)
    {
        var objects = await ObjectsAsync(client, entries, token).ConfigureAwait(false);
        var confirmed = new List<ChainBack>();
        foreach (var chain in Match(objects, target).Take(10))
        {
            try
            {
                if (await client.PointerAllAsync(chain.Jumps, token).ConfigureAwait(false) == target)
                    confirmed.Add(chain);
            }
            catch (UnreadableMemoryException) { }
        }
        return confirmed;
    }
}
