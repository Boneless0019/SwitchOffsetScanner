using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwitchOffsetScanner;

/// <summary>One Switch the user has set up.</summary>
public sealed class SwitchProfile
{
    public string Name { get; set; } = "My Switch";
    public string Ip { get; set; } = "";
    public int Port { get; set; } = Discovery.DefaultPort;

    /// <summary>Set only when the user picked a file by hand; otherwise it's found from the running game.</summary>
    public string? OffsetsPath { get; set; }

    /// <summary>
    /// The trainer name read the last time everything worked. Fix my bot uses it
    /// as proof: a candidate that reads back this exact name is the real one.
    /// </summary>
    public string? TrainerName { get; set; }

    /// <summary>The game's build id the last time everything worked, to spot an update the version text misses.</summary>
    public string? LastGoodBuildId { get; set; }

    public string? LastGoodGameVersion { get; set; }
    public DateTime? LastChecked { get; set; }

    [JsonIgnore]
    public SwitchReport? LastReport { get; set; }

    /// <summary>Remembers what "working" looked like. Called after every check.</summary>
    public void Remember(SwitchReport report, DateTime now)
    {
        LastReport = report;
        LastChecked = now;
        if (report.State != SwitchState.Working)
            return;

        LastGoodBuildId = report.Game?.BuildId ?? LastGoodBuildId;
        LastGoodGameVersion = report.Game?.DisplayVersion ?? LastGoodGameVersion;

        var trainer = report.Items
            .Where(i => i.State == ItemState.Working && i.Entry.Name.Contains("MyStatus", StringComparison.OrdinalIgnoreCase))
            .Select(i => HealthCheck.TrainerName(i.Result.Sample))
            .FirstOrDefault(Fixer.LooksLikeTrainerName);
        if (trainer is not null)
            TrainerName = trainer;
    }

    /// <summary>
    /// A note for the Home screen when the game's code changed since it last
    /// worked although the version text didn't, which a plain version check misses.
    /// </summary>
    public string? BuildChangedNote(SwitchReport report)
        => LastGoodBuildId is not null
           && report.Game?.BuildId is { } now
           && !now.Equals(LastGoodBuildId, StringComparison.OrdinalIgnoreCase)
           && !report.GameUpdated
            ? "The game's files changed since this Switch last worked. If the bot acts strangely, run Fix my bot."
            : null;
}

/// <summary>What the app remembers between runs, kept in %AppData%\SwitchOffsetScanner\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>The bot's folder (a SysBot.NET checkout). Offsets files are found inside it.</summary>
    public string? BotFolder { get; set; }

    public List<SwitchProfile> Switches { get; set; } = [];

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SwitchOffsetScanner", "settings.json");

    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (Exception)
        {
            // A damaged settings file shouldn't stop the app; keep a copy and start fresh.
            try { File.Copy(path, path + ".damaged", overwrite: true); } catch (Exception) { }
        }
        return new AppSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
        File.Move(temp, path, overwrite: true);
    }
}
