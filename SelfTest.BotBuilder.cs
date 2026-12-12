using System.Text;

namespace SwitchOffsetScanner;

public static partial class SelfTest
{
    private static int RunBotBuilderTests()
    {
        Console.WriteLine("Build and restart bot");
        var failures = 0;
        failures += SdkIsJudgedPlainly();
        failures += TheRightProjectIsBuilt();
        failures += BuildErrorsAreExplained();
        failures += ARealBuildWorks().GetAwaiter().GetResult();
        return failures;
    }

    private static int SdkIsJudgedPlainly()
    {
        var list = """
            8.0.404 [C:\Program Files\dotnet\sdk]
            9.0.101 [C:\Program Files\dotnet\sdk]
            """;
        var versions = BotBuilder.ParseSdkList(list);
        var none = BotBuilder.JudgeSdk([], 9);
        var old = BotBuilder.JudgeSdk([new Version(8, 0, 404)], 9);
        var ok = BotBuilder.JudgeSdk(versions, 9);
        return Check("installed SDKs are read from dotnet's list", versions.Count == 2 && versions[1] == new Version(9, 0, 101))
             + Check("no SDK is explained, with where to get it", !none.Ready && none.Message.Contains(".NET 9 SDK") && none.Message.Contains(BotBuilder.SdkDownloadUrl), none.Message)
             + Check("an SDK that's too old is explained", !old.Ready && old.Message.Contains("only has .NET 8"), old.Message)
             + Check("a new enough SDK is ready", ok.Ready, ok.Message)
             + Check("the .NET version is read from the project", BotBuilder.MajorOf("net9.0-windows") == 9 && BotBuilder.MajorOf("net10.0") == 10 && BotBuilder.MajorOf("netstandard2.0") is null);
    }

