using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Tests for the easy-mode features: reading what game is running, finding
/// Switches, the Working / Needs fixing verdict, and Fix my bot end to end
/// against a fake console laid out like a game after an update.
/// </summary>
public static partial class SelfTest
{
    private static int RunEasyModeTests()
    {
        var failures = 0;
        failures += GameInfoIsReadFromTheSwitch().GetAwaiter().GetResult();
        failures += ProbeExplainsProblemsPlainly().GetAwaiter().GetResult();
        failures += ScanFindsASwitch().GetAwaiter().GetResult();
        failures += SubnetHostsAreBounded();
        failures += RewriterTouchesOnlyWhatMoved();
        failures += OffsetSetFindsFilesAndVersions();
        failures += DiagnosisSpeaksPlainly();
        failures += FixMyBotFindsTestsAndSaves().GetAwaiter().GetResult();
        failures += FixMyBotWontGuess().GetAwaiter().GetResult();
        failures += FixMyBotOnTheRealScarletLayout().GetAwaiter().GetResult();
        failures += RunReviewFixTests();
        failures += RunBotBuilderTests();
        failures += ProfileRemembersWhatWorkingLooksLike();
        failures += FriendlyNamesReadWell();
        return failures;
    }

    private static async Task<int> GameInfoIsReadFromTheSwitch()
    {
        using var fake = new FakeSysBotBase { GameVersion = "4.0.1", BuildId = "AABBCCDDEEFF0011" };
        using var client = new SysBotClient();
        await client.ConnectAsync("127.0.0.1", fake.Port, default);

        var info = await GameInfo.ReadAsync(client, default);
        var f = Check("reads the running game", info.TitleId == "0100A3D008C5C000" && info.GameName == "Pokémon Scarlet", info.GameName)
              + Check("reads the game's own version", info.DisplayVersion == "4.0.1", info.DisplayVersion ?? "null")
              + Check("reads the build id", info.BuildId == "AABBCCDDEEFF0011", info.BuildId ?? "null")
              + Check("reads sys-botbase's version", info.BotbaseVersion == "2.5" && !info.BotbaseTooOld, info.BotbaseVersion ?? "null");

        fake.GameRunning = false;
        var none = await GameInfo.ReadAsync(client, default);
        f += Check("no game open reads as no game", !none.GameRunning && none.DisplayVersion is null && client.Connected);

        fake.GameRunning = true;
        fake.BotbaseVersion = "2.4";
        var old = await GameInfo.ReadAsync(client, default);
        f += Check("an old sys-botbase is spotted", old.BotbaseTooOld);
        return f;
    }

    private static async Task<int> ProbeExplainsProblemsPlainly()
    {
        var f = 0;
        using (var fake = new FakeSysBotBase())
        {
            var ok = await Discovery.ProbeAsync("127.0.0.1", fake.Port, default);
            f += Check("a working Switch probes as usable", ok.Usable && ok.Summary == "Running Pokémon Scarlet 4.0.0", ok.Summary);

            fake.SilentOnGetVersion = true;
            var clock = Stopwatch.StartNew();
            var silent = await Discovery.ProbeAsync("127.0.0.1", fake.Port, default);
            f += Check("something that isn't sys-botbase is explained",
                !silent.Usable && silent.Problem!.Contains("didn't answer like sys-botbase") && clock.ElapsedMilliseconds < 6000,
                $"{clock.ElapsedMilliseconds} ms: {silent.Problem}");
        }

        // A port nothing listens on: the PC refuses straight away.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var refused = await Discovery.ProbeAsync("127.0.0.1", closedPort, default);
        f += Check("a Switch without sys-botbase is explained",
            !refused.Usable && refused.Problem!.Contains("sys-botbase isn't running"), refused.Problem ?? "");

        var typo = await Discovery.ProbeAsync("192.168.1", Discovery.DefaultPort, default);
        f += Check("a mistyped address is explained", !typo.Usable && typo.Problem!.Contains("four numbers"), typo.Problem ?? "");
        return f;
    }

