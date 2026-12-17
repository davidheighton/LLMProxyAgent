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
    public void AnUnknownPriorityStillFallsBackToEconomy()
    {
        var current = new CorpStrategySettings(0.03, true, 2_000_000);
        var raw = new CorpStrategyDirectives("x", "dance", current, [], null, []);

        CorpStrategyDirectives sanitized = CorpStrategist.Sanitize(raw, current, ["learner-e109e0-01"]);

        Assert.Equal("economy", sanitized.Priority);
    }
}
