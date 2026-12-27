using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>P4 (2026-12-06): the strategist may choose the outfit priority, which the worker carries out.</summary>
public sealed class CorpStrategistOutfitTests
{
    [Fact]
    public void OutfitIsAnAcceptedPriority()
    {
        var current = new CorpStrategySettings(0.03, true, 2_000_000);
        var raw = new CorpStrategyDirectives("The drive is missing.", "Outfit", current, [], null, []);

        CorpStrategyDirectives sanitized = CorpStrategist.Sanitize(raw, current, ["learner-e109e0-01"]);

        Assert.Equal("outfit", sanitized.Priority);
    }

    [Fact]
    public void OutfitStopsHuntsOnlyWhileTheTreasuryCannotPayForBoth()
    {
        Assert.True(CorpStrategist.OutfitHoldsHunts("outfit", 12_000_000));
        Assert.True(CorpStrategist.OutfitHoldsHunts("outfit", null));
        Assert.False(CorpStrategist.OutfitHoldsHunts("outfit", 1_056_801_413));
        Assert.False(CorpStrategist.OutfitHoldsHunts("capture", 12_000_000));
    }

    [Fact]
    public void ARefusedJumpSaysWhatItMeans()
    {
        Assert.Contains("longer than the Fuel Ore aboard", CorpStrategist.RefusalMeaning("NotEnoughFuel"));
        Assert.Contains("nothing to do with fuel", CorpStrategist.RefusalMeaning("NoLocatorBeam"));
        Assert.Equal(string.Empty, CorpStrategist.RefusalMeaning("Refused"));
    }

    [Fact]
    public void AnUnknownPriorityStillFallsBackToEconomy()
    {
        var current = new CorpStrategySettings(0.03, true, 2_000_000);
        var raw = new CorpStrategyDirectives("x", "dance", current, [], null, []);

        CorpStrategyDirectives sanitized = CorpStrategist.Sanitize(raw, current, ["learner-e109e0-01"]);

        Assert.Equal("economy", sanitized.Priority);
    }
}
