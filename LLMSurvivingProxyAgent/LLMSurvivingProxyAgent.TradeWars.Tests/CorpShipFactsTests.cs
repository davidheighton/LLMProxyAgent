using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpShipFactsTests
{
    [Fact]
    public void AnUnknownScannerIsNeverReportedAsMissing()
    {
        string fact = AutonomousTestWorker.ScannerFact("Holo Scanner", null);

        Assert.Contains("unknown", fact);
        Assert.DoesNotContain("not installed", fact);
    }

    [Fact]
    public void AnInstalledScannerIsReportedSoNothingIsBought()
    {
        Assert.Contains("Do not buy one", AutonomousTestWorker.ScannerFact("Holo Scanner", true));
        Assert.Contains("not installed", AutonomousTestWorker.ScannerFact("Holo Scanner", false));
    }

    [Theory]
    [InlineData("Buy more holds at the port", true)]
    [InlineData("Earn credits to raise the holds", true)]
    [InlineData("Purchase the verified missing Holo Scanner at StarDock.", false)]
    [InlineData("Reach StarDock sector 1 to acquire a scanner", false)]
    public void OnlyHoldsObjectivesAreDroppedAtMaximum(string text, bool expected)
    {
        Assert.Equal(expected, AutonomousTestWorker.IsHoldsObjective(text));
    }
}
