using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SwitchOffsetScanner;

/// <summary>The bot's app project inside the bot folder: the one that gets built and started.</summary>
public sealed record BotProject(string ProjectPath, string Name, string? TargetFramework)
{
    public string Directory => Path.GetDirectoryName(ProjectPath)!;

    /// <summary>The .NET version the bot is built for (9 for net9.0-windows), or null when the project doesn't say.</summary>
    public int? NeedsDotnet => BotBuilder.MajorOf(TargetFramework);
}

/// <summary>Whether this PC can build the bot.</summary>
public sealed record SdkStatus(bool Ready, IReadOnlyList<Version> Installed, int? Needed, string Message);

/// <summary>How a build-and-restart went, in words for the user, plus the raw log for "Show details".</summary>
public sealed record BuildResult(bool Succeeded, string? ExePath, string Message, IReadOnlyList<string> Errors, string Log);

/// <summary>
/// Rebuilds the bot after a fix is saved, and starts the new build. The offsets
/// files are compiled into SysBot, so saving a fix changes nothing until the bot
/// is built again. This does what the user would otherwise do in Visual Studio:
/// close the running bot, run the normal .NET build, and start it again.
///
/// Nothing here runs unless the user presses the button for it.
/// </summary>
public static class BotBuilder
{
    public const string SdkDownloadUrl = "https://dotnet.microsoft.com/download";

    /// <summary>How long the bot gets to close by itself before the user is asked to close it.</summary>
    public static TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // ---- finding the bot -------------------------------------------------

    /// <summary>
    /// The project to build: the one whose program is already running, else the
    /// Windows app (SysBot.Pokemon.WinForms in SysBot.NET), else a console app.
    /// Test projects and this scanner itself are never picked.
    /// </summary>
    public static BotProject? FindProject(string botFolder, IEnumerable<string>? runningExePaths = null)
    {
        if (!System.IO.Directory.Exists(botFolder))
            return null;

        var projects = System.IO.Directory
            .EnumerateFiles(botFolder, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !IsBuildOutput(p))
            .Select(p => (Path: p, Name: Path.GetFileNameWithoutExtension(p), Text: SafeRead(p)))
            .Where(p => p.Text is not null)
            .Where(p => !p.Name.Contains("Test", StringComparison.OrdinalIgnoreCase)
                        && !p.Name.Contains("SwitchOffsetScanner", StringComparison.OrdinalIgnoreCase))
            .Where(p => Regex.IsMatch(p.Text!, @"<OutputType>\s*(WinExe|Exe)\s*</OutputType>", RegexOptions.IgnoreCase))
            .ToList();
        if (projects.Count == 0)
            return null;

        var running = (runningExePaths ?? []).Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pick = projects
            .OrderByDescending(p => running.Contains(p.Name) || running.Contains(AssemblyName(p.Text!) ?? ""))
            .ThenByDescending(p => Regex.IsMatch(p.Text!, @"<OutputType>\s*WinExe", RegexOptions.IgnoreCase))
            .ThenByDescending(p => p.Name.Contains("WinForms", StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Path.Length)
            .First();

        var tfm = Regex.Match(pick.Text!, @"<TargetFrameworks?>\s*([^<;]+)");
        return new BotProject(pick.Path, AssemblyName(pick.Text!) ?? pick.Name, tfm.Success ? tfm.Groups[1].Value.Trim() : null);
    }

    private static string? AssemblyName(string projectText)
    {
        var m = Regex.Match(projectText, @"<AssemblyName>\s*([^<]+?)\s*</AssemblyName>");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool IsBuildOutput(string path)
        => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
               .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static string? SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return null; }
    }

