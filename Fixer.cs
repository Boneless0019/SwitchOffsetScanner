namespace SwitchOffsetScanner;

/// <summary>A static base that was found again, and the proof for it.</summary>
public sealed record BaseFix(long OldBase, long NewBase, IReadOnlyList<string> Chains, string Evidence, bool TestedNow);

/// <summary>Everything one Fix my bot run found, ready to test and save.</summary>
public sealed record FixPlan(
    IReadOnlyList<BaseFix> Bases,
    IReadOnlyList<FlatChange> Flats,
    IReadOnlyList<string> NotFixed,
    string? NewGameVersion)
{
    public bool HasChanges => Bases.Count > 0 || Flats.Count > 0 || NewGameVersion is not null;
}

public sealed record FixProgress(string Step, int Percent);

/// <summary>
/// The engine behind Fix my bot. It finds where each moved static base went,
/// proves the answer, and never offers a guess.
///
/// Three things make it faster and safer than a plain Base Sweep:
///  1. It reads the game's pointer table around the old base in a few large
///     reads, and only tries slots that hold something shaped like a pointer.
///     That turns ~32,000 round trips into a few hundred.
///  2. It scores a candidate on every chain that used the old base, not just one.
///     Bases move together, so the real one makes all of its chains resolve;
///     a lucky slot doesn't.
///  3. A shift that fixed one base is tried first on the others, because a patch
///     usually moves a whole block of the game's data by the same amount.
/// </summary>
public static class Fixer
{
    public const int SearchRange = 0x20000; // +/- 128 KB around the old base
    private const int SampleSize = 0x40;

    /// <summary>The state byte SysBot reads as "walking around" (PokeRoutineExecutor9SV.IsInOverworld).</summary>
    public const byte OverworldByte = 0x11;

