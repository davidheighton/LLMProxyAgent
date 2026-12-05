using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpFleetCleanupTests
{
    // The CEO's transporter listing at 2026-11-28 23:16 (home 20784).
    private static readonly string[] Listing =
    [
        "Ship  Sect Name                  Fighters Shields Hops Type",
        "-----------------------------------------------------------------------------",
        "   2 20784 VORTEXCLIMB     Corp        0      3T   11  Enterprise StarShip    ",
        "   3 20784 Galileo         Corp        0      3T   11  Enterprise StarShip    ",
        "   4 20784 Galileo         Corp        0       0   11  Colonial HoloShip      ",
        "   5 20784 Galileo         Corp      55T      3T   11  Enterprise StarShip    ",
        "   6 20784 Galileo         Corp        0      1T   11  Enterprise StarShip    ",
        "   7 20784 Negh'Dor        Corp      475       0   11  B'rel Bird of Prey     ",
        "   8 20784 Galileo         Corp        0      3T   11  Enterprise StarShip    ",
        "  10 20784 Galileo         Corp        1      30   11  *** Escape Pod ***     ",
        "  11 20784 Galileo         Corp        1      30   11  *** Escape Pod ***     ",
        "  12 20784 Meridian Nebula Corp     100T      8T   11  Nebula StarShip        ",
        "  13 20784 Revilok         Corp        0       0   11  Hideki                 ",
        "  17 20784 Meridian Defian Corp       2T     409   11  Defiant FlagShip       ",
        "  18 20784 Meridian Spare  Corp        0       0   11  Colonial HoloShip      ",
        "  19 20784 Meridian Defian Corp      60T      4T   11  Defiant FlagShip       ",
        "  21 20784 MC Colonial 03  Corp      500      1T   11  Colonial HoloShip      ",
        "  22 20343 MC Spare 2      Corp      462      1T   11  Colonial HoloShip      ",
        "  23 20784 Meridian Coloni Corp      500      1T   11  Colonial HoloShip      ",
        "  24 20784 Meridian Nebula Corp        0      8T   11  Nebula StarShip        ",
        "  25 20784 Meridian Nova   Corp        0      6T   11  Nova StarShip          ",
        "  26 20784 Meridian Coloni Corp        0      1T   11  Colonial HoloShip      ",
        "  30 20784 E'Joh           Corp      172       0   11  B'rel Bird of Prey     ",
        "  32 20784 Kreal           Corp        9       0   11  Freighter              ",
        "  33 20784 Fire Goddess    Corp        0       0   11  Defiant Escort"
    ];

    [Fact]
    public void ParsesShipNumbersShieldsAndTypes()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(Listing);
        Assert.Equal(23, fleet.Count);
        FleetShip pod = fleet.Single(ship => ship.Number == 10);
        Assert.Equal("Escape Pod", pod.Type);
        FleetShip lander = fleet.Single(ship => ship.Number == 5);
        Assert.Equal((55_000, 3_000), (lander.Fighters, lander.Shields));
        Assert.Equal(409, fleet.Single(ship => ship.Number == 17).Shields);
    }

    [Fact]
    public void SellsPodsSmallHullsAndTheWeakestEnterprises()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(Listing);
        int[] sold = CorpFleetCleanup.ToSell(fleet, 20784).Select(ship => ship.Number).Order().ToArray();
        // Pods 10, 11; B'rel 7, 30; Hideki 13; Freighter 32; Defiant Escort 33; Enterprises: keep 5 (3T, 55T fighters)
        // and 2 (3T), sell 6 (1T), 3 and 8.
        Assert.Equal([3, 6, 7, 8, 10, 11, 13, 30, 32, 33], sold);
    }

    [Fact]
    public void PlansSalesFirstThenUniqueNamesAndBackupHomesForDuplicateWarships()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(Listing);
        IReadOnlyList<FleetJob> jobs = CorpFleetCleanup.Plan(fleet, 20784, [22199, 22367, 17356], ["MC Nova 01", "MC Nova 05"]);

        Assert.Equal(FleetJobKind.Sell, jobs[0].Kind);
        Assert.True(CorpFleetCleanup.IsPod(fleet.Single(ship => ship.Number == jobs[0].Number)));
        Assert.Equal(10, jobs.Count(job => job.Kind == FleetJobKind.Sell));

        FleetJob[] renames = jobs.Where(job => job.Kind == FleetJobKind.Rename).ToArray();
        // Galileo HoloShip 4, the two Meridian Coloni, two Meridian Nebula, two Meridian Defian, Enterprise 5 (Galileo)
        // and Enterprise 2 (VORTEXCLIMB, not a corp name).
        Assert.Equal([2, 4, 5, 12, 17, 19, 23, 24, 26], renames.Select(job => job.Number).Order().ToArray());
        Assert.All(renames, job => Assert.True(job.NewName!.Length <= 15));
        Assert.Equal(renames.Length, renames.Select(job => job.NewName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(renames, job => job.NewName == "MC Spare 2"); // taken by the ship in 20343
        Assert.Equal("MC Lander 1", renames.Single(job => job.Number == 2).NewName);

        // The empty Nebula and the 2T FlagShip go to separate backup homes; the stronger ones stay home.
        Assert.Equal(20784, renames.Single(job => job.Number == 12).Destination);
        Assert.Equal(20784, renames.Single(job => job.Number == 19).Destination);
        int nebula = renames.Single(job => job.Number == 24).Destination;
        int flagship = renames.Single(job => job.Number == 17).Destination;
        Assert.NotEqual(20784, nebula);
        Assert.NotEqual(20784, flagship);
        Assert.NotEqual(nebula, flagship);
    }

    [Fact]
    public void LeavesWellNamedUniqueShipsAlone()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(
        [
            "  21 20784 MC Colonial 03  Corp      500      1T   11  Colonial HoloShip",
            "  18 20784 Meridian Spare  Corp        0       0   11  Colonial HoloShip",
            "  25 20784 Meridian Nova   Corp        0      6T   11  Nova StarShip"
        ]);
        Assert.Empty(CorpFleetCleanup.Plan(fleet, 20784, [22199], []));
    }

    [Fact]
    public void NamesSayWhatTheShipIsFor()
    {
        var taken = new HashSet<string>(["MC Spare 1", "MC Spare 2"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal("MC Spare 3", CorpFleetCleanup.NewName(new FleetShip(4, 1, "Galileo", 0, 0, 0, "Colonial HoloShip"), taken));
        Assert.Equal("MC Defiant R1", CorpFleetCleanup.NewName(new FleetShip(17, 1, "x", 0, 0, 0, "Defiant FlagShip"), taken));
        Assert.Equal("MC Lander 1", CorpFleetCleanup.NewName(new FleetShip(2, 1, "x", 0, 0, 0, "Enterprise StarShip"), taken));
    }

    [Fact]
    public void BeamsToOurFighterWithTheFewestSafeHopsToTheShip()
    {
        // Home itself is 9 safe hops away; a toll fighter next door to the ship is 1 hop from it but 12 beam hops from home.
        var picked = AutonomousTestWorker.PickBeamTarget([(20784, 9, 0), (20342, 1, 12), (19000, 1, 15), (5000, 0, 60)]);
        Assert.Equal((20342, 1, 12), picked);
        Assert.Null(AutonomousTestWorker.PickBeamTarget([(5000, 0, 60)])); // beyond any range worth buying
    }

    [Fact]
    public void NamesUseTheHullNotItsMaker()
    {
        Assert.Equal("MC Nova 01", AutonomousTestWorker.FleetShipName("Mammongam Nova StarShip Ported=559 Kills=2", "learner-e109e0-01"));
        Assert.Equal("MC Colonial 03", AutonomousTestWorker.FleetShipName("Colonial HoloShip", "learner-e109e0-03"));
        Assert.Equal("Hideki", CorpFleetCleanup.HullWord("Hideki"));
        Assert.True(AutonomousTestWorker.RegistrarUnstaffed(["You can't seem to find anyone to talk to."]));
    }

    [Fact]
    public void BeamBudgetCoversEveryHopOfRange()
    {
        Assert.Equal(750_000, AutonomousTestWorker.BeamUpgradeBudget(15)); // 1 hop to 15 hops needs at most 15 upgrades
        Assert.Equal(0, AutonomousTestWorker.BeamUpgradeBudget(0));
    }

    [Fact]
    public void FindsOurOwnShipAfterBoardingAParkedOne()
    {
        // 2026-11-29 04:24 at StarDock: the transporter listed from our Nova, beamed us into Enterprise #2, then listed
        // again from the Enterprise - where our Nova shows as #28.
        string[] beamed =
        [
            "   2 23005 VORTEXCLIMB     Corp        0      3T    0  Enterprise StarShip",
            "  25 20784 Meridian Nova   Corp        0      6T   11  Nova StarShip",
            "Security code accepted, engaging transporter control.",
            "  25 20784 Meridian Nova   Corp        0      6T   11  Nova StarShip",
            "  28 23005 Meridian Nova   Corp      75T      6T    0  Nova StarShip"
        ];
        var before = CorpFleetCleanup.Parse(CorpFleetCleanup.BeforeBeam(beamed)).Select(ship => ship.Number).ToHashSet();
        Assert.DoesNotContain(28, before);
        IReadOnlyList<FleetShip> aboard = CorpFleetCleanup.Parse(beamed.Skip(3));
        Assert.Equal(28, CorpFleetCleanup.OwnShipNextToUs(aboard, 2));
        Assert.Equal(28, CorpFleetCleanup.ParkedFlagship(aboard, "Nova StarShip", 20_000)!.Number);
    }

    [Fact]
    public void ADialogTimeoutIsNotARename()
    {
        Assert.False(CorpFleetCleanup.RenameConfirmed(["Ship registration (MC Lander 1) did not finish within 25 seconds."], "MC Lander 1"));
        // 2026-11-29 05:22: '"Still interested?" Yes / MC Spare 1 / You have 497,323 credits.' (10,000 paid).
        Assert.True(CorpFleetCleanup.RenameConfirmed(["\"Still interested?\" Yes", "MC Spare 1", "You have 497,323 credits."], "MC Spare 1"));
        Assert.False(CorpFleetCleanup.RenameConfirmed(["You can't seem to find anyone to talk to."], "MC Spare 1"));
        Assert.Equal([22199], CorpFleetCleanup.FarmSectors("Planet #380 'Farm 22199-2' (Class K): <Enter Citadel>").ToArray());
    }

    [Fact]
    public void HullsWeCannotCaptainAreMovedButNotRenamed()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(Listing);
        IReadOnlyList<FleetJob> jobs = CorpFleetCleanup.Plan(fleet, 20784, [22199, 22367], [], null,
            ship => !ship.Type.Contains("Nebula", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(jobs, job => job.Kind == FleetJobKind.Rename && job.Type.Contains("Nebula"));
        Assert.Contains(jobs, job => job.Kind == FleetJobKind.Move && job.Number == 24);
    }

    [Fact]
    public void EachDuplicateWarshipGetsItsOwnBackupHome()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(
        [
            "  24 22199 Meridian Nebula Corp        0      8T    2  Nebula StarShip",
            "  12 20784 Meridian Nebula Corp     100T      8T    0  Nebula StarShip",
            "  17 20784 MC Defiant R1   Corp       2T     409    0  Defiant FlagShip",
            "  19 20784 Meridian Defian Corp      60T      4T    0  Defiant FlagShip"
        ]);
        FleetJob move = Assert.Single(CorpFleetCleanup.Plan(fleet, 20784, [22199, 22367], ["Meridian Defian"]),
            job => job.Kind == FleetJobKind.Move);
        Assert.Equal(17, move.Number);
        Assert.Equal(22367, move.Destination); // 22199 already holds the spare Nebula
    }

    [Fact]
    public void ASecondWarshipInABackupHomeMovesOn()
    {
        IReadOnlyList<FleetShip> fleet = CorpFleetCleanup.Parse(
        [
            "  24 22199 Meridian Nebula Corp        0      8T    2  Nebula StarShip",
            "  17 22199 MC Defiant R1   Corp       2T     409    2  Defiant FlagShip"
        ]);
        FleetJob move = Assert.Single(CorpFleetCleanup.Plan(fleet, 20784, [22199, 22367], []));
        Assert.Equal((FleetJobKind.Move, 24, 22199, 22367), (move.Kind, move.Number, move.Origin, move.Destination));
    }

    [Fact]
    public void EntersAlienTerritoryOnlyWhenHeavilyOutnumberingTheDefenders()
    {
        // The CEO's holo scan from 20299 (2026-11-29 03:01).
        string[] scan =
        [
            "Sector  : 20343 in uncharted space.",
            "Ports   : Sagger Primus, Class 5 (SBS)",
            "Ships   : MC Spare 2 [Owned by] Meridian Collective [1], w/ 462 ftrs,",
            "           (Talos Colonial HoloShip)",
            "Fighters: 2,000 (The Dominion) [Offensive]",
            "NavHaz  : 1% (Space Debris/Asteroids)",
            "Sector  : 26053 in uncharted space."
        ];
        var defense = CorpFleetCleanup.SectorDefense(scan, 20343);
        Assert.Equal((true, 2_000, false), defense);
        Assert.True(CorpFleetCleanup.HeavilyOutnumbers(75_000, defense));
        Assert.False(CorpFleetCleanup.HeavilyOutnumbers(15_000, defense)); // below the 20,000-fighter entry minimum
        // The Galaxy fetching the captured Warbird from 19614 (2026-12-05 01:31): 111,143 against 23,387 Ferengi is enough,
        // 80,000 (3.4 to 1) is not.
        Assert.True(CorpFleetCleanup.HeavilyOutnumbers(111_143, (true, 23_387, false)));
        Assert.False(CorpFleetCleanup.HeavilyOutnumbers(80_000, (true, 23_387, false)));
        Assert.False(CorpFleetCleanup.HeavilyOutnumbers(75_000, (true, 2_000, true))); // never into mines
        Assert.False(CorpFleetCleanup.HeavilyOutnumbers(75_000, CorpFleetCleanup.SectorDefense(scan, 17468))); // not scanned
    }

    [Fact]
    public void ABigAlienHullWithUnknownOddsNeedsThreeTimesItsFighters()
    {
        // 2026-11-29 12:18: 128,000 against a Breen Interdictor Warship's 77,512 at the learned 1.1 rate - the Soyuz was lost.
        Assert.False(AutonomousTestWorker.HuntOddsAcceptable(128_000, 77_512, (1.1, false)));
        Assert.True(AutonomousTestWorker.HuntOddsAcceptable(240_000, 77_512, (1.1, false)));
        // Small hulls and hulls whose odds are known keep the loss math.
        Assert.True(AutonomousTestWorker.HuntOddsAcceptable(40_000, 15_000, (1.1, false)));
        Assert.True(AutonomousTestWorker.HuntOddsAcceptable(128_000, 77_512, (0.8, true)));
    }

    [Fact]
    public void SellsAllButOneSpareOfEachSurplusHullType()
    {
        FleetShip[] fleet =
        [
            new(1, 20784, "MC Cargo 01", 200, 500, 0, "Cargo Vessel"),
            new(2, 20784, "Letrek'R'atiun", 8_000, 500, 0, "Cargo Vessel"),
            new(3, 20784, "Tenir'Z'antium", 0, 100, 0, "Cargo Vessel"),
            new(4, 22199, "Omed'K'saflicim", 0, 0, 2, "Cargo Vessel"),
            new(5, 20784, "Kranaire", 105_000, 2_000, 0, "Cardassian Keldon"),
        ];
        Assert.Empty(CorpFleetCleanup.ToSell(fleet, 20784));
        // The best-armed Cargo Vessel stays as a spare; the one parked at a backup home and the Keldon are not touched.
        Assert.Equal([1, 3], CorpFleetCleanup.ToSell(fleet, 20784, ["Cargo Vessel"]).Select(ship => ship.Number).Order().ToArray());
        Assert.Equal([1, 3], CorpFleetCleanup.Plan(fleet, 20784, [], [], null, null, ["cargo vessel"])
            .Where(job => job.Kind == FleetJobKind.Sell).Select(job => job.Number).Order().ToArray());
    }
}
