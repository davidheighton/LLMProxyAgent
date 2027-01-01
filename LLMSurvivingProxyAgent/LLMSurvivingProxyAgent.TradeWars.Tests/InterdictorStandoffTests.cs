using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class InterdictorStandoffTests
{
    [Fact]
    public void AHunterKeepsItsGeneratorDownForAWhileAfterAStandoff()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.HunterMayRaiseInterdictor(true, now, default));
        Assert.False(AutonomousTestWorker.HunterMayRaiseInterdictor(true, now, now.AddMinutes(5)));
        Assert.False(AutonomousTestWorker.HunterMayRaiseInterdictor(false, now, default));
    }
}
