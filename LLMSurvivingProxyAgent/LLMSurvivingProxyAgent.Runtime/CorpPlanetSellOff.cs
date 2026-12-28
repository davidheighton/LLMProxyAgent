using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>Product to take from one home farm for a sell-off run.</summary>
public sealed record SellOffLoad(string Planet, PlanetProduct Product, int Units);

/// <summary>
/// One sell-off round trip: the loads to take from the farms, the port that buys them, and (when that port sells Fuel
/// Ore and a farm's fuel store has room) the farm to leave Fuel Ore on, and how much, on the way back.
/// </summary>
public sealed record SellOffPlan(
    AutonomousNearbyPort Port,
    IReadOnlyList<SellOffLoad> Loads,
    string? FuelPlanet,
    int FuelUnits,
    string Why)
{
    public int Units => Loads.Sum(load => load.Units);
}

/// <summary>
/// Planet product sell-off (user, 2026-11-30: "Money can be made from the planets by selling off equipment and organics
/// ... to close ports; upgrading ports that buy equipment and organics is also good. And if they also sell fuel, you can
/// use the same round trip to bring fuel back to the planets, making the sell-off trips twice as useful").
/// The farms' Organics and Equipment above a working reserve go to the nearby port that buys the most of them per warp
/// flown; a port that also sells Fuel Ore (class 3, SBB, is the best) fills the emptied holds with fuel for the farms.
/// </summary>
public static class CorpPlanetSellOff
{
    /// <summary>A store at least this full is sold from: product made into a full store is wasted.</summary>
    public const double SellFromFill = 0.6;

    /// <summary>What a sold store keeps for citadel upgrades, which cost Organics and Equipment.</summary>
    public const double KeepFill = 0.4;

    /// <summary>Ports further than this from home are not worth the trip.</summary>
    public const int MaximumHops = 5;

    /// <summary>Fuel Ore is bought only for a farm whose store has at least this much room.</summary>
    public const int MinimumFuelRoom = 100;

    /// <summary>A trip carries at least half the holds (and 50 units), or it does not go.</summary>
    public static int MinimumLoad(int holds) => Math.Max(50, holds / 2);

    /// <summary>
    /// Port class letters, Fuel Ore, Organics, Equipment: B buys, S sells. Equipment buyers are classes 2, 3, 4 and 8;
    /// Organics buyers 1, 3, 5 and 8; Fuel Ore sellers 3, 4, 5 and 7.
    /// </summary>
    public static string Pattern(int portClass) => portClass switch
    {
        1 => "BBS", 2 => "BSB", 3 => "SBB", 4 => "SSB", 5 => "SBS", 6 => "BSS", 7 => "SSS", 8 => "BBB", _ => "???"
    };

    public static bool Buys(int portClass, PlanetProduct product) => Pattern(portClass)[(int)product - 1] == 'B';

    public static bool SellsFuelOre(int portClass) => Pattern(portClass)[0] == 'S';

    /// <summary>Units of a product the farm can spare: down to the kept reserve, once the store is full enough to sell from.</summary>
    public static long Surplus(PlanetProductionRow row)
    {
        if (row.PlanetMaximum <= 0 || row.PlanetAmount < row.PlanetMaximum * SellFromFill)
        {
            return 0;
        }
        return Math.Max(0, row.PlanetAmount - (long)(row.PlanetMaximum * KeepFill));
    }

    /// <summary>The units the port will still take of a product it buys (null when its report was never seen).</summary>
    public static int? Buying(AutonomousNearbyPort port, PlanetProduct product) => product switch
    {
        PlanetProduct.Organics => port.OrganicsAmount,
        PlanetProduct.Equipment => port.EquipmentAmount,
        _ => port.FuelOreAmount
    };

    /// <summary>The farm with the most room in its Fuel Ore store, and that room; null when none has <see cref="MinimumFuelRoom"/>.</summary>
    public static (string Planet, long Room)? FuelFarm(IReadOnlyList<(string Planet, PlanetReport Report)> farms) =>
        farms
            .Select(farm => (farm.Planet, Row: farm.Report.Row(PlanetProduct.FuelOre)))
            .Where(farm => farm.Row is { PlanetMaximum: > 0 })
            .Select(farm => (farm.Planet, Room: farm.Row!.PlanetMaximum - farm.Row.PlanetAmount))
            .Where(farm => farm.Room >= MinimumFuelRoom)
            .OrderByDescending(farm => farm.Room)
            .Select(farm => ((string, long)?)(farm.Planet, farm.Room))
            .FirstOrDefault();