    public static async Task<FixPlan> FindAsync(
        SysBotClient client,
        SwitchReport before,
        string? knownTrainerName,
        IProgress<FixProgress>? progress,
        CancellationToken token)
    {
        var moved = before.Items.Where(i => i.State == ItemState.Moved).ToList();
        var newVersion = before.GameUpdated ? before.Game!.DisplayVersion : null;

        var main = await client.GetMainNsoBaseAsync(token).ConfigureAwait(false);
        var heap = await client.GetHeapBaseAsync(token).ConfigureAwait(false);

        var allChains = before.Items
            .Where(i => i.Entry.Kind == OffsetKind.PointerChain)
            .Select(i => i.Entry)
            .ToList();

        var movedBases = moved
            .Where(i => i.Entry.StaticBase is not null)
            .Select(i => i.Entry.StaticBase!.Value)
            .Distinct()
            // Bases with the most chains, then those with a strong test, go first:
            // their shift is the best proven, so it's the one to reuse on the rest.
            .OrderByDescending(b => allChains.Count(e => e.StaticBase == b && !HealthCheck.IsPartnerOnly(e.Name)))
            .ThenByDescending(b => allChains.Count(e => e.StaticBase == b && HasStrongTest(e.Name)))
            .ToList();

        var fixes = new List<BaseFix>();
        var notFixed = new List<string>();
        var confirmedDeltas = new List<long>();

        for (int g = 0; g < movedBases.Count; g++)
        {
            var oldBase = movedBases[g];
            var group = allChains.Where(e => e.StaticBase == oldBase && !HealthCheck.IsPartnerOnly(e.Name)).ToList();
            var label = string.Join(", ", group.Select(e => FriendlyNames.Describe(e.Name)).Distinct());
            int Percent(double within) => (int)(100.0 * (g + within) / Math.Max(1, movedBases.Count));

            progress?.Report(new FixProgress($"Looking for: {label}", Percent(0)));

            // 1. A shift that already fixed another base.
            BaseFix? found = null;
            foreach (var delta in confirmedDeltas)
            {
                var score = await ScoreAsync(client, group, delta, knownTrainerName, token).ConfigureAwait(false);
                if (score.Accept(viaKnownShift: true))
                {
                    var why = score.Strong > 0 ? score.Evidence : "it moved by the same amount as the rest, and reads sensibly there";
                    found = new BaseFix(oldBase, oldBase + delta, group.Select(e => e.Name).ToList(), why, true);
                    break;
                }
            }

            // 2. Search the game's pointer table near the old base.
            if (found is null)
            {
                var candidates = await CandidateDeltasAsync(client, oldBase, main, heap, token).ConfigureAwait(false);
                for (int i = 0; i < candidates.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if ((i & 0x1F) == 0)
                        progress?.Report(new FixProgress($"Looking for: {label}", Percent(0.9 * i / Math.Max(1, candidates.Count))));

                    var score = await ScoreAsync(client, group, candidates[i], knownTrainerName, token).ConfigureAwait(false);
                    if (score.Accept(viaKnownShift: false))
                    {
                        found = new BaseFix(oldBase, oldBase + candidates[i], group.Select(e => e.Name).ToList(), score.Evidence, true);
                        break;
                    }
                }
            }

            if (found is null)
            {
                notFixed.AddRange(group.Select(e => e.Name));
                continue;
            }

            fixes.Add(found);
            confirmedDeltas.Remove(found.NewBase - oldBase);
            confirmedDeltas.Insert(0, found.NewBase - oldBase);
        }

        // Trade-only chains hold nothing until someone connects, so they can't be
        // judged now. After an update, when every base that could be checked moved
        // by the same amount, move these by that amount too, but only if each of
        // them then resolves. They get confirmed for real at the next trade.
        if (before.GameUpdated && fixes.Count > 0 && fixes.Select(f => f.NewBase - f.OldBase).Distinct().Count() == 1)
        {
            var shift = fixes[0].NewBase - fixes[0].OldBase;
            var fixedBases = fixes.Select(f => f.OldBase).ToHashSet();
            var tradeBases = allChains
                .Where(e => HealthCheck.IsPartnerOnly(e.Name) && !fixedBases.Contains(e.StaticBase!.Value))
                .GroupBy(e => e.StaticBase!.Value);

            foreach (var tradeGroup in tradeBases)
            {
                // A base shared with a checkable chain was handled above.
                if (allChains.Any(e => e.StaticBase == tradeGroup.Key && !HealthCheck.IsPartnerOnly(e.Name)))
                    continue;
                var allResolve = true;
                foreach (var e in tradeGroup)
                {
                    var jumps = e.Jumps.ToArray();
                    jumps[0] += shift;
                    if (await TryResolveAsync(client, jumps, token).ConfigureAwait(false) == 0) { allResolve = false; break; }
                }
                if (allResolve)
                    fixes.Add(new BaseFix(tradeGroup.Key, tradeGroup.Key + shift, tradeGroup.Select(e => e.Name).ToList(),
                        "moved by the same amount as the rest; it gets checked for real during your next trade", false));
            }
        }

        // Flat offsets have no shared base. The ones SysBot reads off the main
        // base (Legends: Z-A) live in the same block of game data as the static
        // bases, so the same shift is worth one try. Heap ones can't be found
        // this way.
        var flats = new List<FlatChange>();
        foreach (var item in moved.Where(i => i.Entry.Kind == OffsetKind.FlatAddress))
        {
            FlatChange? change = null;
            if (item.Entry.Base == FlatBase.Main)
            {
                foreach (var delta in fixes.Select(f => f.NewBase - f.OldBase).Distinct())
                {
                    var address = (ulong)((long)item.Entry.Address + delta);
                    byte[] sample;
                    try { sample = await client.PeekMainAsync(address, SampleSize, token).ConfigureAwait(false); }
                    catch (UnreadableMemoryException) { continue; }

                    if (Test(item.Entry.Name, sample, knownTrainerName) == Verdict.Strong)
                    {
                        change = new FlatChange(item.Entry.Name, item.Entry.Address, address);
                        break;
                    }
                }
            }
            if (change is null) notFixed.Add(item.Entry.Name);
            else flats.Add(change);
        }

        progress?.Report(new FixProgress("Search finished", 100));
        return new FixPlan(fixes, flats, notFixed, newVersion);
    }

