using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PolicyOrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static string[] Ids(string? theme = null, IReadOnlyDictionary<string, RuleLevel>? levels = null) =>
        PolicyOrder.Order(PolicyRegistry.Rules, theme, levels).Where(item => !item.Held).Select(item => item.Rule.Id).ToArray();

    [Fact]
    public void WithNoThemeAndNoLevelsTheOrderIsTheCascadeAsWritten()
    {
        Assert.Equal(PolicyRegistry.Rules.Select(rule => rule.Id), Ids());
    }

    [Fact]
    public void SafetyRulesNeverMoveWhateverTheThemeOrLevels()
    {
        string[] safety = PolicyRegistry.Rules.Where(rule => rule.Class == RuleClass.Safety).Select(rule => rule.Id).ToArray();
        var levels = PolicyRegistry.Rules.Where(rule => rule.Class == RuleClass.Work).ToDictionary(rule => rule.Id, _ => RuleLevel.High);
        foreach (string theme in PolicyOrder.ThemeGroups.Keys.Append("nothing"))
        {
            Assert.Equal(safety, Ids(theme, levels).Where(safety.Contains));
            // The safety rules also keep their place relative to every work rule: the rules before each stay before it.
            string[] order = Ids(theme, levels);
            string[] original = PolicyRegistry.Rules.Select(rule => rule.Id).ToArray();
            foreach (string id in safety)
            {
                Assert.Equal(Array.IndexOf(original, id), Array.IndexOf(order, id));
            }
        }
    }

    [Fact]
    public void AWorkRuleOnlyMovesInsideItsStretchBetweenSafetyRules()
    {
        // HuntVillain sits in the stretch after RequestSwap; promoting it cannot take it ahead of any safety rule.
        string[] order = Ids(levels: new Dictionary<string, RuleLevel> { ["HuntVillain"] = RuleLevel.High });
        Assert.True(Array.IndexOf(order, "HuntVillain") > Array.IndexOf(order, "RequestSwap"));
        Assert.Equal("HuntVillain", order[Array.IndexOf(order, "RequestSwap") + 1]);
    }

    [Fact]
    public void ThePlanetSellOffCanBeMovedAheadOfDefense()
    {
        string[] order = Ids(levels: new Dictionary<string, RuleLevel> { ["RunHomeDefense"] = RuleLevel.Low });
        Assert.True(Array.IndexOf(order, "RunPlanetTrade") < Array.IndexOf(order, "RunHomeDefense"));
        order = Ids(levels: new Dictionary<string, RuleLevel> { ["RunHomeDefense"] = RuleLevel.High });
        Assert.True(Array.IndexOf(order, "RunHomeDefense") < Array.IndexOf(order, "RunPlanetSellOff"));
    }

    [Fact]
    public void AThemeFavoursItsGroupsButKeepsTheirOwnOrder()
    {
        string[] expansion = Ids("expansion");
        Assert.True(Array.IndexOf(expansion, "WorkHomeCitadel") < Array.IndexOf(expansion, "HuntVillain"));
        Assert.True(Array.IndexOf(expansion, "WorkHomeCitadel") < Array.IndexOf(expansion, "CollectHomeFighters"));
        string[] defense = Ids("defense");
        Assert.True(Array.IndexOf(defense, "RunHomeDefense") < Array.IndexOf(defense, "RunPlanetSellOff"));
        Assert.Equal(Ids(), Ids("no-such-theme"));
    }

    [Fact]
    public void AHeldRuleIsMarkedAndAnUpkeepRuleCannotBeHeld()
    {
        var levels = new Dictionary<string, RuleLevel> { ["RunPlanetTrade"] = RuleLevel.Hold, ["RunCeoMaintenance"] = RuleLevel.Hold };
        var ordered = PolicyOrder.Order(PolicyRegistry.Rules, null, levels);
        Assert.True(ordered.Single(item => item.Rule.Id == "RunPlanetTrade").Held);
        Assert.False(ordered.Single(item => item.Rule.Id == "RunCeoMaintenance").Held);
    }

    [Fact]
    public void RuleLevelsAreRefusedForSafetyRulesAndUpkeepHolds()
    {
        var values = new PolicyValues();
        DateTimeOffset until = Now.AddHours(2);
        Assert.Equal(PolicyChangeResult.SafetyRule, values.SetLevel("AnswerDistress", RuleLevel.Low, "strategist", "why", until, Now));
        Assert.Equal(PolicyChangeResult.NotHoldable, values.SetLevel("RunCeoMaintenance", RuleLevel.Hold, "strategist", "why", until, Now));
        Assert.Equal(PolicyChangeResult.UnknownRule, values.SetLevel("Nope", RuleLevel.High, "strategist", "why", until, Now));
        Assert.Equal(PolicyChangeResult.ReasonMissing, values.SetLevel("HuntVillain", RuleLevel.High, "strategist", " ", until, Now));
        Assert.Equal(PolicyChangeResult.BadExpiry, values.SetLevel("HuntVillain", RuleLevel.High, "strategist", "why", Now.AddDays(2), Now));
        Assert.Equal(PolicyChangeResult.Accepted, values.SetLevel("HuntVillain", RuleLevel.High, "strategist", "hunt now", until, Now));
        Assert.Equal(RuleLevel.High, values.Levels(Now.AddHours(1))["HuntVillain"]);
        Assert.Empty(values.Levels(Now.AddHours(3)));
    }
}
