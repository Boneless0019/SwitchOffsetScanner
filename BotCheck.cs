using System.Net.Sockets;

namespace SwitchOffsetScanner;

/// <summary>The one-word answer the Home screen shows for a Switch.</summary>
public enum SwitchState
{
    NotChecked,
    Working,
    NeedsFixing,

    /// <summary>Nothing answered: the Switch is off, asleep, on other Wi-Fi, or sys-botbase isn't running.</summary>
    CantReach,

    /// <summary>The Switch answered, but there's nothing to check yet (no game open, no settings file for it).</summary>
    CantCheck,
}

/// <summary>How one thing the bot reads is doing, in plain terms.</summary>
public enum ItemState
{
    Working,
    Moved,

    /// <summary>Only has data during a link trade, so it can't be checked now.</summary>
    TradeOnly,
}

public sealed record ItemStatus(OffsetEntry Entry, string Says, ItemState State, HealthResult Result);

public sealed record SwitchReport(
    SwitchState State,
    string Headline,
    string Explanation,
    GameInfo? Game,
    OffsetSet? Offsets,
    IReadOnlyList<ItemStatus> Items)
{
    public int MovedCount => Items.Count(i => i.State == ItemState.Moved);
    public int CheckedCount => Items.Count(i => i.State != ItemState.TradeOnly);

    /// <summary>True when the running game's version differs from the one the settings file was written for.</summary>
    public bool GameUpdated
        => Game?.DisplayVersion is { } running
           && Offsets?.GameVersion is { } expected
           && !string.Equals(running, expected, StringComparison.OrdinalIgnoreCase);

    public static SwitchReport Problem(SwitchState state, string headline, string explanation, GameInfo? game = null, OffsetSet? offsets = null)
        => new(state, headline, explanation, game, offsets, []);
}

