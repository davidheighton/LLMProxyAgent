using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class RuleAdjustmentTests
{
    [Fact]
    public void TheModelsRuleAdjustmentsAreParsed()
    {
        CorpStrategyDirectives parsed = OllamaCorpStrategyProvider.Parse("""
            {"assessment":"a","priority":"economy","huntBudgetShare":0.02,"colonizing":true,"treasuryReserve":2000000,
             "lessons":[],"corpMessage":"","roleRecommendations":[],
             "ruleAdjustments":[{"rule":"RunPlanetSellOff","level":"high","why":"capital is short"}]}
            """);
        CorpRuleAdjustment item = Assert.Single(parsed.RuleAdjustments);
        Assert.Equal(("RunPlanetSellOff", "high"), (item.Rule, item.Level));
    }

    [Fact]
    public void SanitizeKeepsOnlyKnownWorkRulesWithKnownLevels()
    {
        var raw = new CorpStrategyDirectives("a", "economy", CorpStrategist.Defaults(0.03, 2_000_000), [], null, [])
        {
            RuleAdjustments =
            [
                new CorpRuleAdjustment("RunPlanetSellOff", "HIGH", "capital"),
                new CorpRuleAdjustment("AnswerDistress", "low", "ignore mates"),
                new CorpRuleAdjustment("NoSuchRule", "high", "x"),
                new CorpRuleAdjustment("HuntVillain", "sideways", "x"),
                new CorpRuleAdjustment("RunPlanetSellOff", "low", "duplicate")
            ]
        };
        CorpStrategyDirectives safe = CorpStrategist.Sanitize(raw, CorpStrategist.Defaults(0.03, 2_000_000), ["learner-01"]);
        CorpRuleAdjustment kept = Assert.Single(safe.RuleAdjustments);
        Assert.Equal("RunPlanetSellOff", kept.Rule);
    }

    [Fact]
    public void TheBriefListsWorkRulesAndNoSafetyRule()
    {
        string brief = OllamaCorpStrategyProvider.RuleBrief();
        Assert.Contains("RunPlanetSellOff", brief);
        Assert.Contains("RunCeoMaintenance (no-hold)", brief);
        Assert.DoesNotContain("AnswerDistress:", brief);
        Assert.DoesNotContain("RunSwap:", brief);
    }
}
