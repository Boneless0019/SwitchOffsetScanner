using System.Text;

namespace SwitchOffsetScanner;

public enum Health
{
    /// <summary>Resolved and the data looks like what this offset is supposed to hold.</summary>
    Good,

    /// <summary>Resolved to something, but it doesn't look right — or can't be judged from here.</summary>
    Suspect,

    /// <summary>Didn't resolve at all. This one is broken.</summary>
    Broken,

    /// <summary>Only holds data during an active link trade — meaningless until a partner connects.</summary>
    NeedsPartner,
}

public sealed record HealthResult(
    OffsetEntry Entry,
    Health Health,
    ulong Resolved,
    string Detail,
    byte[] Sample);

public static class HealthCheck
{
    /// <summary>
    /// Offsets that are empty unless someone is connected in a link trade. Reported
    /// as NeedsPartner rather than Broken so a normal run doesn't cry wolf — open a
    /// trade on code 1111 1111 and re-run to actually judge these.
    /// </summary>
    private static readonly string[] PartnerOnly =
    [
        "LinkTradePartner",
        "Trader1",
        "Trader2",
    ];

    /// <summary>
    /// True when <see cref="Judge"/> has a rule for this name, so a Suspect verdict
    /// means "the data looks wrong" rather than "found, but nothing to check it with".
    /// </summary>
    public static bool CanJudge(string name)
        => new[] { "Overworld", "PortalBoxStatus", "IsConnected", "CurrentBox", "MyStatus", "BoxStart", "Pokemon" }
            .Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));

    public static bool IsPartnerOnly(string name)
        => PartnerOnly.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static async Task<HealthResult> CheckAsync(
        SysBotClient client,
        OffsetEntry entry,
        bool partnerConnected,
        CancellationToken token,
        ulong heapBase = 0,
        ulong mainBase = 0)
    {
        const int sampleSize = 0x40;

        ulong resolved;
        byte[] sample;
        try
        {
            if (entry.Kind == OffsetKind.PointerChain)
            {
                resolved = await client.PointerAllAsync(entry.Jumps, token).ConfigureAwait(false);
                if (resolved == 0)
                    return new HealthResult(entry, Health.Broken, 0, "pointer chain did not resolve", []);
                sample = await client.PeekAbsoluteAsync(resolved, sampleSize, token).ConfigureAwait(false);
            }
            else
            {
                // A flat offset is relative to the heap or main base, never an
                // absolute address. Read it the way SysBot does ("peek" or
                // "peekMain"), so the base comes from the console itself. The
                // bases passed in only make the Resolved column absolute.
                if (entry.Base == FlatBase.Main)
                {
                    sample = await client.PeekMainAsync(entry.Address, sampleSize, token).ConfigureAwait(false);
                    resolved = mainBase + entry.Address;
                }
                else
                {
                    sample = await client.PeekHeapAsync(entry.Address, sampleSize, token).ConfigureAwait(false);
                    resolved = heapBase + entry.Address;
                }
            }
        }
        catch (UnreadableMemoryException)
        {
            // sys-botbase answered and the connection is fine: the address just
            // isn't mapped. That's the usual look of a stale offset after a patch.
            return new HealthResult(entry, Health.Broken, 0, "lands on unreadable memory", []);
        }
        catch (Exception ex)
        {
            return new HealthResult(entry, Health.Broken, 0, ex.Message, []);
        }

        if (IsPartnerOnly(entry.Name) && !partnerConnected)
            return new HealthResult(entry, Health.NeedsPartner, resolved, "open a trade to judge this one", sample);

        // The health check keeps the generic verdict as-is: here the offset is
        // already trusted, and "looks like populated slot data" is a useful
        // answer. Only Base Sweep, which is choosing between addresses, needs
        // the stricter bar — see JudgeSample.
        var (health, detail, _) = Judge(entry.Name, sample);
        return new HealthResult(entry, health, resolved, detail, sample);
    }

    /// <summary>
    /// How much weight a verdict can carry when it is used to ACCEPT an unknown
    /// address, as opposed to reporting on one that is already trusted.
    /// </summary>
    private enum Strength
    {
        /// <summary>
        /// The test checked a fact specific to this offset — a known state byte,
        /// a 0/1 flag, a box index in range, a readable trainer name. Hitting one
        /// of those at a random address is unlikely, so it can confirm a base.
        /// </summary>
        Confirming,

        /// <summary>
        /// The test only established that the bytes look busy. Uniform random
        /// data passes it, so it can describe health but must never confirm.
        /// </summary>
        Weak,
    }

    /// <summary>
    /// Scores a candidate base for Base Sweep. This is NOT the same bar the
    /// health check uses, and the difference is the point.
    ///
    /// The health check asks "does the offset I already trust still look right?",
    /// where a generic entropy test is a reasonable answer. A sweep asks "is this
    /// one of 32,769 addresses the right one?", where that same test passes on
    /// essentially any mapped heap and would hand back a confident green hit for
    /// an unrelated address — which then gets pasted into a real offsets file.
    ///
    /// So a verdict that did not recognise the offset by name cannot confirm a
    /// base here; it is downgraded to Suspect and reported as a lead.
    /// </summary>
    public static (Health Health, string Detail) JudgeSample(string name, byte[] data, string? trainer = null)
    {
        var (health, detail, strength) = Judge(name, data);
        if (health != Health.Good)
            return (health, detail);

        // Stand in the overworld while sweeping: SysBot only treats 0x11 as
        // "walking around", and 0x10/0x14 on their own are too easy to hit.
        if (name.Contains("Overworld", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PortalBoxStatus", StringComparison.OrdinalIgnoreCase))
            return data[0] == 0x11
                ? (health, detail)
                : (Health.Suspect, $"{detail} — a sweep only accepts 0x11, so stand in the overworld while sweeping");

        // A name the user knows is a real check; a plausible-looking one is not.
        if (name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase) && trainer is not null)
            return TrainerName(data) == trainer
                ? (health, $"{detail}, matches the trainer name you gave")
                : (Health.Suspect, $"{detail}, not the trainer name you gave");

        // A 0/1 flag or a number under 32 matches most zeroed memory, so on its
        // own it can only point at a lead; siblings on the same base decide.
        if (name.Contains("IsConnected", StringComparison.OrdinalIgnoreCase)
            || name.Contains("CurrentBox", StringComparison.OrdinalIgnoreCase))
            strength = Strength.Weak;

        if (strength == Strength.Weak)
            return (Health.Suspect, $"{detail} — generic match, not confirmation");
        return (health, detail);
    }

    /// <summary>
    /// True when a result means the offset has moved, by the same rule the home
    /// screen uses: it didn't resolve, or a recognised offset reads wrong-looking
    /// data and no other offset on the same static base reads right. Trade-only
    /// offsets are never counted, since they read nothing outside a trade.
    /// </summary>
    public static bool LooksMoved(HealthResult r, IReadOnlySet<long> provenBases)
        => !IsPartnerOnly(r.Entry.Name) && r.Health switch
        {
            Health.Broken => true,
            Health.Suspect => CanJudge(r.Entry.Name)
                              && !(r.Entry.StaticBase is { } b && provenBases.Contains(b)),
            _ => false,
        };

    /// <summary>Static bases that at least one offset reads correctly through.</summary>
    public static IReadOnlySet<long> ProvenBases(IEnumerable<HealthResult> results)
        => results.Where(r => r.Health == Health.Good && r.Entry.StaticBase is not null)
                  .Select(r => r.Entry.StaticBase!.Value)
                  .ToHashSet();

    /// <summary>Every result that <see cref="LooksMoved"/>.</summary>
    public static IReadOnlyList<HealthResult> Moved(IReadOnlyList<HealthResult> results)
    {
        var proven = ProvenBases(results);
        return results.Where(r => LooksMoved(r, proven)).ToList();
    }

    /// <summary>
    /// Decides whether the bytes look like what the name promises. These are the
    /// same facts the bot already relies on — e.g. PokeRoutineExecutor9SV treats
    /// 0x11 as overworld, 0x10 as portal and 0x14 as box.
    /// </summary>
    private static (Health, string, Strength) Judge(string name, byte[] data)
    {
        if (data.Length == 0)
            return (Health.Broken, "no data", Strength.Confirming);

        if (data.All(b => b == 0x00))
            return (Health.Suspect, "all zero", Strength.Confirming);
        if (data.All(b => b == 0xFF))
            return (Health.Suspect, "all 0xFF — likely unmapped", Strength.Confirming);

        if (name.Contains("Overworld", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PortalBoxStatus", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v is 0x10 or 0x11 or 0x14
                ? (Health.Good, $"0x{v:X2} ({Describe(v)})", Strength.Confirming)
                : (Health.Suspect, $"0x{v:X2} — not a known state byte", Strength.Confirming);
        }

        if (name.Contains("IsConnected", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v is 0 or 1
                ? (Health.Good, v == 1 ? "online" : "offline", Strength.Confirming)
                : (Health.Suspect, $"0x{v:X2} — expected 0 or 1", Strength.Confirming);
        }

        if (name.Contains("CurrentBox", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v < 32
                ? (Health.Good, $"box {v + 1}", Strength.Confirming)
                : (Health.Suspect, $"{v} — outside 0..31", Strength.Confirming);
        }

        if (name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase))
        {
            // Any two bytes that aren't a control character decode as "a letter",
            // so only names made of letters trainer names actually use count.
            var trainer = ReadUtf16(data, 0, 12);
            return Fixer.LooksLikeTrainerName(trainer)
                ? (Health.Good, $"trainer \"{trainer}\"", Strength.Confirming)
                : (Health.Suspect, "no readable trainer name at the start of the block", Strength.Confirming);
        }

        if (name.Contains("BoxStart", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Pokemon", StringComparison.OrdinalIgnoreCase))
        {
            // Encrypted PK data is high-entropy; an empty slot is zeroed. We can't
            // decrypt here without PKHeX, so entropy is the honest bar — but it is
            // a weak one. Uniform random bytes give ~48 distinct values in 64, so
            // this passes on almost any mapped memory. Good enough to report on an
            // offset we already trust, useless for picking one out of thousands,
            // hence Weak. See JudgeSample.
            var distinct = data.Distinct().Count();
            return distinct > 16
                ? (Health.Good, $"{distinct} distinct bytes — looks like populated slot data", Strength.Weak)
                : (Health.Suspect, $"only {distinct} distinct bytes — slot may be empty", Strength.Confirming);
        }

        return (Health.Suspect, $"resolved, not judged automatically ({Preview(data)})", Strength.Confirming);
    }

    private static string Describe(byte v) => v switch
    {
        0x10 => "Poké Portal",
        0x11 => "overworld",
        0x14 => "box/trade",
        _ => "unknown",
    };

    /// <summary>The trainer name at the start of a MyStatus block, or null when there isn't a readable one.</summary>
    public static string? TrainerName(byte[] myStatus)
    {
        var name = ReadUtf16(myStatus, 0, 12);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string ReadUtf16(byte[] data, int start, int maxChars)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < maxChars; i++)
        {
            int o = start + (i * 2);
            if (o + 1 >= data.Length) break;
            char c = (char)(data[o] | (data[o + 1] << 8));
            if (c == '\0') break;
            if (char.IsControl(c)) return string.Empty;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Preview(byte[] data)
        => string.Concat(data.Take(8).Select(b => b.ToString("X2")));
}
