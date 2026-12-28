using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class StrategistGuardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 3, 27, 0, TimeSpan.Zero);

    private static RuleStats Stats(string rule, int claimed, int passed, params string[] gates) =>
        new(rule, claimed, passed, gates.Select(gate => new KeyValuePair<string, int>(gate, 100)).ToArray());

    [Fact]
    public void AnEarlierPlaceIsRefusedForACeoRuleThatAlreadyHasItsTurn()
    {
        // Corp-a's ledger of 2026-12-27 03:27: the sell-off was asked in every cycle and never ran.
        RuleStats[] hour = [Stats("RunPlanetSellOff", 0, 740, "CEO not in the home sector"), Stats("RunCeoMaintenance", 5, 735)];
        Assert.Contains("740 of 740", StrategistGuard.RuleRequestIsIdle("RunPlanetSellOff", RuleLevel.High, hour));
        Assert.Null(StrategistGuard.RuleRequestIsIdle("RunPlanetSellOff", RuleLevel.Hold, hour));
        // Starved: other rules took most cycles before it was asked.
        Assert.Null(StrategistGuard.RuleRequestIsIdle("RunPlanetSellOff", RuleLevel.High,
            [Stats("RunPlanetSellOff", 0, 200), Stats("RunCeoMaintenance", 500, 240)]));
        // The CEO's ledger says nothing about other members' rules, and little just after a start.
        Assert.Null(StrategistGuard.RuleRequestIsIdle("HuntVillain", RuleLevel.High, [Stats("HuntVillain", 0, 740)]));
        Assert.Null(StrategistGuard.RuleRequestIsIdle("RunPlanetSellOff", RuleLevel.High, [Stats("RunPlanetSellOff", 0, 9)]));
        Assert.Null(StrategistGuard.RuleRequestIsIdle("RunPlanetSellOff", RuleLevel.High, []));
    }

    [Fact]
    public void AShorterIntervalIsRefusedWhenTheIntervalStopsNothing()
    {
        RuleStats[] away = [Stats("RunPlanetSellOff", 0, 740, "CEO not in the home sector")];
        RuleStats[] waiting = [Stats("RunPlanetSellOff", 0, 740, "waiting for the next sell-off interval")];
        Assert.NotNull(StrategistGuard.TunableRequestIsIdle("sell_off.interval_minutes", 15, 30, false, away));
        Assert.Null(StrategistGuard.TunableRequestIsIdle("sell_off.interval_minutes", 15, 30, false, waiting));
        Assert.Null(StrategistGuard.TunableRequestIsIdle("sell_off.interval_minutes", 60, 30, false, away));
        // Its value already: nothing to do for a default, a renewal for a change in force.
        Assert.NotNull(StrategistGuard.TunableRequestIsIdle("planet.shield_refill", 1, 1, false, away));
        Assert.Null(StrategistGuard.TunableRequestIsIdle("planet.shield_refill", 0, 0, true, away));
        Assert.NotNull(StrategistGuard.TunableRequestIsIdle("planet_trade.interval_minutes", 5, 10, false, [])); // 10 is its lowest
    }

    [Fact]
    public void ASettingIsNotTurnedBackWithinThreeHours()
    {
        var guard = new StrategistGuard();
        Assert.True(guard.MayMove("sell_off.interval_minutes", 30, 15, Now));
        Assert.False(guard.MayMove("sell_off.interval_minutes", 15, 30, Now.AddMinutes(45)));
        Assert.True(guard.MayMove("sell_off.interval_minutes", 15, 15, Now.AddMinutes(90)));
        Assert.True(guard.MayMove("sell_off.interval_minutes", 15, 10, Now.AddMinutes(100))); // further the same way
        Assert.False(guard.MayMove("sell_off.interval_minutes", 10, 30, Now.AddHours(4)));
        Assert.True(guard.MayMove("sell_off.interval_minutes", 10, 30, Now.AddMinutes(100).AddHours(3)));
        Assert.True(guard.MayMove("planet.shield_refill", 1, 0, Now)); // each setting on its own
    }

    [Fact]
    public void TheThreeSettingsKeepTheirLastValueWhenTurnedBackTooSoon()
    {
        var guard = new StrategistGuard();
        var refused = new List<string>();
        CorpStrategySettings first = guard.Steady(new(0.04, false, 8_000_000), new(0.03, true, 15_000_000), Now, refused);
        Assert.Equal(new CorpStrategySettings(0.04, false, 8_000_000), first);
        Assert.Empty(refused);
        CorpStrategySettings second = guard.Steady(new(0.05, true, 15_000_000), first, Now.AddMinutes(45), refused);
        Assert.Equal(new CorpStrategySettings(0.05, false, 8_000_000), second);
        Assert.Equal(2, refused.Count);
        Assert.Equal(new CorpStrategySettings(0.05, true, 15_000_000),
            guard.Steady(new(0.05, true, 15_000_000), second, Now.AddHours(4), refused));
    }

    [Fact]
    public void TheStrategistIsToldBothRules()
    {
        string brief = OllamaCorpStrategyProvider.RuleBrief();
        Assert.Contains("three hours before it can be turned back", brief);
        Assert.Contains("already has its turn every cycle", brief);
    }

    [Fact]
    public async Task ACorpMemberGetsItsObjectiveWithoutAReview()
    {
        // No store and no review service: any use of them would throw.
        var provider = new StrategicReviewAutonomousActionObjectiveProvider(null!, null!, null!,
            new ModelConfiguration("Ollama", "qwen3:4b", new Uri("http://localhost:11434/")), corpMember: true);
        provider.RequestStrategicReview("meridian", "Synchronization recovered.");
        AutonomousActionObjective? objective = await provider.GetOrCreateActiveObjectiveAsync(
            "meridian", new GameSnapshot(1, 1_000, 10, null, DateTimeOffset.UtcNow));
        Assert.Same(StrategicReviewAutonomousActionObjectiveProvider.CorpMemberObjective, objective);
        string text = objective!.Goal + " " + objective.Rationale;
        Assert.DoesNotContain("StarDock", text); // a goal that names it starts a trip
        Assert.False(AutonomousTestWorker.IsHoldsObjective(text));
    }
}