    /// <summary>
    /// Builds the fixed entries and checks every one against the Switch again,
    /// the same way the Home screen does. This is the "test" in "find, test, save".
    /// </summary>
    public static async Task<SwitchReport> TestAsync(SysBotClient client, SwitchReport before, FixPlan plan, CancellationToken token)
    {
        var offsets = before.Offsets!;
        var source = OffsetRewriter.ApplyBases(offsets.Source,
            plan.Bases.Select(b => new BaseChange(b.OldBase, b.NewBase)).ToList(), plan.Flats);

        var entries = OffsetFile.Parse(source);
        var main = await client.GetMainNsoBaseAsync(token).ConfigureAwait(false);
        var heap = await client.GetHeapBaseAsync(token).ConfigureAwait(false);

        var results = new List<HealthResult>();
        foreach (var entry in entries)
            results.Add(await HealthCheck.CheckAsync(client, entry, false, token, heap, main).ConfigureAwait(false));

        var patched = new OffsetSet
        {
            Path = offsets.Path,
            Source = source,
            Entries = entries,
            GameVersion = plan.NewGameVersion ?? offsets.GameVersion,
            GameVersionPath = offsets.GameVersionPath,
            ClassName = offsets.ClassName,
        };
        return BotCheck.Diagnose(results, before.Game!, patched);
    }

    /// <summary>
    /// Writes the plan into the bot's files. Every file that changes is first
    /// copied beside itself as a dated backup. Returns the backups made.
    /// </summary>
    public static IReadOnlyList<string> Save(OffsetSet offsets, FixPlan plan, DateTime now)
    {
        var backups = new List<string>();

        var source = OffsetRewriter.ApplyBases(File.ReadAllText(offsets.Path),
            plan.Bases.Select(b => new BaseChange(b.OldBase, b.NewBase)).ToList(), plan.Flats);

        var versionInSameFile = plan.NewGameVersion is not null && offsets.GameVersionPath == offsets.Path;
        if (versionInSameFile)
            source = OffsetRewriter.ApplyVersion(source, plan.NewGameVersion!);

        if (source != File.ReadAllText(offsets.Path))
            backups.Add(OffsetRewriter.SaveWithBackup(offsets.Path, source, now));

        if (plan.NewGameVersion is not null && !versionInSameFile && offsets.GameVersionPath is { } versionPath)
        {
            var text = File.ReadAllText(versionPath);
            var updated = OffsetRewriter.ApplyVersion(text, plan.NewGameVersion);
            if (updated != text)
                backups.Add(OffsetRewriter.SaveWithBackup(versionPath, updated, now));
        }

        return backups;
    }

    // ---- searching -------------------------------------------------------

    /// <summary>
    /// Reads the pointer table around the old base and returns the shifts worth
    /// trying, nearest first. A real static base is a slot holding a pointer, so
    /// slots holding zero, or a number no Switch address can be, are skipped.
    /// Pointers into the game's own heap are tried before anything else.
    /// </summary>
    public static async Task<IReadOnlyList<long>> CandidateDeltasAsync(
        SysBotClient client, long oldBase, ulong main, ulong heap, CancellationToken token, int range = SearchRange)
    {
        var start = Math.Max(0, oldBase - range);
        var end = oldBase + range + 8;
        var table = await ReadMainAsync(client, start, (int)(end - start), token).ConfigureAwait(false);

        var heapHits = new List<long>();
        var otherHits = new List<long>();
        for (int i = 0; i + 8 <= table.Data.Length; i += 8)
        {
            if (!table.Readable[i / RegionChunk]) continue;
            var value = BitConverter.ToUInt64(table.Data, i);
            var delta = start + i - oldBase;
            if (delta == 0) continue; // the old slot is what broke
            if (value >= heap && value < heap + 0x2_0000_0000UL)
                heapHits.Add(delta);
            else if (LooksLikeAddress(value))
                otherHits.Add(delta);
        }

        return [.. heapHits.OrderBy(Math.Abs), .. otherHits.OrderBy(Math.Abs)];
    }

