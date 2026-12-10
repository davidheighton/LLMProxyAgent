using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PolicyRegistryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RuleIdsAndTunableIdsAreUnique()
    {
        Assert.Equal(PolicyRegistry.Rules.Count, PolicyRegistry.Rules.Select(rule => rule.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(PolicyRegistry.Tunables.Count, PolicyRegistry.Tunables.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void DefaultWeightsReproduceTheCascadeOrder()
    {
        Assert.Equal(PolicyRegistry.Rules.Select(rule => rule.Id), PolicyRegistry.DefaultOrder().Select(rule => rule.Id));
    }

    [Fact]
    public void EveryTunableDefaultLiesInsideItsRange()
    {
        foreach (TunableDefinition item in PolicyRegistry.Tunables)
        {
            Assert.InRange(item.Default, item.Minimum, item.Maximum);
        }
    }

    [Fact]
    public void TunableDefaultsEqualTheConstantsTheCodeUsedBefore()
    {
        Assert.Equal(AutonomousTestWorker.EarnerModeOnBelow, PolicyRegistry.Tunable("earner.on_below")!.Default);
        Assert.Equal(AutonomousTestWorker.EarnerModeOffAbove, PolicyRegistry.Tunable("earner.off_above")!.Default);
        Assert.Equal(AutonomousTestWorker.StrikeFuelReserve, PolicyRegistry.Tunable("fuel.strike_reserve")!.Default);
        Assert.Equal(CorpPlanetSellOff.SellFromFill, PolicyRegistry.Tunable("sell_off.sell_from_fill")!.Default);
        Assert.Equal(CorpPlanetSellOff.KeepFill, PolicyRegistry.Tunable("sell_off.keep_fill")!.Default);
    }

    [Fact]
    public void EveryRuleTheCascadeLedgersIsRegistered()
    {
        string? dir = AppContext.BaseDirectory;
        string? file = null;
        while (dir is not null && file is null)
        {
            string candidate = Path.Combine(dir, "LLMSurvivingProxyAgent.Runtime", "AutonomousTestWorker.cs");
            file = File.Exists(candidate) ? candidate : null;
            dir = Path.GetDirectoryName(dir);
        }
        if (file is null)
        {
            return; // the source tree is not beside the test run
        }
        var ids = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"\[""([A-Za-z]+)""\] = async")
            .Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.NotEmpty(ids);
        Assert.All(ids, id => Assert.NotNull(PolicyRegistry.Rule(id)));
        Assert.All(PolicyRegistry.Rules, rule => Assert.Contains(rule.Id, ids));
    }

    [Fact]
    public void ADefaultIsReturnedUntilAChangeIsMadeAndAfterItExpires()
    {
        var values = new PolicyValues();
        Assert.Equal(400_000, values.Get("rearm.class_zero_min_credits", Now));
        Assert.Equal(PolicyChangeResult.Accepted,
            values.Set("rearm.class_zero_min_credits", 150_000, "strategist", "the capture pilot needs a cheaper re-arm", Now.AddHours(2), Now));
        Assert.Equal(150_000, values.Get("rearm.class_zero_min_credits", Now.AddHours(1)));
        Assert.Equal(400_000, values.Get("rearm.class_zero_min_credits", Now.AddHours(3)));
    }

    [Fact]
    public void ChangesAreClampedAndBadOnesRefused()
    {
        var values = new PolicyValues();
        Assert.Equal(PolicyChangeResult.Clamped, values.Set("hunt.budget_share", 0.5, "strategist", "hunt hard", Now.AddHours(1), Now));
        Assert.Equal(0.05, values.Get("hunt.budget_share", Now));
        Assert.Equal(PolicyChangeResult.UnknownTunable, values.Set("nope", 1, "x", "y", Now.AddHours(1), Now));
        Assert.Equal(PolicyChangeResult.ReasonMissing, values.Set("hunt.budget_share", 0.01, "x", " ", Now.AddHours(1), Now));
        Assert.Equal(PolicyChangeResult.BadExpiry, values.Set("hunt.budget_share", 0.01, "x", "y", Now.AddMinutes(-1), Now));
        Assert.Equal(PolicyChangeResult.BadExpiry, values.Set("hunt.budget_share", 0.01, "x", "y", Now.AddDays(3), Now));
        Assert.Equal(PolicyChangeResult.NotANumber, values.Set("hunt.budget_share", double.NaN, "x", "y", Now.AddHours(1), Now));
    }

    [Fact]
    public void TheEarnerDecisionUsesTheTunedThresholds()
    {
        Assert.Null(AutonomousTestWorker.EarnerModeDecision(false, 7_000_000, TimeSpan.FromHours(3)));
        Assert.True(AutonomousTestWorker.EarnerModeDecision(false, 7_000_000, TimeSpan.FromHours(3), onBelow: 8_000_000));
    }
}

public sealed class PilotFundingFloorTests
{
    [Fact]
    public void APilotTooPoorToRearmIsFundedWhateverTheReserve()
    {
        // Treasury 6M under a 15M reserve: the old draw was zero.
        long draw = AutonomousTestWorker.HunterTreasuryDraw(45_000, 143_000, 6_000_000, 15_000_000, pilotFunding: true);
        Assert.Equal(800_000 - 143_000, draw);
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(45_000, 143_000, 6_000_000, 15_000_000)); // other hunters keep the reserve
    }

    [Fact]
    public void TheFloorIsCappedAtTwiceTheRearmLineAndAThirdOfTheTreasury()
    {
        Assert.Equal(500_000, AutonomousTestWorker.HunterTreasuryDraw(45_000, 143_000, 1_500_000, 15_000_000, pilotFunding: true));
    }

    [Fact]
    public void APilotWithEnoughCashIsNotFundedUnderTheReserve()
    {
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(45_000, 500_000, 6_000_000, 15_000_000, pilotFunding: true));
    }
}
