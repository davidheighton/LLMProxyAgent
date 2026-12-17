namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The CEO's usefulness check before a ship is sold (user, 2026-12-05: "comparing it to the stats of all owned ships and
/// judging it by its usefulness for trading, fighting and planetary maintenance ... it shouldn't let very powerful
/// replacement warships and trade ships be sold off for credits").
/// </summary>
public static class CorpShipRoles
{
    /// <summary>A ship at or above this share of the best hull in the catalog, for its role, is never sold.</summary>
    public const double ProtectedShareOfBest = 0.5;

    /// <summary>A TransWarp hull can reach a planet on its own: its holds count more toward planetary work.</summary>
    public const double TransWarpBonus = 1.25;

    /// <summary>What a hull is worth to the corp in each job, from its catalog figures.</summary>
    public sealed record RoleScores(double Trade, double Fight, double Planetary);

    public static RoleScores Score(ShipSpec spec) => new(
        Trade: spec.MaxHolds * (spec.TransWarp ? TransWarpBonus : 1.0) / Math.Max(1, spec.TurnsPerWarp),
        Fight: spec.CombatScore,
        Planetary: spec.TransWarp ? spec.MaxHolds * TransWarpBonus : 0);

    /// <summary>
    /// The fleet numbers that must not be sold: the best owned ship at each job (trading, fighting, planetary work), and any
    /// ship that reaches <see cref="ProtectedShareOfBest"/> of the catalog's best for a job. A ship with no spec is not
    /// protected here; the scan gate in the worker already keeps unscanned hulls from being sold.
    /// </summary>
    public static IReadOnlySet<int> ProtectedNumbers(IReadOnlyList<FleetShip> fleet, IReadOnlyList<ShipSpec> specs)
    {
        var owned = new List<(FleetShip Ship, RoleScores Scores)>();
        foreach (FleetShip ship in fleet)
        {
            if (CorpFleetCleanup.IsPod(ship) || CorpFleetPlanner.SpecFor(ship.Type, specs) is not { } spec)
            {
                continue;
            }
            owned.Add((ship, Score(spec)));
        }
        var protectedNumbers = new HashSet<int>();
        if (owned.Count == 0)
        {
            return protectedNumbers;
        }

        double bestTrade = specs.Count == 0 ? 0 : specs.Max(spec => Score(spec).Trade);
        double bestFight = specs.Count == 0 ? 0 : specs.Max(spec => Score(spec).Fight);
        double bestPlanetary = specs.Count == 0 ? 0 : specs.Max(spec => Score(spec).Planetary);

        // Best owned at each job: never sold, however many of its kind the corp has.
        AddBest(owned, scores => scores.Trade, protectedNumbers);
        AddBest(owned, scores => scores.Fight, protectedNumbers);
        AddBest(owned, scores => scores.Planetary, protectedNumbers);

        foreach ((FleetShip ship, RoleScores scores) in owned)
        {
            if (bestTrade > 0 && scores.Trade >= bestTrade * ProtectedShareOfBest ||
                bestFight > 0 && scores.Fight >= bestFight * ProtectedShareOfBest ||
                bestPlanetary > 0 && scores.Planetary >= bestPlanetary * ProtectedShareOfBest)
            {
                protectedNumbers.Add(ship.Number);
            }
        }
        return protectedNumbers;
    }

    private static void AddBest(
        IReadOnlyList<(FleetShip Ship, RoleScores Scores)> owned,
        Func<RoleScores, double> role,
        ISet<int> protectedNumbers)
    {
        (FleetShip Ship, RoleScores Scores) best = owned
            .OrderByDescending(entry => role(entry.Scores))
            .ThenBy(entry => entry.Ship.Number)
            .First();
        if (role(best.Scores) > 0)
        {
            protectedNumbers.Add(best.Ship.Number);
        }
    }
}
