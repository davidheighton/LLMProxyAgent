namespace LLMSurvivingProxyAgent.Core;

/// <summary>Why a planetary TransWarp jump may or may not be made.</summary>
public enum PGridVerdict
{
    /// <summary>Safe to jump.</summary>
    Go,
    /// <summary>The target is the planet's own sector.</summary>
    AlreadyThere,
    /// <summary>FedSpace, StarDock or an avoided sector (pgrid2 never grids into them).</summary>
    Forbidden,
    /// <summary>The last density scan of the target is at or over the avoid level (pgrid2 default 499).</summary>
    TooDense,
    /// <summary>No fighter of ours holds the target: the jump needs a locating beam (a walk ship drops one first).</summary>
    NeedBeacon,
    /// <summary>The jump is more hops than the planet's Fuel Ore allows once the reserve is kept.</summary>
    TooFar,
    /// <summary>Distance to the target is unknown (no route on the map).</summary>
    Unreachable
}

/// <summary>Limits for planet moves, taken from the PGrid scripts (pgrid2, ls-pgridder06, ram-pgrid-driver).</summary>
/// <param name="AvoidDensityAtOrAbove">Density at or above which the target is avoided (pgrid2 default 499).</param>
/// <param name="FuelReserveShare">Share of the planet's TransWarp power kept unspent (ls-pgridder06 halves its Fuel Ore limit).</param>
/// <param name="RequireReturn">A trade jump also needs the hops to get back to the home sector.</param>
public sealed record PGridSettings(int AvoidDensityAtOrAbove = 499, double FuelReserveShare = 0.25, bool RequireReturn = true);

/// <summary>What the planner knows about the planet and the map.</summary>
/// <param name="PlanetSector">Where the planet is now.</param>
/// <param name="PowerHops">The planet's "TransWarp power = N hops" (its Fuel Ore already divided by the cost per hop).</param>
/// <param name="Beacons">Sectors holding a fighter of ours (the locating beam a jump needs).</param>
/// <param name="Avoid">Sectors the game's avoid list names.</param>
/// <param name="Density">Last density scan per sector.</param>
/// <param name="Distance">Hops between two sectors, null when no route is known.</param>
/// <param name="Protected">True for FedSpace sectors and StarDock.</param>
public sealed record PGridMap(
    int PlanetSector,
    int PowerHops,
    IReadOnlySet<int> Beacons,
    IReadOnlySet<int> Avoid,
    IReadOnlyDictionary<int, int> Density,
    Func<int, int, int?> Distance,
    Func<int, bool> Protected);

/// <summary>One checked jump.</summary>
public sealed record PGridJump(int Target, PGridVerdict Verdict, int? Hops, string Why);

/// <summary>
/// The rules of planet gridding as a pure function (user, 2026-12-07: "build a robust PGrid system", pgrid2 is theirs).
/// A planet moves only to a sector that holds one of our fighters, is not protected, is not avoided, is under the density
/// limit, and is within the Fuel Ore the planet can spend; a trade jump keeps enough to come home. The worker applies
/// <see cref="Evaluate"/> before every planet jump so a jump the scripts would refuse is never sent.
/// </summary>
public static class PGridPlanner
{
    /// <summary>Hops the planet may spend on one move once the reserve is kept.</summary>
    public static int UsableHops(int powerHops, PGridSettings settings) =>
        Math.Max(0, (int)Math.Floor(powerHops * (1 - Math.Clamp(settings.FuelReserveShare, 0, 0.9))));

    public static PGridJump Evaluate(PGridMap map, int target, int? home, PGridSettings settings)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(settings);
        if (target == map.PlanetSector)
        {
            return new PGridJump(target, PGridVerdict.AlreadyThere, 0, "the planet is already in that sector");
        }
        if (map.Protected(target))
        {
            return new PGridJump(target, PGridVerdict.Forbidden, null, "FedSpace and StarDock are never gridded into");
        }
        if (map.Avoid.Contains(target))
        {
            return new PGridJump(target, PGridVerdict.Forbidden, null, "the sector is on the avoid list");
        }
        if (map.Density.TryGetValue(target, out int density) && density >= settings.AvoidDensityAtOrAbove)
        {
            return new PGridJump(target, PGridVerdict.TooDense, null, $"density {density} is at or over {settings.AvoidDensityAtOrAbove}");
        }
        if (!map.Beacons.Contains(target))
        {
            return new PGridJump(target, PGridVerdict.NeedBeacon, null, "no fighter of ours there to lock the jump on");
        }
        if (map.Distance(map.PlanetSector, target) is not { } hops)
        {
            return new PGridJump(target, PGridVerdict.Unreachable, null, "no known route to the sector");
        }
        int usable = UsableHops(map.PowerHops, settings);
        int back = settings.RequireReturn && home is { } homeSector && homeSector != target
            ? map.Distance(target, homeSector) ?? int.MaxValue / 2
            : 0;
        if (hops + back > usable)
        {
            return new PGridJump(target, PGridVerdict.TooFar, hops,
                $"{hops} hops out" + (back > 0 ? $" and {back} back" : string.Empty) + $" is over the {usable} the fuel allows");
        }
        return new PGridJump(target, PGridVerdict.Go, hops, $"{hops} hops of {usable} usable");
    }

    /// <summary>
    /// The beacon sectors to land on, in order, to bring the planet to the destination. A jump goes straight to the
    /// destination when it is a beacon and in range; otherwise the planner steps to the safe beacon in range that leaves the
    /// fewest hops to go. Stops, with what it has, when no step gets closer.
    /// </summary>
    public static IReadOnlyList<PGridJump> PlanLegs(PGridMap map, int destination, int? home, PGridSettings settings, int maximumLegs = 8)
    {
        var legs = new List<PGridJump>();
        PGridMap current = map;
        for (int leg = 0; leg < maximumLegs && current.PlanetSector != destination; leg++)
        {
            PGridJump direct = Evaluate(current, destination, null, settings);
            if (direct.Verdict == PGridVerdict.Go)
            {
                legs.Add(direct);
                break;
            }
            int? here = current.Distance(current.PlanetSector, destination);
            PGridJump? best = null;
            int bestLeft = here ?? int.MaxValue;
            foreach (int beacon in current.Beacons)
            {
                PGridJump step = Evaluate(current, beacon, null, settings);
                if (step.Verdict != PGridVerdict.Go || current.Distance(beacon, destination) is not { } left || left >= bestLeft)
                {
                    continue;
                }
                best = step;
                bestLeft = left;
            }
            if (best is null)
            {
                break;
            }
            legs.Add(best);
            current = current with { PlanetSector = best.Target, PowerHops = Math.Max(0, current.PowerHops - (best.Hops ?? 0)) };
        }
        return legs;
    }
}
