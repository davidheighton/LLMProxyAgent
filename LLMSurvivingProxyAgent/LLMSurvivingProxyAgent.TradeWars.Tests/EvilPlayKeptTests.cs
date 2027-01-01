using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class EvilPlayKeptTests
{
    [Fact]
    public void ACrowdingNoteAboutEvilPlayIsNoProposal() =>
        Assert.True(ReflexAnalyst.IsItsOwnJob(
            "learner-9ecb07-02 (defender): PlayEvil took 72% of the 120 cycles claimed in the last 1 h; the other work rules got little time."));

    [Theory]
    [InlineData("PlayEvil on learner-9ecb07-03 consumes cycles; lowering its rule priority frees time for Trader duties.")]
    [InlineData("RunPlanetRoutine consumed 107% of claimed cycles for the CEO; lower its priority temporarily.")]
    public void ALessonAboutCycleSharesIsNotKept(string lesson) => Assert.True(CorpStrategist.IsPassingState(lesson));

    [Fact]
    public void AnEvilPilotCallsNoStrikeOnAVillain()
    {
        Assert.False(AutonomousTestWorker.MayStrike(true, "Klingon Dread Pirate Tan'gapar"));
        Assert.False(AutonomousTestWorker.MayStrike(true, "Robber Jeff Grubber"));
        Assert.True(AutonomousTestWorker.MayStrike(true, "Bajoran Chief Warrant Officer Shak"));
        Assert.True(AutonomousTestWorker.MayStrike(false, "Robber Jeff Grubber"));
        Assert.False(AutonomousTestWorker.MayStrike(true, new SectorAlien("Ferrengi", "Robber", "Jeff Grubber", 100, null)));
    }
}
