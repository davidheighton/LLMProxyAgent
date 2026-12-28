using MTC;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FighterAssaultTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly SectorAssaultOrder Order = new(500, 60_000, 2.0, Now.AddMinutes(10));

    [Fact]
    public void AnOrderFightsOnlyInItsOwnSector()
    {
        string[] onTheWay = ["Sector  : 500 in uncharted space.", "Warps to Sector(s) :  499", "Sector  : 499 in uncharted space.",
            "Fighters: 50 (belong to Zed) [Toll]", "Option? (A,D,I,R,P,S,?):?"];
        string[] arrived = ["Sector  : 499 in uncharted space.", "Sector  : 500 in uncharted space.", "Fighters: 8,000 (belong to Zed) [Defensive]"];

        Assert.Null(FighterAssault.OrderFor(Order, onTheWay, Now));
        Assert.Equal(Order, FighterAssault.OrderFor(Order, arrived, Now));
        Assert.Null(FighterAssault.OrderFor(Order, ["Option? (A,D,I,R,P,S,?):?"], Now)); // no sector shown: do not guess
        Assert.Null(FighterAssault.OrderFor(Order, arrived, Now.AddMinutes(11)));
        Assert.Null(FighterAssault.OrderFor(null, arrived, Now));
    }

    [Theory]
    [InlineData(30_000, 20_000, 0)] // below the 2x minimum: was a 30,000-fighter attack
    [InlineData(30_000, null, 0)] // odds never shown
    [InlineData(null, 20_000, 0)]
    [InlineData(30_000, 10_000, 15_100)]
    [InlineData(null, 10_000, 15_100)] // the prompt's own maximum stands for our fighters
    public void APlanetWaveIsNothingWhenTheOddsAreRefusedOrUnknown(int? ours, int? theirs, int expected) =>
        Assert.Equal(expected, FighterAssault.PlanetWave(Order, ours, theirs, 30_000));

    [Theory]
    [InlineData(0, false)] // undefended: was aborted
    [InlineData(10_000, false)]
    [InlineData(20_000, true)] // below the 2x minimum
    public void ALandingIsAbortedOnlyForDefendersTooStrong(int shown, bool aborts) =>
        Assert.Equal(aborts, FighterAssault.AbortsLanding(Order, 30_000, shown));

    [Theory]
    [InlineData("belong to Corp#2, Halcyon Syndicate", true)]
    [InlineData("belong to Zed", true)]
    [InlineData("belong to your Corp", false)]
    [InlineData("yours", false)]
    [InlineData("The Cardassians", false)]
    [InlineData("the Ferrengi", false)]
    [InlineData("belong to aliens", false)]
    public void OnlyAnotherPlayersFightersAreARivalGuard(string owner, bool rival) =>
        Assert.Equal(rival, FighterAssault.IsRivalGuardOwner(owner));
}