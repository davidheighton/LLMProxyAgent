using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class SecondPlanetDepositTests
{
    [Theory]
    [InlineData("Halcyon 01-0935-2", null)]
    [InlineData("Farm 1", 2_336_758L)]
    public void OnlyTheTreasuryPlanetsDepositReportIsTheCorpsBalance(string planet, long? expected) =>
        Assert.Equal(expected, AutonomousTestWorker.CorpTreasuryReading(
            [$"Left 9,537 fighters on {planet} and deposited 2,336,758 credits: You have 1,000,000 credits, and the Treasury has 2,336,758"], "Farm 1"));
}
