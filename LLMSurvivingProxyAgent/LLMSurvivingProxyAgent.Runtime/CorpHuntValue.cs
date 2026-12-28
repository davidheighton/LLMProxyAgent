using System.Globalization;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>How the corp should treat an alien ship it could capture.</summary>
public enum HuntClass
{
    /// <summary>Not worth the fighters: already inventoried, or costs more to take than it would sell for.</summary>
    Skip,
    /// <summary>Pays for itself: selling the hull and holds at StarDock would bring back more than the fighters it costs to take.</summary>
    Worthwhile,
    /// <summary>Stronger or bigger than anything flown now, or the same hull as one in use: take it whatever the price.</summary>
    HighValue,
}

/// <summary>A hunt decision with the figures behind it, so the activity log shows why a target was chosen.</summary>
public sealed record HuntAssessment(HuntClass Class, string Reason, long CaptureCost, long SaleValue)
{
    /// <summary>Credits the target would bring back beyond its capture cost; the order among worthwhile targets.</summary>
    public long Margin => SaleValue - CaptureCost;
}

/// <summary>
/// Values alien ships as capture targets (user, 2026-12-06): a ship is worth taking when it sells for more than it costs
/// to capture; a ship stronger than the corp's best flown hull, or the same hull as one in use, is high value; an alien
/// hull not yet captured and inventoried is always a valid target, since the corp has to learn it and keep it.
/// </summary>
public static class CorpHuntValue
{
    /// <summary>
    /// ASSUMPTION: a hull sells at StarDock for this share of its catalog cost (the hull and its holds together). No sale
    /// has been observed yet; calibrate from the first "sold" result in the activity log.
    /// </summary>
    public const double SaleFractionOfCost = 0.5;

    /// <summary>The most a solo hunt may spend on learning a new hull, about 15,000 alien fighters. A strike has its own rules.</summary>
    public const long UnknownHullLimit = 6_000_000;

    public static HuntAssessment Assess(
        string? hull,
        int alienFighters,
        double lossPerKill,
        IReadOnlyList<ShipSpec> specs,
        IReadOnlyCollection<string> parkedHulls,
        IReadOnlyCollection<string> flownHulls,
        double? fireRate = null)
    {
        long captureCost = CorpStrike.SoloHuntCost(alienFighters, lossPerKill, fireRate);
        if (string.IsNullOrWhiteSpace(hull))
        {
            return new HuntAssessment(HuntClass.Skip, "hull not identified", captureCost, 0);
        }

        ShipSpec? spec = CorpFleetPlanner.SpecFor(hull, specs);
        if (spec is null)
        {
            // Never seen: capture it to learn its stats, then inventory it, but not at any price.
            if (captureCost > UnknownHullLimit)
            {
                return new HuntAssessment(HuntClass.Skip, $"unknown hull, but {captureCost:N0} of fighters is too much to learn it", captureCost, 0);
            }
            return new HuntAssessment(HuntClass.Worthwhile, "unknown hull: capture to learn and inventory it", captureCost, 0);
        }
        if (CorpFleetPlanner.OwnedCaptured(spec, parkedHulls))
        {
            return new HuntAssessment(HuntClass.Skip, $"{spec.Name} is already captured and parked at home", captureCost, 0);
        }

        long saleValue = SaleValue(spec, specs);
        if (PowerEdge(spec, flownHulls, specs) is { } edge)
        {
            return new HuntAssessment(HuntClass.HighValue, edge, captureCost, saleValue);
        }
        if (saleValue > captureCost)
        {
            return new HuntAssessment(HuntClass.Worthwhile,
                $"sells for {saleValue:N0} against {captureCost:N0} of fighters to take", captureCost, saleValue);
        }
        return new HuntAssessment(HuntClass.Skip,
            $"costs {captureCost:N0} of fighters to take and sells for only {saleValue:N0}", captureCost, saleValue);
    }

    /// <summary>
    /// Why a hull is worth keeping against the hulls the corp flies now: the same hull as one in use, stronger than the
    /// strongest of them, or with more holds (and a TransWarp). Null when it has no edge over what is already flown.
    /// </summary>
    public static string? PowerEdge(ShipSpec spec, IReadOnlyCollection<string> flownHulls, IReadOnlyList<ShipSpec> specs)
    {
        bool flownType = flownHulls.Any(flown => string.Equals(flown, spec.Name, StringComparison.OrdinalIgnoreCase) ||
                                                 flown.Contains(spec.Name, StringComparison.OrdinalIgnoreCase));
        if (flownType)
        {
            return $"same hull as one in use: {spec.Name}";
        }
        IReadOnlyList<ShipSpec> flown = FlownSpecs(flownHulls, specs).ToArray();
        double bestFlownCombat = flown.Select(hull => hull.CombatScore).DefaultIfEmpty(0).Max();
        int bestFlownHolds = flown.Select(hull => hull.MaxHolds).DefaultIfEmpty(0).Max();
        if (spec.CombatScore > bestFlownCombat)
        {
            return $"stronger than any flown hull: {spec.Name} ({spec.CombatScore:N0} combat vs {bestFlownCombat:N0})";
        }
        if (spec.MaxHolds > bestFlownHolds && spec.TransWarp)
        {
            return $"more holds than any flown hull: {spec.Name} ({spec.MaxHolds} vs {bestFlownHolds})";
        }
        return null;
    }

    /// <summary>What the hull would bring at StarDock: its catalog price (captured copies carry no price) times the share.</summary>
    public static long SaleValue(ShipSpec spec, IReadOnlyList<ShipSpec> specs)
    {
        long catalogCost = specs.Where(known => known.Buyable &&
                                                string.Equals(known.Name, spec.Name, StringComparison.OrdinalIgnoreCase))
            .Select(known => known.Cost)
            .DefaultIfEmpty(spec.Buyable ? spec.Cost : 0)
            .Max();
        return (long)(catalogCost * SaleFractionOfCost);
    }

    /// <summary>The specs of the hulls in use (flown names may be longer than the spec names).</summary>
    private static IEnumerable<ShipSpec> FlownSpecs(IReadOnlyCollection<string> flownHulls, IReadOnlyList<ShipSpec> specs) =>
        flownHulls.Select(flown => CorpFleetPlanner.SpecFor(flown, specs)).OfType<ShipSpec>();

    /// <summary>Hunt order: high value first, then the widest margin, so the corp goes after the best prey it can afford.</summary>
    public static int Rank(HuntAssessment assessment) =>
        assessment.Class switch
        {
            HuntClass.HighValue => 2,
            HuntClass.Worthwhile => 1,
            _ => 0,
        };

    public static string Describe(HuntAssessment assessment) =>
        $"{assessment.Class}: {assessment.Reason} (capture {assessment.CaptureCost.ToString("N0", CultureInfo.InvariantCulture)}, " +
        $"sale {assessment.SaleValue.ToString("N0", CultureInfo.InvariantCulture)})";
}
