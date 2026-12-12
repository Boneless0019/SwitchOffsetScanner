using System.Text;

namespace SwitchOffsetScanner;

/// <summary>Tests for the review fixes in the advanced tools, and for rebuilding the bot.</summary>
public static partial class SelfTest
{
    private static int RunReviewFixTests()
    {
        Console.WriteLine("Review fixes");
        var failures = 0;
        failures += MovedChainsAreSeen();
        failures += JunkNoLongerPasses();
        failures += SweepNeedsTheWholeBaseToAgree().GetAwaiter().GetResult();
        failures += RecoverFindsAChainSysBotCanUse().GetAwaiter().GetResult();
        failures += ALostConnectionIsAnnounced().GetAwaiter().GetResult();
        return failures;
    }

    private static HealthResult Result(string name, long staticBase, Health health)
        => new(new OffsetEntry(name, OffsetKind.PointerChain, [staticBase, 0x10], 0), health, 1, "", []);

    /// <summary>Review item 4: a chain that still resolves but lands on the wrong data counts as moved.</summary>
    private static int MovedChainsAreSeen()
    {
        var results = new[]
        {
            Result("MyStatusPointer", 0x100, Health.Suspect),        // wrong data, nothing proves its base: moved
            Result("ConfigPointer", 0x100, Health.Suspect),          // can't be judged, but shares a moved base
            Result("CurrentBoxPointer", 0x200, Health.Suspect),      // wrong data, but a sibling proves the base
            Result("BoxStartPokemonPointer", 0x200, Health.Good),
            Result("LinkTradePartnerPokemonPointer", 0x300, Health.Broken), // trade-only: never counted
            Result("IsConnectedPointer", 0x400, Health.Broken),
        };
        var moved = HealthCheck.Moved(results).Select(r => r.Entry.Name).ToList();
        return Check("a chain that resolves to the wrong data counts as moved",
                   moved.Contains("MyStatusPointer") && moved.Contains("IsConnectedPointer"), string.Join(", ", moved))
             + Check("a chain whose base another chain proves isn't counted as moved",
                   !moved.Contains("CurrentBoxPointer") && !moved.Contains("ConfigPointer"), string.Join(", ", moved))
             + Check("trade-only chains are never counted as moved", !moved.Contains("LinkTradePartnerPokemonPointer"));
    }

    /// <summary>Review item 5: the tests that used to pass on junk memory.</summary>
    private static int JunkNoLongerPasses()
    {
        var rng = new Random(5);
        int randomPass = 0, zeroPass = 0;
        const int samples = 10_000;
        for (int i = 0; i < samples; i++)
        {
            var random = new byte[0x40];
            rng.NextBytes(random);
            if (HealthCheck.JudgeSample("MyStatusPointer", random).Health == Health.Good) randomPass++;

            // Mostly-zero memory: a few stray bytes, like most of the heap.
            var zero = new byte[0x40];
            for (int k = 0; k < 3; k++) zero[rng.Next(0, 8)] = (byte)rng.Next(1, 256);
            if (HealthCheck.JudgeSample("MyStatusPointer", zero).Health == Health.Good) zeroPass++;
        }

        var weird = Encoding.Unicode.GetBytes("䄑䈀\0").Concat(new byte[0x38]).ToArray();
        var real = Encoding.Unicode.GetBytes("Bones\0").Concat(new byte[0x34]).ToArray();
        var one = new byte[0x40]; one[0] = 1; one[5] = 9;
        var portal = new byte[0x40]; portal[0] = 0x10; portal[3] = 7;
        var overworld = new byte[0x40]; overworld[0] = 0x11; overworld[3] = 7;

        return Check("random memory almost never passes as a trainer name", randomPass < samples / 200, $"{100.0 * randomPass / samples:0.00}% (was 98.8%)")
             + Check("mostly-zero memory rarely passes as a trainer name (two stray letters still can, so sweeps also need the siblings)", zeroPass < samples / 10, $"{100.0 * zeroPass / samples:0.00}% (was 92.7%)")
             + Check("\"䄑䈀\" is no longer a trainer name", HealthCheck.JudgeSample("MyStatusPointer", weird).Health != Health.Good)
             + Check("a real trainer name still passes", HealthCheck.JudgeSample("MyStatusPointer", real).Health == Health.Good)
             + Check("a trainer name you typed must match", HealthCheck.JudgeSample("MyStatusPointer", real, "Misty").Health != Health.Good
                                                         && HealthCheck.JudgeSample("MyStatusPointer", real, "Bones").Health == Health.Good)
             + Check("a 0 or 1 alone can't confirm a sweep", HealthCheck.JudgeSample("IsConnectedPointer", one).Health != Health.Good)
             + Check("a sweep only accepts 0x11 for the overworld byte",
                   HealthCheck.JudgeSample("OverworldPointer", portal).Health != Health.Good
                   && HealthCheck.JudgeSample("OverworldPointer", overworld).Health == Health.Good)
             + Check("a sweep step must be a multiple of 8", !BaseSweep.IsValidStep(12) && BaseSweep.IsValidStep(16) && !BaseSweep.IsValidStep(0));
    }

    private static Dictionary<string, byte[]> ScarletValues()
    {
        var slot = new byte[0x40];
        new Random(3).NextBytes(slot);
        return new()
        {
            ["MyStatusPointer"] = Encoding.Unicode.GetBytes("Bones\0"),
            ["CurrentBoxPointer"] = [4],
            ["BoxStartPokemonPointer"] = slot,
            ["PortalBoxStatusPointer"] = [Fixer.OverworldByte],
            ["OverworldPointer"] = [Fixer.OverworldByte],
            ["IsConnectedPointer"] = [1],
        };
    }

