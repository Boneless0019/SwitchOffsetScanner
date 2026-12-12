using System.Diagnostics;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Exercises the pure logic — frame diffing, state-sequence intersection, content
/// search, offset parsing — against synthetic data. Everything that talks to a
/// Switch stays unverified until it meets one, but this is the half that can be
/// checked, and it's where an off-by-one would hide.
/// </summary>
public static partial class SelfTest
{
    public static int Run()
    {
        var failures = 0;
        failures += StateSequenceFindsThePlantedByte();
        failures += ContentSearchFindsATrainerName();
        failures += BaselineIsNotTreatedAsChanged();
        failures += ParserReadsAChainAndRejectsAProgramId();
        failures += EntropyAloneCannotConfirmASweepCandidate();
        failures += RecognisedFactsStillConfirmASweepCandidate();
        failures += UnreadableMemoryDoesNotKillTheConnection().GetAwaiter().GetResult();
        failures += BadFramingStillAbandonsTheConnection().GetAwaiter().GetResult();
        failures += FlatOffsetsKnowTheirBase();
        failures += ParserReadsBdspOverrides();
        failures += FlatOffsetsAreReadFromTheirBase().GetAwaiter().GetResult();
        failures += RunEasyModeTests();

        Console.WriteLine(failures == 0 ? "\nAll self-tests passed." : $"\n{failures} self-test(s) FAILED.");
        return failures;
    }

    /// <summary>
    /// The wrong-base regression. Random bytes clear the entropy bar the health
    /// check uses for slot data, so before the strength gate a sweep would accept
    /// any mapped heap address as a confident hit and offer it up as the new
    /// static base. The health check itself must keep reporting Good — it is
    /// judging an offset that is already trusted — while the sweep must not.
    /// </summary>
    private static int EntropyAloneCannotConfirmASweepCandidate()
    {
        // ~48 distinct values in 64 bytes: comfortably over the "> 16" bar, and
        // representative of any live heap page rather than real slot data.
        var noise = new byte[0x40];
        new Random(7).NextBytes(noise);

        var (sweepHealth, sweepDetail) = HealthCheck.JudgeSample("BoxStartPokemon", noise);

        var failuresHere = 0;
        failuresHere += Check(
            "entropy alone cannot confirm a sweep candidate",
            sweepHealth != Health.Good,
            $"got {sweepHealth}");
        failuresHere += Check(
            "the downgrade says why",
            sweepDetail.Contains("not confirmation", StringComparison.Ordinal),
            sweepDetail);
        return failuresHere;
    }

    /// <summary>
    /// The other half: the gate must not have made the sweep useless. A rule that
    /// recognised the offset by name and checked a fact specific to it — here the
    /// portal state byte — still confirms, and a wrong byte still doesn't.
    /// </summary>
    private static int RecognisedFactsStillConfirmASweepCandidate()
    {
        var portal = new byte[0x40];
        new Random(11).NextBytes(portal);
        portal[0] = 0x11; // overworld

        var wrong = (byte[])portal.Clone();
        wrong[0] = 0x99;

        var (goodHealth, _) = HealthCheck.JudgeSample("PortalBoxStatus", portal);
        var (badHealth, _) = HealthCheck.JudgeSample("PortalBoxStatus", wrong);

        var failuresHere = 0;
        failuresHere += Check(
            "a known state byte still confirms a candidate",
            goodHealth == Health.Good,
            $"got {goodHealth}");
        failuresHere += Check(
            "an unknown state byte still does not",
            badHealth == Health.Suspect,
            $"got {badHealth}");
        return failuresHere;
    }

    /// <summary>
    /// A fake sys-botbase laid out like a patched game: one static slot still
    /// points into the heap, and every other slot holds junk that points at
    /// nothing, which is what the stale bases look like after an update.
    /// </summary>
    private static FakeSysBotBase PatchedConsole()
    {
        var fake = new FakeSysBotBase();

        var main = new byte[0x10000];
        new Random(21).NextBytes(main);
        fake.Map(fake.MainBase, main);

        var heap = new byte[0x40000];
        new Random(22).NextBytes(heap);
        heap[0x140] = 0x11; // overworld, at the end of the live chain
        fake.Map(fake.HeapBase, heap);

        fake.WritePointer(fake.MainBase + 0x1000, fake.HeapBase + 0x100);  // live base
        fake.WritePointer(fake.MainBase + 0x2000, 0x9_0000_0000);          // stale base -> unmapped
        return fake;
    }

