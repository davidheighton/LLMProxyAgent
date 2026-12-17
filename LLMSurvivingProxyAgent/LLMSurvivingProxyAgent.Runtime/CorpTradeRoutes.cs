using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>One port on a trade route: what is sold there from the hold, and what is bought for the next stop.</summary>
public sealed record TradeStop(AutonomousNearbyPort Port, IReadOnlyDictionary<PlanetProduct, int> Sell, PlanetProduct? Buy, int BuyUnits);

/// <summary>A member's trade route from home, through up to three ports, back home.</summary>
public sealed record TradeRoute(string Member, IReadOnlyList<TradeStop> Stops, double Profit, int Legs, string Why)
{
    public double ProfitPerLeg => Legs <= 0 ? 0 : Profit / Legs;
}

/// <summary>
/// Corp trade routes (user, 2026-12-08: "go to an SSS port and buy and upgrade everything, then the BBB port and sell and upgrade
/// everything ... look for profitable pairs, like SBS and SSB: take all the Fuel Ore and Equipment from one, sell the Equipment at the
/// other, buy its Fuel and Organics, then a port that buys Organics and sells Equipment"). Each member flies a chain of up to three
/// ports: at every stop the hold is sold to the port that buys it, and filled again with the product the NEXT stop buys most. Ports rest
/// 24 hours between visits (they restock and reset their buying power), so the team's routes use disjoint ports and skip resting ones.
/// Prices are estimates (a base price per product and a 20% spread); the first live runs should replace them with the observed ones.
/// </summary>
public static class CorpTradeRoutes
{
    public const int MaximumStops = 3;
    private const double Spread = 0.2;

    /// <summary>Estimated base price per unit, by product.</summary>
    public static double BasePrice(PlanetProduct product) => product switch
    {
        PlanetProduct.FuelOre => 25,
        PlanetProduct.Organics => 50,
        _ => 85
    };

    private static readonly PlanetProduct[] Products = [PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment];

    /// <summary>Units a port can still take of a product it buys, or give of a product it sells; an unseen report counts as a full hold.</summary>
    private static int Capacity(AutonomousNearbyPort port, PlanetProduct product, int holds) =>
        Math.Min(holds, CorpPlanetSellOff.Buying(port, product) is { } seen ? Math.Max(0, seen) : holds);

    /// <summary>The best route for one member over the ports allowed, or null when no route is worth flying.</summary>
    public static TradeRoute? BestRoute(string member, int holds, IReadOnlyList<AutonomousNearbyPort> ports, IReadOnlySet<int> unavailable)
    {
        if (holds <= 0)
        {
            return null;
        }
        AutonomousNearbyPort[] usable = ports.Where(port => !unavailable.Contains(port.Sector) && port.PortClass is >= 1 and <= 8).ToArray();
        TradeRoute? best = null;
        foreach (AutonomousNearbyPort[] chain in Chains(usable, MaximumStops))
        {
            if (Fly(member, holds, chain) is { } route && route.Profit > 0 && (best is null || route.ProfitPerLeg > best.ProfitPerLeg))
            {
                best = route;
            }
        }
        return best;
    }

    /// <summary>One routes per member, best first, with no port shared between members.</summary>
    public static IReadOnlyList<TradeRoute> PlanTeam(
        IReadOnlyList<(string Member, int Holds)> members,
        IReadOnlyList<AutonomousNearbyPort> ports,
        IReadOnlySet<int> resting)
    {
        var taken = new HashSet<int>(resting);
        var routes = new List<TradeRoute>();
        // The biggest holds choose first: they gain the most from the best pair.
        foreach ((string member, int holds) in members.OrderByDescending(item => item.Holds))
        {
            if (BestRoute(member, holds, ports, taken) is { } route)
            {
                routes.Add(route);
                foreach (TradeStop stop in route.Stops)
                {
                    taken.Add(stop.Port.Sector);
                }
            }
        }
        return routes;
    }

