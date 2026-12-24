using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class RivalDoctrineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("war", RivalPosture.War)]
    [InlineData(" Opportunistic ", RivalPosture.Opportunistic)]
    [InlineData("DEFENSIVE", RivalPosture.Defensive)]
    public void PostureNamesParse(string text, RivalPosture expected) => Assert.Equal(expected, RivalDoctrine.Parse(text));

    [Theory]
    [InlineData("peace")]
    [InlineData("7")]
    [InlineData("")]
    [InlineData(null)]
    public void UnknownPosturesAreIgnored(string? text) => Assert.Null(RivalDoctrine.Parse(text));

    [Fact]
    public void AChangeWaitsOutTheDwellTime()
    {
        Assert.Equal(RivalPosture.Defensive,
            RivalDoctrine.Choose(RivalPosture.Defensive, RivalPosture.Opportunistic, Now.AddMinutes(-10), Now, 100_000_000));
        Assert.Equal(RivalPosture.Opportunistic,
            RivalDoctrine.Choose(RivalPosture.Defensive, RivalPosture.Opportunistic, Now.AddMinutes(-31), Now, 100_000_000));
    }

    [Fact]
    public void WarIsReachedOnlyFromOpportunisticWithTheTreasuryToPayForIt()
    {
        DateTimeOffset long_ago = Now.AddHours(-3);
        Assert.Equal(RivalPosture.Defensive, RivalDoctrine.Choose(RivalPosture.Defensive, RivalPosture.War, long_ago, Now, 900_000_000));
        Assert.Equal(RivalPosture.Opportunistic, RivalDoctrine.Choose(RivalPosture.Opportunistic, RivalPosture.War, long_ago, Now, 10_000_000));
        Assert.Equal(RivalPosture.War, RivalDoctrine.Choose(RivalPosture.Opportunistic, RivalPosture.War, long_ago, Now, 60_000_000));
    }

    [Fact]
    public void TheCorpDropsOutOfWarAtOnceWhenTheTreasuryRunsLow()
    {
        Assert.Equal(RivalPosture.Opportunistic, RivalDoctrine.Choose(RivalPosture.War, null, Now.AddMinutes(-1), Now, 20_000_000));
    }

    [Fact]
    public void DefensiveFightsBackOnlyWhenProvokedAndOutnumbering()
    {
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.Defensive, RivalTargetKind.Ship, 50_000, 1_000, provoked: false));
        Assert.True(RivalDoctrine.MayEngage(RivalPosture.Defensive, RivalTargetKind.Ship, 50_000, 1_000, provoked: true));
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.Defensive, RivalTargetKind.Ship, 1_200, 1_000, provoked: true));
    }

    [Fact]
    public void OpportunisticNeedsAThreeToOneEdgeAndLeavesFixedDefensesAlone()
    {
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.Opportunistic, RivalTargetKind.Ship, 20_000, 10_000, provoked: false));
        Assert.True(RivalDoctrine.MayEngage(RivalPosture.Opportunistic, RivalTargetKind.Ship, 30_000, 10_000, provoked: false));
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.Opportunistic, RivalTargetKind.FixedDefense, 900_000, 1_000, provoked: true));
    }

    [Fact]
    public void WarTakesShipsAtAModestMarginAndFixedDefensesAtTwoToOne()
    {
        Assert.True(RivalDoctrine.MayEngage(RivalPosture.War, RivalTargetKind.Ship, 15_000, 10_000, provoked: false));
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.War, RivalTargetKind.FixedDefense, 15_000, 10_000, provoked: false));
        Assert.True(RivalDoctrine.MayEngage(RivalPosture.War, RivalTargetKind.FixedDefense, 20_000, 10_000, provoked: false));
    }

    [Fact]
    public void NoPostureFightsWithAHandfulOfFighters()
    {
        Assert.False(RivalDoctrine.MayEngage(RivalPosture.War, RivalTargetKind.Ship, 500, 10, provoked: true));
    }

    [Fact]
    public void TheStrategistsPostureAnswerIsReadAndSanitized()
    {
        CorpStrategyDirectives parsed = OllamaCorpStrategyProvider.Parse("""{"assessment":"ok","priority":"economy","rivalPosture":"War"}""");
        Assert.Equal("War", parsed.RivalPosture);
        CorpStrategyDirectives clean = CorpStrategist.Sanitize(parsed, CorpStrategist.Defaults(0.03, 2_000_000), []);
        Assert.Equal("war", clean.RivalPosture);
        CorpStrategyDirectives junk = CorpStrategist.Sanitize(parsed with { RivalPosture = "genocide" }, CorpStrategist.Defaults(0.03, 2_000_000), []);
        Assert.Null(junk.RivalPosture);
    }
}