    private static int TheRightProjectIsBuilt()
    {
        var root = Path.Combine(Path.GetTempPath(), "sos-bot-" + Guid.NewGuid().ToString("N")[..8]);
        void Project(string folder, string name, string output, string tfm = "net9.0-windows")
        {
            var dir = Path.Combine(root, folder);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, name + ".csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>{output}</OutputType><TargetFramework>{tfm}</TargetFramework></PropertyGroup></Project>");
        }
        try
        {
            Project("SysBot.Pokemon", "SysBot.Pokemon", "Library");
            Project("SysBot.Pokemon.ConsoleApp", "SysBot.Pokemon.ConsoleApp", "Exe");
            Project("SysBot.Pokemon.WinForms", "SysBot.Pokemon.WinForms", "WinExe");
            Project("SysBot.Tests", "SysBot.Tests", "Exe");
            Project(Path.Combine("SysBot.Pokemon.WinForms", "bin", "Release"), "Stale", "WinExe");

            var picked = BotBuilder.FindProject(root);
            var running = Path.Combine(root, "SysBot.Pokemon.ConsoleApp", "bin", "Debug", "net9.0", "SysBot.Pokemon.ConsoleApp.exe");
            var pickedRunning = BotBuilder.FindProject(root, [running]);
            var config = pickedRunning is null ? null : BotBuilder.InferConfiguration(pickedRunning, [running]);

            return Check("the bot's Windows app is the one built", picked?.Name == "SysBot.Pokemon.WinForms" && picked.NeedsDotnet == 9, picked?.ProjectPath ?? "none")
                 + Check("the program that's running wins, in the same setting (Debug or Release)",
                     pickedRunning?.Name == "SysBot.Pokemon.ConsoleApp" && config == "Debug", $"{pickedRunning?.Name}, {config}")
                 + Check("a folder with no bot app is reported as such", BotBuilder.FindProject(Path.Combine(root, "SysBot.Pokemon")) is null);
        }
        finally { Directory.Delete(root, true); }
    }

    private static int BuildErrorsAreExplained()
    {
        BotBuilder.BuildError E(string line) => BotBuilder.ParseError(line)!;
        var offsets = E(@"C:\Users\Cam\Desktop\BonesBot\SysBot.Pokemon\SV\Vision\PokeDataOffsetsSV.cs(14,90): error CS1002: ; expected [C:\Users\Cam\Desktop\BonesBot\SysBot.Pokemon\SysBot.Pokemon.csproj]");
        var locked = E(@"C:\Program Files\dotnet\sdk\9.0.101\Microsoft.Common.CurrentVersion.targets(4807,5): error MSB3027: Could not copy ""obj\Release\SysBot.Pokemon.dll"" to ""bin\Release\SysBot.Pokemon.dll"". Exceeded retry count of 10. The file is locked by: ""SysBot.Pokemon.WinForms (1234)"" [C:\x\SysBot.Pokemon.WinForms.csproj]");
        var sdk = E(@"C:\Program Files\dotnet\sdk\8.0.404\Sdks\Microsoft.NET.Sdk\targets\Microsoft.NET.TargetFrameworkInference.targets(166,5): error NETSDK1045: The current .NET SDK does not support targeting .NET 9.0. [C:\x\a.csproj]");
        var offline = E(@"C:\x\a.csproj : error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.");
        var tool = E("MSBUILD : error MSB1009: Project file does not exist.");

        var offsetsText = BotBuilder.Explain([offsets]);
        return Check("a build error with a Windows path is read", offsets.Line == 14 && offsets.Code == "CS1002" && offsets.File!.EndsWith("PokeDataOffsetsSV.cs"), $"{offsets.File} {offsets.Line} {offsets.Code}")
             + Check("a mistake in the offsets file points to the backup", offsetsText.Contains("PokeDataOffsetsSV.cs, line 14") && offsetsText.Contains("backup"), offsetsText)
             + Check("a bot that's still open is explained", BotBuilder.Explain([locked]).Contains("still open"), BotBuilder.Explain([locked]))
             + Check("an SDK that's too old is explained", BotBuilder.Explain([sdk]).Contains("newer .NET SDK"))
             + Check("no internet is explained", BotBuilder.Explain([offline]).Contains("online"))
             + Check("a tool name isn't shown as a file", tool.File is null);
    }

    /// <summary>A real build of a tiny program: succeeds, finds the program, then explains a real error.</summary>
    private static async Task<int> ARealBuildWorks()
    {
        var sdk = await BotBuilder.CheckSdkAsync(null, default);
        if (!sdk.Ready)
            return Check("a real build (skipped: this PC has no .NET SDK)", true);

        var root = Path.Combine(Path.GetTempPath(), "sos-build-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "TinyBot");
        Directory.CreateDirectory(dir);
        var major = sdk.Installed.Max()!.Major;
        File.WriteAllText(Path.Combine(dir, "TinyBot.csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net{major}.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(dir, "Program.cs"), "System.Console.WriteLine(\"hi\");\n");
        try
        {
            var project = BotBuilder.FindProject(root)!;
            var steps = new List<string>();
            var good = await BotBuilder.BuildAsync(project, "Release", new SyncProgress(steps.Add), default);

            File.WriteAllText(Path.Combine(dir, "Program.cs"), "System.Console.WriteLine(\"hi\")\n");
            var bad = await BotBuilder.BuildAsync(project, "Release", null, default);

            return Check("a real build succeeds and finds the program it built",
                       good.Succeeded && good.ExePath is not null && File.Exists(good.ExePath), good.ExePath ?? good.Message)
                 + Check("the build reports plain progress", steps.Count > 0 && steps[0].StartsWith("Building your bot"), string.Join(" | ", steps))
                 + Check("a real build error is explained with the file and line",
                       !bad.Succeeded && bad.Message.Contains("Program.cs, line 1") && bad.Log.Length > 0, bad.Message);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Progress that reports on the calling thread, so a test sees every step before the build returns.</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) { lock (this) report(value); }
    }
}
