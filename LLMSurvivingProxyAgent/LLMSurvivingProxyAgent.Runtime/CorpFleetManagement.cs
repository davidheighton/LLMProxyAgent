namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>What the CEO's fleet management decides for a ship in the home sector.</summary>
public enum FleetCall
{
    /// <summary>High value or highly useful: stays in the corp, never sold.</summary>
    Keep,
    /// <summary>Low value with nothing to add over the hulls flown: sold at StarDock and cleared.</summary>
    Sell,
    /// <summary>Hull not yet read and stored in the ship database: boarded and inventoried first, decided afterwards.</summary>
    Inventory,
    /// <summary>Still owned by a member: the owner is asked to make it a corp ship, then decided on the next scan.</summary>
    MakeCorp,
}

public sealed record FleetCallDecision(FleetShip Ship, FleetCall Call, string Reason);

/// <summary>
/// The CEO's fleet management (user, 2026-12-06): above the yard's housekeeping, it reads every ship in the home sector,
/// stores the hulls not yet in the ship database, then decides keep or sell. High value and highly useful hulls are kept;
/// low value hulls are sold and cleared; a ship a member still owns is handed back to its owner to make corporate.
/// </summary>
public static class CorpFleetManagement
{
    public static IReadOnlyList<FleetCallDecision> Review(
        IReadOnlyList<FleetShip> fleet,
        int home,
        IReadOnlyList<ShipSpec> specs,
        IReadOnlyCollection<string> flownHulls,
        IReadOnlySet<int> protectedNumbers) =>
        fleet.Where(ship => ship.Sector == home)
            .Select(ship => Decide(ship, specs, flownHulls, protectedNumbers.Contains(ship.Number)))
            .ToArray();

    public static FleetCallDecision Decide(FleetShip ship, IReadOnlyList<ShipSpec> specs, IReadOnlyCollection<string> flownHulls, bool protectedShip)
    {
        if (ship.Personal)
        {
            return new FleetCallDecision(ship, FleetCall.MakeCorp, $"{ship.Name} ({ship.Type}) is still personal: its owner makes it corporate");
        }
        if (CorpFleetCleanup.IsPod(ship))
        {
            return new FleetCallDecision(ship, FleetCall.Sell, "escape pod: sold without a scan");
        }
        if (protectedShip)
        {
            return new FleetCallDecision(ship, FleetCall.Keep, $"{ship.Type} is the best owned ship at its job");
        }
        ShipSpec? spec = CorpFleetPlanner.SpecFor(ship.Type, specs);
        if (spec is null)
        {
            return new FleetCallDecision(ship, FleetCall.Inventory, $"{ship.Type} is not in the ship database yet: inventory it first");
        }
        if (CorpFleetPlanner.IsInterdictorHull(ship.Type, specs))
        {
            // Holds and combat say nothing about it: corp-a sold its only one while its treasury could pay for the hunt
            // (2026-12-26 15:02).
            return new FleetCallDecision(ship, FleetCall.Keep, $"{ship.Type} carries an Interdictor: the corp's capture ship");
        }
        if (CorpHuntValue.PowerEdge(spec, flownHulls, specs) is { } edge)
        {
            return new FleetCallDecision(ship, FleetCall.Keep, $"high value or useful: {edge}");
        }
        return new FleetCallDecision(ship, FleetCall.Sell,
            $"low value: {spec.Name} has no edge over the hulls flown ({spec.MaxHolds} holds, {spec.CombatScore:N0} combat)");
    }
}
