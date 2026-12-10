using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpTradeRoutesTests
{
    private static AutonomousNearbyPort Port(int sector, int portClass, int hops) =>
        new(sector, portClass, hops, FuelOreAmount: 5_000, OrganicsAmount: 5_000, EquipmentAmount: 5_000);

    private static readonly IReadOnlySet<int> None = new HashSet<int>();

    [Fact]
    public void ChainsAnSbsAndAnSsbPortIntoAProfitablePair()
    {
        // SSB sells Organics, buys Equipment; SBS sells Equipment, buys Organics: carry each product to the other.
        var ssb = Port(10, 4, 1);
        var sbs = Port(11, 5, 1);
        TradeRoute? route = CorpTradeRoutes.BestRoute("m", 100, [ssb, sbs], None);
        Assert.NotNull(route);
        Assert.True(route!.Profit > 0);
        Assert.True(route.Stops.Count >= 2);
        Assert.Contains(route.Stops, stop => stop.Sell.Count > 0);
    }

    [Fact]
    public void SkipsPortsThatAreResting()
    {
        var ssb = Port(10, 4, 1);
        var sbs = Port(11, 5, 1);
        Assert.Null(CorpTradeRoutes.BestRoute("m", 100, [ssb, sbs], new HashSet<int> { 10 }));
    }

    [Fact]
    public void GivesTheMembersDisjointPorts()
    {
        AutonomousNearbyPort[] ports = [Port(10, 4, 1), Port(11, 5, 1), Port(12, 4, 2), Port(13, 5, 2)];
        IReadOnlyList<TradeRoute> routes = CorpTradeRoutes.PlanTeam([("a", 200), ("b", 100)], ports, None);
        Assert.Equal(2, routes.Count);
        int[] used = routes.SelectMany(route => route.Stops.Select(stop => stop.Port.Sector)).ToArray();
        Assert.Equal(used.Length, used.Distinct().Count());
    }

    [Fact]
    public void NoRouteWithoutAPortThatBuysWhatAnotherSells()
    {
        // Two sellers-only ports (SSS) trade nothing between them.
        Assert.Null(CorpTradeRoutes.BestRoute("m", 100, [Port(10, 7, 1), Port(11, 7, 1)], None));
    }
}
