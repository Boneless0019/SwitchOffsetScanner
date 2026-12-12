namespace SwitchOffsetScanner;

/// <summary>A Pokémon game SysBot supports, and which offsets file belongs to it.</summary>
public sealed record KnownGame(string TitleId, string Name, string OffsetsClass);

/// <summary>
/// The games SysBot.NET supports. Title ids and class names are the ones in
/// upstream SysBot.NET's PokeDataOffsets*.cs files (ScarletID, SwordID, ...),
/// so a running game can be matched to its offsets file without asking anyone.
/// </summary>
public static class GameCatalog
{
    public static IReadOnlyList<KnownGame> All { get; } =
    [
        new("0100A3D008C5C000", "Pokémon Scarlet", "PokeDataOffsetsSV"),
        new("01008F6008C5E000", "Pokémon Violet", "PokeDataOffsetsSV"),
        new("0100ABF008968000", "Pokémon Sword", "PokeDataOffsetsSWSH"),
        new("01008DB008C2C000", "Pokémon Shield", "PokeDataOffsetsSWSH"),
        new("0100000011D90000", "Pokémon Brilliant Diamond", "PokeDataOffsetsBS_BD"),
        new("010018E011D92000", "Pokémon Shining Pearl", "PokeDataOffsetsBS_SP"),
        new("01001F5010DFA000", "Pokémon Legends: Arceus", "PokeDataOffsetsLA"),
        new("0100F43008C44000", "Pokémon Legends: Z-A", "PokeDataOffsetsLZA"),
    ];

    public static KnownGame? Find(string? titleId)
        => titleId is null
            ? null
            : All.FirstOrDefault(g => g.TitleId.Equals(titleId.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A name people recognise: the game's name, or "an unknown game" for anything else.</summary>
    public static string NameOf(string? titleId)
        => Find(titleId)?.Name ?? (string.IsNullOrEmpty(titleId) ? "no game" : "a game this app doesn't know");
}

/// <summary>What the Switch says is running right now.</summary>
public sealed record GameInfo(
    string? TitleId,
    string? DisplayVersion,
    string? BuildId,
    string? BotbaseVersion)
{
    public bool GameRunning => !string.IsNullOrEmpty(TitleId);
    public KnownGame? Game => GameCatalog.Find(TitleId);
    public string GameName => GameCatalog.NameOf(TitleId);

    /// <summary>SysBot.NET needs sys-botbase 2.5 or newer (PokeRoutineExecutorBase.BotbaseVersion).</summary>
    public static readonly Version MinimumBotbase = new(2, 5);

    public bool BotbaseTooOld
        => BotbaseVersion is not null
           && Version.TryParse(BotbaseVersion, out var v)
           && v < MinimumBotbase;

    /// <summary>Asks the Switch what's running. Each part is null when no game is open.</summary>
    public static async Task<GameInfo> ReadAsync(SysBotClient client, CancellationToken token)
    {
        // A server that never answers getVersion isn't sys-botbase 2.x; the
        // timeout that follows is the caller's cue to explain that plainly.
        var botbase = await client.GetBotbaseVersionAsync(token).ConfigureAwait(false);

        string? title = null;
        try { title = await client.GetTitleIdAsync(token).ConfigureAwait(false); }
        catch (UnreadableMemoryException) { }

        if (title is null)
            return new GameInfo(null, null, null, botbase);

        var version = await client.GetGameDisplayVersionAsync(token).ConfigureAwait(false);
        var build = await client.GetBuildIdAsync(token).ConfigureAwait(false);
        return new GameInfo(title, version, build, botbase);
    }
}
