using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>A colonist move: within one planet (from one production group to another), or from one planet to another.</summary>
public sealed record ColonistRebalance(
    string FromPlanet,
    PlanetProduct FromProduct,
    string ToPlanet,
    PlanetProduct ToProduct,
    int Thousands,
    string Why)
{
    public bool SamePlanet => string.Equals(FromPlanet, ToPlanet, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Colonist balancing for the CEO's planet maintenance (user, 2026-11-30: "colonists will reproduce and grow past their max
/// level, then start producing less, diminishing returns. So they need to be moved to other production types or other
/// planets occasionally to rebalance, while also keeping planets moving toward upgrades").
/// </summary>
public static class CorpColonists
{
    /// <summary>The least excess worth a move, in thousands of colonists.</summary>
    public const int MinimumMoveThousands = 50;

    /// <summary>At most this share of a group moves in one step, so a target group is never flooded past its own peak.</summary>
    public const double MaximumShareMoved = 0.25;

    /// <summary>
    /// Colonists (thousands) a production group holds beyond what its daily output needs. The planet display gives the
    /// colonists, the colonists per unit and the daily product; a group within its productive limit makes about
    /// colonists / per-unit a day, so anything past (daily + 1) * per-unit is producing nothing (the Pack2 script's
    /// "overfull" test). Zero when the group is not past its peak.
    /// </summary>
    public static long Excess(PlanetProductionRow row) =>
        row.ColonistsPerUnit is { } perUnit and > 0
            ? Math.Max(0, row.ColonistsThousands - (row.DailyProduct + 1) * perUnit)
            : 0;

    /// <summary>A group still turning every colonist into product: a place that can take more.</summary>
    public static bool StillProductive(PlanetProductionRow row) =>
        row.ColonistsPerUnit is > 0 && Excess(row) == 0;

    /// <summary>
    /// How full the planet's store of a product is (0 empty, 1 full). Output into a full store is wasted; the emptiest
    /// store is the one upgrades (citadel levels, which cost Fuel Ore, Organics and Equipment) are waiting on.
    /// </summary>
    public static double StoreFill(PlanetProductionRow row) =>
        row.PlanetMaximum > 0 ? Math.Clamp(row.PlanetAmount / (double)row.PlanetMaximum, 0, 1) : 0;

    /// <summary>
    /// The next move: the most overfull group's surplus goes to the emptiest-store productive group on the same planet,
    /// or, when every group there is past its peak, to the productive group with the emptiest store on another farm (at
    /// most what the ship's empty holds can carry). Null when nothing is overfull enough to bother.
    /// </summary>
    public static ColonistRebalance? Plan(IReadOnlyList<(string Planet, PlanetReport Report)> farms, int emptyHolds)
    {
        var overfull = farms
            .SelectMany(farm => farm.Report.Production.Select(row => (farm.Planet, farm.Report, Row: row, Excess: Excess(row))))
            .Where(candidate => candidate.Excess >= MinimumMoveThousands)
            .OrderByDescending(candidate => candidate.Excess)
            .ToList();
        foreach (var source in overfull)
        {
            int share = (int)Math.Min(source.Excess, source.Row.ColonistsThousands * MaximumShareMoved);
            if (share < MinimumMoveThousands)
            {
                continue;
            }
            // Same planet first: a population change costs no trip and no holds.
            if (source.Report.Production
                    .Where(row => row.Product != source.Row.Product && StillProductive(row))
                    .OrderBy(StoreFill)
                    .ThenBy(row => row.ColonistsPerUnit)
                    .FirstOrDefault() is { } local)
            {
                return new ColonistRebalance(source.Planet, source.Row.Product, source.Planet, local.Product, share,
                    $"{source.Row.Product} on {source.Planet} holds {source.Excess:N0}k colonists past its peak " +
                    $"({source.Row.ColonistsThousands:N0}k make {source.Row.DailyProduct:N0}/day); {local.Product} there still grows " +
                    $"and its store is {StoreFill(local):P0} full.");
            }
            // Every group there is past its peak: carry the surplus to another farm.
            if (emptyHolds >= MinimumMoveThousands &&
                farms.Where(farm => !string.Equals(farm.Planet, source.Planet, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(farm => farm.Report.Production.Where(StillProductive).Select(row => (farm.Planet, Row: row)))
                    .OrderBy(target => target.Row.Product == source.Row.Product ? 0 : 1)
                    .ThenBy(target => StoreFill(target.Row))
                    .Select(target => ((string Planet, PlanetProductionRow Row)?)target)
                    .FirstOrDefault() is { } away)
            {
                int carried = Math.Min(share, emptyHolds);
                return new ColonistRebalance(source.Planet, source.Row.Product, away.Planet, away.Row.Product, carried,
                    $"Every group on {source.Planet} is past its peak ({source.Row.Product} holds {source.Excess:N0}k too many); " +
                    $"{away.Row.Product} on {away.Planet} still grows.");
            }
        }
        return null;
    }
}
