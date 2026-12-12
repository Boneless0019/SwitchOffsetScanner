namespace SwitchOffsetScanner;

public sealed record SweepHit(long CandidateBase, long Delta, ulong Resolved, Health Health, string Detail);

/// <summary>What applying one shift to a moved static base showed.</summary>
public sealed record BaseApplyResult(long OldBase, IReadOnlyList<string> Chains, bool Fixed, string Detail);

/// <summary>
/// Recovers a moved static base by keeping the old trail and sweeping the base.
///
/// This is deliberately not a general pointer search. A patch shifts the static
/// base while the trailing hops — struct field offsets in the game's own data —
/// stay put. So the unknown is one number, not a whole chain, and you can simply
/// try candidates: resolve [candidate, ...oldTrail] and judge what it lands on.
///
/// A candidate only counts when every chain on the same static base agrees with
/// it, by the same bar Fix my bot uses. Bases move as a whole, so a real hit
/// fixes its siblings and a lucky one doesn't. And by default only slots in the
/// game's pointer table that actually hold a pointer are tried, which cuts tens
/// of thousands of round trips to a few hundred.
/// </summary>
public static class BaseSweep
{
    /// <summary>Pointers are 8-byte aligned, so stepping by 8 loses nothing; the step must stay a multiple of 8.</summary>
    public const int DefaultStep = 8;

    public const int DefaultRange = 0x20000; // +/- 128 KB

    public static bool IsValidStep(long step) => step > 0 && step % 8 == 0;

    public static async Task<IReadOnlyList<SweepHit>> SweepAsync(
        SysBotClient client,
        OffsetEntry entry,
        IReadOnlyList<OffsetEntry> allEntries,
        int range,
        int step,
        bool onlyPointerSlots,
        string? trainer,
        IProgress<(int Done, int Total, int Found)>? progress,
        CancellationToken token)
    {
        if (entry.Kind != OffsetKind.PointerChain || entry.Jumps.Count == 0)
            return [];
        if (!IsValidStep(step))
            throw new ArgumentException("The step must be a multiple of 8, because pointers sit on 8-byte boundaries.", nameof(step));

        var oldBase = entry.Jumps[0];
        var group = Fixer.SiblingsOf(entry, allEntries);

        IReadOnlyList<long> deltas;
        if (onlyPointerSlots)
        {
            var main = await client.GetMainNsoBaseAsync(token).ConfigureAwait(false);
            var heap = await client.GetHeapBaseAsync(token).ConfigureAwait(false);
            deltas = (await Fixer.CandidateDeltasAsync(client, oldBase, main, heap, token, range).ConfigureAwait(false))
                .Where(d => Math.Abs(d) <= range && d % step == 0)
                .ToList();
        }
        else
        {
            var list = new List<long>();
            for (long d = -range; d <= range; d += step)
                if (oldBase + d > 0) list.Add(d);
            deltas = list;
        }

        var hits = new List<SweepHit>();
        for (int i = 0; i < deltas.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if ((i & 0x3F) == 0)
                progress?.Report((i, deltas.Count, hits.Count));

            var delta = deltas[i];
            try
            {
                var hit = group.Count > 0
                    ? await TryGroupAsync(client, group, oldBase, delta, trainer, token).ConfigureAwait(false)
                    : await TryAloneAsync(client, entry, delta, trainer, token).ConfigureAwait(false);
                if (hit is not null)
                    hits.Add(hit);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An unmapped candidate is the normal case here and must stay
                // quiet. A dead or desynchronised connection is not: swallowing
                // that turns "the console went away" into "no candidate found",
                // and the user goes off rewriting an offsets file that was right.
                ThrowIfConnectionIsGone(client, i + 1, ex);
            }
        }

        progress?.Report((deltas.Count, deltas.Count, hits.Count));
        return hits;
    }

