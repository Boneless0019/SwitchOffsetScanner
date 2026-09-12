using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Exercises the pure logic — frame diffing, state-sequence intersection, content
/// search, offset parsing — against synthetic data. Everything that talks to a
/// Switch stays unverified until it meets one, but this is the half that can be
/// checked, and it's where an off-by-one would hide.
/// </summary>
public static class SelfTest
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
