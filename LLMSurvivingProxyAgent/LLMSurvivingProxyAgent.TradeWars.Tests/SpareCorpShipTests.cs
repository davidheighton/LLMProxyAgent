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

    [Theory]
    [InlineData(null, AutonomousTestWorker.CorpTask.WorldTrade, true)]
    [InlineData(AutonomousTestWorker.RoleOps, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleOps, AutonomousTestWorker.CorpTask.Citadel, true)]
    [InlineData(AutonomousTestWorker.RoleHunter, AutonomousTestWorker.CorpTask.CollectFighters, false)]
    [InlineData(AutonomousTestWorker.RoleHunter, AutonomousTestWorker.CorpTask.Hunt, true)]
    [InlineData(AutonomousTestWorker.RoleColonizer, AutonomousTestWorker.CorpTask.Colonize, true)]
    [InlineData(AutonomousTestWorker.RoleColonizer, AutonomousTestWorker.CorpTask.WorldTrade, false)]
    [InlineData(AutonomousTestWorker.RoleEarner, AutonomousTestWorker.CorpTask.Colonize, false)]
    [InlineData(AutonomousTestWorker.RoleEarner, AutonomousTestWorker.CorpTask.Defense, true)]
    public void EachRoleRunsOnlyItsOwnWork(string? role, AutonomousTestWorker.CorpTask task, bool allowed) =>
        Assert.Equal(allowed, AutonomousTestWorker.RoleAllowsTask(role, task));
}