    /// <summary>
    /// Review items 5 and 9: a sweep confirms a base by its siblings, so a 0..31
    /// value can't confirm on its own, and trying only the slots that hold a
    /// pointer cuts the round trips.
    /// </summary>
    private static async Task<int> SweepNeedsTheWholeBaseToAgree()
    {
        const long shift = 0x2F48;
        using var fake = ConsoleFor(UpstreamSv, shift, ScarletValues(), 11);
        var entries = OffsetFile.Parse(UpstreamSv);
        var currentBox = entries.First(e => e.Name == "CurrentBoxPointer");

        using var client = new SysBotClient();
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        var before = fake.Commands.Count;
        var quick = await BaseSweep.SweepAsync(client, currentBox, entries, 0x4000, 8, onlyPointerSlots: true, trainer: null, null, default);
        var quickCommands = fake.Commands.Count - before;

        before = fake.Commands.Count;
        var full = await BaseSweep.SweepAsync(client, currentBox, entries, 0x4000, 8, onlyPointerSlots: false, trainer: null, null, default);
        var fullCommands = fake.Commands.Count - before;

        // Health check results on the old file, then apply the found shift to every moved base.
        var health = new List<HealthResult>();
        foreach (var e in entries)
            health.Add(await HealthCheck.CheckAsync(client, e, false, default));
        var moved = HealthCheck.Moved(health).Select(r => r.Entry).ToList();
        var applied = await BaseSweep.ApplyDeltaAsync(client, moved, entries, shift, null, default);
        var judgeable = entries.Where(e => e.StaticBase is not null && !HealthCheck.IsPartnerOnly(e.Name)).Select(e => e.StaticBase).Distinct().Count();

        return Check("a sweep on a 0..31 value finds only the real base", quick.Count == 1 && quick[0].Delta == shift,
                   string.Join(", ", quick.Select(h => $"{h.Delta:+0x#;-0x#}")) + $"; {quick.FirstOrDefault()?.Detail}")
             + Check("a full sweep agrees, without decoys", full.Count == 1 && full[0].Delta == shift, $"{full.Count} hit(s)")
             + Check("trying only slots that hold a pointer needs far fewer round trips", quickCommands * 5 < fullCommands,
                   $"{quickCommands:N0} vs {fullCommands:N0} commands")
             + Check("every moved base the Health Check flags is fixed by the found shift",
                   applied.Count(a => a.Fixed) == judgeable,
                   string.Join("; ", applied.Select(a => $"0x{a.OldBase:X} {(a.Fixed ? "fixed" : "not fixed")}")));
    }

    /// <summary>Review item 7: an address Recover finds on the heap gets a chain SysBot can follow on every boot.</summary>
    private static async Task<int> RecoverFindsAChainSysBotCanUse()
    {
        const long shift = 0x2F48;
        using var fake = ConsoleFor(UpstreamSv, shift, ScarletValues(), 12);
        // The offsets as they are after a fix: every base moved by the shift.
        var fixedEntries = OffsetFile.Parse(UpstreamSv)
            .Select(e => e with { Jumps = [e.Jumps[0] + shift, .. e.Jumps.Skip(1)] })
            .ToList();

        using var client = new SysBotClient();
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        // Something new, 0x123 into the object MyStatus's chain passes through last.
        var myStatus = fixedEntries.First(e => e.Name == "MyStatusPointer");
        var obj = await client.PointerAllAsync([.. myStatus.Jumps.Take(myStatus.Jumps.Count - 1), 0], default);
        var target = obj + 0x123;

        var chains = await ChainFinder.FindAsync(client, fixedEntries, target, default);
        var first = chains.FirstOrDefault();
        var reaches = first is not null && await client.PointerAllAsync(first.Jumps, default) == target;
        var nothing = await ChainFinder.FindAsync(client, fixedEntries, fake.HeapBase + 0xF_0000, default);

        return Check("Recover finds a chain to a new address through a known object",
                   reaches && first!.Offset == 0x123 && first.Jumps[0] == myStatus.Jumps[0],
                   first?.Display ?? "none")
             + Check("an address no known object holds gets no made-up chain", nothing.Count == 0, $"{nothing.Count} chain(s)");
    }

    /// <summary>Review item 8: the advanced screen hears when the connection dies, so it stops showing "connected".</summary>
    private static async Task<int> ALostConnectionIsAnnounced()
    {
        using var fake = PatchedConsole();
        using var client = new SysBotClient();
        var told = 0;
        client.ConnectionLost += () => told++;
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Exception? wrongAddress = null;
        using (var other = new SysBotClient())
        {
            // 192.0.2.x is reserved for documentation: nothing ever answers there.
            try { await other.ConnectAsync("192.0.2.1", 6000, default); }
            catch (Exception ex) { wrongAddress = ex; }
        }
        var waited = clock.ElapsedMilliseconds;

        fake.NextRawReply = "ABC\n";
        try { await client.PeekAbsoluteAsync(fake.HeapBase, 2, default); } catch { }
        try { await client.PeekAbsoluteAsync(fake.HeapBase, 2, default); } catch { }

        return Check("a dropped connection is announced once", told == 1 && !client.Connected, $"{told} time(s)")
             + Check("a wrong address gives up within about 5 seconds", wrongAddress is not null && waited < 7000, $"{waited} ms, {wrongAddress?.GetType().Name}");
    }
}
