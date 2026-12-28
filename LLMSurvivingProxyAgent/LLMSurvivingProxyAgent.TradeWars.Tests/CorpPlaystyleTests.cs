using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpPlaystyleTests
{
    [Theory]
    [InlineData("evil", true)]
    [InlineData(" Evil ", true)]
    [InlineData("good", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheNamedPlaystyleIsEvil(string? value, bool evil) => Assert.Equal(evil, CorpPlaystyle.IsEvil(value));

    [Theory]
    [InlineData(true, 0L, true)]
    [InlineData(true, -99L, true)]
    [InlineData(true, -100L, false)]
    [InlineData(false, 500L, false)]
    public void AnEvilMemberTurnsUntilItCanSteal(bool evil, long alignment, bool must) =>
        Assert.Equal(must, CorpPlaystyle.MustTurn(evil, alignment));

    [Fact]
    public void TheCorpIsJoinedBeforeAnyoneTurns()
    {
        Assert.False(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: false, TimeSpan.FromMinutes(10)));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: true, TimeSpan.Zero));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: false, inCorp: false, TimeSpan.Zero));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: false, TimeSpan.FromMinutes(90)));
    }

    [Theory]
    [InlineData(false, "Robber", true, false, true)]
    [InlineData(false, "Captain", false, false, false)]
    [InlineData(true, "Captain", false, false, true)]
    [InlineData(true, "Captain", false, true, false)] // never in FedSpace
    [InlineData(true, "Robber", true, false, false)]
    [InlineData(true, "", false, false, false)] // Species 8472 raised alignment
    public void EachSideHuntsTheOther(bool evil, string rank, bool criminal, bool fedSpace, bool prey) =>
        Assert.Equal(prey, CorpPlaystyle.IsPrey(evil, rank, criminal, fedSpace));

    [Fact]
    public void ColonistsAreDumpedOnlyWhileItCostsAlignment()
    {
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(0, 0));
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(1, 0));
        Assert.False(CorpPlaystyle.ColonistsWorthDumping(2, 0));
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(5, 12));
    }

    [Fact]
    public void PlanetsWaitUntilTheirAlignmentCanBeSpared()
    {
        Assert.True(CorpPlaystyle.MayMakePlanets(evil: false, 0));
        Assert.False(CorpPlaystyle.MayMakePlanets(evil: true, -150));
        Assert.True(CorpPlaystyle.MayMakePlanets(evil: true, -200));
        Assert.False(CorpPlaystyle.MayMakePlanets(evil: true, null));
    }

    [Fact]
    public void TheStrategistHearsWhoIsStillTurning()
    {
        string text = CorpPlaystyle.Describe(true, new Dictionary<string, long> { ["m-02"] = -140, ["m-01"] = 3 })!;
        Assert.Contains("m-01 3 (still turning), m-02 -140 (evil)", text);
        Assert.Null(CorpPlaystyle.Describe(false, new Dictionary<string, long>()));
        Assert.Contains("PlayEvil", OllamaCorpStrategyProvider.EvilBrief);
        Assert.Contains(PolicyRegistry.Rules, rule => rule.Id == "PlayEvil");
    }
}
