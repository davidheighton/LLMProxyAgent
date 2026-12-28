using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>How to leave a question that nobody is answering, without agreeing to anything.</summary>
public static partial class StalledPrompts
{
    [GeneratedRegex(@"[(,/]\s*Q(?:uit)?\s*[,)=]|<Q\b|\[Q\]|\bQ to |Q=Quit|Which ship are you interested in|<StarDock>|<Shipyards>")]
    private static partial Regex QuitOffered();

    [GeneratedRegex(@"\(Y/N\)\s*\[N\]\s*\??\s*$|want to surrender\s*\?\s*$|^\s*Are you sure\b[^\r\n]*\(Y/N\)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex MayBeDeclined();

    [GeneratedRegex(@"^\s*How (?:many|much)\b[^\r\n]*\?\s*[(\[]0[)\]]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AmountOfNothing();

    [GeneratedRegex(@"which planet|Q to abort", RegexOptions.IgnoreCase)]
    private static partial Regex TypedLine();

    [GeneratedRegex(@"\(C\)orporate planet or \(P\)ersonal planet", RegexOptions.IgnoreCase)]
    private static partial Regex NewPlanetOwner();

    /// <summary>
    /// Whether the answer is a typed line, which needs Enter after its Q: corp-b's CEO stood at Terra with "Land on which planet
    /// &lt;Q to abort&gt; ? QQQQ" as every back-out added another Q (2026-12-26 14:45).
    /// </summary>
    public static bool NeedsEnter(string prompt) => TypedLine().IsMatch(prompt);

    [GeneratedRegex(@"^\s*Sector\s+:\s+\d+")]
    private static partial Regex SectorHeader();

    [GeneratedRegex(@"^\s*Fighters\s*:\s+(?<n>[\d,]+)\s+\((?:belong to your Corp|yours)\)", RegexOptions.IgnoreCase)]
    private static partial Regex OwnSectorFighters();

    /// <summary>
    /// The answer to a "How many fighters do you want defending this sector?" left open: the count the sector showed last, so
    /// nothing changes. A bare Enter means 0 here: it took all 75,001 fighters out of corp-a's home sector and with them the beam a
    /// corp mate was jumping home on (2026-12-26 15:15). With no sector display to go by one fighter stays as the beam.
    /// </summary>
    public static int FightersToLeave(IEnumerable<string> lines, int available)
    {
        int? shown = null;
        foreach (string line in lines)
        {
            if (SectorHeader().IsMatch(line))
            {
                shown = 0;
            }
            else if (OwnSectorFighters().Match(line) is { Success: true } match &&
                     int.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), out int count))
            {
                shown = count;
            }
        }
        return Math.Clamp(shown ?? 1, 0, Math.Max(0, available));
    }

    /// <summary>Whether the prompt itself offers Q as a way out: "(Q=Quit)", "&lt;Q to abort&gt;", "(1/2/U/Quit)".</summary>
    public static bool OffersQuit(string prompt) => QuitOffered().IsMatch(prompt);

    /// <summary>
    /// The harmless answer to a question left open, or null when none is known. Two of corp-a's ships sat at "Which would you like?
    /// (1/2/U/Quit)" and "(H/D/Quit)" from 2026-12-26 14:11 and 14:22 until a restart, as "Quit" was not seen as a quit key.
    /// </summary>
    public static (string Key, bool Enter)? WayOut(string prompt) =>
        OffersQuit(prompt) ? ("Q", NeedsEnter(prompt))
        : MayBeDeclined().IsMatch(prompt) ? ("N", false)
        : AmountOfNothing().IsMatch(prompt) ? ("0", true)
        // No way to decline: the planet is made already. The corp's, as every launch asks (corp-a's CEO, 2026-12-26 15:06).
        : NewPlanetOwner().IsMatch(prompt) ? ("C", false)
        : null;
}
