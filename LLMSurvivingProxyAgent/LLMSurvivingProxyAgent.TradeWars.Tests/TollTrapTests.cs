using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class TollTrapTests
{
    private static readonly string[] ThreeWarps = ["Fighters: 1 (belong to Corp#1, Meridian Collective) [Toll]", "Warps to Sector(s) :  1624 - (4912) - 27729"];
    private static readonly string[] DeadEnd = ["Fighters: 1 (belong to Corp#1, Meridian Collective) [Toll]", "Warps to Sector(s) :  9554"];

    [Fact]
    public void ATrappedShipDestroysThePostThatHasAWayOnward()
    {
        Assert.Equal(TollAnswer.Attack, RivalTolls.Trapped(57_000, 1, ThreeWarps, retreats: 1));
        Assert.Equal(TollAnswer.Retreat, RivalTolls.Trapped(57_000, 1, DeadEnd, retreats: 1));
        // Two dead ends would be no sector at all to choose: take the one at hand.
        Assert.Equal(TollAnswer.Attack, RivalTolls.Trapped(57_000, 1, DeadEnd, retreats: 2));
    }

    [Fact]
    public void OnlyATokenPostIsFoughtAndOnlyByAShipThatWins()
    {
        Assert.Null(RivalTolls.Trapped(57_000, RivalTolls.TokenPost + 1, ThreeWarps, retreats: 1));
        Assert.Null(RivalTolls.Trapped(5, 1, ThreeWarps, retreats: 1));
    }

    [Fact]
    public void NobodysPostIsAttackedBeforeTheTrucesAreKnown()
    {
        Assert.True(RivalTolls.Peace(null, 1));
        Assert.True(RivalTolls.Peace(new HashSet<int> { 1 }, 1));
        Assert.False(RivalTolls.Peace(new HashSet<int>(), 1));
    }

    [Fact]
    public void TheModelIsOfferedOnlyWhatCanBeDone()
    {
        Assert.Equal(["attack", "retreat", "wait"], RivalTolls.Choices(57_000, 1, retreats: 1));
        Assert.Equal(["retreat", "wait"], RivalTolls.Choices(5, 1, retreats: 1));
        Assert.Equal(["attack", "wait"], RivalTolls.Choices(57_000, 1, retreats: RivalTolls.MostRetreats));
        Assert.Equal(3, RivalTolls.Exits(ThreeWarps));
    }

    [Fact]
    public void AnAnswerThatWasNotOfferedIsNotTaken()
    {
        TollVerdict verdict = OllamaTollJudgeProvider.Parse("{\"reason\":\"The truce pays.\",\"choice\":\"wait\"}", ["retreat", "wait"]);
        Assert.Equal(("wait", "The truce pays."), (verdict.Choice, verdict.Reason));
        Assert.Throws<InvalidDataException>(() => OllamaTollJudgeProvider.Parse("{\"reason\":\"x\",\"choice\":\"attack\"}", ["retreat", "wait"]));
    }
}
