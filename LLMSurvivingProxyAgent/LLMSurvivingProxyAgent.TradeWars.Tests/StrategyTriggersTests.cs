using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class StrategyTriggersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(12_000_000L, 24_000_000L, "rose from 12,000,000 to 24,000,000")]
    [InlineData(40_000_000L, 28_000_000L, "fell from 40,000,000 to 28,000,000")]
    [InlineData(40_000_000L, 46_000_000L, null)] // under a quarter
    [InlineData(4_000_000L, 8_000_000L, null)] // under five million
    [InlineData(null, 30_000_000L, null)]
    public void OnlyABigTreasuryMoveIsNews(long? before, long? now, string? expected)
    {
        string? said = StrategyTriggers.TreasuryMoved(before, now);
        if (expected is null) Assert.Null(said); else Assert.Contains(expected, said);
    }

    [Theory]
    [InlineData("Banked 871,238 credits in the Halcyon 01-1011-7 treasury: the Treasury has 12,799,722.", true)]
    [InlineData("Halcyon 01-1011-7: 9,889 more fighters now guard the treasury.", true)]
    [InlineData("Left 0 fighters on Meridian 01-0947-1 and deposited 3,672,411 credits: ...", true)]
    [InlineData("Did not deposit: Halcyon 01-1011-7 could not be brought to 10,000 fighters (the guard every deposit asks for).", false)]
    [InlineData("Halcyon 01-1011-7: after a withdrawal the Treasury has 11,921,997 credits.", false)]
    public void AnEarnerHearsThatTheTreasuryHasItsGuard(string post, bool guarded) =>
        Assert.Equal(guarded, AutonomousTestWorker.TellsOfAGuard(post));

    [Fact]
    public void ACitadelIsNewsWhenItRisesNotWhenItIsFirstSeen()
    {
        Assert.Empty(StrategyTriggers.CitadelsFinished([], [("Farm 1", 3)]));
        Assert.Empty(StrategyTriggers.CitadelsFinished([("Farm 1", 5)], [("Farm 1", 5), ("Farm 2", 4)])); // missed by the last list
        Assert.Empty(StrategyTriggers.CitadelsFinished([("Farm 1", 3)], [("Farm 1", 3)]));
        Assert.Equal(["The citadel on Farm 1 reached level 3.", "The citadel on Farm 2 reached level 1."],
            StrategyTriggers.CitadelsFinished([("Farm 1", 2)], [("Farm 1", 3), ("Farm 2", 1)]));
    }

    [Fact]
    public void AnEventWaitsForTheSpacingAndIsThenToldOnce()
    {
        var triggers = new StrategyTriggers();
        Assert.Null(triggers.Take(null, Now.AddHours(-1), Now));
        Assert.True(triggers.Note("distress 02", "02 is under attack.", Now));
        Assert.Null(triggers.Take(null, Now.AddMinutes(-9), Now)); // kept, not lost
        Assert.Equal("02 is under attack.", triggers.Take(null, Now.AddMinutes(-9), Now.AddMinutes(1)));
        Assert.Null(triggers.Take(null, Now.AddHours(-1), Now.AddMinutes(20)));
    }

    [Fact]
    public void OneLongAttackDoesNotCallTheStrategistEveryTenMinutes()
    {
        var triggers = new StrategyTriggers();
        Assert.True(triggers.Note("home 22240", "An enemy is in the home sector.", Now));
        Assert.False(triggers.Note("home 22240", "An enemy is in the home sector.", Now.AddMinutes(44)));
        Assert.True(triggers.Note("home 22240", "An enemy is in the home sector.", Now.AddMinutes(45)));
    }
}
