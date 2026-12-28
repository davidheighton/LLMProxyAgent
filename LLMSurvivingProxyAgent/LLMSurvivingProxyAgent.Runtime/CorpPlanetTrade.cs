using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// One planetary trade run: a citadel planet TransWarps to a port, trades its surplus Organics and Equipment there
/// through the planetary trade agreement, buys Fuel Ore for its own store, and TransWarps home.
/// </summary>
public sealed record PlanetTradePlan(
    string Planet,
    int PlanetNumber,
    AutonomousNearbyPort Port,
    IReadOnlyDictionary<PlanetProduct, int> Sell,
    int FuelUnits,
    string Why,
    bool BeaconLaid = false,
    bool WellFuelled = false);

/// <summary>
/// Planetary trading (user, 2026-12-05: "TWAP planets can warp to SBB ports, upgrade them enough to sell off their
/// inventory, then upgrade the Fuel Ore and dump the fuel to the planet and move on"). The planner picks the citadel
/// planet and the port that together return the most: the planet's surplus Organics and Equipment the port buys, plus
/// the Fuel Ore it sells to a planet with room for it, per warp of the round trip.
/// </summary>
public static class CorpPlanetTrade
{
    /// <summary>Ports within this many hops are trade targets: the planet TransWarps (500 hops), and every port within 5 hops of home had been visited and was resting (2026-12-08 14:20).</summary>
    public const int MaximumHops = 12;

    /// <summary>
    /// A planetary TransWarp burns Fuel Ore. The cost per jump is not measured yet: a planet plans a jump only with this
    /// much Fuel Ore aboard. Verify against the first live run and adjust.
    /// </summary>
    public const long MinimumFuelForWarp = 500;

    /// <summary>
    /// A run must trade at least this many value units (Equipment counts double), or it does not go. The planet keeps producing, so a
    /// sale put off is not lost. Nearly half of the runs of 2026-12-25 and 26 sold under 500 units, at about 73 credits each, while the
    /// visit's own port upgrade costs 50,000 and the trip one to two minutes of the CEO's time.
    /// </summary>
    public const long MinimumValue = 1_500;

    /// <summary>
    /// Cargo units of Fuel Ore to upgrade a visited port by. To the maximum where the planet needs the port's fuel (user, 2026-12-05); where
    /// it has plenty, the small slice every visit adds (user, 2026-12-08); none at a port the ship buys no Fuel Ore from. Corp-a's CEO paid
    /// the maximum, about 790,000 credits, at 21 stops on 2026-12-26, for a planet with over 100 hops of fuel in store.
    /// </summary>
    public static int FuelUpgradeUnits(PlanetTradePlan plan, int full, int slice) =>
        plan.FuelUnits <= 0 ? 0 : plan.WellFuelled ? slice : full;

    /// <summary>
    /// A planet with fuel for this many hops needs no more to trade: four of the longest round trips. It still takes on some at
    /// a port it visits anyway (user, 2026-12-05: "dump the fuel to the planet and move on"), but fuel is no reason to go, and the
    /// ship moves on after <see cref="WellFuelledTopUp"/>. Corp-a's CEO spent 13 minutes carrying 32,760 Fuel Ore, 175 at a
    /// time, to a planet with 317 hops in store, and set out four times to sell 18-40 Organics (2026-12-26).
    /// </summary>
    public const int WellFuelledHops = 100;

    /// <summary>The most Fuel Ore bought for a well fuelled planet in one visit: about 20 loads, a minute and a half.</summary>
    public const int WellFuelledTopUp = 3_500;

    /// <summary>
    /// Whether the planet can TransWarp: a landing prints "TransWarp power = N hops" only on a planet with the drive. Farm 3, without
    /// a citadel, was sent to a port three times in an hour, each after a 5M draw and a trip to lay the beam, and its C key asked
    /// whether to build a citadel (corp-a's CEO, 2026-12-26 16:53, 17:09 and 17:43).
    /// </summary>
    public static bool HasTransWarp(PlanetReport report) => report.PowerHops is not null;

