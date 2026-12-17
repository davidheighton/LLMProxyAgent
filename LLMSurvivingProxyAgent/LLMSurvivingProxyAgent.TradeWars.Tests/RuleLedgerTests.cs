using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class RuleLedgerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CountsClaimedAndPassedCyclesPerRule()
    {
        var ledger = new RuleLedger();
        ledger.Record("A", true, Now);
        ledger.Record("A", false, Now);
        ledger.Record("A", false, Now.AddMinutes(1));
        RuleStats stats = Assert.Single(ledger.Snapshot(Now.AddMinutes(2), TimeSpan.FromHours(1)));
        Assert.Equal((1, 2), (stats.Claimed, stats.Passed));
    }

    [Fact]
    public void ARuleThatNeverRanWithAGateIsListedFirstWithItsReason()
    {
        var ledger = new RuleLedger();
        ledger.Record("Busy", true, Now);
        ledger.Record("Starved", false, Now);
        ledger.NoteBlocked("Starved", "CEO not in the home sector", Now);
        ledger.NoteBlocked("Starved", "CEO not in the home sector", Now.AddMinutes(1));
        ledger.NoteBlocked("Starved", "holds not empty", Now.AddMinutes(1));
        IReadOnlyList<string> lines = ledger.Lines(Now.AddMinutes(2), TimeSpan.FromHours(1));
        Assert.StartsWith("Rule Starved: ran 0", lines[0]);
        Assert.Contains("'CEO not in the home sector' x2", lines[0]);
        Assert.Contains("Rule Busy: ran 1", lines[1]);
    }

    [Fact]
    public void QuietPassesWithNoNamedGateAreNotListed()
    {
        var ledger = new RuleLedger();
        ledger.Record("Quiet", false, Now);
        Assert.Empty(ledger.Lines(Now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void CountsOutsideTheWindowAreLeftOut()
    {
        var ledger = new RuleLedger();
        ledger.Record("Old", true, Now);
        Assert.Empty(ledger.Snapshot(Now.AddHours(2), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void ReasonsPerRuleAreCapped()
    {
        var ledger = new RuleLedger();
        for (int i = 0; i < 40; i++)
        {
            ledger.NoteBlocked("R", $"reason {i}", Now);
        }
        Assert.True(ledger.Snapshot(Now, TimeSpan.FromHours(1)).Single().Blocked.Count <= 12);
    }
}
