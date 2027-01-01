using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FighterWallTests
{
    [Fact]
    public void OnlyAnUnendedFighterEncounterBarsTheWay()
    {
        Assert.True(AutonomousTestWorker.IsStuckAtAFighterWall(
            new TimeoutException("MTC did not return to the Command prompt after answering the fighter encounter.")));
        Assert.False(AutonomousTestWorker.IsStuckAtAFighterWall(new TimeoutException("The server did not answer.")));
    }

    [Fact]
    public void AShipThatStaysStuckIsReportedOnce()
    {
        var failures = new AutonomousTestWorker.RepeatedFailure();
        Assert.Equal(1, Enumerable.Range(0, 30).Count(_ => failures.Note(failed: true)));
        failures.Note(failed: false);
        Assert.Equal(1, Enumerable.Range(0, AutonomousTestWorker.RepeatedFailure.Alarm).Count(_ => failures.Note(failed: true)));
    }
}
