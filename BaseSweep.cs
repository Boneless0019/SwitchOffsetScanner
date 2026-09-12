namespace SwitchOffsetScanner;

public sealed record SweepHit(long CandidateBase, long Delta, ulong Resolved, Health Health, string Detail);

/// <summary>
/// Recovers a moved static base by keeping the old trail and sweeping the base.
///
/// This is deliberately not a general pointer search. A patch shifts the static
/// base while the trailing hops — struct field offsets in the game's own data —
/// stay put. So the unknown is one number, not a whole chain, and you can simply
/// try candidates: resolve [candidate, ...oldTrail] and judge what it lands on
/// with the same test the health check uses.
///
/// A generic pointer search would need full RAM dumps and a tool like
/// PointerSearcher-SSD. This needs one round trip per candidate.
/// </summary>
public static class BaseSweep
{
    /// <summary>Pointers are 8-byte aligned, so stepping by 8 loses nothing.</summary>
    public const int DefaultStep = 8;

    public const int DefaultRange = 0x20000; // +/- 128 KB

    public static async Task<IReadOnlyList<SweepHit>> SweepAsync(
        SysBotClient client,
        OffsetEntry entry,
        int range,
        int step,
        IProgress<(int Done, int Total, int Found)>? progress,
        CancellationToken token)
    {
        if (entry.Kind != OffsetKind.PointerChain || entry.Jumps.Count == 0)
            return [];

        var oldBase = entry.Jumps[0];
        var trail = entry.Jumps.Skip(1).ToArray();
        var hits = new List<SweepHit>();

        var candidates = (range * 2 / step) + 1;
        var done = 0;

        for (long offset = -range; offset <= range; offset += step)
        {
            token.ThrowIfCancellationRequested();
            done++;
            if ((done & 0x3F) == 0)
                progress?.Report((done, candidates, hits.Count));

            var candidate = oldBase + offset;
            if (candidate <= 0)
                continue;

            var jumps = new long[trail.Length + 1];
            jumps[0] = candidate;
            trail.CopyTo(jumps, 1);

            ulong resolved;
            try
            {
                resolved = await client.PointerAllAsync(jumps, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An unmapped candidate is the normal case here and must stay
                // quiet. A dead or desynchronised connection is not: swallowing
                // that turns "the console went away" into "no candidate found",
                // and the user goes off rewriting an offsets file that was right.
                ThrowIfConnectionIsGone(client, done, ex);
                continue;
            }

            if (resolved == 0)
                continue;

            byte[] sample;
            try
            {
                sample = await client.PeekAbsoluteAsync(resolved, 0x40, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ThrowIfConnectionIsGone(client, done, ex);
                continue;
            }

            var (health, detail) = HealthCheck.JudgeSample(entry.Name, sample);
            if (health == Health.Good)
                hits.Add(new SweepHit(candidate, offset, resolved, health, detail));
        }

        progress?.Report((candidates, candidates, hits.Count));
        return hits;
    }

    /// <summary>
    /// A sweep runs tens of thousands of round trips, so it cannot report every
    /// failed candidate — but it must not report a broken link as a clean miss.
    /// SysBotClient latches itself as unusable the moment a reply is abandoned or
    /// mis-framed, so Connected is the honest signal for "stop, this run is void".
    /// </summary>
    private static void ThrowIfConnectionIsGone(SysBotClient client, int done, Exception cause)
    {
        if (client.Connected)
            return;
        throw new IOException(
            $"The connection failed {done:N0} candidate(s) into the sweep, so these results are not trustworthy. Reconnect and run it again.",
            cause);
    }

    /// <summary>
    /// Once one base is recovered, try the same displacement on the others. Patches
    /// usually move everything in a region together, so this often fixes the rest of
    /// the file without another sweep.
    /// </summary>
    public static async Task<IReadOnlyList<(OffsetEntry Entry, SweepHit? Hit)>> ApplyDeltaAsync(
        SysBotClient client,
        IEnumerable<OffsetEntry> entries,
        long delta,
        CancellationToken token)
    {
        var results = new List<(OffsetEntry, SweepHit?)>();

        foreach (var entry in entries)
        {
            if (entry.Kind != OffsetKind.PointerChain || entry.Jumps.Count == 0)
            {
                results.Add((entry, null));
                continue;
            }

            var jumps = entry.Jumps.ToArray();
            jumps[0] += delta;

            try
            {
                var resolved = await client.PointerAllAsync(jumps, token).ConfigureAwait(false);
                if (resolved == 0)
                {
                    results.Add((entry, null));
                    continue;
                }
                var sample = await client.PeekAbsoluteAsync(resolved, 0x40, token).ConfigureAwait(false);
                var (health, detail) = HealthCheck.JudgeSample(entry.Name, sample);
                results.Add((entry, new SweepHit(jumps[0], delta, resolved, health, detail)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Same reasoning as the sweep: one entry failing is information,
                // the connection dying makes every remaining verdict meaningless.
                ThrowIfConnectionIsGone(client, results.Count, ex);
                results.Add((entry, new SweepHit(jumps[0], delta, 0, Health.Broken, ex.Message)));
            }
        }

        return results;
    }
}