    /// <summary>Non-zero, 4-byte aligned, inside the 39-bit space Switch games run in.</summary>
    public static bool LooksLikeAddress(ulong value)
        => value >= 0x1000_0000UL && value < 0x80_0000_0000UL && (value & 3) == 0;

    private const int RegionChunk = RegionReader.ChunkSize;

    private sealed record Table(byte[] Data, bool[] Readable);

    /// <summary>Reads main + start .. +length in chunks, remembering which chunks were readable.</summary>
    private static async Task<Table> ReadMainAsync(SysBotClient client, long start, int length, CancellationToken token)
    {
        var data = new byte[length];
        var chunks = (length + RegionChunk - 1) / RegionChunk;
        var readable = new bool[chunks];
        for (int c = 0; c < chunks; c++)
        {
            var offset = c * RegionChunk;
            var take = Math.Min(RegionChunk, length - offset);
            try
            {
                var bytes = await client.PeekMainAsync((ulong)(start + offset), take, token).ConfigureAwait(false);
                bytes.CopyTo(data, offset);
                readable[c] = true;
            }
            catch (UnreadableMemoryException)
            {
                // A gap in the table: nothing there can be a static base.
            }
        }
        return new Table(data, readable);
    }

    // ---- scoring ---------------------------------------------------------

    /// <summary>What trying one shift on a group of chains that share a static base showed.</summary>
    public sealed record ShiftCheck(bool Accepted, int Chains, int Resolved, int Strong, string Evidence);

    /// <summary>
    /// Tries one shift on every chain in <paramref name="group"/> (chains that share
    /// a static base) and applies the same bar Fix my bot uses. The first chain is
    /// tried first, and a candidate is dropped at the first chain that fails, so a
    /// miss costs one or two round trips.
    /// </summary>
    public static async Task<ShiftCheck> CheckShiftAsync(
        SysBotClient client, IReadOnlyList<OffsetEntry> group, long delta, string? trainer, bool viaKnownShift, CancellationToken token)
    {
        var score = await ScoreAsync(client, group, delta, trainer, token).ConfigureAwait(false);
        return new ShiftCheck(score.Accept(viaKnownShift), score.Chains, score.Resolved, score.Strong, score.Evidence);
    }

    /// <summary>The chains in <paramref name="entries"/> that share <paramref name="entry"/>'s static base and can be judged without a trade, with <paramref name="entry"/> first.</summary>
    public static IReadOnlyList<OffsetEntry> SiblingsOf(OffsetEntry entry, IEnumerable<OffsetEntry> entries)
    {
        if (entry.StaticBase is not { } b || HealthCheck.IsPartnerOnly(entry.Name))
            return [];
        return [entry, .. entries.Where(e => e.Name != entry.Name && e.Kind == OffsetKind.PointerChain
                                             && e.StaticBase == b && !HealthCheck.IsPartnerOnly(e.Name))];
    }

    private enum Verdict { Fail, Neutral, Weak, Strong }

    private sealed record Score(int Chains, int Resolved, int Strong, int Weak, int Failed, string Evidence)
    {
        /// <summary>
        /// The bar for calling a base found. Every chain on the base must resolve
        /// and none may read wrong-looking data. On top of that it needs either a
        /// strong fact (the overworld byte while walking around, or the player's
        /// own trainer name), or several chains agreeing, or a shift that already
        /// proved itself on another base.
        /// </summary>
        public bool Accept(bool viaKnownShift)
        {
            if (Chains == 0 || Failed > 0 || Resolved < Chains)
                return false;
            if (Strong > 0)
                return true;
            if (viaKnownShift)
                return true;
            return Chains >= 2 && Weak >= 1;
        }
    }

