using System.Text.Json;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PilotFocusTests
{
    private static string[] Ids(string? theme = null, IReadOnlyDictionary<string, RuleLevel>? levels = null, string? focus = null) =>
        PolicyOrder.Order(PolicyRegistry.Rules, theme, levels, focus).Where(item => !item.Held).Select(item => item.Rule.Id).ToArray();

    [Fact]
    public void FocusParsesKnownNamesOnly()
    {
        Assert.Equal("hunt", PilotFocus.Parse(" HUNT "));
        Assert.Null(PilotFocus.Parse("none"));
        Assert.Null(PilotFocus.Parse(""));
        Assert.Null(PilotFocus.Parse(null));
        Assert.Null(PilotFocus.Parse("teleport"));
    }

    [Fact]
    public void ANoFocusLeavesTheOrderAlone()
    {
        Assert.Equal(Ids(), Ids(focus: null));
        Assert.Equal(Ids(), Ids(focus: "none"));
    }

    [Fact]
    public void AFocusMovesItsGroupAheadOfNeighbouringWorkButNotAcrossSafetyRules()
    {
        string[] order = Ids(focus: "home");
        Assert.True(Array.IndexOf(order, "WorkHomeCitadel") < Array.IndexOf(order, "FitTransWarpFirst"));
        string[] original = Ids();
        foreach (RuleDefinition safety in PolicyRegistry.Rules.Where(rule => rule.Class == RuleClass.Safety))
        {
            Assert.Equal(Array.IndexOf(original, safety.Id), Array.IndexOf(order, safety.Id));
        }
    }

    [Fact]
    public void TheStrategistsPriorityThemeOutranksTheFocus()
    {
        // The theme favours hunting (+1,000); the pilot's nudge toward the home group (+500) cannot lift it past a hunt rule.
        string[] order = Ids("capture", focus: "home");
        Assert.True(Array.IndexOf(order, "HuntVillain") < Array.IndexOf(order, "WorkHomeCitadel"));
    }

    [Fact]
    public void AStrategistLowOrHoldBeatsTheFocus()
    {
        var low = new Dictionary<string, RuleLevel> { ["WorkHomeCitadel"] = RuleLevel.Low };
        int Weight(string? focus) => PolicyOrder.Order(PolicyRegistry.Rules, null, low, focus).Single(item => item.Rule.Id == "WorkHomeCitadel").Weight;
        Assert.Equal(Weight(null), Weight("home")); // the nudge adds nothing where the strategist lowered the rule
        Assert.True(Weight("home") < Weight(null) + 1);
        var hold = new Dictionary<string, RuleLevel> { ["WorkHomeCitadel"] = RuleLevel.Hold };
        Assert.DoesNotContain("WorkHomeCitadel", Ids(levels: hold, focus: "home"));
    }

    [Fact]
    public void TheDecisionJsonCarriesTheFocus()
    {
        var decision = JsonSerializer.Deserialize<AutonomousTestActionDecision>(
            """{"action":0,"rationale":"x","targetSector":0,"nextFocus":"income"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("income", decision!.NextFocus);
    }
}
