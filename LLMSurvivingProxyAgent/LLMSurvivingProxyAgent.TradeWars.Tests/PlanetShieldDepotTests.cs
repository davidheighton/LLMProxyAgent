using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PlanetShieldDepotTests
{
    [Theory]
    // Full 8,000-shield hull, keeps 6,000: stores the other 200 planetary shields.
    [InlineData(8_000, 8_000, 0, 2_000, 200)]
    // The depot only wants 80 more.
    [InlineData(8_000, 8_000, 1_920, 2_000, 80)]
    // Too little surplus to be worth a landing.
    [InlineData(6_300, 8_000, 0, 2_000, 0)]
    // Under the keep level, or the depot is full: nothing.
    [InlineData(4_000, 8_000, 0, 2_000, 0)]
    [InlineData(8_000, 8_000, 2_500, 2_000, 0)]
    public void StoresOnlySpareShieldsTheDepotWants(int shields, int maximum, int stock, int target, int expected) =>
        Assert.Equal(expected, AutonomousTestWorker.ShieldDepositAmount(shields, maximum, 0.75, stock, target));

    [Fact]
    public void ReadsTheGeneratorsLatestCount()
    {
        Assert.Equal(1_250, AutonomousTestWorker.ShieldDepotStockIn(
        [
            "You have 1754 shields, and the Shield System has 0",
            "How many shields (tens of shields) to transfer?",
            "You have 4 shields, and the Planetary Shielding System has 1,250"
        ]));
        Assert.Null(AutonomousTestWorker.ShieldDepotStockIn(["Citadel treasury contains 5 credits."]));
    }
}