/// <summary>
/// Turns raw health results into the Working / Needs fixing answer, and says why
/// in words that don't need offsets explained first.
/// </summary>
public static class BotCheck
{
    /// <summary>Connects, asks what's running, checks every offset and disconnects.</summary>
    public static async Task<SwitchReport> RunAsync(
        string ip,
        int port,
        string? botFolder,
        string? offsetsPathOverride,
        IProgress<string>? progress,
        CancellationToken token)
    {
        using var client = new SysBotClient();
        progress?.Report("Connecting to the Switch…");
        try
        {
            await client.ConnectAsync(ip, port, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return SwitchReport.Problem(SwitchState.CantReach, "Can't reach", Plain.CantConnect(ip, ex));
        }

        GameInfo game;
        try
        {
            progress?.Report("Asking which game is running…");
            game = await GameInfo.ReadAsync(client, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return SwitchReport.Problem(SwitchState.CantReach, "Can't reach", Plain.NotSysBotbase(ip));
        }
        catch (IOException ex)
        {
            return SwitchReport.Problem(SwitchState.CantReach, "Can't reach", Plain.ConnectionDropped(ex));
        }

        if (game.BotbaseTooOld)
            return SwitchReport.Problem(SwitchState.CantCheck, "Needs an update", Plain.BotbaseTooOld(game.BotbaseVersion!), game);
        if (!game.GameRunning)
            return SwitchReport.Problem(SwitchState.CantCheck, "Open your game", Plain.NoGameRunning, game);
        if (game.Game is null)
            return SwitchReport.Problem(SwitchState.CantCheck, "Open your Pokémon game", Plain.UnknownGame(game.TitleId!), game);

        var path = offsetsPathOverride;
        if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(botFolder))
            path = OffsetSet.FindForGame(botFolder, game.TitleId);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return SwitchReport.Problem(SwitchState.CantCheck, "Can't find your bot's files", Plain.NoOffsetsFile(game, botFolder), game);

        OffsetSet offsets;
        try { offsets = OffsetSet.Load(path); }
        catch (Exception ex)
        {
            return SwitchReport.Problem(SwitchState.CantCheck, "Can't read your bot's files", Plain.CantReadFile(path, ex), game);
        }

        progress?.Report($"Checking the {offsets.Entries.Count} things your bot reads…");
        ulong heap = 0, main = 0;
        try
        {
            main = await client.GetMainNsoBaseAsync(token).ConfigureAwait(false);
            heap = await client.GetHeapBaseAsync(token).ConfigureAwait(false);
        }
        catch (UnreadableMemoryException) { }

        var results = new List<HealthResult>();
        foreach (var entry in offsets.Entries)
        {
            token.ThrowIfCancellationRequested();
            results.Add(await HealthCheck.CheckAsync(client, entry, false, token, heap, main).ConfigureAwait(false));
            if (!client.Connected)
                return SwitchReport.Problem(SwitchState.CantReach, "Can't reach", Plain.ConnectionDropped(null), game, offsets);
        }

        return Diagnose(results, game, offsets);
    }

    /// <summary>
    /// The judgement, kept apart from the network so it can be tested.
    ///
    /// A patch moves static bases, and every chain on one base moves with it. So a
    /// base that still gives one recognisable value is proven right, and its other
    /// chains count as working even when their data can't be judged. A base with
    /// no recognisable value and something broken or wrong-looking has moved.
    /// </summary>
    public static SwitchReport Diagnose(IReadOnlyList<HealthResult> results, GameInfo game, OffsetSet offsets)
    {
        var provenBases = results
            .Where(r => r.Health == Health.Good && r.Entry.StaticBase is not null)
            .Select(r => r.Entry.StaticBase!.Value)
            .ToHashSet();

        var items = new List<ItemStatus>();
        foreach (var r in results)
        {
            var says = FriendlyNames.Describe(r.Entry.Name);
            var state = r.Health switch
            {
                // Trade-only chains often lead nowhere until a partner connects,
                // so even "doesn't resolve" says nothing about them right now.
                _ when HealthCheck.IsPartnerOnly(r.Entry.Name) => ItemState.TradeOnly,
                Health.NeedsPartner => ItemState.TradeOnly,
                Health.Good => ItemState.Working,
                Health.Broken => ItemState.Moved,
                // Suspect: wrong-looking data on a recognised offset is a move
                // unless a sibling on the same base proves the base is right.
                _ when !HealthCheck.CanJudge(r.Entry.Name) => ItemState.Working,
                _ when r.Entry.StaticBase is { } b && provenBases.Contains(b) => ItemState.Working,
                _ => ItemState.Moved,
            };
            items.Add(new ItemStatus(r.Entry, says, state, r));
        }

        var report = new SwitchReport(SwitchState.Working, "", "", game, offsets, items);
        var moved = report.MovedCount;
        var total = report.CheckedCount;

        if (report.GameUpdated)
        {
            var why = moved > 0
                ? $"{Plain.Count(moved, "thing")} your bot reads moved in the update."
                : "Everything your bot reads is still in place, but the bot checks the game version and won't start until its files say the new one.";
            return report with
            {
                State = SwitchState.NeedsFixing,
                Headline = "Needs fixing",
                Explanation = $"{game.GameName} was updated from {offsets.GameVersion} to {game.DisplayVersion}. {why}",
            };
        }

        if (moved > 0)
        {
            return report with
            {
                State = SwitchState.NeedsFixing,
                Headline = "Needs fixing",
                Explanation = $"{moved} of {total} things your bot reads in {game.GameName} have moved, so the bot can't do its job right now.",
            };
        }

        return report with
        {
            State = SwitchState.Working,
            Headline = "Working",
            Explanation = $"{game.GameName} {game.DisplayVersion}: all {total} things your bot reads were found.",
        };
    }
}

/// <summary>Problem messages, worded for someone who has never seen the inside of a bot.</summary>
public static class Plain
{
    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    public static string CantConnect(string ip, Exception ex)
        => ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
            ? $"The Switch at {ip} is on, but sys-botbase isn't running on it. Restart the Switch into custom firmware (Atmosphère) and try again."
            : $"Nothing answered at {ip}. Check the Switch is switched on and awake, is on the same Wi-Fi as this PC, and that its address hasn't changed (System Settings > Internet on the Switch shows it).";

    public static string NotSysBotbase(string ip)
        => $"Something at {ip} accepted the connection but didn't answer like sys-botbase. Restart the Switch and try again. If it keeps happening, reinstall sys-botbase.";

    public static string ConnectionDropped(Exception? ex)
        => "The Switch stopped answering partway through. It may have gone to sleep or lost Wi-Fi. Wake it up and check again.";

    public static string BotbaseTooOld(string version)
        => $"The Switch has sys-botbase {version}, and your bot needs {GameInfo.MinimumBotbase} or newer. Update sys-botbase on the Switch's SD card, then restart the Switch.";

    public const string NoGameRunning
        = "The Switch is reachable, but no game is open. Open your Pokémon game, wait until you can walk around, then check again.";

    public static string UnknownGame(string titleId)
        => "The Switch is running something other than a Pokémon game your bot supports. Open your Pokémon game and check again.";

    public static string NoOffsetsFile(GameInfo game, string? botFolder)
        => string.IsNullOrEmpty(botFolder)
            ? $"The Switch is running {game.GameName}, but this app doesn't know where your bot is. Use Settings to pick your bot's folder."
            : $"The Switch is running {game.GameName}, but your bot folder ({botFolder}) has no settings file for that game.";

    public static string CantReadFile(string path, Exception ex)
        => $"Couldn't open {Path.GetFileName(path)}: {ex.Message}";
}