    /// <summary>
    /// The trip worth making, or null. Each port within <see cref="MaximumHops"/> is scored by the value it buys of the
    /// farms' surplus (Equipment trades for about twice Organics), doubled when it sells the Fuel Ore a farm has room for
    /// (the user: the fuel makes "the sell-off trips twice as useful"), per warp of the round trip. A port whose last report shows it buying less than a worthwhile load is
    /// passed over (a port upgrade raises that).
    /// </summary>
    public static SellOffPlan? Plan(
        IReadOnlyList<(string Planet, PlanetReport Report)> farms,
        IReadOnlyList<AutonomousNearbyPort> ports,
        int holds,
        IReadOnlySet<int>? skippedPorts = null,
        IReadOnlySet<PlanetProduct>? keptForHome = null)
    {
        if (holds <= 0)
        {
            return null;
        }
        var surplus = farms
            .SelectMany(farm => new[] { PlanetProduct.Equipment, PlanetProduct.Organics }
                .Where(product => keptForHome?.Contains(product) != true) // what a home citadel waits for is ferried to it, not sold
                .Select(product => (farm.Planet, Product: product,
                    Units: farm.Report.Row(product) is { } row ? Surplus(row) : 0)))
            .Where(entry => entry.Units > 0)
            .ToList();
        if (surplus.Count == 0)
        {
            return null;
        }
        (string Planet, long Room)? fuelFarm = FuelFarm(farms);
        int minimum = MinimumLoad(holds);

        SellOffPlan? best = null;
        double bestScore = 0;
        foreach (AutonomousNearbyPort port in ports
                     .Where(port => port.Hops <= MaximumHops && !(skippedPorts?.Contains(port.Sector) ?? false))
                     .OrderBy(port => port.Hops)
                     .ThenBy(port => port.Sector))
        {
            var loads = new List<SellOffLoad>();
            int room = holds;
            // Equipment first: it is worth more per hold.
            foreach (PlanetProduct product in new[] { PlanetProduct.Equipment, PlanetProduct.Organics })
            {
                if (!Buys(port.PortClass, product))
                {
                    continue;
                }
                long portTakes = Buying(port, product) ?? long.MaxValue;
                foreach (var source in surplus.Where(entry => entry.Product == product).OrderByDescending(entry => entry.Units))
                {
                    int units = (int)Math.Min(Math.Min(source.Units, room), portTakes);
                    if (units <= 0)
                    {
                        break;
                    }
                    loads.Add(new SellOffLoad(source.Planet, product, units));
                    room -= units;
                    portTakes -= units;
                }
            }
            int carried = loads.Sum(load => load.Units);
            if (carried < minimum)
            {
                continue;
            }
            bool fuel = fuelFarm is not null && SellsFuelOre(port.PortClass);
            double value = loads.Sum(load => load.Product == PlanetProduct.Equipment ? 2.0 * load.Units : load.Units);
            double score = value * (fuel ? 2.0 : 1.0) / (2 * port.Hops + 1);
            if (score > bestScore)
            {
                bestScore = score;
                int fuelUnits = fuel ? (int)Math.Min(holds, fuelFarm!.Value.Room) : 0;
                string sold = string.Join(", ", loads.GroupBy(load => load.Product)
                    .Select(group => $"{group.Sum(load => load.Units):N0} {group.Key}"));
                best = new SellOffPlan(port, loads, fuel ? fuelFarm!.Value.Planet : null, fuelUnits,
                    $"sell {sold} at the {Pattern(port.PortClass)} port in sector {port.Sector} ({port.Hops} hops)" +
                    (fuel ? $" and bring back {fuelUnits:N0} Fuel Ore for {fuelFarm!.Value.Planet}" : string.Empty));
            }
        }
        return best;
    }

    /// <summary>
    /// Port upgrade units (each adds 10 to the port's capacity for the product) to take the cargo it would not buy, within
    /// the budget at the unit cost; 0 when nothing was left or the budget cannot pay for one.
    /// </summary>
    public static int UpgradeUnitsForUnsold(int unsold, long budget, int unitCost) =>
        unsold <= 0 || unitCost <= 0 || budget < unitCost
            ? 0
            : (int)Math.Min((unsold + 9) / 10, budget / unitCost);
}