    /// <summary>
    /// The failed-read regression. sys-botbase answers an unreadable address with
    /// a bare newline. The client used to wait 10 s for a full-length reply, then
    /// declare the connection dead, so a Health Check after a patch reported
    /// everything broken and a Base Sweep stopped at its first bad candidate.
    /// </summary>
    private static async Task<int> UnreadableMemoryDoesNotKillTheConnection()
    {
        using var fake = PatchedConsole();
        using var client = new SysBotClient();
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        var failuresHere = 0;

        // A plain unreadable peek: quick, typed, and the link survives it.
        var clock = Stopwatch.StartNew();
        Exception? caught = null;
        try { await client.PeekAbsoluteAsync(0x9_0000_0000, 0x40, default); }
        catch (Exception ex) { caught = ex; }
        failuresHere += Check(
            "an unreadable address is reported as unreadable",
            caught is UnreadableMemoryException,
            caught?.GetType().Name ?? "no exception");
        failuresHere += Check(
            "an unreadable address answers fast",
            clock.ElapsedMilliseconds < 2000,
            $"{clock.ElapsedMilliseconds} ms");
        failuresHere += Check("the connection survives an unreadable address", client.Connected);

        // Health Check: a stale chain is Broken, and the next offset is still judged.
        var stale = new OffsetEntry("ConfigPointer", OffsetKind.PointerChain, [0x2000, 0x40], 0);
        var live = new OffsetEntry("OverworldPointer", OffsetKind.PointerChain, [0x1000, 0x40], 0);
        var staleResult = await HealthCheck.CheckAsync(client, stale, false, default);
        var liveResult = await HealthCheck.CheckAsync(client, live, false, default);
        failuresHere += Check("a stale chain is Broken", staleResult.Health == Health.Broken, staleResult.Detail);
        failuresHere += Check(
            "the offset after a stale chain is still judged",
            liveResult.Health == Health.Good,
            $"{liveResult.Health}: {liveResult.Detail}");

        // Base Sweep: every junk candidate lands on unmapped memory, and the sweep
        // still runs to the end and finds the base that moved by +0x100.
        var moved = new OffsetEntry("OverworldPointer", OffsetKind.PointerChain, [0x0F00, 0x40], 0);
        string sweepOutcome;
        IReadOnlyList<SweepHit> hits = [];
        try
        {
            hits = await BaseSweep.SweepAsync(client, moved, [moved], 0x200, 8, onlyPointerSlots: false, trainer: null, progress: null, default);
            sweepOutcome = $"{hits.Count} hit(s)";
        }
        catch (Exception ex)
        {
            sweepOutcome = ex.Message;
        }
        failuresHere += Check(
            "a sweep through unreadable candidates finds the moved base",
            hits.Any(h => h.CandidateBase == 0x1000 && h.Delta == 0x100),
            sweepOutcome);

        // Region read off the end of the heap keeps what it could read, both when a
        // whole chunk is unreadable and when sys-botbase stops partway through one.
        var wholeChunk = await RegionReader.ReadAsync(client, fake.HeapBase + 0x38000, 0x10000, null, default);
        failuresHere += Check(
            "a region read keeps the chunks before unmapped memory",
            wholeChunk.Length == 0x8000,
            $"{wholeChunk.Length:N0} bytes");
        var partChunk = await RegionReader.ReadAsync(client, fake.HeapBase + 0x3A000, 0x8000, null, default);
        failuresHere += Check(
            "a region read keeps a partial chunk",
            partChunk.Length == 344 * 32 * 2,
            $"{partChunk.Length:N0} bytes");

        // No game running: the base queries answer a bare newline too.
        fake.GameRunning = false;
        caught = null;
        clock.Restart();
        try { await client.GetTitleIdAsync(default); }
        catch (Exception ex) { caught = ex; }
        failuresHere += Check(
            "no game running is reported, not waited out",
            caught is UnreadableMemoryException && clock.ElapsedMilliseconds < 2000 && client.Connected,
            $"{caught?.GetType().Name ?? "no exception"}, {clock.ElapsedMilliseconds} ms");

        return failuresHere;
    }

    /// <summary>
    /// The other half: reading to the newline must not loosen the framing checks.
    /// A reply that can't be a clean answer still condemns the connection.
    /// </summary>
    private static async Task<int> BadFramingStillAbandonsTheConnection()
    {
        using var fake = PatchedConsole();
        var failuresHere = 0;

        foreach (var (raw, what) in new[] { ("ABC\n", "odd hex"), ("00\n11\n", "two replies run together"), ("00ZZ\n", "non-hex") })
        {
            using var client = new SysBotClient();
            await client.ConnectAsync("127.0.0.1", fake.Port, default);
            fake.NextRawReply = raw;
            Exception? caught = null;
            try { await client.PeekAbsoluteAsync(fake.HeapBase, 2, default); }
            catch (Exception ex) { caught = ex; }
            failuresHere += Check(
                $"a reply with {what} abandons the connection",
                caught is IOException and not UnreadableMemoryException && !client.Connected,
                caught?.Message ?? "no exception");
        }
        return failuresHere;
    }

