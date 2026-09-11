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

    private static bool IsPartnerOnly(string name)
        => PartnerOnly.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static async Task<HealthResult> CheckAsync(
        SysBotClient client,
        OffsetEntry entry,
        bool partnerConnected,
        CancellationToken token)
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
                resolved = entry.Address;
                sample = await client.PeekAbsoluteAsync(resolved, sampleSize, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            return new HealthResult(entry, Health.Broken, 0, ex.Message, []);
        }

        if (IsPartnerOnly(entry.Name) && !partnerConnected)
            return new HealthResult(entry, Health.NeedsPartner, resolved, "open a trade to judge this one", sample);

        var (health, detail) = Judge(entry.Name, sample);
        return new HealthResult(entry, health, resolved, detail, sample);
    }

    /// <summary>
    /// Exposed so Base Sweep can score a candidate base with the same bar the
    /// health check uses — a sweep is only as good as its "is this right?" test.
    /// </summary>
    public static (Health Health, string Detail) JudgeSample(string name, byte[] data) => Judge(name, data);

    /// <summary>
    /// Decides whether the bytes look like what the name promises. These are the
    /// same facts the bot already relies on — e.g. PokeRoutineExecutor9SV treats
    /// 0x11 as overworld, 0x10 as portal and 0x14 as box.
    /// </summary>
    private static (Health, string) Judge(string name, byte[] data)
    {
        if (data.Length == 0)
            return (Health.Broken, "no data");

        if (data.All(b => b == 0x00))
            return (Health.Suspect, "all zero");
        if (data.All(b => b == 0xFF))
            return (Health.Suspect, "all 0xFF — likely unmapped");

        if (name.Contains("Overworld", StringComparison.OrdinalIgnoreCase)
            || name.Contains("PortalBoxStatus", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v is 0x10 or 0x11 or 0x14
                ? (Health.Good, $"0x{v:X2} ({Describe(v)})")
                : (Health.Suspect, $"0x{v:X2} — not a known state byte");
        }

        if (name.Contains("IsConnected", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v is 0 or 1
                ? (Health.Good, v == 1 ? "online" : "offline")
                : (Health.Suspect, $"0x{v:X2} — expected 0 or 1");
        }

        if (name.Contains("CurrentBox", StringComparison.OrdinalIgnoreCase))
        {
            byte v = data[0];
            return v < 32
                ? (Health.Good, $"box {v + 1}")
                : (Health.Suspect, $"{v} — outside 0..31");
        }

        if (name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase))
        {
            var trainer = ReadUtf16(data, 0, 12);
            return !string.IsNullOrWhiteSpace(trainer)
                ? (Health.Good, $"trainer \"{trainer}\"")
                : (Health.Suspect, "no readable trainer name at the start of the block");
        }

        if (name.Contains("BoxStart", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Pokemon", StringComparison.OrdinalIgnoreCase))
        {
            // Encrypted PK data is high-entropy; an empty slot is zeroed. We can't
            // decrypt here without PKHeX, so entropy is the honest bar.
            var distinct = data.Distinct().Count();
            return distinct > 16
                ? (Health.Good, $"{distinct} distinct bytes — looks like populated slot data")
                : (Health.Suspect, $"only {distinct} distinct bytes — slot may be empty");
        }

        return (Health.Suspect, $"resolved, not judged automatically ({Preview(data)})");
    }

    private static string Describe(byte v) => v switch
    {
        0x10 => "Poké Portal",
        0x11 => "overworld",
        0x14 => "box/trade",
        _ => "unknown",
    };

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
