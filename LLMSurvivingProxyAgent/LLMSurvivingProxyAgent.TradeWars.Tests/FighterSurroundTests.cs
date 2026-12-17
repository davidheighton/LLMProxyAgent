using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FighterSurroundTests
{
    private const int StarDock = 23005;

    private static SectorAlien Alien(int fighters, string name = "Hovar Smith") =>
        new("Maquis", "Pirate", name, fighters, "Maquis Raider");

    private static IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> Holo(params (int Sector, SectorAlien[] Aliens)[] sectors) =>
        sectors.ToDictionary(entry => entry.Sector, entry => (IReadOnlyList<SectorAlien>)entry.Aliens);

    [Fact]
    public void CoversEveryExitButSolStarDockAndTheSectorItself()
    {
        FighterSurroundPlan plan = FighterSurround.PlanExits(
            5000, [4999, 3, StarDock, 5001, 5001, 5000, 6200], Holo(), 20_000, [StarDock]);

        Assert.Equal([4999, 5001, 6200], plan.Exits);
        Assert.Null(plan.Threat);
    }

    [Fact]
    public void AThreateningAlienNextDoorRulesTheSurroundOut()
    {
        FighterSurroundPlan plan = FighterSurround.PlanExits(
            5000, [4999, 5001], Holo((4999, []), (5001, [Alien(200, "Weak"), Alien(12_000, "Strong")])), 20_000, []);

        Assert.Empty(plan.Exits);
        Assert.Equal(5001, plan.ThreatSector);
        Assert.Equal("Strong", plan.Threat!.Name);
    }

    [Fact]
    public void ExitsHoldingAWeakerAlienAreSkippedNotFought()
    {
        FighterSurroundPlan plan = FighterSurround.PlanExits(
            5000, [4999, 5001], Holo((4999, [Alien(300)]), (5001, [])), 20_000, []);

        Assert.Equal([5001], plan.Exits);
        Assert.Null(plan.Threat);
    }

    [Fact]
    public void ThePreyInTheSectorItselfIsNoThreatToTheSurround()
    {
        FighterSurroundPlan plan = FighterSurround.PlanExits(5000, [4999], Holo((5000, [Alien(50_000)])), 20_000, []);

        Assert.Equal([4999], plan.Exits);
    }

    [Theory]
    [InlineData(9_999, 20_000, false)]
    [InlineData(10_000, 20_000, true)]
    [InlineData(1, 0, true)]
    public void AThreatHasHalfOurFightersOrMore(int theirs, int ours, bool threat) =>
        Assert.Equal(threat, FighterSurround.IsThreat(Alien(theirs), ours));

    [Theory]
    [InlineData("Done. You have 19,900 fighter(s) in close support.", false)]
    [InlineData("These fighters belong to another. You cannot deploy here.", true)]
    [InlineData("You do not have any fighters to deploy!", true)]
    public void ReadsARefusedFighterDrop(string line, bool refused) =>
        Assert.Equal(refused, FighterSurround.DeploymentRefused([line]));

    [Theory]
    // A small prey, no interdictor, enough fighters: surround (4 exits x 250 = 1,000, a tenth of 10,000).
    [InlineData(false, true, false, 10_000, 250, 4, 5000, false, true)]
    // The Soyuz's interdictor already holds it.
    [InlineData(true, true, false, 10_000, 250, 4, 5000, false, false)]
    // Not small prey.
    [InlineData(false, false, false, 10_000, 250, 4, 5000, false, false)]
    // Under fire: fight back at once.
    [InlineData(false, true, true, 10_000, 250, 4, 5000, false, false)]
    // The surround would cost more than a tenth of the fleet.
    [InlineData(false, true, false, 9_999, 250, 4, 5000, false, false)]
    // FedSpace: sectors 1-10, StarDock, or a FedSpace display.
    [InlineData(false, true, false, 10_000, 250, 4, 7, false, false)]
    [InlineData(false, true, false, 10_000, 250, 4, StarDock, false, false)]
    [InlineData(false, true, false, 10_000, 250, 4, 5000, true, false)]
    // No exit to cover.
    [InlineData(false, true, false, 10_000, 250, 0, 5000, false, false)]
    public void SurroundsOnlySmallPreyWithFightersToSpareOutsideFedSpace(
        bool interdictorHolds, bool smallPrey, bool underFire, int ours, int perExit, int exits, int sector, bool fed, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.SurroundsBeforeHunt(
            interdictorHolds, smallPrey, underFire, ours, perExit, exits, sector, StarDock, fed));

    [Theory]
    [InlineData(10, 25)]
    [InlineData(600, 300)]
    [InlineData(40_000, 1_000)]
    public void DropsHalfThePreysFleetPerExitWithinLimits(int prey, int perExit) =>
        Assert.Equal(perExit, AutonomousTestWorker.SurroundFightersPerExit(prey));
}