    /// <summary>
    /// BDSP declares its chains as overrides of an abstract base class. The parser
    /// used to require "public" directly before the type, so BDSP files loaded with
    /// 0 offsets and Health Check stayed disabled.
    /// </summary>
    private static int ParserReadsBdspOverrides()
    {
        const string bdsp = """
            public class PokeDataOffsetsBS_BD : BasePokeDataOffsetsBS
            {
                public override IReadOnlyList<long> BoxStartPokemonPointer         { get; } = [0x4C64DC0, 0xB8, 0x10, 0xA0, 0x20, 0x20, 0x20];
                public override IReadOnlyList<long> SceneIDPointer                 { get; } = [0x4C59B50, 0xB8, 0x18];
                public override IReadOnlyList<long> UnionWorkIsGamingPointer       { get; } = [0x4C59C98, 0xB8, 0x3C]; // 1 when loaded into Union Room, 0 otherwise
            }
            """;
        const string baseClass = """
            public abstract class BasePokeDataOffsetsBS
            {
                public abstract IReadOnlyList<long> SceneIDPointer { get; }
            }
            """;

        var entries = OffsetFile.Parse(bdsp);
        var scene = entries.FirstOrDefault(e => e.Name == "SceneIDPointer");
        return Check("parses BDSP override chains", entries.Count == 3, $"{entries.Count} offset(s)")
             + Check("reads a BDSP chain's hops", scene is { Jumps.Count: 3 } && scene.StaticBase == 0x4C59B50)
             + Check("skips abstract declarations with no value", OffsetFile.Parse(baseClass).Count == 0);
    }

    /// <summary>
    /// SWSH's flat offsets are heap-relative and PLZA's are main-relative. They
    /// used to be read as absolute addresses, which is wrong for both games.
    /// </summary>
    private static int FlatOffsetsKnowTheirBase()
    {
        const string swsh = """
            public class PokeDataOffsetsSWSH
            {
                public const uint CurrentBoxOffset = 0x450C680E;
            }
            """;
        const string lza = """
            public class PokeDataOffsetsLZA
            {
                public IReadOnlyList<long> MyStatusPointer { get; } = [0x610A710, 0xA0, 0x40];
                // Main offsets
                public const uint OverworldOffset = 0x610C858;
            }
            """;

        var swshFlat = OffsetFile.Parse(swsh).Single(e => e.Name == "CurrentBoxOffset");
        var lzaFlat = OffsetFile.Parse(lza).Single(e => e.Name == "OverworldOffset");

        return Check("SWSH flat offsets are heap-relative", swshFlat.Base == FlatBase.Heap, swshFlat.Display)
             + Check("PLZA flat offsets are main-relative", lzaFlat.Base == FlatBase.Main, lzaFlat.Display);
    }

    private static async Task<int> FlatOffsetsAreReadFromTheirBase()
    {
        using var fake = PatchedConsole();
        // Plant recognisable values at heap + 0x500 and main + 0x3000. Neither
        // 0x500 nor 0x3000 is mapped as an absolute address, so reading them
        // the old way can only fail.
        fake.Poke(fake.HeapBase + 0x500, [3]);     // box 4
        fake.Poke(fake.MainBase + 0x3000, [0x11]); // overworld

        using var client = new SysBotClient();
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        var box = new OffsetEntry("CurrentBoxOffset", OffsetKind.FlatAddress, [], 0x500, FlatBase.Heap);
        var overworld = new OffsetEntry("OverworldOffset", OffsetKind.FlatAddress, [], 0x3000, FlatBase.Main);
        var boxResult = await HealthCheck.CheckAsync(client, box, false, default, fake.HeapBase, fake.MainBase);
        var overworldResult = await HealthCheck.CheckAsync(client, overworld, false, default, fake.HeapBase, fake.MainBase);

        List<string> sent;
        lock (fake.Commands) sent = [.. fake.Commands];

        return Check(
                "a heap-relative flat offset is read with peek",
                sent.Contains("peek 0x0000000000000500 64") && boxResult.Health == Health.Good,
                $"{boxResult.Health}: {boxResult.Detail}")
             + Check(
                "a main-relative flat offset is read with peekMain",
                sent.Contains("peekMain 0x0000000000003000 64") && overworldResult.Health == Health.Good,
                $"{overworldResult.Health}: {overworldResult.Detail}")
             + Check(
                "flat offsets report their absolute address",
                boxResult.Resolved == fake.HeapBase + 0x500 && overworldResult.Resolved == fake.MainBase + 0x3000)
             + Check(
                "no flat offset is read as an absolute address",
                !sent.Any(c => c.StartsWith("peekAbsolute", StringComparison.Ordinal)));
    }