    private static IEnumerable<AutonomousNearbyPort[]> Chains(AutonomousNearbyPort[] ports, int maximum)
    {
        foreach (AutonomousNearbyPort first in ports)
        {
            yield return [first];
            foreach (AutonomousNearbyPort second in ports)
            {
                if (second.Sector == first.Sector)
                {
                    continue;
                }
                yield return [first, second];
                if (maximum < 3)
                {
                    continue;
                }
                foreach (AutonomousNearbyPort third in ports)
                {
                    if (third.Sector != first.Sector && third.Sector != second.Sector)
                    {
                        yield return [first, second, third];
                    }
                }
            }
        }
    }

    private static TradeRoute? Fly(string member, int holds, AutonomousNearbyPort[] chain)
    {
        var cargo = new Dictionary<PlanetProduct, int>();
        var stops = new List<TradeStop>();
        double profit = 0;
        for (int index = 0; index < chain.Length; index++)
        {
            AutonomousNearbyPort port = chain[index];
            var sold = new Dictionary<PlanetProduct, int>();
            foreach (PlanetProduct product in Products)
            {
                if (cargo.GetValueOrDefault(product) > 0 && CorpPlanetSellOff.Buys(port.PortClass, product))
                {
                    int units = Math.Min(cargo[product], Capacity(port, product, holds));
                    if (units > 0)
                    {
                        sold[product] = units;
                        cargo[product] -= units;
                        profit += units * BasePrice(product) * (1 + Spread);
                    }
                }
            }
            // Fill the emptied holds with the product the next stop buys best (nothing at the last stop: it goes home empty).
            PlanetProduct? buy = null;
            int buyUnits = 0;
            if (index + 1 < chain.Length)
            {
                AutonomousNearbyPort next = chain[index + 1];
                int free = holds - cargo.Values.Sum();
                double bestGain = 0;
                foreach (PlanetProduct product in Products)
                {
                    if (CorpPlanetSellOff.Buys(port.PortClass, product) || !CorpPlanetSellOff.Buys(next.PortClass, product))
                    {
                        continue;
                    }
                    int units = Math.Min(free, Math.Min(Capacity(next, product, holds), port.PortClassSellsAmount(product, holds)));
                    double gain = units * BasePrice(product) * (1 + Spread) - units * BasePrice(product) * (1 - Spread);
                    if (units > 0 && gain > bestGain)
                    {
                        bestGain = gain;
                        buy = product;
                        buyUnits = units;
                    }
                }
                if (buy is { } chosen)
                {
                    cargo[chosen] = cargo.GetValueOrDefault(chosen) + buyUnits;
                    profit -= buyUnits * BasePrice(chosen) * (1 - Spread);
                }
            }
            stops.Add(new TradeStop(port, sold, buy, buyUnits));
        }
        if (stops.All(stop => stop.Sell.Count == 0))
        {
            return null;
        }
        // Legs: home to the first port, between ports (their separation is not known: one more than the gap in hops from home), and back.
        int legs = chain[0].Hops + chain[^1].Hops;
        for (int index = 1; index < chain.Length; index++)
        {
            legs += Math.Abs(chain[index].Hops - chain[index - 1].Hops) + 1;
        }
        string why = string.Join(" -> ", stops.Select(stop =>
            $"{CorpPlanetSellOff.Pattern(stop.Port.PortClass)} {stop.Port.Sector}" +
            (stop.Sell.Count > 0 ? $" sell {string.Join("+", stop.Sell.Select(pair => $"{pair.Value} {pair.Key}"))}" : string.Empty) +
            (stop.Buy is { } product ? $" buy {stop.BuyUnits} {product}" : string.Empty)));
        return new TradeRoute(member, stops, profit, Math.Max(1, legs), why);
    }

    private static int PortClassSellsAmount(this AutonomousNearbyPort port, PlanetProduct product, int holds)
    {
        if (CorpPlanetSellOff.Pattern(port.PortClass)[(int)product - 1] != 'S')
        {
            return 0;
        }
        int? stock = CorpPlanetSellOff.Buying(port, product);
        return stock is { } seen ? Math.Max(0, Math.Min(holds, seen)) : holds;
    }
}
