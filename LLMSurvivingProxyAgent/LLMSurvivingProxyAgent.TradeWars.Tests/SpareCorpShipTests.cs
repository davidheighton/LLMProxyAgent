using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class SpareCorpShipTests
{
    [Theory]
    // Observed 2026-11-26: the Soyuz pilot's replacement hull while its Enterprise sat parked at home.
    [InlineData("Antarian Colonial HoloShip", true)]
    [InlineData("Markham Space Tech *** Escape Pod ***", true)]
    [InlineData("Constellation StarShip", true)]
    // The corp's capital ships are real ships, not stopgaps.
    [InlineData("Federation Enterprise StarShip", false)]
    [InlineData("Imperial StarShip", false)]
    [InlineData("Sovremenny Soyuz Destroyer", false)]
    public void TreatsOnlyNonCapitalHullsAsStopgaps(string shipType, bool stopgap)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(1617, 110, 0, new Ship("Galileo", "Learner", shipType, 1617, 1, now), now);

        Assert.Equal(stopgap, AutonomousTestWorker.IsStopgapHull(snapshot));
    }

    [Fact]
    public void FindsTheFlagShipSectorInTheTransporterScanByNameAndType()
    {
        // Observed 2026-11-26: a HoloShip and an Enterprise were both named "Galileo"; the Enterprise was in 1617.
        string[] scan =
        [
            "Ship  Sect Name                  Fighters Shields Hops Type",
            "-----------------------------------------------------------------------------",
            "   2 23005 VORTEXCLIMB     Corp      55T      3T   11  Enterprise StarShip    ",
            "   4 20784 Galileo         Corp        0       0    0  Colonial HoloShip      ",
            "   5  1617 Galileo         Corp      55T      3T   12  Enterprise StarShip    ",
            "   7 13189 Negh'Dor        Corp      475       0   14  B'rel Bird of Prey     "
        ];

        Assert.Equal(1617, AutonomousTestWorker.FindOwnedShipSector(scan, "Galileo", "Enterprise"));
        Assert.Equal(20784, AutonomousTestWorker.FindOwnedShipSector(scan, "Galileo", "HoloShip"));
        Assert.Null(AutonomousTestWorker.FindOwnedShipSector(scan, "Missing", "Enterprise"));
    }

    [Fact]
    public void TheShipYardReadsEveryUnmannedCorpShipAndWhereItIs()
    {
        // Transporter rows observed 2026-11-27 10:09 (names cut to a 15-character column).
        string[] scan =
        [
            "Choose which ship to beam to (Q=Quit)",
            "   17 20784 Meridian Defian Corp       2T     409   11  Defiant FlagShip",
            "   18 23005 Meridian Spare  Corp        0       0    0  Colonial HoloShip",
            "   20 23005 Meridian Coloni Corp      500      1T    0  Colonial HoloShip",
            "   22 20784 MC Spare 2      Corp      500      1T   11  Colonial HoloShip",
            "    7 13189 Negh'Dor        Corp      475       0   14  B'rel Bird of Prey"
        ];

        var ships = AutonomousTestWorker.ParseShipYardScan(scan);

        Assert.Equal(5, ships.Count);
        Assert.Equal(("Meridian Spare", 23005, 0, "Colonial HoloShip", 0), ships[1]);
        Assert.Equal(("Meridian Coloni", 23005, 0, "Colonial HoloShip", 500), ships[2]);
        Assert.Equal(("MC Spare 2", 20784, 11, "Colonial HoloShip", 500), ships[3]);
        Assert.Equal(("Negh'Dor", 13189, 14, "B'rel Bird of Prey", 475), ships[4]);
        Assert.Equal(2_000, ships[0].Fighters); // "2T" is two thousand
    }

    [Fact]
    public void DefenseTargetsScaleWithTheCorpsCredits()
    {
        // ~99M credits (88.8M treasury + 10M aboard): half of it as fighters at ~200 each is ~247,000 fighters,
        // split 60% over three planets, 25% in the home sector, 15% at the gate.
        var (perPlanet, homeSector, gate) = AutonomousTestWorker.DefenseTargets(98_800_000, 3);
        Assert.Equal(49_400, perPlanet);
        Assert.Equal(61_750, homeSector);
        Assert.Equal(37_050, gate);

        // A poor corp keeps the existing minimums (10,000 on the treasury planet and in the home sector).
        var (poorPlanet, poorSector, poorGate) = AutonomousTestWorker.DefenseTargets(1_000_000, 3);
        Assert.Equal(10_000, poorPlanet);
        Assert.Equal(10_000, poorSector);
        Assert.Equal(375, poorGate);
    }

    [Fact]
    public void TheCeoAssignsOpsHuntersAColonizerAndEarners()
    {
        var ships = new Dictionary<string, string>
        {
            ["learner-01"] = "4 Dragons Ltd Enterprise StarShip",
            ["learner-02"] = "Yokotosaki Soyuz Destroyer",
            ["learner-03"] = "Antarian Enterprise StarShip",
            ["learner-04"] = "Martin Ind Soyuz Destroyer",
            ["learner-05"] = "Antarian Enterprise StarShip"
        };

        IReadOnlyDictionary<string, string> roles = AutonomousTestWorker.AssignCorpRoles("learner-01", ships, colonizingNeeded: true);
        Assert.Equal(AutonomousTestWorker.RoleOps, roles["learner-01"]);
        Assert.Equal(AutonomousTestWorker.RoleHunter, roles["learner-02"]);
        Assert.Equal(AutonomousTestWorker.RoleColonizer, roles["learner-03"]);
        Assert.Equal(AutonomousTestWorker.RoleHunter, roles["learner-04"]);
        Assert.Equal(AutonomousTestWorker.RoleEarner, roles["learner-05"]);

        // The serving colonizer keeps the role even when another Enterprise sorts first.
        IReadOnlyDictionary<string, string> kept = AutonomousTestWorker.AssignCorpRoles("learner-01", ships, colonizingNeeded: true, currentColonizer: "learner-05");
        Assert.Equal(AutonomousTestWorker.RoleColonizer, kept["learner-05"]);
        Assert.Equal(AutonomousTestWorker.RoleEarner, kept["learner-03"]);

        // ...but not once it flies a ship that cannot colonize.
        var lost = new Dictionary<string, string>(ships) { ["learner-05"] = "Markham Space Tech *** Escape Pod ***" };
        Assert.Equal(AutonomousTestWorker.RoleColonizer, AutonomousTestWorker.AssignCorpRoles("learner-01", lost, colonizingNeeded: true, currentColonizer: "learner-05")["learner-03"]);

        // Planets full: no colonizer, everyone else earns.
        IReadOnlyDictionary<string, string> full = AutonomousTestWorker.AssignCorpRoles("learner-01", ships, colonizingNeeded: false);
        Assert.Equal(AutonomousTestWorker.RoleEarner, full["learner-03"]);
    }

    [Fact]
    public void TheCeoMovesFarmColonistsIntoFuelOreUntilHomeMakesEnough()
    {
        // Observed 2026-11-26 on Farm 5 (Mountainous): every colonist in Organics, none in Fuel Ore at 1 per unit.
        var farm5 = new PlanetReport(11, 20784, "Farm 5", 'L', "Mountainous",
        [
            new PlanetProductionRow(PlanetProduct.FuelOre, 0, 1, 100, 200_000, 0),
            new PlanetProductionRow(PlanetProduct.Organics, 9_524, 2, 5_629, 200_000, 4_762),
            new PlanetProductionRow(PlanetProduct.Equipment, 0, 10, 0, 100_000, 0)
        ]);

        Assert.Equal((PlanetProduct.Organics, 2_000), AutonomousTestWorker.PlanFuelColonists(farm5, homeFuelPerDay: 0));
        Assert.Equal((PlanetProduct.Organics, 500), AutonomousTestWorker.PlanFuelColonists(farm5, homeFuelPerDay: 1_500));
        Assert.Null(AutonomousTestWorker.PlanFuelColonists(farm5, homeFuelPerDay: 2_000));

        // A planet that makes fuel poorly (Equipment-type rates) is left alone.
        var poor = new PlanetReport(9, 20784, "Farm 2", 'M', "Earth Type",
        [
            new PlanetProductionRow(PlanetProduct.FuelOre, 0, 7, 75, 100_000, 0),
            new PlanetProductionRow(PlanetProduct.Equipment, 9_530, 5, 1_385, 100_000, 1_906)
        ]);
        Assert.Null(AutonomousTestWorker.PlanFuelColonists(poor, homeFuelPerDay: 0));
    }

    [Fact]
    public void AFarmIsFullOnlyWhenItsCheapestGroupOutgrowsProduction()
    {
        // Observed 2026-11-26 21:59: Farm 3 still taking Fuel Ore colonists (16,781k at 1 per unit, 16,781 a day)
        // when Mass Colonise stopped - it had burned the farm's Fuel Ore down to 15, it was not full.
        var farm3 = new PlanetReport(10, 20784, "Farm 3", 'L', "Mountainous",
        [
            new PlanetProductionRow(PlanetProduct.FuelOre, 16_781, 1, 15, 200_000, 16_781),
            new PlanetProductionRow(PlanetProduct.Organics, 0, 2, 0, 200_000, 0),
            new PlanetProductionRow(PlanetProduct.Equipment, 0, 10, 0, 100_000, 0)
        ]);
        Assert.False(AutonomousTestWorker.IsAtProductiveLimit(farm3));

        // Observed 2026-11-27 02:18: Farm 3's Fuel Ore group outgrew production (20,194k for 19,806 a day), but its
        // Organics group is empty - it is the colonist reservoir for new farms, so the farm still takes colonists.
        var fuelFull = farm3 with
        {
            Production = [new PlanetProductionRow(PlanetProduct.FuelOre, 20_194, 1, 99, 200_000, 19_806),
                          new PlanetProductionRow(PlanetProduct.Organics, 0, 2, 0, 200_000, 0)]
        };
        Assert.False(AutonomousTestWorker.IsAtProductiveLimit(fuelFull));

        // Full once Organics production also stops keeping pace with its colonists.
        var crowded = farm3 with
        {
            Production = [new PlanetProductionRow(PlanetProduct.FuelOre, 20_194, 1, 99, 200_000, 19_806),
                          new PlanetProductionRow(PlanetProduct.Organics, 41_000, 2, 0, 200_000, 20_000)]
        };
        Assert.True(AutonomousTestWorker.IsAtProductiveLimit(crowded));

        // An unreadable display is never taken as full.
        Assert.False(AutonomousTestWorker.IsAtProductiveLimit(farm3 with { Production = [] }));
    }

    [Fact]
    public void AMoveDecidedDuringASlowModelCallIsRevalidatedNotRefused()
    {
        // Observed 2026-11-27 06:30: the colonizer's decisions took ~75 s, so the situation they were made from was
        // past the 60 s snapshot and 45 s prompt limits, and every move home was refused before revalidation.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset decidedFrom = now.AddSeconds(-75);
        var snapshot = new GameSnapshot(23005, 9_285_457, 1_000_000, new Ship("VORTEXCLIMB", "Learner", "Antarian Enterprise StarShip", 23005, 1, decidedFrom), decidedFrom);
        var slow = new GameSituationReport(now, GamePresenceState.Connected, GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy, "Command", decidedFrom, snapshot, []);
        Assert.True(AutonomousTestWorker.IsMovementSituationPlausible(slow));

        // Still refused away from the Command prompt or with no turns.
        Assert.False(AutonomousTestWorker.IsMovementSituationPlausible(slow with { CurrentPrompt = "Planet command" }));
        Assert.False(AutonomousTestWorker.IsMovementSituationPlausible(slow with { Snapshot = snapshot with { Turns = 0 } }));
    }

    [Theory]
    [InlineData(null, AutonomousTestWorker.CorpTask.WorldTrade, true)]
    [InlineData(AutonomousTestWorker.RoleOps, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleOps, AutonomousTestWorker.CorpTask.Citadel, true)]
    [InlineData(AutonomousTestWorker.RoleHunter, AutonomousTestWorker.CorpTask.CollectFighters, false)]
    [InlineData(AutonomousTestWorker.RoleHunter, AutonomousTestWorker.CorpTask.Hunt, true)]
    [InlineData(AutonomousTestWorker.RoleCapturer, AutonomousTestWorker.CorpTask.Hunt, true)]
    [InlineData(AutonomousTestWorker.RoleCapturer, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleDefender, AutonomousTestWorker.CorpTask.Defense, true)]
    [InlineData(AutonomousTestWorker.RoleDefender, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleDefender, AutonomousTestWorker.CorpTask.Colonize, true)]
    [InlineData(AutonomousTestWorker.RoleCapturer, AutonomousTestWorker.CorpTask.Colonize, true)]
    [InlineData(AutonomousTestWorker.RoleColonizer, AutonomousTestWorker.CorpTask.Colonize, true)]
    [InlineData(AutonomousTestWorker.RoleColonizer, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleEarner, AutonomousTestWorker.CorpTask.Colonize, false)]
    [InlineData(AutonomousTestWorker.RoleEarner, AutonomousTestWorker.CorpTask.Defense, true)]
    public void EachRoleRunsOnlyItsOwnWork(string? role, AutonomousTestWorker.CorpTask task, bool allowed) =>
        Assert.Equal(allowed, AutonomousTestWorker.RoleAllowsTask(role, task));
}