    /// <summary>9 for "net9.0-windows", 10 for "net10.0".</summary>
    public static int? MajorOf(string? targetFramework)
    {
        if (targetFramework is null) return null;
        var m = Regex.Match(targetFramework, @"^net(\d+)\.\d+", RegexOptions.IgnoreCase);
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    /// <summary>
    /// Debug or Release: whichever the running bot came from, else whichever was
    /// built last, so the new build lands where the user's own build does.
    /// </summary>
    public static string InferConfiguration(BotProject project, IEnumerable<string> runningExePaths)
    {
        foreach (var path in runningExePaths)
        {
            var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var bin = Array.FindLastIndex(parts, p => p.Equals("bin", StringComparison.OrdinalIgnoreCase));
            if (bin >= 0 && bin + 1 < parts.Length)
                return parts[bin + 1];
        }

        var newest = new[] { "Release", "Debug" }
            .Select(c => (Config: c, Dir: Path.Combine(project.Directory, "bin", c)))
            .Where(c => System.IO.Directory.Exists(c.Dir))
            .OrderByDescending(c => System.IO.Directory.GetLastWriteTimeUtc(c.Dir))
            .FirstOrDefault();
        return newest.Config ?? "Release";
    }

    /// <summary>Programs running from this project's build output, never this app itself.</summary>
    public static IReadOnlyList<Process> RunningBots(BotProject project)
    {
        var output = Path.Combine(project.Directory, "bin") + Path.DirectorySeparatorChar;
        var self = Environment.ProcessId;
        var found = new List<Process>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id != self && p.MainModule?.FileName is { } file
                    && file.StartsWith(output, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(p);
                    continue;
                }
            }
            catch
            {
                // Another user's or a system process: not ours to look at.
            }
            p.Dispose();
        }
        return found;
    }

    public static string? PathOf(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch { return null; }
    }

    /// <summary>
    /// Asks the bot to close the way clicking its X does, so it saves its settings,
    /// and waits. It is never forced: if it won't close, the user is asked to.
    /// </summary>
    public static async Task<bool> CloseAsync(Process process, CancellationToken token)
    {
        try
        {
            if (process.HasExited) return true;
            if (!process.CloseMainWindow())
                return false;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(CloseTimeout);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    // ---- checking the SDK -------------------------------------------------

    /// <summary>The SDK versions in the output of "dotnet --list-sdks".</summary>
    public static IReadOnlyList<Version> ParseSdkList(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Select(line => Regex.Match(line, @"^(\d+\.\d+\.\d+)"))
                 .Where(m => m.Success)
                 .Select(m => Version.Parse(m.Groups[1].Value))
                 .ToList();

    /// <summary>Judges installed SDKs against what the bot needs. Kept apart from the process call so it can be tested.</summary>
    public static SdkStatus JudgeSdk(IReadOnlyList<Version> installed, int? needed)
    {
        var want = needed is { } n ? $".NET {n} SDK" : ".NET SDK";
        if (installed.Count == 0)
            return new SdkStatus(false, installed, needed,
                $"This PC doesn't have the {want}, which is needed to rebuild your bot after a fix. "
                + $"You can download it free from {SdkDownloadUrl}, install it, then come back. Until then you can still rebuild in Visual Studio.");
        if (needed is { } major && installed.All(v => v.Major < major))
            return new SdkStatus(false, installed, needed,
                $"Your bot needs the {want}, and this PC only has .NET {installed.Max()!.Major}. "
                + $"You can download the newer one free from {SdkDownloadUrl}, install it, then come back.");
        return new SdkStatus(true, installed, needed, $"This PC can rebuild your bot (it has the .NET {installed.Max()!.Major} SDK).");
    }

    public static async Task<SdkStatus> CheckSdkAsync(BotProject? project, CancellationToken token)
    {
        var lines = new List<string>();
        try
        {
            var code = await RunAsync("dotnet", ["--list-sdks"], null, lines.Add, token).ConfigureAwait(false);
            if (code != 0) lines.Clear();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            // dotnet isn't on this PC at all.
        }
        return JudgeSdk(ParseSdkList(string.Join("\n", lines)), project?.NeedsDotnet);
    }

    // ---- building -----------------------------------------------------------

    private static readonly Regex ErrorLine = new(
        @"^\s*(?<file>.*?)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]*\])?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex OutputLine = new(@"^\s*(?<name>[^\s]+)\s+->\s+(?<path>.+?)\s*$", RegexOptions.Compiled);

    public sealed record BuildError(string? File, int? Line, string Code, string Message);

    public static BuildError? ParseError(string line)
    {
        var m = ErrorLine.Match(line);
        if (!m.Success) return null;
        var file = m.Groups["file"].Value.Trim();
        int? lineNo = null;
        var pos = Regex.Match(file, @"\((\d+)(?:,\d+)?\)$");
        if (pos.Success)
        {
            lineNo = int.Parse(pos.Groups[1].Value);
            file = file[..pos.Index];
        }
        // "MSBUILD : error ..." names a tool, not a file.
        if (!Path.HasExtension(file)) file = "";
        return new BuildError(file.Length == 0 ? null : file, lineNo, m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
    }

    /// <summary>The file name in a path written for Windows or anything else.</summary>
    private static string NameOf(string path)
        => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    /// <summary>What went wrong, said so that someone who has never built software knows what to do.</summary>
    public static string Explain(IReadOnlyList<BuildError> errors)
    {
        if (errors.Count == 0)
            return "Your bot didn't build, and the build didn't say why. Press Show details, or rebuild it in Visual Studio to see more.";

        if (errors.FirstOrDefault(e => e.Code is "MSB3021" or "MSB3026" or "MSB3027" or "MSB3061"
                                        || e.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)) is not null)
            return "A copy of your bot is still open, so it couldn't be replaced. Close every SysBot window, then press Try again.";

        if (errors.Any(e => e.Code is "NETSDK1045" or "NETSDK1004" or "NETSDK1005"))
            return $"Your bot needs a newer .NET SDK than this PC has. You can download it free from {SdkDownloadUrl}, install it, then press Try again.";

        if (errors.Any(e => e.Code.StartsWith("NU", StringComparison.OrdinalIgnoreCase)))
            return "Your bot couldn't download some of the parts it's built from. Check this PC is online, then press Try again.";

        var first = errors[0];
        var where = first.File is null ? "" : $" ({NameOf(first.File)}{(first.Line is { } l ? $", line {l}" : "")})";
        if (first.File is not null && NameOf(first.File).StartsWith("PokeDataOffsets", StringComparison.OrdinalIgnoreCase))
            return $"Your bot's settings file{where} has a mistake in it, so the bot can't be built. "
                 + "The old file is backed up next to it (the name ends in \".backup\" and a date): rename it back to undo the fix, and run Fix my bot again.";

        return $"Your bot's own code has a problem that stops it building{where}. It isn't something the fix changed. "
             + $"The first problem was: {first.Message}";
    }

    /// <summary>
    /// Runs the bot's normal .NET build and reports plain progress. The path to the
    /// program that was built comes from the build's own output.
    /// </summary>
    public static async Task<BuildResult> BuildAsync(
        BotProject project, string configuration, IProgress<string>? progress, CancellationToken token)
    {
        var log = new List<string>();
        var errors = new List<BuildError>();
        string? built = null;
        var restoring = false;

        void OnLine(string line)
        {
            lock (log) log.Add(line);
            if (ParseError(line) is { } e)
            {
                lock (errors) errors.Add(e);
                return;
            }
            if (OutputLine.Match(line) is { Success: true } o)
            {
                var name = o.Groups["name"].Value;
                if (name.Equals(project.Name, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(Path.GetFileNameWithoutExtension(project.ProjectPath), StringComparison.OrdinalIgnoreCase))
                    built = o.Groups["path"].Value;
                progress?.Report($"Built {name}…");
                return;
            }
            if (!restoring && line.Contains("restore", StringComparison.OrdinalIgnoreCase))
            {
                restoring = true;
                progress?.Report("Getting the parts your bot is built from…");
            }
        }

        progress?.Report("Building your bot. This usually takes a minute or two…");
        int code;
        try
        {
            code = await RunAsync("dotnet",
                ["build", project.ProjectPath, "-c", configuration, "-nologo", "-v:minimal"],
                project.Directory, OnLine, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            var sdk = JudgeSdk([], project.NeedsDotnet);
            return new BuildResult(false, null, sdk.Message, [], ex.Message);
        }

        var text = string.Join(Environment.NewLine, log);
        var unique = errors.DistinctBy(e => (e.File, e.Line, e.Code, e.Message)).ToList();
        if (code != 0)
            return new BuildResult(false, null, Explain(unique), unique.Select(Describe).ToList(), text);

        var exe = ProgramFor(built);
        return exe is null
            ? new BuildResult(false, null, "Your bot built, but I couldn't tell where the new program is. Start it the way you usually do.", [], text)
            : new BuildResult(true, exe, "Your bot built with the fix.", [], text);
    }

    private static string Describe(BuildError e)
        => $"{(e.File is null ? "" : $"{NameOf(e.File)}{(e.Line is { } l ? $"({l})" : "")}: ")}{e.Code}: {e.Message}";

    /// <summary>The program to start for a built .dll: the .exe beside it on Windows, the extensionless one elsewhere, or the .dll itself.</summary>
    public static string? ProgramFor(string? builtDll)
    {
        if (builtDll is null) return null;
        foreach (var candidate in new[] { Path.ChangeExtension(builtDll, ".exe"), Path.ChangeExtension(builtDll, null), builtDll })
            if (File.Exists(candidate))
                return candidate;
        return null;
    }

    /// <summary>Starts the bot the way double-clicking it does, from its own folder so it finds its settings.</summary>
    public static Process? Start(string program)
    {
        var info = program.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("dotnet", $"\"{program}\"")
            : new ProcessStartInfo(program) { UseShellExecute = true };
        info.WorkingDirectory = Path.GetDirectoryName(program)!;
        return Process.Start(info);
    }

    // ---- running a command ----------------------------------------------------

    private static async Task<int> RunAsync(string file, IReadOnlyList<string> args, string? workDir, Action<string> onLine, CancellationToken token)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        if (workDir is not null) info.WorkingDirectory = workDir;
        // English output, so errors can be recognised and explained.
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";

        using var p = new Process { StartInfo = info };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Our own build process: stopping it is safe and leaves the old program in place.
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        p.WaitForExit(); // flush the last output lines
        return p.ExitCode;
    }
}
