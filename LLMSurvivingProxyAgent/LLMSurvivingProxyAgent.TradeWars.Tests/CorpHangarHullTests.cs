using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpHangarHullTests
{
    private static readonly ShipSpec Galaxy = new("Galaxy StarShip", 0, 250, 5_000, 1_000, 3, true, 1.0, 0, 1.0, ShipSpec.CapturedSource);
    private static readonly ShipSpec DKora = new("D'Kora Marauder", 0, 235, 89_999, 0, 3, false, 1.0, 0, 1.0, ShipSpec.CapturedSource);
    private static readonly ShipSpec Keldon = new("Keldon Warship", 0, 120, 40_000, 2_000, 4, false, 2.5, 0, 1.0, ShipSpec.CapturedSource);
    private static readonly ShipSpec Constellation = new("Constellation StarShip", 900_000, 150, 20_000, 3_000, 4, true, 2.0, 0);

    private static readonly ShipSpec[] Specs = [Galaxy, DKora, Keldon, Constellation];
    private static readonly string[] Parked = ["Galaxy StarShip", "D'Kora Marauder", "Keldon Warship"];

    [Fact]
    public void AnEarnerTakesTheBiggestHoldHullItOwns()
    {
        // The Constellation is bought, not owned. Galaxy has more holds but only 5,000 fighters, so it does not defend its
        // cargo: the earner takes the biggest-hold hull among the armed ones (D'Kora, 235 holds).
        ShipSpec? pick = CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleEarner, Specs, Parked);

        Assert.Equal("D'Kora Marauder", pick?.Name);
    }

    [Fact]
    public void ADefenderTakesTheStrongestHullInCombat()
    {
        // Keldon: 40,000 fighters x 2.5 offense = 100,000, ahead of the D'Kora's 89,999.
        ShipSpec? pick = CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleDefender, Specs, Parked);

        Assert.Equal("Keldon Warship", pick?.Name);
    }

    [Fact]
    public void TheCapturePilotTakesNoHangarHull()
    {
        Assert.Null(CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleCapturer, Specs, Parked));
    }

    [Fact]
    public void AnUnownedCapturedHullIsNotOffered()
    {
        ShipSpec? pick = CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleEarner, Specs, ["Keldon Warship"]);

        Assert.Equal("Keldon Warship", pick?.Name);
    }

    [Fact]
    public void AnyInterdictorIsACaptureShipNotAHangarHull()
    {
        // The interdictor rule reads the stats line, so a captured hull with no Interdictor in its name but an "Interdictor ON"
        // line is capture-only. The name stays a fallback for a hull whose stats are not read.
        var generatorUnnamed = new ShipSpec("Gold Warship", 0, 120, 40_000, 2_000, 4, false, 2.5, 0, 1.0, ShipSpec.CapturedSource, Interdictor: true);
        ShipSpec[] specs = [Galaxy, DKora, Constellation, generatorUnnamed];

        Assert.True(CorpFleetPlanner.IsInterdictorHull("Gold Warship", specs));
        Assert.True(CorpFleetPlanner.IsInterdictorHull("Meridian Interdictor", specs));
        Assert.False(CorpFleetPlanner.IsInterdictorHull("D'Kora Marauder", specs));
        Assert.NotEqual("Gold Warship",
            CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleDefender, specs, ["Gold Warship", "Galaxy StarShip"])?.Name);
    }

    [Fact]
    public void AMemberWithAShipIsOrderedTheParkedHullThatHasMoreHolds()
    {
        // 04 flies a Constellation (150 holds) it bought; the corp's parked D'Kora carries 235 holds and defends its cargo.
        // The earner is ordered the parked hull rather than keeping the catalog ship.
        var members = new[]
        {
            new FleetMember("learner-e109e0-01", "Galaxy StarShip", 1_000, Commissioned: true),
            new FleetMember("learner-e109e0-04", "Constellation StarShip", 1_000, Commissioned: true),
        };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-e109e0-01", members, Specs, colonizingNeeded: false, capturePilot: null, corpFunds: 0,
            parkedHulls: ["D'Kora Marauder"]);

        Assert.Equal("D'Kora Marauder", plan["learner-e109e0-04"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-e109e0-04"].Role);
    }

    [Fact]
    public void TheParkedHullsPostRoundTripsForEveryMember()
    {
        // The scanning member posts the list; every member (the CEO included) reads it back as its ParkedHulls.
        string body = CorpFleetPlanner.FormatParkedHulls(["D'Kora Marauder", "Keldon Warship", "Bad|Name ", ""]);

        Assert.Equal("D'Kora Marauder|Keldon Warship|Bad/Name", body);
        Assert.Equal(["D'Kora Marauder", "Keldon Warship", "Bad/Name"], CorpFleetPlanner.ParseParkedHulls(body));
    }

    [Fact]
    public void AnEmptyParkedHullsPostClearsTheList()
    {
        string body = CorpFleetPlanner.FormatParkedHulls([]);

        Assert.Equal("none", body);
        Assert.Empty(CorpFleetPlanner.ParseParkedHulls(body));
    }

    [Fact]
    public void NothingParkedMeansNoPick()
    {
        Assert.Null(CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleEarner, Specs, []));
        Assert.Null(CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleEarner, Specs, null));
    }
}