    /// <summary>
    /// The planner. <paramref name="laidBeamPorts"/> are the sectors where our grid fighter is already laid (from a fresh
    /// deployed-fighter scan): a run to one of them needs no beacon trip by the ship, so it is scored ahead of a port the
    /// ship must fly out to first.
    /// </summary>
    public static PlanetTradePlan? Plan(
        IReadOnlyList<(string Planet, int PlanetNumber, PlanetReport Report)> citadels,
        IReadOnlyList<AutonomousNearbyPort> ports,
        IReadOnlySet<string> noDrivePlanets,
        IReadOnlySet<int> skippedPorts,
        IReadOnlySet<int>? laidBeamPorts = null,
        IReadOnlySet<PlanetProduct>? keptForHome = null)
    {
        laidBeamPorts ??= new HashSet<int>();
        PlanetTradePlan? best = null;
        double bestScore = 0;
        foreach ((string planet, int planetNumber, PlanetReport report) in citadels)
        {
            if (noDrivePlanets.Contains(planet) || report.Row(PlanetProduct.FuelOre) is not { } fuelRow ||
                fuelRow.PlanetAmount < MinimumFuelForWarp)
            {
                continue;
            }
            long fuelRoom = fuelRow.PlanetMaximum > 0 ? Math.Max(0, fuelRow.PlanetMaximum - fuelRow.PlanetAmount) : 0;
            var surplus = new Dictionary<PlanetProduct, long>
            {
                [PlanetProduct.Equipment] = report.Row(PlanetProduct.Equipment) is { } equipment ? Sellable(equipment) : 0,
                [PlanetProduct.Organics] = report.Row(PlanetProduct.Organics) is { } organics ? Sellable(organics) : 0
            };

            // What a home citadel waits for is not for sale: corp-d's CEO set out to sell the 5,598 Equipment of a planet that was refused its next
            // level for want of 10,000 (2026-12-27 23:04).
            foreach (PlanetProduct product in keptForHome ?? new HashSet<PlanetProduct>())
            {
                surplus[product] = 0;
            }

            // Goods to sell are what a planet goes out for (user, 2026-12-05: "sell off their inventory, then upgrade the Fuel Ore and dump the fuel
            // to the planet and move on"); fuel is taken on along the way. Counted as a gain of its own, it sent corp-c's fuel depot, with
            // next to nothing to sell, to ten ports in 24 minutes: nothing sold, over a million credits spent (2026-12-27 21:10).
            if (2 * surplus[PlanetProduct.Equipment] + surplus[PlanetProduct.Organics] < MinimumValue)
            {
                continue;
            }

            // The planet's TransWarp power (hops its Fuel Ore buys) must cover the way out and back, with the PGrid reserve: 01 laid a
            // beacon at a port 8 hops out for Farm 2, whose fuel allowed 2 (2026-12-08 21:48), and the planet never left.
            int reachableHops = report.PowerHops is { } powerHops
                ? PGridPlanner.UsableHops(powerHops, new PGridSettings(FuelReserveShare: 0.15, RequireReturn: true)) / 2
                : MaximumHops;
            foreach (AutonomousNearbyPort port in ports
                         .Where(port => port.Hops <= Math.Min(MaximumHops, reachableHops) && !skippedPorts.Contains(port.Sector))
                         .OrderBy(port => port.Hops)
                         .ThenBy(port => port.Sector))
            {
                var sell = new Dictionary<PlanetProduct, int>();
                long value = 0;
                // Equipment first: it is worth more per unit.
                foreach (PlanetProduct product in new[] { PlanetProduct.Equipment, PlanetProduct.Organics })
                {
                    if (!CorpPlanetSellOff.Buys(port.PortClass, product) || surplus[product] <= 0)
                    {
                        continue;
                    }
                    long units = Math.Min(surplus[product], CorpPlanetSellOff.Buying(port, product) ?? long.MaxValue);
                    if (units <= 0)
                    {
                        continue;
                    }
                    sell[product] = (int)Math.Min(units, int.MaxValue);
                    value += product == PlanetProduct.Equipment ? 2 * units : units;
                }

                // The ship buys the Fuel Ore at the port (a port that sells it), up to the planet's room and the port's stock.
                int fuelUnits = 0;
                if (CorpPlanetSellOff.SellsFuelOre(port.PortClass) && fuelRoom >= CorpPlanetSellOff.MinimumFuelRoom)
                {
                    long stock = port.FuelOreAmount is { } inStock ? Math.Max(0, inStock) : 0;
                    bool wellFuelled = report.PowerHops is >= WellFuelledHops;
                    fuelUnits = (int)Math.Min(Math.Min(fuelRoom, stock), wellFuelled ? WellFuelledTopUp : int.MaxValue);
                    value += wellFuelled ? 0 : fuelUnits;
                }

                if (value < MinimumValue || sell.Count == 0 && fuelUnits == 0)
                {
                    continue;
                }
                // Out and back: the planet warps twice, so a near port scores higher for the same value. A port with no
                // laid beacon also costs the ship's trip out to lay one.
                bool beaconLaid = laidBeamPorts.Contains(port.Sector);
                double score = value / (2.0 * port.Hops + 1 + (beaconLaid ? 0 : port.Hops));
                if (score <= bestScore)
                {
                    continue;
                }
                bestScore = score;
                string sold = string.Join(", ", sell.Select(pair => $"{pair.Value:N0} {ProductLabel(pair.Key)}"));
                string why = $"{planet} to the {CorpPlanetSellOff.Pattern(port.PortClass)} port in sector {port.Sector} ({port.Hops} hops" +
                             (beaconLaid ? ", beacon already laid" : string.Empty) + ")" +
                             (sold.Length > 0 ? $": sell {sold}" : string.Empty) +
                             (fuelUnits > 0 ? $", the ship buys {fuelUnits:N0} Fuel Ore at the port and leaves it on {planet}" : string.Empty);
                best = new PlanetTradePlan(planet, planetNumber, port, sell, fuelUnits, why, beaconLaid,
                    report.PowerHops is >= WellFuelledHops);
            }
        }
        return best;
    }

    /// <summary>
    /// A planet walk sells the planet's stock down to a small reserve (user, 2026-12-08: "you didn't sell off all of the organics"): the
    /// farm sell-off's "only above 60% full" rule left a planet holding 49,856 Organics (50% full) with nothing planned to sell.
    /// The reserve is 1% of the store, for citadel upgrades.
    /// </summary>
    public static long Sellable(PlanetProductionRow row) =>
        row.PlanetMaximum <= 0 ? 0 : Math.Max(0, row.PlanetAmount - row.PlanetMaximum / 100);

    private static string ProductLabel(PlanetProduct product) => product switch
    {
        PlanetProduct.FuelOre => "Fuel Ore",
        PlanetProduct.Organics => "Organics",
        _ => "Equipment"
    };
}
