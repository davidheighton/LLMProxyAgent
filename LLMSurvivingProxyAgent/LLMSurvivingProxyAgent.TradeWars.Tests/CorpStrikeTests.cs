using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpStrikeTests
{
    [Fact]
    public void PlansAStrikeTheTwoFleetsCanFinishTogether()
    {
        // The Soyuz (125,167) and a full Nova (75,000) against a 60,000-fighter Ferengi Marauder of unknown odds.
        StrikePlan? plan = CorpStrike.Plan(60_000, 125_167, 75_000, (1.1, false), 2_000);
        Assert.NotNull(plan);
        Assert.Equal(41_722, plan!.Leave); // a third of the Soyuz: its unknown-hull finishing margin
        Assert.Equal(23_122, plan.DefenderSpend);
    }

    [Fact]
    public void DeclinesWhatTheCapturerTakesAloneOrTheDefenderCannotWearDown()
    {
        Assert.Null(CorpStrike.Plan(35_000, 125_167, 75_000, (1.1, false), 2_000)); // the Soyuz alone suffices
        Assert.Null(CorpStrike.Plan(20_000, 10_000, 75_000, (1.1, false), 2_000));  // too small for a strike
        // A 90,000-fighter Breen Interdictor Warship needs ~61,000 from the defender: 05's 64,171 leaves under the reserve.
        Assert.Null(CorpStrike.Plan(90_000, 125_167, 64_171, (1.1, false), 2_000));
        Assert.NotNull(CorpStrike.Plan(90_000, 125_167, 75_000, (1.1, false), 2_000));
    }

    [Fact]
    public void TheDefenderSalvoStopsAtTheCapturersShareAndItsReserve()
    {
        Assert.Equal(20_240, CorpStrike.DefenderSalvo(60_000, 41_600, 75_000, 1.1));
        Assert.Equal(0, CorpStrike.DefenderSalvo(41_000, 41_600, 75_000, 1.1));
        Assert.Equal(1_000, CorpStrike.DefenderSalvo(60_000, 41_600, 6_000, 1.1)); // keeps its 5,000 reserve
    }
}

public sealed class SoloHuntBudgetTests
{
    [Fact]
    public void AWeakCapturePilotCallsNoStrike()
    {
        Assert.Null(CorpStrike.Plan(89_993, 2_589, 130_000, (1.98, true), 500)); // the Soyuz at 09:21
        Assert.NotNull(CorpStrike.Plan(89_993, 60_000, 130_000, (1.0, true), 500));
    }

    [Fact]
    public void TheCeoBudgetDecidesWhichSoloHuntsAreAffordable()
    {
        long budget = CorpStrike.SoloHuntBudget(18_447_593); // the treasury after the Marauder fight, 2026-11-30 01:14
        Assert.Equal(553_427, budget);
        // The 61,019-fighter Ferengi Marauder at 1.98 losses per kill would cost about 24M in fighters: strike only.
        Assert.False(CorpStrike.SoloHuntAffordable(61_019, 1.98, budget));
        Assert.True(CorpStrike.SoloHuntAffordable(1_500, 1.1, budget)); // a small Bird of Prey still fits
        Assert.False(CorpStrike.SoloHuntAffordable(0, 1.1, budget)); // unknown strength: no solo fight
        Assert.False(CorpStrike.SoloHuntAffordable(1_500, 1.1, null)); // no budget from the CEO yet
        // A grid report of an unknown small hull (a Breen Tradeship) is worth a look; the scan there decides.
        Assert.True(CorpStrike.SoloHuntTripAffordable(0, 1.1, budget));
        Assert.False(CorpStrike.SoloHuntTripAffordable(61_019, 1.98, budget));
    }
}

public sealed class GridStrikeTests
{
    [Fact]
    public void ReadsTheDeployedFighterDisplay()
    {
        string[] lines =
        [
            "Command [TL=00:00:00]:[20784] (?=Help)? : G",
            "                 Deployed  Fighter  Scan",
            " Sector    Fighters    Personal/Corp    Mode",
            "===========================================================",
            "  20784      10,000       Corp         Defensive",
            "  20859           1       Corp         Defensive",
            "   9064           2       Corp         Defensive",
            "                     12,003 Total"
        ];
        Assert.Equal([20784, 20859, 9064], LLMSurvivingProxyAgent.Runtime.DeployedFighterList.Parse(lines));
    }

    [Fact]
    public void BigHullsInGridReportsCallAStrike()
    {
        Assert.True(DeployedFighterList.IsStrikeHull("Interdictor Warship")); // Breen Loshu Shuathoj, 2026-11-29
        Assert.True(DeployedFighterList.IsStrikeHull("Vor'Cha Attack Cruiser"));
        Assert.True(DeployedFighterList.IsStrikeHull("D'Kora Marauder"));
        Assert.False(DeployedFighterList.IsStrikeHull("Probe"));
        Assert.False(DeployedFighterList.IsStrikeHull("Cargo Vessel"));
    }

    [Fact]
    public void PicksOurFighterNextToTheHitAsTheBeacon()
    {
        var ours = new HashSet<int> { 20859, 9064, 5 };
        Assert.Equal(20859, AutonomousTestWorker.PickGridBeacon(20860, [5, 20859], ours, new HashSet<int>(), 23005));
        Assert.Null(AutonomousTestWorker.PickGridBeacon(20860, [5, 20861], ours, new HashSet<int>(), 23005)); // FedSpace only
        Assert.Null(AutonomousTestWorker.PickGridBeacon(20860, [20859], ours, new HashSet<int> { 20859 }, 23005)); // alien territory
    }

    [Fact]
    public void MatchesTheReportedAlienOnTheHoloScan()
    {
        var seen = new LLMSurvivingProxyAgent.Core.SectorAlien("Breen", "Captain", "Loshu Shuathoj", 89_998, "Interdictor Warship");
        Assert.True(AutonomousTestWorker.SameAlien("Breen Loshu Shuathoj", seen));
        Assert.False(AutonomousTestWorker.SameAlien("Klingon Koz'rak", seen));
    }
}