    private static async Task<Score> ScoreAsync(
        SysBotClient client, IReadOnlyList<OffsetEntry> group, long delta, string? trainer, CancellationToken token)
    {
        int resolved = 0, strong = 0, weak = 0, failed = 0;
        var evidence = new List<string>();

        foreach (var entry in group)
        {
            var jumps = entry.Jumps.ToArray();
            jumps[0] += delta;

            var at = await TryResolveAsync(client, jumps, token).ConfigureAwait(false);
            if (at == 0) { failed++; break; } // one dead chain rules the candidate out

            byte[] sample;
            try { sample = await client.PeekAbsoluteAsync(at, SampleSize, token).ConfigureAwait(false); }
            catch (UnreadableMemoryException) { failed++; break; }
            catch (Exception) when (!client.Connected) { throw ConnectionGone(); }

            resolved++;
            switch (Test(entry.Name, sample, trainer))
            {
                case Verdict.Strong:
                    strong++;
                    evidence.Add(StrongEvidence(entry.Name, sample, trainer));
                    break;
                case Verdict.Weak: weak++; break;
                case Verdict.Fail: failed++; break;
            }
            if (failed > 0) break;
        }

        var text = evidence.Count > 0
            ? string.Join("; ", evidence)
            : group.Count == 1 ? "it reads sensibly there" : $"all {group.Count} settings that share it read sensibly there";
        return new Score(group.Count, resolved, strong, weak, failed, text);
    }

    private static async Task<ulong> TryResolveAsync(SysBotClient client, long[] jumps, CancellationToken token)
    {
        try { return await client.PointerAllAsync(jumps, token).ConfigureAwait(false); }
        catch (UnreadableMemoryException) { return 0; }
        catch (Exception) when (!client.Connected) { throw ConnectionGone(); }
    }

    private static IOException ConnectionGone()
        => new("The Switch stopped answering during the search, so nothing was changed. Wake the Switch and run Fix my bot again.");

    private static bool HasStrongTest(string name)
        => name.Contains("Overworld", StringComparison.OrdinalIgnoreCase)
           || name.Contains("PortalBoxStatus", StringComparison.OrdinalIgnoreCase)
           || name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stricter than the Health Check's tests, because here the question is
    /// "is this one of hundreds of slots the right one?". Facts that random or
    /// zeroed memory passes often (a 0/1 flag, a small number) only count as weak.
    /// </summary>
    private static Verdict Test(string name, byte[] data, string? trainer)
    {
        if (data.Length == 0)
            return Verdict.Fail;

        if (name.Contains("Overworld", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PortalBoxStatus", StringComparison.OrdinalIgnoreCase))
            // Fix my bot asks the player to stand in the overworld first.
            return data[0] == OverworldByte ? Verdict.Strong : Verdict.Fail;

        if (name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase))
        {
            var found = HealthCheck.TrainerName(data);
            if (trainer is not null)
                return found == trainer ? Verdict.Strong : Verdict.Fail;
            return LooksLikeTrainerName(found) ? Verdict.Weak : Verdict.Fail;
        }

        if (name.Contains("IsConnected", StringComparison.OrdinalIgnoreCase))
            return data[0] is 0 or 1 ? Verdict.Weak : Verdict.Fail;

        if (name.Contains("CurrentBox", StringComparison.OrdinalIgnoreCase))
            return data[0] < 32 ? Verdict.Weak : Verdict.Fail;

        if (name.Contains("BoxStart", StringComparison.OrdinalIgnoreCase))
            return data.Distinct().Count() > 16 ? Verdict.Weak : Verdict.Neutral; // an empty first slot is normal

        return Verdict.Neutral;
    }

    /// <summary>2 to 12 letters from scripts trainer names use, ending in a terminator.</summary>
    public static bool LooksLikeTrainerName(string? name)
        => name is { Length: >= 2 and <= 12 }
           && name.All(c => c == ' '
                            || char.IsAsciiLetterOrDigit(c)
                            || (c >= 'À' && c <= 'ɏ')   // accented Latin
                            || (c >= '぀' && c <= 'ヿ')   // kana
                            || (c >= '一' && c <= '鿿')   // kanji / hanzi
                            || (c >= '가' && c <= '힣')); // hangul

    private static string StrongEvidence(string name, byte[] data, string? trainer)
        => name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase)
            ? $"your trainer name \"{trainer}\" reads back"
            : "it sees you walking around in the game";
}
