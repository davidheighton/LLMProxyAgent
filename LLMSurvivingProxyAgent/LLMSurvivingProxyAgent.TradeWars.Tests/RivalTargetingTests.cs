using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class RivalTargetingTests
{
    private static readonly SectorRival[] Traders =
    [
        new("Captain Zed", 4, 3_000, "Merchant Cruiser"),
        new("Captain Mara", 1, 9_000, "CargoTran"),
        new("Pilot Dax", null, 500, "Scout Marauder"),
        new("Commander Ours", 4, 100, "Scout")
    ];

    [Fact]
    public void OurShipOurCorpAndOurMatesAreNeverRivals()
    {
        var rivals = AutonomousTestWorker.RivalShips(Traders, "Mara", 1, ["Dax"]);
        Assert.Equal(["Captain Zed", "Commander Ours"], rivals.Select(rival => rival.Name));
    }

    [Fact]
    public void ANameShownWithATitleMatchesTheKnownName()
    {
        var rivals = AutonomousTestWorker.RivalShips([new SectorRival("Lieutenant Mara", null, 10, null)], "Mara", null, []);
        Assert.Empty(rivals);
    }

    [Fact]
    public void DefensiveTakesOnlyAProvokingRivalWeOutnumber()
    {
        SectorRival zed = Traders[0];
        Assert.Null(AutonomousTestWorker.ChooseRival(RivalPosture.Defensive, Traders, 50_000, _ => false, _ => true));
        Assert.Equal(zed, AutonomousTestWorker.ChooseRival(RivalPosture.Defensive, Traders, 50_000, rival => rival == zed, _ => true));
    }

    [Fact]
    public void OpportunisticTakesTheWeakestRivalWeOutnumberThreeToOne()
    {
        var chosen = AutonomousTestWorker.ChooseRival(RivalPosture.Opportunistic, Traders, 12_000, _ => false, _ => true);
        Assert.Equal("Commander Ours", chosen?.Name); // the weakest in the list (the caller filters out our own)
    }

    [Fact]
    public void ARivalWithBadOddsIsLeftAlone()
    {
        Assert.Null(AutonomousTestWorker.ChooseRival(RivalPosture.War, Traders, 100_000, _ => true, _ => false));
    }
}