    private static async Task<int> ScanFindsASwitch()
    {
        using var fake = new FakeSysBotBase();
        var found = await Discovery.ScanAsync(["127.0.0.1", "127.0.0.2"], fake.Port, null, default);
        return Check("a network scan finds the Switch and checks it",
            found.Count >= 1 && found.Any(s => s.Ip == "127.0.0.1" && s.Usable), $"{found.Count} found");
    }

    private static int SubnetHostsAreBounded()
    {
        var c = Discovery.HostsIn(IPAddress.Parse("192.168.1.20"), IPAddress.Parse("255.255.255.0")).ToList();
        var b = Discovery.HostsIn(IPAddress.Parse("10.0.5.9"), IPAddress.Parse("255.255.0.0")).ToList();
        var ll = Discovery.HostsIn(IPAddress.Parse("169.254.3.4"), IPAddress.Parse("255.255.0.0")).ToList();
        return Check("a home network is 254 addresses", c.Count == 254 && c[0] == "192.168.1.1" && c[^1] == "192.168.1.254", $"{c.Count}")
             + Check("a big network is capped", b.Count == 1022, $"{b.Count}")
             + Check("a network with no router isn't scanned", ll.Count == 0);
    }

    private const string SvFile = """
        using System.Collections.Generic;

        namespace SysBot.Pokemon;

        public class PokeDataOffsetsSV
        {
            public const string SVGameVersion = "4.0.0";
            public const string ScarletID = "0100A3D008C5C000";
            public IReadOnlyList<long> MyStatusPointer                { get; } = [0x20000, 0x10, 0x20];
            public IReadOnlyList<long> CurrentBoxPointer              { get; } = [0x20000, 0x10, 0x30];
            public IReadOnlyList<long> BoxStartPokemonPointer         { get; } = [0x20000, 0x10, 0x40];
            public IReadOnlyList<long> OverworldPointer               { get; } = [0x21000, 0x50];
            public IReadOnlyList<long> IsConnectedPointer             { get; } = [0x22000, 0x8];
            public IReadOnlyList<long> LinkTradePartnerPokemonPointer { get; } = [0x23000, 0x48];

            public const int BoxFormatSlotSize = 0x158;
        }
        """;

    private static int RewriterTouchesOnlyWhatMoved()
    {
        const string text = """
            public const string SVGameVersion = "4.0.0";
            public IReadOnlyList<long> MyStatusPointer { get; } = [0x47350d8, 0xD8, 0x8];
            public override IReadOnlyList<long> SceneIDPointer { get; } = [0x4C59B50, 0xB8, 0x18];
            public IReadOnlyList<long> OverworldPointer { get; } = [0x473ADE0, 0x160];
            public const uint OverworldOffset = 0x610C858;
            """;
        var changed = OffsetRewriter.ApplyBases(text,
            [new BaseChange(0x47350D8, 0x4736100), new BaseChange(0x4C59B50, 0x4C5A000)],
            [new FlatChange("OverworldOffset", 0x610C858, 0x610D000)]);
        changed = OffsetRewriter.ApplyVersion(changed, "4.0.1");

        return Check("a moved base is rewritten", changed.Contains("[0x4736100, 0xD8, 0x8]"))
             + Check("a BDSP override base is rewritten", changed.Contains("[0x4C5A000, 0xB8, 0x18]"))
             + Check("a base that didn't move is untouched", changed.Contains("[0x473ADE0, 0x160]"))
             + Check("a moved flat offset is rewritten", changed.Contains("OverworldOffset = 0x610D000;"))
             + Check("the game version is rewritten", changed.Contains("SVGameVersion = \"4.0.1\";"))
             + Check("nothing else changes", changed.Split('\n').Length == text.Split('\n').Length);
    }