    private static int Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "pass" : "FAIL")}  {name}{(detail.Length > 0 ? $"  ({detail})" : "")}");
        return ok ? 0 : 1;
    }

    /// <summary>The portal-status case: one byte walks 0x11 -> 0x10 -> 0x14 while its neighbours don't.</summary>
    private static int StateSequenceFindsThePlantedByte()
    {
        const int size = 4096;
        const int planted = 1234;

        var rng = new Random(1);
        var a = new byte[size];
        rng.NextBytes(a);
        var b = (byte[])a.Clone();
        var c = (byte[])a.Clone();

        a[planted] = 0x11;
        b[planted] = 0x10;
        c[planted] = 0x14;

        // A decoy that matches the first two states but not the third.
        const int decoy = 2000;
        a[decoy] = 0x11; b[decoy] = 0x10; c[decoy] = 0x99;

        var rec = new Recorder();
        rec.Reset(0x1000, size);
        var f1 = rec.CaptureFrom(a, "overworld");
        var f2 = rec.CaptureFrom(b, "portal");
        var f3 = rec.CaptureFrom(c, "box");

        var hits = rec.Intersect([(f1, 0x11), (f2, 0x10), (f3, 0x14)]);

        var found = hits.Contains(planted);
        var rejectedDecoy = !hits.Contains(decoy);
        var address = rec.AddressOf(planted) == 0x1000 + planted;

        return Check("state sequence finds the planted byte", found, $"{hits.Count} survivor(s)")
             + Check("state sequence rejects the two-of-three decoy", rejectedDecoy)
             + Check("address maps back to the region start", address);
    }

    private static int ContentSearchFindsATrainerName()
    {
        const int size = 2048;
        var data = new byte[size];
        new Random(2).NextBytes(data);

        var name = Encoding.Unicode.GetBytes("Boneless");
        name.CopyTo(data, 512);

        var rec = new Recorder();
        rec.Reset(0, size);
        rec.CaptureFrom(data, "base");

        var hits = rec.FindPattern(name);
        return Check("content search finds a UTF-16 trainer name", hits.Contains(512), $"{hits.Count} hit(s)");
    }

    /// <summary>A frame identical to the baseline must record zero changes, or every diff is noise.</summary>
    private static int BaselineIsNotTreatedAsChanged()
    {
        var data = new byte[256];
        new Random(3).NextBytes(data);

        var rec = new Recorder();
        rec.Reset(0, data.Length);
        rec.CaptureFrom(data, "first");
        var same = rec.CaptureFrom((byte[])data.Clone(), "same");

        var changed = (byte[])data.Clone();
        changed[42] ^= 0xFF;
        var differs = rec.CaptureFrom(changed, "differs");

        return Check("identical frame records no changes", same.Changes.Count == 0, $"{same.Changes.Count}")
             + Check("changed frame records exactly one", differs.Changes.Count == 1 && differs.Changes.ContainsKey(42));
    }

    private static int ParserReadsAChainAndRejectsAProgramId()
    {
        const string source = """
            public class PokeDataOffsetsSV
            {
                public const int BoxFormatSlotSize = 0x158;
                public const ulong LibAppletWeID = 0x010000000000100a;
                public const string SVGameVersion = "4.0.0";
                public const uint BoxStartOffset = 0x45075880;
                public IReadOnlyList<long> PortalBoxStatusPointer { get; } = [0x475A0D0, 0x188, 0x350];
            }
            """;

        var entries = OffsetFile.Parse(source);
        var chain = entries.FirstOrDefault(e => e.Name == "PortalBoxStatusPointer");

        return Check("parses a pointer chain", chain is { Jumps.Count: 3 } && chain.StaticBase == 0x475A0D0)
             + Check("keeps a real flat address", entries.Any(e => e.Name == "BoxStartOffset"))
             + Check("drops a program id", entries.All(e => e.Name != "LibAppletWeID"))
             + Check("drops a struct size", entries.All(e => e.Name != "BoxFormatSlotSize"))
             + Check("reads the game version", OffsetFile.ParseGameVersion(source) == "4.0.0");
    }
}
