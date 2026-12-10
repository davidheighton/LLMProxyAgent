using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>The capture pilot's hull choice when it flies an interdictor without a TransWarp drive (2026-12-06).</summary>
public sealed class CorpCapturerHullTests
{
    private static readonly ShipSpec Keldon = new("Keldon", 0, 70, 180_000, 9_000, 9, false, 2.4, 0, 1.7, ShipSpec.CapturedSource, Interdictor: true);
    private static readonly ShipSpec Soyuz = new("Soyuz Destroyer", 2_500_000, 120, 100_000, 5_000, 5, true, 2.0, 0);

    private static FleetAssignment PilotPlan(long corpFunds)
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "Cardassian Keldon Ported=391 Kills=0", 5_000) };
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", corpFunds);
        return plan["pilot"];
    }

    [Fact]
    public void AKeldonPilotKeepsTheKeldonWhenTheCorpCannotPayForASoyuz()
    {
        FleetAssignment plan = PilotPlan(1_000_000);

        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan.Role);
        Assert.Contains("Keldon", plan.Ship);
    }

    [Fact]
    public void AKeldonPilotIsOrderedASoyuzWhenTheCorpCanPayForOne()
    {
        FleetAssignment plan = PilotPlan(20_000_000);

        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan.Role);
        Assert.Equal("Soyuz Destroyer", plan.Ship);
    }

    [Fact]
    public void ASoyuzOutOfStockIsNotOrderedAndTheParkedKeldonIsAssigned()
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "Enterprise StarShip", 5_000) };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", 20_000_000, ["Keldon"], ["Soyuz Destroyer"]);

        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["pilot"].Role);
        Assert.Equal("Keldon", plan["pilot"].Ship);
    }

    [Fact]
    public void ASoyuzTheEmporiumRefusedADriveForIsNotOrderedOverTheKeldon()
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "Cardassian Keldon Ported=391 Kills=0", 5_000) };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", 20_000_000, driveRefused: ["Soyuz Destroyer"]);

        Assert.Contains("Keldon", plan["pilot"].Ship);
    }

    [Fact]
    public void ASoyuzPilotWithARefusedDriveMovesToTheParkedKeldon()
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "AldenShrike Soyuz Destroyer Ported=88 Kills=1", 5_000) };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", 20_000_000, ["Keldon"], [], driveRefused: ["Soyuz Destroyer"]);

        Assert.Equal("Keldon", plan["pilot"].Ship);
    }

    [Fact]
    public void ASoyuzInStockIsStillTheDefaultForAPilotWithNoInterdictor()
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "Enterprise StarShip", 5_000) };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", 20_000_000, ["Keldon"], []);

        Assert.Equal("Soyuz Destroyer", plan["pilot"].Ship);
    }

    [Theory]
    [InlineData("Cardassian Keldon Ported=391 Kills=0", "Cardassian Keldon")]
    [InlineData("Soyuz Destroyer", "Soyuz Destroyer")]
    [InlineData(null, "")]
    public void TheHullNameDropsTheStatusCounters(string? shipType, string expected)
    {
        Assert.Equal(expected, AutonomousTestWorker.HullName(shipType));
    }
    [Theory]
    [InlineData(180_000, 60_000, 1.7, true)]   // a third of the hull's fighters, losses well inside the reserve
    [InlineData(180_000, 100_000, 1.7, false)]  // more than half the hull's fighters
    [InlineData(100_000, 50_000, 2.0, false)]  // half, but 100,000 expected losses leave under the 5,000 reserve
    [InlineData(180_000, 0, 1.7, false)]
    public void SoloCaptureByStrengthNeedsTwiceTheAliensFightersAndTheReserveKept(int ours, int alien, double rate, bool expected)
    {
        Assert.Equal(expected, CorpStrike.SoloCaptureByStrength(ours, alien, rate));
    }

    [Fact]
    public void EarnerModeLeavesTheCapturePilotAnEarner()
    {
        var members = new[] { new FleetMember("ceo", "Enterprise StarShip", 9_000), new FleetMember("pilot", "Cardassian Keldon Ported=391 Kills=0", 5_000) };

        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
            "ceo", members, [Keldon, Soyuz], false, "pilot", 1_000_000, earnerMode: true);

        Assert.Equal(CorpFleetPlanner.RoleEarner, plan["pilot"].Role);
    }

    [Theory]
    [InlineData(false, 4_000_000, 3, true)]    // poor and not recently changed: earner mode on
    [InlineData(false, 4_000_000, 1, null)]    // changed under two hours ago: held
    [InlineData(false, 9_000_000, 3, null)]    // between the thresholds: no change
    [InlineData(true, 16_000_000, 3, false)]   // recovered: capture role back
    [InlineData(true, 9_000_000, 3, null)]
    public void EarnerModeFollowsTheTreasuryWithAHold(bool current, long treasury, int hoursSinceChange, bool? expected)
    {
        Assert.Equal(expected, AutonomousTestWorker.EarnerModeDecision(current, treasury, TimeSpan.FromHours(hoursSinceChange)));
    }
}
