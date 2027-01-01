using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class TollPurseTests
{
    [Theory]
    [InlineData(3L, 70_000_000L, true)]
    [InlineData(10_000L, 70_000_000L, false)]
    [InlineData(3L, 500_000L, false)] // a young treasury is left to build
    [InlineData(3L, null, false)]     // none known
    [InlineData(null, 70_000_000L, false)]
    public void APilotShortOfTollMoneyDrawsItAtHome(long? credits, long? treasury, bool draws) =>
        Assert.Equal(draws, AutonomousTestWorker.NeedsTollPurse(credits, treasury));
}
