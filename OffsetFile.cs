using System.Globalization;
using System.Text.RegularExpressions;

namespace SwitchOffsetScanner;

public enum OffsetKind
{
    /// <summary>A pointer chain: static base followed by struct field hops (SV, LA, PLZA).</summary>
    PointerChain,

    /// <summary>A flat offset (SWSH, and a few in PLZA). No chain, no shared base. See <see cref="FlatBase"/>.</summary>
    FlatAddress,
}

/// <summary>
/// What a flat offset is relative to. SysBot never reads these as absolute
/// addresses: SWSH reads every one with ReadBytesAsync, which is sys-botbase's
/// heap-relative "peek", and PLZA reads its OverworldOffset, MenuOffset and
/// ConnectedOffset with ReadBytesMainAsync, which is "peekMain".
/// </summary>
public enum FlatBase
{
    /// <summary>Heap base + offset (sys-botbase "peek"). SysBot's default read, used by SWSH.</summary>
    Heap,

    /// <summary>Main NSO base + offset (sys-botbase "peekMain"). Used by PLZA.</summary>
    Main,
}

public sealed record OffsetEntry(
    string Name,
    OffsetKind Kind,
    IReadOnlyList<long> Jumps,
    ulong Address,
    FlatBase Base = FlatBase.Heap)
{
    /// <summary>The static base — the part a game patch moves. Null for flat addresses.</summary>
    public long? StaticBase => Kind == OffsetKind.PointerChain && Jumps.Count > 0 ? Jumps[0] : null;

    public string Display => Kind == OffsetKind.PointerChain
        ? $"[{string.Join(", ", Jumps.Select(j => $"0x{j:X}"))}]"
        : $"{(Base == FlatBase.Main ? "main" : "heap")}+0x{Address:X}";
}

/// <summary>
/// Reads a PokeDataOffsets*.cs as plain text. Parsing the source rather than
/// referencing SysBot.Pokemon is what keeps this tool dependency-free — and it
/// means it still works against a fork whose offsets have drifted from upstream.
/// </summary>
public static class OffsetFile
{
    // public IReadOnlyList<long> PortalBoxStatusPointer { get; } = [0x475A0D0, 0x188, 0x350];
    // public override IReadOnlyList<long> SceneIDPointer { get; } = [0x4C59B50, 0xB8, 0x18];   (BDSP)
    // BDSP's files override an abstract base class, so a modifier can sit between
    // "public" and the type. The abstract declarations in that base class have no
    // initializer and are correctly skipped.
    private static readonly Regex ChainPattern = new(
        @"public\s+(?:(?:override|virtual|new|sealed)\s+)*IReadOnlyList<long>\s+(?<name>\w+)\s*\{\s*get;\s*\}\s*=\s*[\[\{](?<body>[^\]\}]+)[\]\}]\s*;",
        RegexOptions.Compiled);

    // public const uint BoxStartOffset = 0x45075880;
    private static readonly Regex FlatPattern = new(
        @"public\s+const\s+(?:uint|ulong)\s+(?<name>\w+)\s*=\s*0x(?<value>[0-9A-Fa-f]+)\s*;",
        RegexOptions.Compiled);

    // public class PokeDataOffsetsLZA
    private static readonly Regex ClassPattern = new(
        @"class\s+PokeDataOffsets(?<game>\w+)",
        RegexOptions.Compiled);

    // public const string SVGameVersion = "4.0.0";
    private static readonly Regex VersionPattern = new(
        @"public\s+const\s+string\s+\w*GameVersion\w*\s*=\s*""(?<value>[^""]+)""\s*;",
        RegexOptions.Compiled);

    public static IReadOnlyList<OffsetEntry> Parse(string source)
    {
        var entries = new List<OffsetEntry>();

        foreach (Match m in ChainPattern.Matches(source))
        {
            var jumps = new List<long>();
            var ok = true;
            foreach (var raw in m.Groups["body"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!TryParseNumber(raw, out var value)) { ok = false; break; }
                jumps.Add(value);
            }
            if (ok && jumps.Count > 0)
                entries.Add(new OffsetEntry(m.Groups["name"].Value, OffsetKind.PointerChain, jumps, 0));
        }

        var flatBase = FlatBaseFor(source);
        foreach (Match m in FlatPattern.Matches(source))
        {
            var name = m.Groups["name"].Value;
            if (!ulong.TryParse(m.Groups["value"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                continue;

            // BoxFormatSlotSize and friends are struct sizes, not addresses.
            if (value < 0x10000)
                continue;

            // Switch program/title ids (LibAppletWeID = 0x010000000000100A) are in a
            // range no heap or main address reaches. They are not offsets and must
            // not be peeked — a read there would just fail confusingly.
            if (value >= 0x0100_0000_0000_0000)
                continue;
            entries.Add(new OffsetEntry(name, OffsetKind.FlatAddress, [], value, flatBase));
        }

        return entries;
    }

    /// <summary>
    /// Which base this file's flat offsets are read from. Only PLZA
    /// (PokeDataOffsetsLZA) keeps main-relative flat offsets; every other game
    /// with flat offsets (SWSH) reads them off the heap, which is also what
    /// SysBot's plain ReadBytesAsync does, so that's the default.
    /// </summary>
    public static FlatBase FlatBaseFor(string source)
    {
        var m = ClassPattern.Match(source);
        return m.Success && m.Groups["game"].Value.Contains("LZA", StringComparison.OrdinalIgnoreCase)
            ? FlatBase.Main
            : FlatBase.Heap;
    }

    public static string? ParseGameVersion(string source)
    {
        var m = VersionPattern.Match(source);
        return m.Success ? m.Groups["value"].Value : null;
    }

    private static bool TryParseNumber(string raw, out long value)
    {
        raw = raw.Trim();
        var negative = raw.StartsWith('-');
        if (negative) raw = raw[1..].TrimStart();

        bool ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        if (ok && negative) value = -value;
        return ok;
    }

    /// <summary>Finds the PokeDataOffsets*.cs files under a SysBot checkout.</summary>
    public static IEnumerable<string> Discover(string sysBotRoot)
    {
        if (!Directory.Exists(sysBotRoot))
            return [];
        return Directory.EnumerateFiles(sysBotRoot, "PokeDataOffsets*.cs", SearchOption.AllDirectories)
            .OrderBy(p => p);
    }
}
