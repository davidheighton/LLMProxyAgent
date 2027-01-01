using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// The marks by which the TWX scripts know a busted port: the sector parameter the TWX bust trackers use. World Trade knew nothing of the busts
/// and docked at one: 1,429 experience (corp-f's 03 at 3981, 2026-12-28 17:02).
/// </summary>
public static class BustedPortMarks
{
    public const string Parameter = "BUSTED";

    private static readonly Regex MainPrompt = new(@"^\s*Command \[TL=[^\]]*\]:\[(?<sector>\d+)\]", RegexOptions.Compiled);

    /// <summary>Whether these keys, at this prompt, would dock at a busted port. The game takes any docking there for the old theft.</summary>
    public static bool RefusesDocking(string keys, string prompt, IReadOnlySet<int> busted) =>
        busted.Count > 0 && string.Equals(keys, "P", StringComparison.OrdinalIgnoreCase) && MainPrompt.Match(prompt) is { Success: true } match &&
        int.TryParse(match.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector) && busted.Contains(sector);

    /// <summary>Marks these ports and takes the mark off every other sector.</summary>
    public static void Sync(int sectors, Func<int, string> read, Action<int, string> write, IReadOnlyCollection<int> busted)
    {
        for (int sector = 1; sector <= sectors; sector++)
        {
            string mark = busted.Contains(sector) ? "1" : string.Empty;
            if (read(sector) != mark)
            {
                write(sector, mark);
            }
        }
    }
}
