using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ReflexAnalystTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static RuleStats Stats(string rule, int claimed, int passed, params (string Reason, int Count)[] blocked) =>
        new(rule, claimed, passed, blocked.Select(item => new KeyValuePair<string, int>(item.Reason, item.Count)).ToArray());

    [Fact]
    public void ARuleThatFoundNothingToDoIsNotStarved()
    {
        Assert.Empty(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetSellOff", 0, 720, (RuleLedger.FoundNothing, 545))], Hour));
        var ledger = new RuleLedger();
        ledger.NoteBlocked("RunPlanetTrade", RuleLedger.FoundNothing, DateTimeOffset.UtcNow);
        string line = Assert.Single(ledger.Lines(DateTimeOffset.UtcNow, Hour));
        Assert.Contains("found nothing that pays, and looks again by itself", line);
        Assert.DoesNotContain("blocked by", line);
        Assert.Contains("no action needed", line);
    }

    [Fact]
    public void AStarvedRuleWithATunableGateProposesThatTunable()
    {
        var proposals = ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetSellOff", 0, 3000, ("waiting for the next sell-off interval", 2900))], Hour);
        RuleProposal proposal = Assert.Single(proposals);
        Assert.Equal("starved-rule", proposal.Kind);
        Assert.Contains("sell_off.interval_minutes", proposal.Text);
        Assert.Contains("lower", proposal.Text);
    }

    [Fact]
    public void AProposalIsDroppedOnceItsRuleHasRun()
    {
        const string text = "learner-1cd627-01 (ops): RunPlanetSellOff never ran in the last 1 h; its top gate was 'waiting for the next sell-off interval' (709 cycles).";
        Assert.True(ReflexAnalyst.StillHolds(text, "learner-1cd627-01", [Stats("RunPlanetSellOff", 0, 1181)]));
        Assert.False(ReflexAnalyst.StillHolds(text, "learner-1cd627-01", [Stats("RunPlanetSellOff", 1, 1181)]));
        // A mate's rule is not in this member's ledger, and other proposals say nothing the ledger can refute.
        Assert.True(ReflexAnalyst.StillHolds(text, "learner-1cd627-02", [Stats("RunPlanetSellOff", 1, 1181)]));
        Assert.True(ReflexAnalyst.StillHolds("learner-1cd627-01 (ops): RunPlanetRoutine took 91% of the 157 cycles claimed.", "learner-1cd627-01",
            [Stats("RunPlanetRoutine", 48, 1162)]));
    }

    [Fact]
    public void AStarvedRuleWithNoTunableSaysSo()
    {
        RuleProposal proposal = Assert.Single(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetTrade", 0, 900, ("tow active", 800))], Hour));
        Assert.Contains("No tunable covers that gate", proposal.Text);
        // The CEO out on its work is no starved rule.
        Assert.Empty(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetTrade", 0, 900, ("CEO not in the home sector", 800))], Hour));
    }

    [Fact]
    public void ARuleThatRanOrWasOnlyLightlyBlockedIsNotReported()
    {
        Assert.Empty(ReflexAnalyst.Analyze([Stats("RunPlanetTrade", 3, 900, ("CEO not in the home sector", 800))], Hour));
        Assert.Empty(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetTrade", 0, 900, ("CEO not in the home sector", 10))], Hour));
    }

    [Fact]
    public void ACeoOnlyRoutineBlockedOnAnotherMemberIsNotStarved()
    {
        Assert.Empty(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("RunPlanetSellOff", 0, 3000, (ReflexAnalyst.NotThisMembersRoutine, 2900))], Hour));
    }

    [Fact]
    public void ARuleThatTakesMostCyclesIsReportedAsCrowding()
    {
        var proposals = ReflexAnalyst.Analyze([Stats("HuntVillain", 400, 10), Stats("WorkHomeCitadel", 20, 500), Stats("RunPlanetSellOff", 0, 50)], Hour);
        RuleProposal proposal = Assert.Single(proposals);
        Assert.Equal(("crowding-rule", "HuntVillain"), (proposal.Kind, proposal.Target));
    }

    [Fact]
    public void AMemberThatClaimedNothingIsReportedIdle()
    {
        RuleProposal proposal = Assert.Single(ReflexAnalyst.Analyze([Stats("HuntVillain", 0, 400), Stats("WorkHomeCitadel", 0, 300)], Hour));
        Assert.Equal("idle-member", proposal.Kind);
    }

    [Fact]
    public void SafetyRulesAreNeverProposedForChange()
    {
        Assert.Empty(ReflexAnalyst.Analyze([Stats("WorkHomeCitadel", 5, 0), Stats("AnswerDistress", 0, 500, ("some gate", 400))], Hour));
    }

    [Fact]
    public void TunableAdjustmentsAreParsedAndSanitizedToAdjustableTunables()
    {
        CorpStrategyDirectives parsed = OllamaCorpStrategyProvider.Parse("""
            {"assessment":"a","priority":"economy","huntBudgetShare":0.02,"colonizing":true,"treasuryReserve":2000000,
             "lessons":[],"corpMessage":"","roleRecommendations":[],"ruleAdjustments":[],
             "tunableAdjustments":[{"tunable":"sell_off.interval_minutes","value":10,"why":"capital is short"},
                                   {"tunable":"hunt.budget_share","value":0.04,"why":"not wired"},
                                   {"tunable":"nope","value":1,"why":"x"}]}
            """);
        Assert.Equal(3, parsed.TunableAdjustments.Count);
        CorpStrategyDirectives safe = CorpStrategist.Sanitize(parsed, CorpStrategist.Defaults(0.03, 2_000_000), ["m"]);
        Assert.Equal("sell_off.interval_minutes", Assert.Single(safe.TunableAdjustments).Tunable);
    }

    [Fact]
    public void AnOutOfRangeTunableMoveIsClampedAndTheBriefListsOnlyAdjustableOnes()
    {
        var values = new PolicyValues();
        DateTimeOffset now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(PolicyChangeResult.Clamped, values.Set("sell_off.interval_minutes", 1, "strategist", "capital", now.AddHours(3), now));
        Assert.Equal(5, values.Get("sell_off.interval_minutes", now));
        string brief = OllamaCorpStrategyProvider.RuleBrief();
        Assert.Contains("sell_off.interval_minutes", brief);
        Assert.DoesNotContain("hunt.budget_share", brief);
    }
}
