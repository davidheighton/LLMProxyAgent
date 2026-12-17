using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>An earner in an alien hull the catalog has no sheet for is never ordered into a bought hull (user, 2026-12-08).</summary>
public sealed class CorpUnknownHullTests
{
    private static readonly ShipSpec Nebula = new("Nebula StarShip", 900_000, 125, 60_000, 5_000, 4, true, 2.0, 0);

    [Fact]
    public void AnEarnerInAnUnlistedAlienHullKeepsItsShip()
    {
        var members = new[] { new FleetMember("ceo", "Nebula StarShip", 9_000), new FleetMember("earner", "Romulen D'deridex Warbird Ported=1 Kills=0", 5_000) };
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet("ceo", members, [Nebula], false, null, 20_000_000);
        Assert.Null(plan["earner"].Ship);
    }
}
