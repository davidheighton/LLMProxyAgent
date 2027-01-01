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

    [Fact]
    public void AScannedCapturedHullSheetIsReadWithoutABaseCost()
    {
        // The computer's "Scan Current Ship" (C, ;) uses the catalog's labels; a captured alien hull may list no base cost.
        string[] scan =
        [
            "Basic Hold Cost: 0 Initial Holds: 70 Maximum Shields: 4,000",
            "Main Drive Cost: 0 Max Fighters: 40,000 Offensive Odds: 1.8:1",
            "Computer Cost: 0 Turns Per Warp: 3 Defensive Odds: 1.6:1",
            "Max Figs Per Attack: 8000 TransWarp Drive: Yes Planet Scanner: No",
            "Maximum Holds: 120 Transport Range: 18 Photon Missiles: No"
        ];
        ShipSpec? keldon = CorpFleetPlanner.ParseScannedSheet("Keldon", scan);
        Assert.NotNull(keldon);
        Assert.Equal(("Keldon", 0L, 120, 40_000, 4_000, 3, true), (keldon!.Name, keldon.Cost, keldon.MaxHolds, keldon.MaxFighters,
            keldon.MaxShields, keldon.TurnsPerWarp, keldon.TransWarp));
        Assert.Equal((1.8, 1.6), (keldon.OffensiveOdds, keldon.DefensiveOdds));
        Assert.Equal(ShipSpec.CapturedSource, keldon.Source);
        Assert.Null(CorpFleetPlanner.ParseScannedSheet("Keldon", ["Computer command [TL=00:00:00]:[20784] (?=Help)?"]));
        // The catalog reader still needs the cost: a sheet without one is not a shipyard hull.
        Assert.Null(CorpFleetPlanner.ParseSheet("Keldon", string.Join(" | ", scan)));
    }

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
    public void OnlyTheCeoIsGivenAFlagShip()
    {
        // Corp-a, 2026-12-26 18:14: the defender was refused the captured Negh'Var FlagShip and flew on in its Enterprise.
        ShipSpec negh = WithPageTwo()[0] with
        {
            Name = "Negh'Var FlagShip", Cost = 0, MaxHolds = 200, MaxFighters = 170_000, MaxShields = 12_000, TransWarp = true, OffensiveOdds = 2.0,
            ExperienceRequired = 0, Source = ShipSpec.CapturedSource
        };
        ShipSpec[] specs = [.. WithPageTwo(), negh];
        string[] parked = ["Negh'Var FlagShip", "Negh'Var FlagShip", "Negh'Var FlagShip", "Negh'Var FlagShip", "Negh'Var FlagShip"];

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet("learner-01", Corp, specs, false, null, 60_000_000, parked);

        Assert.Equal("Negh'Var FlagShip", plan["learner-01"].Ship);
        Assert.All(plan.Where(item => item.Key != "learner-01"), item => Assert.DoesNotContain("FlagShip", item.Value.Ship ?? string.Empty));
        Assert.Null(CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleDefender, specs, parked));
        Assert.Equal("Negh'Var FlagShip", CorpFleetPlanner.BestHangarHull(CorpFleetPlanner.RoleOps, specs, parked)?.Name);
    }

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
        // Colonizing is paused: the rest earn, in the 55,000-fighter Enterprise rather than the 500-fighter HoloShip, whose
        // full holds kept dying (user, 2026-11-30).
        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleEarner, "Enterprise StarShip", plan["learner-03"].Reason), plan["learner-03"]);
        Assert.Equal("Enterprise StarShip", plan["learner-05"].Ship);
    }

    private static List<ShipSpec> GameXWarships() =>
    [
        .. FirstPage().Where(spec => spec.Name != "Nova StarShip"),
        new("Nova StarShip", 1_326_000, 180, 75_000, 6_000, 4, true, 2.6, 32_768),
        new("Galaxy StarShip", 2_120_000, 240, 130_000, 10_000, 5, true, 2.9, 131_072)
    ];

    [Fact]
    public void AVeteranSoyuzPilotMovesUpToDefenderAndTheSoyuzPassesOn()
    {
        // Game X, 2026-11-30: VORTEXCLIMB (02, 145,746 experience) flew the Soyuz and Vorathion (05, 52,773) defended in a
        // Nova; 02's experience buys a Galaxy, far stronger than the Nova.
        List<ShipSpec> specs = GameXWarships();
        FleetMember[] corp =
        [
            new("learner-01", "Bofors Nova StarShip", 49_325),
            new("learner-02", "4 Dragons Ltd Soyuz Destroyer", 145_746),
            new("learner-03", "Martin Ind Colonial HoloShip", 6_387),
            new("learner-04", "AldenShrike Colonial HoloShip", 3_651),
            new("learner-05", "Talos Nova StarShip", 52_773)
        ];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, specs, colonizingNeeded: true, capturePilot: "learner-02", corpFunds: 15_000_000);
        Assert.Equal(CorpFleetPlanner.RoleColonizer, plan["learner-02"].Role);
        Assert.Equal("Galaxy StarShip", plan["learner-02"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-05"].Role);
        Assert.Equal("Soyuz Destroyer", plan["learner-05"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-03"].Role);

        // Mid-swap (02 in its Galaxy, the Soyuz parked, the record still naming 02) and after it: the roles hold.
        FleetMember[] parked = [.. corp.Where(member => member.Id != "learner-02"), new("learner-02", "MC Galaxy 02 Galaxy StarShip", 145_746)];
        IReadOnlyDictionary<string, FleetAssignment> midSwap = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", parked, specs, colonizingNeeded: true, capturePilot: "learner-02", corpFunds: 15_000_000);
        Assert.Equal(CorpFleetPlanner.RoleColonizer, midSwap["learner-02"].Role);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, midSwap["learner-05"].Role);
        FleetMember[] done = [.. parked.Where(member => member.Id != "learner-05"), new("learner-05", "Meridian Interdictor Soyuz Destroyer", 52_773)];
        IReadOnlyDictionary<string, FleetAssignment> after = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", done, specs, colonizingNeeded: true, capturePilot: "learner-05", corpFunds: 15_000_000);
        Assert.Equal(CorpFleetPlanner.RoleColonizer, after["learner-02"].Role);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, after["learner-05"].Role);
    }

    [Theory]
    [InlineData("learner-02")] // the defender keeps its post
    [InlineData("learner-03")] // and gets it back once the roles were swapped
    public void ADefenderInACapturedWarshipKeepsItOnceItIsNoLongerParked(string currentDefender)
    {
        // Corp-a, 2026-12-27 00:33: XenonVark (02) had boarded the captured Vor'Cha, so the yard no longer listed it.
        List<ShipSpec> specs =
        [
            .. GameXWarships(),
            new("Nebula StarShip", 1_770_000, 200, 100_000, 8_000, 5, true, 2.9, 65_536),
            new("Vor'Cha Attack Cruiser", 0, 175, 150_000, 10_000, 5, true, 3.3, 0) { Source = ShipSpec.CapturedSource }
        ];
        FleetMember[] corp =
        [
            new("learner-01", "Klingon Negh'Var FlagShip Ported=972 Kills=4", 57_768),
            new("learner-02", "Klingon Vor'Cha Attack Cruiser Ported=2871 Kills=2", 154_814),
            new("learner-03", "Murene Soyuz Destroyer Ported=212 Kills=1", 121_088)
        ];

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, specs, colonizingNeeded: false, capturePilot: "learner-03", corpFunds: 100_000_000,
            parkedHulls: ["Nebula StarShip", "Galaxy StarShip"], currentDefender: currentDefender, treasury: 100_000_000);

        Assert.Equal((CorpFleetPlanner.RoleDefender, "Vor'Cha Attack Cruiser"), (plan["learner-02"].Role, plan["learner-02"].Ship));
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-03"].Role);
        Assert.Contains("Soyuz", plan["learner-03"].Ship);
    }

    [Fact]
    public void ALowTreasuryNeverOrdersAMemberOutOfTheWarshipItFlies()
    {
        FleetMember[] corp =
        [
            new("learner-01", "Bofors Nova StarShip", 49_325),
            new("learner-02", "Murene Galaxy StarShip", 145_746),
            new("learner-03", "Martin Ind Colonial HoloShip", 9_883),
            new("learner-05", "4 Dragons Ltd Soyuz Destroyer", 60_128)
        ];
        // 2026-11-30 04:30: the treasury had fallen to 1,704,887.
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, GameXWarships(), colonizingNeeded: false, capturePilot: "learner-05", corpFunds: 1_704_887);
        Assert.Equal("Galaxy StarShip", plan["learner-02"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["learner-02"].Role);
        Assert.Equal("Nova StarShip", plan["learner-01"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-05"].Role);
        // No new warship is bought on it: an earner is not ordered into one.
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-03"].Role);

        // Already moved into a HoloShip, with the Galaxy parked: it is ordered back into the Galaxy, which costs nothing.
        FleetMember[] moved = [.. corp.Where(member => member.Id != "learner-02"), new("learner-02", "MC Colonial 02 Colonial HoloShip", 145_746)];
        IReadOnlyDictionary<string, FleetAssignment> back = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", moved, GameXWarships(), colonizingNeeded: false, capturePilot: "learner-05", corpFunds: 1_704_887,
            parkedHulls: ["Galaxy StarShip"]);
        Assert.Equal("Galaxy StarShip", back["learner-02"].Ship);
        Assert.Equal(CorpFleetPlanner.RoleDefender, back["learner-02"].Role);
        IReadOnlyDictionary<string, FleetAssignment> none = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", moved, GameXWarships(), colonizingNeeded: false, capturePilot: "learner-05", corpFunds: 1_704_887);
        Assert.Equal(CorpFleetPlanner.RoleEarner, none["learner-02"].Role); // none parked and none affordable
    }

    [Fact]
    public void AnEscapePodIsOrderedAHullTheTreasuryCanPayFor()
    {
        List<ShipSpec> specs = GameXWarships();
        specs.Add(new ShipSpec("Intrepid GunStar", 1_145_000, 100, 25_000, 4_000, 2, true, 1.9, 0));
        FleetMember[] corp =
        [
            new("learner-01", "Bofors Nova StarShip", 49_325),
            new("learner-03", "Markham Space Tech *** Escape Pod ***", 9_745, Commissioned: false)
        ];
        IReadOnlyDictionary<string, FleetAssignment> poor = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, specs, colonizingNeeded: false, capturePilot: null, corpFunds: 1_116_113);
        Assert.Equal("Constellation StarShip", poor["learner-03"].Ship); // 151,000, not the 1,145,000 Intrepid
        IReadOnlyDictionary<string, FleetAssignment> rich = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, specs, colonizingNeeded: false, capturePilot: null, corpFunds: 12_000_000);
        Assert.Equal("Intrepid GunStar", rich["learner-03"].Ship);
    }

    [Fact]
    public void ASoyuzPilotWithoutAClearlyStrongerWarshipKeepsTheSoyuz()
    {
        FleetMember[] corp =
        [
            new("learner-01", "Bofors Nova StarShip", 49_325),
            new("learner-02", "4 Dragons Ltd Soyuz Destroyer", 60_000), // a Nova at best: no stronger than the Soyuz
            new("learner-05", "Talos Nova StarShip", 52_773)
        ];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, GameXWarships(), colonizingNeeded: false, capturePilot: "learner-02", corpFunds: 15_000_000);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["learner-02"].Role);
        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["learner-05"].Role);
    }

    [Fact]
    public void TheMemberAlreadyFlyingTheWarshipKeepsTheDefenderRole()
    {
        // learner-03 already flies the Galaxy; learner-02 has more experience but would need a new ship.
        FleetMember[] corp = [.. Corp.Where(member => member.Id != "learner-03"), new("learner-03", "Bofors Galaxy StarShip", 101_000)];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", corp, WithPageTwo(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 35_000_000);

        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["learner-03"].Role);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-02"].Role);
    }

    [Fact]
    public void WarshipOrdersWaitForTheSecondCatalogPage()
    {
        // With page 1 only, the big hulls are unknown: no warship orders, no defender, everyone else earns.
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "learner-01", Corp, FirstPage(), colonizingNeeded: false, capturePilot: "learner-04", corpFunds: 35_000_000);

        Assert.Equal(new FleetAssignment(CorpFleetPlanner.RoleOps, null, plan["learner-01"].Reason), plan["learner-01"]);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["learner-02"].Role);
        Assert.Equal("Enterprise StarShip", plan["learner-02"].Ship);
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
        // Members in HoloShips are ordered into the armed Enterprise.
        Assert.Equal((CorpFleetPlanner.RoleEarner, "Enterprise StarShip"), (plan["learner-03"].Role, plan["learner-03"].Ship));
        Assert.Equal("Enterprise StarShip", plan["learner-05"].Ship);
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

        // More holds than any StarDock hull, but it cannot be bought: the earner is still ordered into the armed Enterprise.
        Assert.Equal("Enterprise StarShip", CorpFleetPlanner.BestTradeHull(10_000, [.. FirstPage(), breen])?.Name);
        // Not commissioned: the Federation will not sell it the Enterprise (03, 2026-11-30 06:00).
        Assert.Equal("Constellation StarShip", CorpFleetPlanner.BestTradeHull(10_000, FirstPage(), commissioned: false)?.Name);
        // Below the Enterprise's experience the armed choice is the Constellation (30,000 fighters).
        Assert.Equal("Constellation StarShip", CorpFleetPlanner.BestTradeHull(1_000, FirstPage())?.Name);

        // Posts from before the odds were shared still read, as catalog hulls with 1:1 defence.
        ShipSpec old = Assert.Single(CorpFleetPlanner.ParseSpecPost("Nova StarShip;1326000;180;75000;6000;4;1;2.6;0"));
        Assert.Equal((1.0, ShipSpec.CatalogSource), (old.DefensiveOdds, old.Source));
        Assert.Equal(32_768, old.ExperienceRequired); // its sheet prints none, the yard asks for it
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
        Assert.Equal("MC Colonial 04", AutonomousTestWorker.FleetShipName("Colonial HoloShip", "learner-e109e0-04"));
        Assert.Equal("MC Defiant 01", AutonomousTestWorker.FleetShipName("Defiant FlagShip", "learner-e109e0-01"));
        Assert.Equal("MC NovaB 01", AutonomousTestWorker.FleetShipName("Nova StarShip", "learner-e109e0-01", "MC Nova 01"));
        Assert.Equal(15, AutonomousTestWorker.FleetShipName("Constellation", "x-01", AutonomousTestWorker.FleetShipName("Constellation", "x-01")).Length);
        // Each member's Nova gets its own name, within the 15 characters a ship list shows.
        Assert.NotEqual(AutonomousTestWorker.FleetShipName("Nova StarShip", "learner-e109e0-03"),
            AutonomousTestWorker.FleetShipName("Nova StarShip", "learner-e109e0-05"));
        Assert.True(AutonomousTestWorker.FleetShipName("Interdictor Cruiser", "learner-e109e0-05").Length <= 15);
    }

    [Fact]
    public void AFreshCorpTradesInTheFastestEarnerItCanAfford()
    {
        // The hulls of the 2026-12-17 server: the Constellation (100 holds, 3 turns) was ordered for every earner.
        ShipSpec Hull(string name, long cost, int holds, int fighters, int shields, int turns, bool transWarp) =>
            new(name, cost, holds, fighters, shields, turns, transWarp, 1.0, 0, 1.0, ShipSpec.CatalogSource, false);
        ShipSpec[] specs =
        [
            Hull("Constellation StarShip", 151_000, 100, 30_000, 2_000, 3, true),
            Hull("Daedalus GunStar", 96_500, 100, 13_000, 4_000, 2, true),
            Hull("Oberth Courier", 117_000, 180, 15_000, 1_500, 4, false),
            Hull("Yorkshire Freighter", 72_000, 150, 4_000, 8_000, 3, false),
            Hull("Colonial HoloShip", 71_000, 250, 500, 1_000, 5, false),
        ];

        Assert.Equal("Daedalus GunStar",
            CorpFleetPlanner.BestTradeHull(0, specs, budget: CorpFleetPlanner.TradeHullFloorBudget)?.Name);
    }

    [Theory]
    [InlineData(100_000, null, false, false)]
    [InlineData(100_000, null, true, true)]
    [InlineData(100_000, 400_000L, false, true)]
    [InlineData(500_000, 0L, false, true)]
    public void AHullOrderWaitsUntilItCanBePaidFor(long credits, long? savings, bool hasHome, bool progresses) =>
        Assert.Equal(progresses, AutonomousTestWorker.OrderCanProgress(credits, 496_500, savings, hasHome));

    [Theory]
    [InlineData("Peregrine Courier", false, true)]
    [InlineData("Peregrine Courier", true, false)]
    [InlineData("Sydney Shuttle", true, true)]
    [InlineData("", false, false)]
    public void WithNoHomeTheOldHullIsTradedIn(string hull, bool hasHome, bool tradesIn) =>
        Assert.Equal(tradesIn, AutonomousTestWorker.TradesInForOrder(hull, hasHome));

    [Theory]
    [InlineData("Enterprise StarShip")]
    [InlineData("Imperial StarShip")]
    [InlineData("Nova StarShip")]
    public void TheseHullsNeedAFederationCommission(string hull) => Assert.True(CorpFleetPlanner.RequiresCommission(hull));

    [Fact]
    public void AHullTheFederationRefusedIsLearnedAsCommissionOnly()
    {
        // Game Y, 2026-12-18: 03 was refused the Nebula StarShip after the CEO had ordered it and a treasury draw paid for it.
        Assert.False(CorpFleetPlanner.RequiresCommission("Learned Test Hull"));
        Assert.True(CorpFleetPlanner.RequiresCommission("Nebula StarShip")); // known from the start, in every new game
        Assert.False(CorpFleetPlanner.RequiresCommission("Saber BattleShip"));
        CorpFleetPlanner.LearnCommissionHull("Learned Test Hull");
        Assert.True(CorpFleetPlanner.RequiresCommission("learned test hull"));
    }

    private static ShipSpec[] EarlyCatalog()
    {
        ShipSpec Hull(string name, long cost, int holds, int fighters, int shields, int turns, bool transWarp) =>
            new(name, cost, holds, fighters, shields, turns, transWarp, 1.0, 0, 1.0, ShipSpec.CatalogSource, false);
        // The research counts as complete only past the first catalog page: pad it with hulls nobody can afford.
        IEnumerable<ShipSpec> filler = Enumerable.Range(1, CorpFleetPlanner.FirstPageHulls)
            .Select(index => Hull($"Filler Hull {index}", 90_000_000, 10, 100, 100, 9, false));
        return
        [
            ..filler,
            Hull("Peregrine Courier", 56_000, 125, 5_000, 1_000, 3, false),
            Hull("Daedalus GunStar", 96_500, 100, 13_000, 4_000, 2, true),
            Hull("Merced FlagShip", 235_000, 90, 35_000, 1_750, 3, true),
            Hull("Defiant FlagShip", 2_330_000, 175, 65_000, 4_500, 4, true),
            Hull("Enterprise StarShip", 329_000, 160, 55_000, 2_500, 4, true) with { ExperienceRequired = 4_096 },
        ];
    }

    [Fact]
    public void TheCeoOrdersTheMercedFlagshipItCanPayForBeforeAnyTreasuryExists()
    {
        ShipSpec[] specs = EarlyCatalog();
        FleetMember[] members =
        [
            new("ceo", "Peregrine Courier", 0),
            new("m2", "Peregrine Courier", 0),
            new("m3", "Peregrine Courier", 0),
        ];

        var withCash = CorpFleetPlanner.PlanCorpFleet("ceo", members, specs, false, null, 0, ceoCredits: 600_000);
        var broke = CorpFleetPlanner.PlanCorpFleet("ceo", members, specs, false, null, 0, ceoCredits: 100_000);

        Assert.Equal("Merced FlagShip", withCash["ceo"].Ship);
        Assert.Null(broke["ceo"].Ship);
    }

    [Fact]
    public void AColonizerIsNamedEarlyFromTheEarnersAndTheCeoKeepsItsCash()
    {
        ShipSpec[] specs = EarlyCatalog();
        FleetMember[] members =
        [
            new("ceo", "Peregrine Courier", 0),
            new("m2", "Peregrine Courier", 0),
            new("m3", "Daedalus GunStar", 0),
        ];

        var plan = CorpFleetPlanner.PlanCorpFleet("ceo", members, specs, true, null, 0);

        // Both earners end up in the Daedalus (TransWarp, 100 holds); one of them colonizes.
        Assert.Equal(CorpFleetPlanner.RoleColonizer, plan["m2"].Role);
        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["m3"].Role);
        Assert.Equal(1, plan.Values.Count(assignment => assignment.Role == CorpFleetPlanner.RoleColonizer));
        Assert.Equal(CorpFleetPlanner.RoleOps, plan["ceo"].Role);
    }
}
