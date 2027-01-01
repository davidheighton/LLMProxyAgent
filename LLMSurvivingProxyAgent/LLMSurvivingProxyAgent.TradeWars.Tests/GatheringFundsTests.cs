using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class GatheringFundsTests
{
    [Fact]
    public void ATripToAYardIsKeptByTheStrikeFuelRule()
    {
        Assert.True(AutonomousTestWorker.OnReArmTrip(2623, [1, 2623]));
        Assert.False(AutonomousTestWorker.OnReArmTrip(13405, [1, 2623]));
        Assert.False(AutonomousTestWorker.OnReArmTrip(null, [1, 2623]));
    }

    [Fact]
    public void AnAvoidedPortIsNeverChosenForStealing()
    {
        Assert.True(AutonomousTestWorker.StealPortOffLimits(17956, [2623], [17956]));
        Assert.True(AutonomousTestWorker.StealPortOffLimits(2623, [2623], []));
        Assert.False(AutonomousTestWorker.StealPortOffLimits(7147, [2623], [17956]));
    }

    [Fact]
    public void AChosenAvoidedHopIsConfirmedOnlyWhileFresh()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.AvoidedTravelHopIsFresh(now.AddSeconds(-2), now));
        Assert.False(AutonomousTestWorker.AvoidedTravelHopIsFresh(now.AddMinutes(-1), now));
    }

    [Fact]
    public void ARepeatedCommandPromptDoesNotCompeteWithATradeQuestion()
    {
        const string command = "Command [TL=00:00:00]:[3852] (?=Help)? : ";
        Assert.True(Core.ServerDataLines.OnlyCommandAgain([command, command]));
        Assert.True(Core.ServerDataLines.OnlyCommandAgain(["You don't have anything they want, and they don't have anything you can buy.", command]));
        Assert.False(Core.ServerDataLines.OnlyCommandAgain([command, "Your offer [817] ? "]));
        Assert.False(Core.ServerDataLines.OnlyCommandAgain(["Your offer [817] ? ", command]));
    }

    [Theory]
    [InlineData(162, 157, 5, true)] // no room for a steal beside the fuel
    [InlineData(162, 120, 5, false)] // room enough: kept for the TransWarp
    [InlineData(162, 100, 0, true)] // no Equipment aboard, as before
    public void CargoIsClearedWhenItLeavesNoRoomForASteal(int holds, int fuel, int equipment, bool clear) =>
        Assert.Equal(clear, AutonomousTestWorker.NeedsRoomForEquipment(
            new Core.GameSnapshot(null, null, null, null, DateTimeOffset.UtcNow) { HoldsTotal = holds, FuelOre = fuel, Equipment = equipment }, 10));

    [Fact]
    public void AMatesDriveIsFittedOnlyForTheHullThatReportedIt()
    {
        Assert.Equal("TransWarp drive FITTED", AutonomousTestWorker.MateDriveFact("Soyuz", "Soyuz", true));
        Assert.Contains("not read", AutonomousTestWorker.MateDriveFact("Soyuz", "Oberth", true));
        Assert.Equal("TransWarp not known", AutonomousTestWorker.MateDriveFact("Soyuz", null, false));
    }

    [Fact]
    public void ARichTreasuryPaysForCitadelGoods()
    {
        Assert.Equal(9_465_000, AutonomousTestWorker.GatheringFundsDraw(535_000, 155_000_000));
        Assert.Equal(0, AutonomousTestWorker.GatheringFundsDraw(6_000_000, 155_000_000));
        Assert.Equal(0, AutonomousTestWorker.GatheringFundsDraw(535_000, 40_000_000));
        Assert.Equal(0, AutonomousTestWorker.GatheringFundsDraw(535_000, 155_000_000, atOutlyingFarm: true));
        Assert.Equal(0, AutonomousTestWorker.GatheringFundsDraw(535_000, null));
    }
}
