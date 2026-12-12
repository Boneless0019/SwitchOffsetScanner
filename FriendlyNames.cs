using System.Text;

namespace SwitchOffsetScanner;

/// <summary>
/// Says what an offset is for in words anyone can follow. The names come from
/// SysBot's PokeDataOffsets files; the descriptions say what the bot uses each
/// one for, so a person can see why a broken one matters.
/// </summary>
public static class FriendlyNames
{
    private static readonly (string Contains, string Says)[] Known =
    [
        ("LinkTradePartner", "Reads your trade partner during a trade"),
        ("TradePartner", "Reads your trade partner during a trade"),
        ("Trader1", "Reads your trade partner during a trade"),
        ("Trader2", "Reads your trade partner during a trade"),
        ("LinkTradeCode", "Enters the link trade code"),
        ("Overworld", "Knows when you're walking around in the game"),
        ("PortalBoxStatus", "Knows which menu is open"),
        ("SceneID", "Knows which screen the game is on"),
        ("MyStatus", "Reads your trainer card"),
        ("BoxStart", "Reads the Pokémon in your boxes"),
        ("CurrentBox", "Knows which box is open"),
        ("IsConnected", "Knows if you're online"),
        ("Connected", "Knows if you're online"),
        ("Party", "Reads your party"),
        ("Menu", "Knows when a menu is open"),
        ("Config", "Reads your game settings"),
        ("TextSpeed", "Reads your text speed setting"),
        ("UnionWork", "Knows when you're in the Union Room"),
    ];

    public static string Describe(string offsetName)
    {
        foreach (var (contains, says) in Known)
            if (offsetName.Contains(contains, StringComparison.OrdinalIgnoreCase))
                return says;
        return $"\"{Words(offsetName)}\" setting";
    }

    /// <summary>OverworldPointer -> "Overworld"; BoxStartOffset -> "Box Start".</summary>
    public static string Words(string offsetName)
    {
        var name = offsetName;
        foreach (var suffix in new[] { "Pointer", "Offset" })
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
                name = name[..^suffix.Length];

        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1]))
                sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
