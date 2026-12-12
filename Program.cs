namespace SwitchOffsetScanner;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Headless parse check: `SwitchOffsetScanner --parse <PokeDataOffsets*.cs>`.
        // Lets the file-reading half be verified without a console attached.
        if (args.Length >= 2 && args[0] == "--parse")
        {
            ParseOnly(args[1]);
            return;
        }

        if (args.Length >= 1 && args[0] == "--advanced")
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new AdvancedForm());
            return;
        }

        if (args.Length >= 1 && args[0] == "--selftest")
        {
            Environment.ExitCode = SelfTest.Run();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new HomeForm());
    }

    private static void ParseOnly(string path)
    {
        var source = File.ReadAllText(path);
        var entries = OffsetFile.Parse(source);
        var version = OffsetFile.ParseGameVersion(source);

        Console.WriteLine($"{Path.GetFileName(path)}  ({entries.Count} offsets"
            + (version is null ? "" : $", game version {version}") + ")");

        var chains = entries.Where(e => e.Kind == OffsetKind.PointerChain).ToList();
        if (chains.Count > 0)
        {
            var groups = chains.GroupBy(e => e.StaticBase!.Value).OrderBy(g => g.Key);
            Console.WriteLine($"  {chains.Count} pointer chains across {groups.Count()} static bases:");
            foreach (var group in groups)
                Console.WriteLine($"    0x{group.Key:X}  ->  {string.Join(", ", group.Select(e => e.Name))}");
        }

        var flats = entries.Where(e => e.Kind == OffsetKind.FlatAddress).ToList();
        if (flats.Count > 0)
        {
            Console.WriteLine($"  {flats.Count} flat addresses, read relative to the {(flats[0].Base == FlatBase.Main ? "main" : "heap")} base"
                + " (no shared base - each breaks independently):");
            foreach (var f in flats.Take(5))
                Console.WriteLine($"    {f.Display}  {f.Name}");
            if (flats.Count > 5)
                Console.WriteLine($"    … and {flats.Count - 5} more");
        }
    }
}
