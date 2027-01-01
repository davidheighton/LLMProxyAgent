using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class StaleLessonTests
{
    [Theory]
    [InlineData("With treasury 61,542,085 and stable inflows, treasuryReserve at 5,000,000 is appropriate.", true)]
    [InlineData("Treasury 79M with no recent fleet losses justifies keeping treasuryReserve at 5M.", true)]
    [InlineData("With 85.97M treasury and no recent fleet losses, hold the line.", true)]
    [InlineData("Maintain alignment at -100 via fighter strikes before switching to neutral.", true)]
    [InlineData("Port thefts under PlayEvil earn about 3x World Trade income.", false)]
    [InlineData("treasuryReserve at 5M cushions the next engagement.", false)]
    public void TodaysBalanceAndGoodSideAdviceAreNotLessons(string lesson, bool dropped) =>
        Assert.Equal(dropped, CorpStrategist.QuotesFigures(lesson));

    [Theory]
    [InlineData("Banking 11M+ in a single hour shows the treasury is self-sustaining.", true)]
    [InlineData("The colonizer duty should be held by 02 during the next 3 hours.", true)]
    [InlineData("The 1M+ credits banked across the hour shows thefts are paying.", true)]
    [InlineData("PlayEvil remains active at -30k to -74k alignment.", true)]
    [InlineData("A port bust costs about a tenth of the experience.", false)]
    [InlineData("Port thefts earn far more than World Trade does per hour of play.", false)]
    public void RemarksAboutOneStretchOfTimeAreNotLessons(string lesson, bool dropped) =>
        Assert.Equal(dropped, !CorpStrategist.DistinctLessons([lesson]).Contains(lesson));
}
