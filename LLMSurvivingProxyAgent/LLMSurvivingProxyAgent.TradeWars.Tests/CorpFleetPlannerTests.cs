using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpFleetPlannerTests
{
    // Game X's catalog sheets (Computer C), squeezed as the catalog reader returns them.
    private static readonly string[] EnterpriseSheet =
    [
        "Ship spec: Enterprise StarShip",
        "Ensign Class StarShip: 4,096 Exp. Required.",
        "Basic Hold Cost: 23,000 Initial Holds: 40 Maximum Shields: 2,500",
        "Main Drive Cost: 10,000 Max Fighters: 55,000 Offensive Odds: 1.5:1",
        "Computer Cost: 231,000 Turns Per Warp: 4 Defensive Odds: 1.5:1",
        "Ship Hull Cost: 65,000 Mine Max: 100 Beacon Max: 150",
        "Ship Base Cost: 329,000 Genesis Max: 10 Long Range Scan: Yes",
        "Max Figs Per Attack: 10000 TransWarp Drive: Yes Planet Scanner: Yes",
        "Maximum Holds: 160 Transport Range: 15 Photon Missiles: Yes"
    ];

    private static readonly string[] HoloShipSheet =
    [
        "Ship spec: Colonial HoloShip",
        "Basic Hold Cost: 30,000 Initial Holds: 50 Maximum Shields: 1,000",
        "Main Drive Cost: 1,000 Max Fighters: 500 Offensive Odds: 0.6:1",
        "Computer Cost: 15,000 Turns Per Warp: 5 Defensive Odds: 0.6:1",
        "Ship Base Cost: 71,000 Genesis Max: 8 Long Range Scan: Yes",
        "Max Figs Per Attack: 100 TransWarp Drive: No Planet Scanner: Yes",
        "Maximum Holds: 250 Transport Range: 7 Photon Missiles: No"
    ];

    [Fact]
    public void ReadsEachHullsSpecSheetFromTheCatalog()
    {
        IReadOnlyList<ShipSpec> specs = CorpFleetPlanner.ParseShipSpecs([.. EnterpriseSheet, .. HoloShipSheet]);

        Assert.Equal(2, specs.Count);
        ShipSpec enterprise = specs[0];
        Assert.Equal(new ShipSpec("Enterprise StarShip", 329_000, 160, 55_000, 2_500, 4, true, 1.5, 4_096, DefensiveOdds: 1.5), enterprise);
        Assert.Equal(new ShipSpec("Colonial HoloShip", 71_000, 250, 500, 1_000, 5, false, 0.6, 0, DefensiveOdds: 0.6), specs[1]);

        // The corp bus form round-trips.
        Assert.Equal(specs, CorpFleetPlanner.ParseSpecPost(CorpFleetPlanner.FormatSpecs(specs)));
    }

    [Fact]
    public void MatchesAFlownShipToItsCatalogHull()
    {
        IReadOnlyList<ShipSpec> specs = CorpFleetPlanner.ParseShipSpecs([.. EnterpriseSheet, .. HoloShipSheet]);
        Assert.Equal("Enterprise StarShip", CorpFleetPlanner.SpecFor("Antarian Enterprise StarShip", specs)?.Name);
        Assert.Null(CorpFleetPlanner.SpecFor("Breen Tradeship", specs));
    }

    // Page 1 of the real catalog (the hulls that matter here), padded to its 17 entries, plus two page-2 warships with
    // made-up figures: the planner must not depend on their exact numbers, only on their order.
    private static List<ShipSpec> FirstPage()
    {
        var specs = new List<ShipSpec>
        {
            new("Colonial HoloShip", 71_000, 250, 500, 1_000, 5, false, 0.6, 0),
            new("Hokulea Transport", 72_000, 200, 3_000, 2_000, 4, false, 0.8, 0),
            new("Enterprise StarShip", 329_000, 160, 55_000, 2_500, 4, true, 1.5, 4_096),
            new("Constellation StarShip", 151_000, 100, 30_000, 2_000, 3, true, 1.5, 0),
            new("Soyuz Destroyer", 774_000, 120, 130_000, 8_000, 10, true, 1.5, 0),
            new("Nova StarShip", 1_326_000, 150, 60_000, 4_000, 4, true, 1.6, 20_000)
        };
        for (int i = specs.Count; i < CorpFleetPlanner.FirstPageHulls; i++)
        {
            specs.Add(new ShipSpec($"Filler Hull {i}", 50_000, 20, 1_000, 500, 3, false, 1.0, 0));
        }
        return specs;
    }

    private static List<ShipSpec> WithPageTwo() =>
    [
        .. FirstPage(),
        new("Defiant FlagShip", 5_000_000, 150, 150_000, 10_000, 3, true, 2.0, 25_000),
        new("Galaxy StarShip", 8_000_000, 300, 200_000, 12_000, 4, true, 1.8, 100_000)
    ];

    // The corp on 2026-11-27: experience from each member's Info screen.
    private static readonly FleetMember[] Corp =
    [
        new("learner-01", "4 Dragons Ltd Enterprise StarShip", 31_111),
        new("learner-02", "Antarian Enterprise StarShip", 119_377),
        new("learner-03", "High Velocity Ltd Enterprise StarShip", 46_830),
        new("learner-04", "Martin Ind Soyuz Destroyer", 29_456),
        new("learner-05", "Yokotosaki Enterprise StarShip", 13_084)
    ];

    [Fact]
    public void TheCeoPutsEarnersInTradeHullsAndTheVeteranInTheBiggestWarship()
    {
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", Corp, WithPageTwo(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 35_000_000);

        // The CEO flies the strongest hull its 31k experience allows (the Galaxy needs 100k).
        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleOps, "Defiant FlagShip", plan["learner-01"].Reason), plan["learner-01"]);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-04"].Role);
        // The Commander with 119k experience defends in the biggest warship.
        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["learner-02"].Role);
        Assert.Equal("Galaxy StarShip", plan["learner-02"].Ship);
        // Colonizing is paused: the rest earn, in the 250-hold HoloShip rather than a 160-hold Enterprise.
        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleEarner, "Colonial HoloShip", plan["learner-03"].Reason), plan["learner-03"]);
        Assert.Equal("Colonial HoloShip", plan["learner-05"].Ship);
    }

    [Fact]
    public void WarshipOrdersWaitForTheSecondCatalogPage()
    {
        // With page 1 only, the big hulls are unknown: no warship orders, no defender, everyone else earns.
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", Corp, FirstPage(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 35_000_000);

        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleOps, null, plan["learner-01"].Reason), plan["learner-01"]);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-02"].Role);
        Assert.Equal("Colonial HoloShip", plan["learner-02"].Ship);
        Assert.DoesNotContain(plan.Values, assignment => assignment.Role == CorpFleetPlanner.RoleDefender);
    }

    [Fact]
    public void TheDefenderColonizesWhileTheFarmsTakeColonists()
    {
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", Corp, WithPageTwo(), colonizingNeeded: true, capturePilot: "learner-04", corpFunds: 35_000_000);

        Assert.Equal(CorpFleetPlanner.RoleColonizer, plan["learner-02"].Role);
        // Earning stays the others' job.
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-03"].Role);
    }

    [Fact]
    public void ACapturedTradeshipIsKeptAndAPoorCorpBuysNoWarship()
    {
        FleetMember[] corp = [.. Corp.Where(member => member.Id != "learner-05"), new("learner-05", "Breen Tradeship", 13_084)];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, WithPageTwo(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 3_000_000);

        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleEarner, null, plan["learner-05"].Reason), plan["learner-05"]);
        // 3M of funds allows a 1M warship budget: the Nova is not 1.3x an Enterprise, so no warship orders.
        Assert.Null(plan["learner-01"].Ship);
        Assert.NotEqual(CorpFleetPlanner.RoleDefender, plan["learner-02"].Role);
    }

    [Fact]
    public void AMemberAlreadyInItsOrderedHullKeepsItNamed()
    {
        // Once flown, the HoloShip and the Defiant stay the ordered hulls: a "keep" order would let the stopgap check
        // move the pilot back into the parked Enterprise.
        FleetMember[] corp =
        [
            new("learner-01", "Meridian Defiant FlagShip", 31_111),
            new("learner-02", "Antarian Galaxy StarShip", 119_377),
            new("learner-03", "Meridian Colonial HoloShip", 46_830),
            new("learner-04", "Martin Ind Soyuz Destroyer", 29_456),
            new("learner-05", "Meridian Colonial HoloShip", 13_084)
        ];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, WithPageTwo(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 35_000_000);

        Assert.Equal("Defiant FlagShip", plan["learner-01"].Ship);
        Assert.Equal((CorpFleetPlanner.RoleDefender, "Galaxy StarShip"), (plan["learner-02"].Role, plan["learner-02"].Ship));
        Assert.Equal((CorpFleetPlanner.RoleEarner, "Colonial HoloShip"), (plan["learner-03"].Role, plan["learner-03"].Ship));
        Assert.Equal("Colonial HoloShip", plan["learner-05"].Ship);
    }

    [Fact]
    public void CaptureMathComesFromTheHullsOdds()
    {
        var soyuz = new ShipSpec("Soyuz Destroyer", 774_000, 120, 130_000, 8_000, 10, true, 1.5, 0, DefensiveOdds: 1.3);
        // A hull defending at 1.5:1 against our 1.5:1 offense costs one fighter per kill; at 2.25:1, one and a half.
        Assert.Equal(1.0, CorpFleetPlanner.LossPerKill(soyuz, 1.5));
        Assert.Equal(1.5, CorpFleetPlanner.LossPerKill(soyuz, 2.25));
        Assert.Null(CorpFleetPlanner.LossPerKill(soyuz, null));
        Assert.Null(CorpFleetPlanner.LossPerKill(null, 1.5));

        // Observed 2026-11-27 03:59 from a Soyuz (1.5:1): 45,001 lost for 44,317 killed of a Maquis Defiant Escort.
        Assert.Equal(1.523, Math.Round(CorpFleetPlanner.ImpliedDefensiveOdds(45_001, 44_317, 1.5), 3));
    }

    [Fact]
    public void ACapturedHullJoinsTheCatalogButIsNeverOrderedFromStarDock()
    {
        var breen = new ShipSpec("Breen Tradeship", 0, 400, 2_000, 500, 0, false, 1.0, 0, 0.9, ShipSpec.CapturedSource);
        IReadOnlyList<ShipSpec> posted = CorpFleetPlanner.ParseSpecPost(CorpFleetPlanner.FormatSpecs([breen]));
        Assert.Equal([breen], posted);
        Assert.False(posted[0].Buyable);

        // More holds than the HoloShip, but it cannot be bought: the earner is still ordered into the HoloShip.
        Assert.Equal("Colonial HoloShip", CorpFleetPlanner.BestTradeHull(10_000, [.. FirstPage(), breen])?.Name);

        // Posts from before the odds were shared still read, as catalog hulls with 1:1 defence.
        ShipSpec old = Assert.Single(CorpFleetPlanner.ParseSpecPost("Nova StarShip;1326000;180;75000;6000;4;1;2.6;0"));
        Assert.Equal((1.0, ShipSpec.CatalogSource), (old.DefensiveOdds, old.Source));
    }

    [Fact]
    public void AStaleSoyuzPilotRecordDoesNotMakeASecondCapturePilot()
    {
        // Observed 2026-11-27 08:14: the corp still recorded 02 as the Soyuz pilot after its Soyuz was lost; 04 flies
        // the Soyuz. 02, the veteran, must defend in the warship its experience allows.
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", Corp, WithPageTwo(), colonizingNeeded: false, capturePilot: "learner-02", corpFunds: 35_000_000);

        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-04"].Role);
        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["learner-02"].Role);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-03"].Role);
    }

    [Fact]
    public void NamesNewCorpShipsWithinTheGamesLimit()
    {
        Assert.Equal("Meridian Colonial", AutonomousTestWorker.FleetShipName("Colonial HoloShip"));
        Assert.Equal("Meridian Defiant", AutonomousTestWorker.FleetShipName("Defiant FlagShip"));
    }
}