    private static async Task<SweepHit?> TryGroupAsync(
        SysBotClient client, IReadOnlyList<OffsetEntry> group, long oldBase, long delta, string? trainer, CancellationToken token)
    {
        var check = await Fixer.CheckShiftAsync(client, group, delta, trainer, viaKnownShift: false, token).ConfigureAwait(false);
        if (!check.Accepted)
            return null;

        var jumps = group[0].Jumps.ToArray();
        jumps[0] += delta;
        var resolved = await client.PointerAllAsync(jumps, token).ConfigureAwait(false);
        var detail = group.Count == 1
            ? check.Evidence
            : $"all {group.Count} chains on this base agree: {check.Evidence}";
        return new SweepHit(oldBase + delta, delta, resolved, Health.Good, detail);
    }

    /// <summary>
    /// Trade-only chains have no siblings that can be judged outside a trade, so
    /// they fall back to judging the one chain, and never count as confirmed.
    /// </summary>
    private static async Task<SweepHit?> TryAloneAsync(
        SysBotClient client, OffsetEntry entry, long delta, string? trainer, CancellationToken token)
    {
        var jumps = entry.Jumps.ToArray();
        jumps[0] += delta;
        ulong resolved;
        try { resolved = await client.PointerAllAsync(jumps, token).ConfigureAwait(false); }
        catch (UnreadableMemoryException) { return null; }
        if (resolved == 0)
            return null;

        byte[] sample;
        try { sample = await client.PeekAbsoluteAsync(resolved, 0x40, token).ConfigureAwait(false); }
        catch (UnreadableMemoryException) { return null; }

        var (health, detail) = HealthCheck.JudgeSample(entry.Name, sample, trainer);
        if (health == Health.Good)
            return new SweepHit(jumps[0], delta, resolved, Health.Good, detail);
        // A resolving chain with readable data is still a lead for a trade-only
        // offset: the user checks it during a real trade.
        return HealthCheck.IsPartnerOnly(entry.Name) && sample.Any(b => b != 0)
            ? new SweepHit(jumps[0], delta, resolved, Health.Suspect, $"resolves; check it during a trade ({detail})")
            : null;
    }

    /// <summary>
    /// A sweep runs many round trips, so it cannot report every failed
    /// candidate — but it must not report a broken link as a clean miss.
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
    /// Once one base is recovered, try the same displacement on the other moved
    /// bases. Patches usually move a whole block of game data together, so this
    /// often fixes the rest of the file without another sweep. Each base is
    /// judged as a group, with the shift counting in its favour because it
    /// already proved itself once.
    /// </summary>
    public static async Task<IReadOnlyList<BaseApplyResult>> ApplyDeltaAsync(
        SysBotClient client,
        IEnumerable<OffsetEntry> moved,
        IReadOnlyList<OffsetEntry> allEntries,
        long delta,
        string? trainer,
        CancellationToken token)
    {
        var results = new List<BaseApplyResult>();
        foreach (var byBase in moved.Where(e => e.StaticBase is not null).GroupBy(e => e.StaticBase!.Value))
        {
            var first = byBase.First();
            var group = Fixer.SiblingsOf(first, allEntries);
            var names = byBase.Select(e => e.Name).ToList();
            try
            {
                if (group.Count == 0)
                {
                    var hit = await TryAloneAsync(client, first, delta, trainer, token).ConfigureAwait(false);
                    results.Add(new BaseApplyResult(byBase.Key, names, false,
                        hit is null ? "did not resolve with this shift" : $"untested until a trade: {hit.Detail}"));
                    continue;
                }

                var check = await Fixer.CheckShiftAsync(client, group, delta, trainer, viaKnownShift: true, token).ConfigureAwait(false);
                results.Add(new BaseApplyResult(byBase.Key, group.Select(e => e.Name).ToList(), check.Accepted,
                    check.Accepted ? check.Evidence : $"this shift doesn't hold up here ({check.Resolved} of {check.Chains} chain(s) resolved, and all must read right)"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ThrowIfConnectionIsGone(client, results.Count, ex);
                results.Add(new BaseApplyResult(byBase.Key, names, false, ex.Message));
            }
        }
        return results;
    }
}
