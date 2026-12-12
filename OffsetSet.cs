using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SwitchOffsetScanner;

/// <summary>
/// One game's offsets file as loaded from a SysBot folder, plus where its game
/// version line lives. BDSP keeps the version in BasePokeDataOffsetsBS.cs next to
/// the per-game files, so the two can be different files.
/// </summary>
public sealed class OffsetSet
{
    public required string Path { get; init; }
    public required string Source { get; init; }
    public required IReadOnlyList<OffsetEntry> Entries { get; init; }

    /// <summary>The game version this file was written for, e.g. "4.0.0". Null when no file says.</summary>
    public string? GameVersion { get; init; }

    /// <summary>The file holding the GameVersion line. Usually <see cref="Path"/>.</summary>
    public string? GameVersionPath { get; init; }

    /// <summary>Class name in the file, e.g. PokeDataOffsetsSV.</summary>
    public string? ClassName { get; init; }

    public string FileName => System.IO.Path.GetFileName(Path);

    private static readonly Regex ClassPattern = new(@"class\s+(?<name>PokeDataOffsets\w+)", RegexOptions.Compiled);

    public static OffsetSet Load(string path)
    {
        var source = File.ReadAllText(path);
        var version = OffsetFile.ParseGameVersion(source);
        var versionPath = version is null ? null : path;

        if (version is null)
        {
            // BDSP: the version sits in the shared base class beside this file.
            var dir = System.IO.Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
            {
                foreach (var sibling in Directory.EnumerateFiles(dir, "*.cs").Order())
                {
                    if (sibling == path) continue;
                    var other = OffsetFile.ParseGameVersion(File.ReadAllText(sibling));
                    if (other is null) continue;
                    version = other;
                    versionPath = sibling;
                    break;
                }
            }
        }

        var cls = ClassPattern.Match(source);
        return new OffsetSet
        {
            Path = path,
            Source = source,
            Entries = OffsetFile.Parse(source),
            GameVersion = version,
            GameVersionPath = versionPath,
            ClassName = cls.Success ? cls.Groups["name"].Value : null,
        };
    }

    /// <summary>
    /// Finds the offsets file for a running game in a SysBot folder, matching the
    /// class name upstream SysBot.NET uses for that game. Null when there isn't one.
    /// </summary>
    public static string? FindForGame(string botFolder, string? titleId)
    {
        var game = GameCatalog.Find(titleId);
        if (game is null)
            return null;

        foreach (var path in OffsetFile.Discover(botFolder))
        {
            // Skip build output copies; the source file is the one SysBot compiles.
            if (path.Contains($"{System.IO.Path.DirectorySeparatorChar}bin{System.IO.Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || path.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            string text;
            try { text = File.ReadAllText(path); }
            catch (IOException) { continue; }

            var m = ClassPattern.Match(text);
            if (m.Success && m.Groups["name"].Value == game.OffsetsClass)
                return path;
        }
        return null;
    }

    /// <summary>
    /// Places people usually keep SysBot, checked so setup can skip the folder picker.
    /// </summary>
    public static IEnumerable<string> LikelyBotFolders()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root).ToList(); }
            catch (Exception) { continue; }

            foreach (var dir in children)
            {
                var name = System.IO.Path.GetFileName(dir);
                if (name.Contains("SysBot", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Bot", StringComparison.OrdinalIgnoreCase))
                    yield return dir;
            }
        }
    }
}

/// <summary>A new static base for every chain that used one old base.</summary>
public sealed record BaseChange(long OldBase, long NewBase);

/// <summary>A flat offset that moved.</summary>
public sealed record FlatChange(string Name, ulong OldAddress, ulong NewAddress);

/// <summary>
/// Writes a fix into an offsets file's text, touching only the numbers that
/// changed so the file still diffs cleanly against upstream.
/// </summary>
public static class OffsetRewriter
{
    private static readonly Regex ChainLine = new(
        @"(?<head>public\s+(?:(?:override|virtual|new|sealed)\s+)*IReadOnlyList<long>\s+(?<name>\w+)\s*\{\s*get;\s*\}\s*=\s*[\[\{]\s*)(?<first>-?\s*(?:0x[0-9A-Fa-f]+|\d+))",
        RegexOptions.Compiled);

    private static readonly Regex VersionLine = new(
        @"(?<head>public\s+const\s+string\s+\w*GameVersion\w*\s*=\s*"")(?<value>[^""]+)(?<tail>""\s*;)",
        RegexOptions.Compiled);

    /// <summary>Replaces the first hop of every chain whose old base is in <paramref name="changes"/>.</summary>
    public static string ApplyBases(string source, IReadOnlyCollection<BaseChange> changes, IReadOnlyCollection<FlatChange>? flats = null)
    {
        var map = changes.ToDictionary(c => c.OldBase, c => c.NewBase);

        var result = ChainLine.Replace(source, m =>
        {
            if (!TryParse(m.Groups["first"].Value, out var oldBase) || !map.TryGetValue(oldBase, out var newBase))
                return m.Value;
            return m.Groups["head"].Value + FormatHex(newBase);
        });

        if (flats is { Count: > 0 })
        {
            foreach (var flat in flats)
            {
                var pattern = new Regex(
                    $@"(?<head>public\s+const\s+(?:uint|ulong)\s+{Regex.Escape(flat.Name)}\s*=\s*)0x[0-9A-Fa-f]+");
                result = pattern.Replace(result, m => m.Groups["head"].Value + $"0x{flat.NewAddress:X}", 1);
            }
        }

        return result;
    }

    /// <summary>Sets the GameVersion string. Returns the text unchanged when there is no such line.</summary>
    public static string ApplyVersion(string source, string version)
        => VersionLine.Replace(source, m => m.Groups["head"].Value + version + m.Groups["tail"].Value, 1);

    /// <summary>
    /// Saves new text over a file, first copying the original beside it as
    /// "&lt;name&gt;.backup-&lt;date&gt;-&lt;time&gt;". Returns the backup's path.
    /// </summary>
    public static string SaveWithBackup(string path, string newText, DateTime now)
    {
        var backup = $"{path}.backup-{now:yyyyMMdd-HHmmss}";
        File.Copy(path, backup, overwrite: false);

        // Keep the file's own encoding (upstream files start with a BOM, some don't).
        var original = File.ReadAllBytes(path);
        var hasBom = original.Length >= 3 && original[0] == 0xEF && original[1] == 0xBB && original[2] == 0xBF;
        File.WriteAllText(path, newText, new UTF8Encoding(hasBom));
        return backup;
    }

    private static string FormatHex(long value)
        => value < 0 ? $"-0x{-value:X}" : $"0x{value:X}";

    private static bool TryParse(string raw, out long value)
    {
        raw = raw.Replace(" ", "");
        var negative = raw.StartsWith('-');
        if (negative) raw = raw[1..];
        var ok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        if (ok && negative) value = -value;
        return ok;
    }
}