    private static string TempBotFolder(string svText)
    {
        var root = Path.Combine(Path.GetTempPath(), "sos-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "SysBot.Pokemon", "SV", "Vision"));
        Directory.CreateDirectory(Path.Combine(root, "SysBot.Pokemon", "bin", "Debug"));
        File.WriteAllText(Path.Combine(root, "SysBot.Pokemon", "SV", "Vision", "PokeDataOffsetsSV.cs"), svText, new UTF8Encoding(true));
        // A stale build-output copy that must never be picked.
        File.WriteAllText(Path.Combine(root, "SysBot.Pokemon", "bin", "Debug", "PokeDataOffsetsSV.cs"), svText);
        return root;
    }

    private static int OffsetSetFindsFilesAndVersions()
    {
        var root = TempBotFolder(SvFile);
        var bdsp = Path.Combine(root, "SysBot.Pokemon", "BDSP", "Vision");
        Directory.CreateDirectory(bdsp);
        File.WriteAllText(Path.Combine(bdsp, "BasePokeDataOffsetsBS.cs"), """
            public abstract class BasePokeDataOffsetsBS
            {
                public const string BSGameVersion = "1.3.0";
                public abstract IReadOnlyList<long> SceneIDPointer { get; }
            }
            """);
        File.WriteAllText(Path.Combine(bdsp, "PokeDataOffsetsBS_BD.cs"), """
            public class PokeDataOffsetsBS_BD : BasePokeDataOffsetsBS
            {
                public override IReadOnlyList<long> SceneIDPointer { get; } = [0x4C59B50, 0xB8, 0x18];
            }
            """);

        try
        {
            var sv = OffsetSet.FindForGame(root, "01008F6008C5E000"); // Violet uses the SV file too
            var bd = OffsetSet.FindForGame(root, "0100000011D90000");
            var none = OffsetSet.FindForGame(root, "0100F43008C44000");
            var bdSet = OffsetSet.Load(bd!);

            return Check("finds the offsets file for the running game", sv is not null && sv.Contains("Vision") && !sv.Contains("bin"), sv ?? "null")
                 + Check("finds BDSP's file by its class", bd is not null && bd.EndsWith("PokeDataOffsetsBS_BD.cs"), bd ?? "null")
                 + Check("says when there's no file for a game", none is null)
                 + Check("finds BDSP's version in its base class",
                     bdSet.GameVersion == "1.3.0" && bdSet.GameVersionPath!.EndsWith("BasePokeDataOffsetsBS.cs"), bdSet.GameVersionPath ?? "null");
        }
        finally { Directory.Delete(root, true); }
    }

    private static HealthResult R(string name, Health h, long @base = 0x100, string detail = "")
        => new(new OffsetEntry(name, OffsetKind.PointerChain, [@base, 0x10], 0), h, 0, detail, []);

    private static int DiagnosisSpeaksPlainly()
    {
        var game = new GameInfo("0100A3D008C5C000", "4.0.0", "00", "2.5");
        var offsets = new OffsetSet { Path = "x.cs", Source = "", Entries = [], GameVersion = "4.0.0" };

        var working = BotCheck.Diagnose(
            [R("MyStatusPointer", Health.Good), R("ConfigPointer", Health.Suspect), R("IsConnectedPointer", Health.Suspect),
             R("LinkTradePartnerPokemonPointer", Health.Broken, 0x900)], game, offsets);
        var moved = BotCheck.Diagnose(
            [R("MyStatusPointer", Health.Good), R("OverworldPointer", Health.Broken, 0x200), R("CurrentBoxPointer", Health.Suspect, 0x300)],
            game, offsets);
        var updated = BotCheck.Diagnose([R("MyStatusPointer", Health.Good)], game with { DisplayVersion = "4.0.1" }, offsets);

        return Check("a base proven by one value counts as working", working.State == SwitchState.Working, working.Explanation)
             + Check("trade-only settings don't raise an alarm", working.Items.Single(i => i.Entry.Name.StartsWith("LinkTrade")).State == ItemState.TradeOnly)
             + Check("moved settings mean Needs fixing", moved.State == SwitchState.NeedsFixing && moved.MovedCount == 2, moved.Explanation)
             + Check("the explanation counts what moved without jargon",
                 moved.Explanation.StartsWith("2 of 3 things your bot reads") && !moved.Explanation.Contains("offset"), moved.Explanation)
             + Check("a game update alone needs fixing, and says why",
                 updated.State == SwitchState.NeedsFixing && updated.GameUpdated
                 && updated.Explanation.Contains("from 4.0.0 to 4.0.1") && updated.Explanation.Contains("won't start"), updated.Explanation);
    }

    private const long Shift = 0x1238;

    /// <summary>
    /// A fake Switch laid out like Scarlet after an update: every static base has
    /// moved by <see cref="Shift"/>, the old slots are empty, the game version is
    /// newer than the file, and the pointer table is littered with decoy pointers,
    /// one of which even lands on a convincing overworld byte nearer the old base
    /// than the real one.
    /// </summary>
    private static FakeSysBotBase UpdatedConsole()
    {
        var fake = new FakeSysBotBase { GameVersion = "4.0.1", BuildId = "1111222233334444" };

        var main = new byte[0x40000];
        fake.Map(fake.MainBase, main);

        var heap = new byte[0x40000];
        new Random(5).NextBytes(heap);
        fake.Map(fake.HeapBase, heap);
        ulong H(int o) => fake.HeapBase + (ulong)o;

        // Decoys: heap pointers scattered through the pointer table near the old bases.
        var rng = new Random(9);
        for (int i = 0; i < 120; i++)
        {
            var slot = 0x1E000 + (rng.Next(0, 0x8000) & ~7);
            fake.WritePointer(fake.MainBase + (ulong)slot, H(rng.Next(0, 0x3F000) & ~7));
        }

        // Trainer block: slot -> X, X+0x10 -> Y, data at Y+0x20/0x30/0x40.
        fake.WritePointer(H(0x1000 + 0x10), H(0x2000));
        var name = Encoding.Unicode.GetBytes("Cam\0");
        fake.Poke(H(0x2000 + 0x20), name);
        fake.Poke(H(0x2000 + 0x30), [3]);
        fake.WritePointer(fake.MainBase + (ulong)(0x20000 + Shift), H(0x1000));

        // Overworld: slot -> O, data at O+0x50.
        fake.Poke(H(0x3000 + 0x50), [Fixer.OverworldByte]);
        fake.WritePointer(fake.MainBase + (ulong)(0x21000 + Shift), H(0x3000));

        // A decoy 16 bytes from the old overworld base, also reading 0x11.
        fake.Poke(H(0x5000 + 0x50), [Fixer.OverworldByte]);
        fake.WritePointer(fake.MainBase + 0x21010, H(0x5000));

        // Online flag: slot -> C, data at C+0x8.
        fake.Poke(H(0x4000 + 0x8), [1]);
        fake.WritePointer(fake.MainBase + (ulong)(0x22000 + Shift), H(0x4000));

        // Trade partner: resolves, holds nothing meaningful until a trade.
        fake.WritePointer(fake.MainBase + (ulong)(0x23000 + Shift), H(0x6000));
        return fake;
    }

    private static async Task<int> FixMyBotFindsTestsAndSaves()
    {
        using var fake = UpdatedConsole();
        var root = TempBotFolder(SvFile);
        try
        {
            var before = await BotCheck.RunAsync("127.0.0.1", fake.Port, root, null, null, default);
            var f = Check("an updated game is reported as Needs fixing",
                before.State == SwitchState.NeedsFixing && before.GameUpdated && before.MovedCount == 5, before.Explanation);

            using var client = new SysBotClient();
            await client.ConnectAsync("127.0.0.1", fake.Port, default);

            var clock = Stopwatch.StartNew();
            var plan = await Fixer.FindAsync(client, before, "Cam", null, default);
            var commands = fake.Commands.Count;

            f += Check("Fix my bot finds every moved base",
                plan.Bases.Count == 4 && plan.Bases.All(b => b.NewBase - b.OldBase == Shift) && plan.NotFixed.Count == 0,
                string.Join(", ", plan.Bases.Select(b => $"0x{b.OldBase:X}->0x{b.NewBase:X}")) + $" not fixed: {string.Join(",", plan.NotFixed)}");
            f += Check("it isn't fooled by a decoy nearer the old base",
                plan.Bases.Single(b => b.OldBase == 0x21000).NewBase == 0x21000 + Shift);
            f += Check("a one-setting base is fixed only by a proven shift",
                plan.Bases.Single(b => b.OldBase == 0x22000).NewBase == 0x22000 + Shift);
            f += Check("trade settings move with the rest, flagged as untested",
                plan.Bases.Single(b => b.OldBase == 0x23000) is { TestedNow: false });
            f += Check("it searches in hundreds of reads, not tens of thousands", commands < 2000, $"{commands} commands, {clock.ElapsedMilliseconds} ms");
            f += Check("it plans the new game version", plan.NewGameVersion == "4.0.1");

            var after = await Fixer.TestAsync(client, before, plan, default);
            f += Check("the fix tests as Working", after.State == SwitchState.Working, after.Explanation);

            var path = before.Offsets!.Path;
            var original = File.ReadAllText(path);
            var backups = Fixer.Save(before.Offsets!, plan, new DateTime(2026, 12, 12, 23, 0, 0));
            var saved = File.ReadAllText(path);
            f += Check("saving keeps a dated backup of the old file",
                backups.Count == 1 && backups[0].EndsWith(".backup-20261212-230000") && File.ReadAllText(backups[0]) == original, backups.FirstOrDefault() ?? "none");
            f += Check("saving writes the new bases and version",
                saved.Contains($"[0x{0x20000 + Shift:X}, 0x10, 0x20]") && saved.Contains("SVGameVersion = \"4.0.1\""));
            f += Check("saving keeps the file's encoding", File.ReadAllBytes(path)[0] == 0xEF);

            var recheck = await BotCheck.RunAsync("127.0.0.1", fake.Port, root, null, null, default);
            f += Check("after saving, the Switch checks as Working", recheck.State == SwitchState.Working, recheck.Explanation);
            return f;
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>A base with nothing to prove it by stays unfixed instead of getting a guess.</summary>
    private static async Task<int> FixMyBotWontGuess()
    {
        using var fake = UpdatedConsole();
        const string configOnly = """
            public class PokeDataOffsetsSV
            {
                public const string SVGameVersion = "4.0.0";
                public IReadOnlyList<long> ConfigPointer { get; } = [0x20000, 0x10, 0x20];
                public IReadOnlyList<long> IsConnectedPointer { get; } = [0x22000, 0x8];
            }
            """;
        var root = TempBotFolder(configOnly);
        try
        {
            var before = await BotCheck.RunAsync("127.0.0.1", fake.Port, root, null, null, default);
            using var client = new SysBotClient();
            await client.ConnectAsync("127.0.0.1", fake.Port, default);
            var plan = await Fixer.FindAsync(client, before, null, null, default);
            return Check("with nothing to prove a fix, nothing is changed",
                plan.Bases.Count == 0 && plan.NotFixed.Contains("IsConnectedPointer"),
                $"{plan.Bases.Count} fixed, not fixed: {string.Join(",", plan.NotFixed)}");
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Upstream SysBot.NET's PokeDataOffsetsSV.cs for Scarlet/Violet 4.0.0, as published.</summary>
    private const string UpstreamSv = """
        using System.Collections.Generic;

        namespace SysBot.Pokemon;

        /// <summary>
        /// Pokémon Scarlet/Violet RAM offsets
        /// </summary>
        public class PokeDataOffsetsSV
        {
            public const string SVGameVersion = "4.0.0";
            public const string ScarletID = "0100A3D008C5C000";
            public const string VioletID  = "01008F6008C5E000";
            public IReadOnlyList<long> BoxStartPokemonPointer         { get; } = [0x47350d8, 0xD8, 0x8, 0xB8, 0x30, 0x9D0, 0x0];
            public IReadOnlyList<long> MyStatusPointer                { get; } = [0x47350d8, 0xD8, 0x8, 0xB8,  0x0, 0x40];
            public IReadOnlyList<long> ConfigPointer                  { get; } = [0x47350d8, 0xD8, 0x8, 0xB8, 0xD0, 0x40];
            public IReadOnlyList<long> CurrentBoxPointer              { get; } = [0x47350d8, 0xD8, 0x8, 0xB8, 0x28, 0x570];
            public IReadOnlyList<long> LinkTradePartnerNIDPointer     { get; } = [0x475EA28, 0xF8, 0x8];
            public IReadOnlyList<long> LinkTradePartnerPokemonPointer { get; } = [0x473A110, 0x48, 0x58, 0x40, 0x148];
            public IReadOnlyList<long> Trader1MyStatusPointer         { get; } = [0x473A110, 0x48, 0xB0, 0x0];
            public IReadOnlyList<long> Trader2MyStatusPointer         { get; } = [0x473A110, 0x48, 0xE0, 0x0];
            public IReadOnlyList<long> PortalBoxStatusPointer         { get; } = [0x475A0D0, 0x188, 0x350, 0xF0, 0x140, 0x78];
            public IReadOnlyList<long> IsConnectedPointer             { get; } = [0x4739648, 0x30];
            public IReadOnlyList<long> OverworldPointer               { get; } = [0x473ADE0, 0x160, 0xE8, 0x28];

            public const int BoxFormatSlotSize = 0x158;
            public const ulong LibAppletWebID = 0x0100000000001043; // Current "openWeb" applet ID as of FW 23.5.0
        }
        """;

    /// <summary>
    /// Builds a fake Switch where every chain in <paramref name="source"/> really
    /// resolves, hop by hop, but from bases moved by <paramref name="shift"/>, and
    /// plants <paramref name="values"/> at the end of the named chains.
    /// </summary>
    private static FakeSysBotBase ConsoleFor(string source, long shift, Dictionary<string, byte[]> values, int seed)
    {
        var fake = new FakeSysBotBase { GameVersion = "4.0.1" };
        var entries = OffsetFile.Parse(source).Where(e => e.Kind == OffsetKind.PointerChain).ToList();
        var lowest = entries.Min(e => e.StaticBase!.Value);
        var highest = entries.Max(e => e.StaticBase!.Value);

        // Map the stretch of the game binary that holds the static slots, with room for the search either side.
        var mainStart = (ulong)(lowest - 0x40000);
        var mainBytes = new byte[highest - lowest + 0x80000];
        fake.Map(fake.MainBase + mainStart, mainBytes);

        var heap = new byte[0x100000];
        var rng = new Random(seed);
        rng.NextBytes(heap);
        fake.Map(fake.HeapBase, heap);

        // Decoy pointers into the heap all over the pointer table.
        for (int i = 0; i < 2000; i++)
        {
            var slot = mainStart + (ulong)(rng.Next(0, mainBytes.Length - 8) & ~7);
            fake.WritePointer(fake.MainBase + slot, fake.HeapBase + (ulong)(rng.Next(0, heap.Length - 8) & ~7));
        }

        // Real objects, shared between chains that share a prefix, as in the game.
        var objects = new Dictionary<string, ulong>();
        var next = 0x10000;
        ulong Object(string key)
        {
            if (!objects.TryGetValue(key, out var at))
            {
                at = fake.HeapBase + (ulong)next;
                next += 0x2000;
                fake.Poke(at, new byte[0x2000]);
                objects[key] = at;
            }
            return at;
        }

        foreach (var e in entries)
        {
            var j = e.Jumps;
            var key = $"{j[0]:X}";
            var p = Object(key);
            fake.WritePointer(fake.MainBase + (ulong)(j[0] + shift), p);
            for (int i = 1; i < j.Count - 1; i++)
            {
                key += $"/{j[i]:X}";
                var child = Object(key);
                fake.WritePointer((ulong)((long)p + j[i]), child);
                p = child;
            }
            if (values.TryGetValue(e.Name, out var data))
                fake.Poke((ulong)((long)p + j[^1]), data);
        }
        return fake;
    }

    private static async Task<int> FixMyBotOnTheRealScarletLayout()
    {
        var slot = new byte[0x40];
        new Random(3).NextBytes(slot);
        var values = new Dictionary<string, byte[]>
        {
            ["MyStatusPointer"] = Encoding.Unicode.GetBytes("Bones\0"),
            ["CurrentBoxPointer"] = [4],
            ["BoxStartPokemonPointer"] = slot,
            ["PortalBoxStatusPointer"] = [Fixer.OverworldByte],
            ["OverworldPointer"] = [Fixer.OverworldByte],
            ["IsConnectedPointer"] = [1],
        };
        const long shift = 0x2F48;
        using var fake = ConsoleFor(UpstreamSv, shift, values, 77);
        var root = TempBotFolder(UpstreamSv);
        try
        {
            var before = await BotCheck.RunAsync("127.0.0.1", fake.Port, root, null, null, default);
            using var client = new SysBotClient();
            await client.ConnectAsync("127.0.0.1", fake.Port, default);
            // No remembered trainer name: the first run after setup may be the first run ever.
            var plan = await Fixer.FindAsync(client, before, null, null, default);
            var after = await Fixer.TestAsync(client, before, plan, default);

            return Check("real Scarlet file: an update is spotted", before.State == SwitchState.NeedsFixing && before.GameUpdated, before.Explanation)
                 + Check("real Scarlet file: every base is found at the right place",
                     plan.Bases.Count == 6 && plan.Bases.All(b => b.NewBase - b.OldBase == shift) && plan.NotFixed.Count == 0,
                     string.Join(", ", plan.Bases.Select(b => $"0x{b.OldBase:X}->0x{b.NewBase:X}")) + $"; not fixed: {string.Join(",", plan.NotFixed)}")
                 + Check("real Scarlet file: the fix tests as Working", after.State == SwitchState.Working, after.Explanation);
        }
        finally { Directory.Delete(root, true); }
    }

    private static int ProfileRemembersWhatWorkingLooksLike()
    {
        var sample = new byte[0x40];
        Encoding.Unicode.GetBytes("Cam\0").CopyTo(sample, 0);
        var entry = new OffsetEntry("MyStatusPointer", OffsetKind.PointerChain, [0x100, 0x10], 0);
        var game = new GameInfo("0100A3D008C5C000", "4.0.0", "AAAA", "2.5");
        var offsets = new OffsetSet { Path = "x.cs", Source = "", Entries = [entry], GameVersion = "4.0.0" };
        var report = BotCheck.Diagnose([new HealthResult(entry, Health.Good, 1, "", sample)], game, offsets);

        var profile = new SwitchProfile();
        profile.Remember(report, DateTime.Now);
        var later = report with { Game = game with { BuildId = "BBBB" } };

        return Check("a working check remembers the trainer name", profile.TrainerName == "Cam", profile.TrainerName ?? "null")
             + Check("a working check remembers the build", profile.LastGoodBuildId == "AAAA")
             + Check("a changed build is noticed", profile.BuildChangedNote(later) is not null)
             + Check("trainer-name test rejects junk", !Fixer.LooksLikeTrainerName("䄑\u0001") && !Fixer.LooksLikeTrainerName("A"));
    }

    private static int FriendlyNamesReadWell()
        => Check("offsets are described in plain words",
               FriendlyNames.Describe("OverworldPointer") == "Knows when you're walking around in the game"
               && FriendlyNames.Describe("BoxStartPokemonPointer") == "Reads the Pokémon in your boxes")
         + Check("unknown offsets still read as words", FriendlyNames.Describe("TextBoxSpeedThingPointer") == "\"Text Box Speed Thing\" setting",
               FriendlyNames.Describe("TextBoxSpeedThingPointer"));
}
