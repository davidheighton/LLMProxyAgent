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
        Assert.Contains("normal waits x3 (its interval, a planet without its drive yet, or the CEO away or carrying cargo).", lines[0]);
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
    public void AGateMetOnceByARunningRuleIsLeftOut()
    {
        var ledger = new RuleLedger();
        ledger.Record("RunPlanetTrade", true, Now);
        for (int pass = 0; pass < 60; pass++)
        {
            ledger.Record("RunPlanetTrade", false, Now);
        }
        ledger.NoteBlocked("RunPlanetTrade", "no fresh survey of Farm 1", Now);
        Assert.DoesNotContain("survey", Assert.Single(ledger.Lines(Now, TimeSpan.FromHours(1))));
    }

    [Fact]
    public void ARulesOwnClockIsNotShownAsAnObstacle()
    {
        // Corp-a's digest, 2026-12-26 19:06: RunPlanetTrade ran 29 times, and the strategist asked for the CEO's return.
        var ledger = new RuleLedger();
        ledger.Record("RunPlanetTrade", true, Now);
        ledger.NoteBlocked("RunPlanetTrade", "waiting for the next trade interval", Now);
        ledger.NoteBlocked("RunPlanetTrade", "CEO not in the home sector", Now);
        ledger.NoteBlocked("RunPlanetTrade", "tow active", Now);

        string line = Assert.Single(ledger.Lines(Now, TimeSpan.FromHours(1)));

        Assert.Contains("blocked by 'tow active' x1; normal waits x2", line);
        Assert.EndsWith("no action needed.", line);
        Assert.DoesNotContain("'CEO not", line);
    }

    [Fact]
    public void AGateTheRuleHasLeftBehindIsNotShown()
    {
        // Corp-b, 2026-12-27 00:30: the sell-off had just run without Farm 5, and the drive was all the planet trade still lacked.
        var ledger = new RuleLedger();
        for (int minute = 0; minute < 3; minute++)
        {
            ledger.NoteBlocked("RunPlanetSellOff", "no fresh survey of Farm 5", Now.AddMinutes(minute));
            ledger.NoteBlocked("RunPlanetTrade", "no TransWarp drive; no fresh survey of Farm 5", Now.AddMinutes(minute));
        }
        ledger.Record("RunPlanetSellOff", true, Now.AddMinutes(5));
        ledger.NoteBlocked("RunPlanetTrade", "no TransWarp drive", Now.AddMinutes(5));
        ledger.NoteBlocked("RunPlanetTrade", "CEO not in the home sector", Now.AddMinutes(6));

        string text = string.Join(' ', ledger.Lines(Now.AddMinutes(7), TimeSpan.FromHours(1)));

        Assert.DoesNotContain("Farm 5", text);
        Assert.Contains("blocked by 'no TransWarp drive' x1", text);
        Assert.Contains("Rule RunPlanetSellOff: ran 1", text);
    }

    [Fact]
    public void AGateMetAfterTheLastRunIsShown()
    {
        var ledger = new RuleLedger();
        ledger.Record("R", true, Now);
        ledger.NoteBlocked("R", "tow active", Now.AddMinutes(1));
        Assert.Contains("'tow active' x1", Assert.Single(ledger.Lines(Now.AddMinutes(2), TimeSpan.FromHours(1))));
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
