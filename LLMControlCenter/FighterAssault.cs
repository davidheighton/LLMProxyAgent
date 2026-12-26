using System.Globalization;
using System.Text.RegularExpressions;

namespace MTC;

/// <summary>An order to fight the guard fighters of one sector rather than pay or flee them.</summary>
internal sealed record SectorAssaultOrder(int Sector, int MaxWave, double MinRatio, DateTimeOffset Until);

/// <summary>The decisions of an assault on fixed defenses, apart from the prompts so the tests can reach them.</summary>
internal static class FighterAssault
{
    private static readonly Regex SectorHeader = new(@"^\s*Sector\s*:\s*(?<sector>[\d,]+)\s+in\s+\S", RegexOptions.Compiled);

    /// <summary>The next wave of an assault, or null when our fighters no longer stand at the order's ratio over theirs.</summary>
    public static int? Wave(SectorAssaultOrder order, long ours, long theirs)
    {
        if (theirs <= 0 || ours < theirs * order.MinRatio || ours - 1000 < 1)
        {
            return null;
        }
        long wave = Math.Min(Math.Min(order.MaxWave, ours - 1000), theirs + theirs / 2 + 100);
        return (int)Math.Max(1, Math.Min(wave, int.MaxValue));
    }

    /// <summary>
    /// The answer to "How many fighters do you wish to use (0 to N)" over a planet: 0 when the odds are below the order's ratio or
    /// were never shown. A refused wave used to become a full-sized attack.
    /// </summary>
    public static int PlanetWave(SectorAssaultOrder order, int? ours, int? theirs, int shownMaximum) =>
        theirs is { } defenders && Wave(order, ours ?? shownMaximum, defenders) is { } wave
            ? Math.Clamp(wave, 0, Math.Max(0, shownMaximum))
            : 0;

    /// <summary>
    /// Whether to abort a landing at the Planet Scanner's question: only for defenders too strong for the order. A planet that
    /// shows none is landed on (a wave is null for zero defenders too, which used to abort).
    /// </summary>
    public static bool AbortsLanding(SectorAssaultOrder order, long ours, long shownDefenders) =>
        shownDefenders > 0 && Wave(order, ours, shownDefenders) is null;

    /// <summary>
    /// The armed order when it is for the sector this encounter is in: the last sector header the game printed. An order armed for a
    /// distant sector must not fight another player's toll fighters on the way, nor one in a sector we could not read.
    /// </summary>
    public static SectorAssaultOrder? OrderFor(SectorAssaultOrder? armed, IEnumerable<string> lines, DateTimeOffset now) =>
        armed is not null && now < armed.Until && EncounterSector(lines) == armed.Sector ? armed : null;

    /// <summary>The sector of the last "Sector  : 1234 in ..." header among the lines, oldest first.</summary>
    public static int? EncounterSector(IEnumerable<string> lines)
    {
        Match? header = lines.Select(line => SectorHeader.Match(line)).LastOrDefault(match => match.Success);
        return header is not null && int.TryParse(header.Groups["sector"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int sector)
            ? sector
            : null;
    }

    /// <summary>
    /// Whether a "Fighters : N (owner)" owner is another player or corporation: not ours, not the Ferrengi or aliens, and not a race
    /// ("(The Cardassians)"), whose fighters are alien territory rather than a rival's guard.
    /// </summary>
    public static bool IsRivalGuardOwner(string owner) =>
        !owner.Contains("your", StringComparison.OrdinalIgnoreCase) &&
        !owner.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase) &&
        !owner.TrimStart().StartsWith("The ", StringComparison.OrdinalIgnoreCase) &&
        !Regex.IsMatch(owner, @"\baliens?\b", RegexOptions.IgnoreCase);
}