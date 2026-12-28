namespace LLMSurvivingProxyAgent.Core;

/// <summary>The verdict on a strike target after an ether probe looked at its sector.</summary>
/// <param name="Go">Whether the strike may go ahead.</param>
/// <param name="Reason">One short sentence for the activity log.</param>
/// <param name="AlienFighters">The target's fighters as the probe read them, when it was there.</param>
public sealed record ProbeVerdict(bool Go, string Reason, int? AlienFighters);

/// <summary>
/// Vets a strike target from what an ether probe saw (user, 2026-12-07: send a probe ahead to learn the fighter count and
/// know whether the target is worth it). The probe's own reading replaces the stale grid or scan figure.
/// </summary>
public static class ProbeVetting
{
    /// <summary>Hostile deployed fighters in the target's sector above this make the sector a guarded one.</summary>
    public const int GuardLimit = 1_000;

    /// <summary>Mines in the target's sector at or above this are not worth crossing for a capture.</summary>
    public const int MineLimit = 50;

    /// <summary>The fighters of the named ship in a probed sector, from its "w/ N ftrs" line (null: not there).</summary>
    public static int? OccupantFighters(ProbedSector sector, string who)
    {
        if (string.IsNullOrWhiteSpace(who))
        {
            return null;
        }
        foreach (string line in sector.Occupants)
        {
            if (!line.Contains(who, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            int marker = line.IndexOf("w/", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
            {
                continue;
            }
            string digits = new(line[(marker + 2)..].SkipWhile(character => !char.IsDigit(character))
                .TakeWhile(character => char.IsDigit(character) || character == ',').ToArray());
            if (int.TryParse(digits.Replace(",", string.Empty, StringComparison.Ordinal), out int fighters))
            {
                return fighters;
            }
        }
        return null;
    }

    /// <summary>
    /// The sector a probe was destroyed in, or null when it was not. Only a loss in the target sector says the target is guarded: a
    /// strike TransWarps to our own fighter next door and never flies the probe's route. Ten strikes were dropped on 2026-12-26
    /// for "the route is guarded", some of them after the probe's first hop out of StarDock.
    /// </summary>
    public static int? LostIn(EtherProbeReport report) =>
        report.Destroyed && report.Sectors.Count > 0 ? report.Sectors[^1].Sector : null;

    /// <summary>Whether the fighters in a probed sector are the corp's own (a beacon or a guard of ours).</summary>
    public static bool OwnFighters(ProbedSector sector) =>
        sector.FighterOwner?.Contains("your", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// <paramref name="probed"/> is null when no probe could look (none aboard, or it was lost on the way): the caller then
    /// decides whether to go on its older figure. <paramref name="planFits"/> says whether the hunt or two-ship strike can take
    /// that many fighters.
    /// </summary>
    public static ProbeVerdict Vet(ProbedSector? probed, string who, Func<int, bool> planFits, string tooMany = "too many for two ships")
    {
        if (probed is null)
        {
            return new ProbeVerdict(true, "no probe reading; going on the older figure", null);
        }
        if (probed.Fighters is > GuardLimit && !OwnFighters(probed))
        {
            return new ProbeVerdict(false,
                $"sector {probed.Sector} holds {probed.Fighters:N0} deployed fighters ({probed.FighterOwner ?? "unknown owner"})", null);
        }
        if (probed.Mines is >= MineLimit)
        {
            return new ProbeVerdict(false, $"sector {probed.Sector} holds {probed.Mines:N0} mines", null);
        }
        if (OccupantFighters(probed, who) is not { } fighters)
        {
            return new ProbeVerdict(false, $"{who} is no longer in sector {probed.Sector}", null);
        }
        return planFits(fighters)
            ? new ProbeVerdict(true, $"{who} has {fighters:N0} fighters in sector {probed.Sector}", fighters)
            : new ProbeVerdict(false, $"{who} has {fighters:N0} fighters: {tooMany}", fighters);
    }
}
