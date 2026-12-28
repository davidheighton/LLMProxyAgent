using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ProbeVettingTests
{
    private static ProbedSector Sector(int? fighters = null, string? owner = null, int? mines = null, params string[] occupants) =>
        new(500, null, null, null, fighters, owner, null, mines, [], occupants);

    private static readonly string Keldon = "Cardassian Gul Dukat, w/ 50,000 ftrs,";

    [Fact]
    public void NoProbeReadingGoesOnTheOlderFigure()
    {
        ProbeVerdict verdict = ProbeVetting.Vet(null, "Gul Dukat", _ => false);

        Assert.True(verdict.Go);
        Assert.Null(verdict.AlienFighters);
    }

    [Fact]
    public void TheTargetsOwnFightersComeFromTheProbeNotTheGridReport()
    {
        ProbeVerdict verdict = ProbeVetting.Vet(Sector(occupants: Keldon), "Gul Dukat", fighters => fighters <= 60_000);

        Assert.True(verdict.Go);
        Assert.Equal(50_000, verdict.AlienFighters);
    }

    [Fact]
    public void ATargetTooBigForTwoShipsIsSkippedWithItsRealCount()
    {
        ProbeVerdict verdict = ProbeVetting.Vet(Sector(occupants: Keldon), "Gul Dukat", fighters => fighters <= 20_000);

        Assert.False(verdict.Go);
        Assert.Equal(50_000, verdict.AlienFighters);
        Assert.Contains("too many", verdict.Reason);
    }

    [Fact]
    public void AnAlienThatHasMovedOnIsSkippedWithoutAJump()
    {
        ProbeVerdict verdict = ProbeVetting.Vet(Sector(), "Gul Dukat", _ => true);

        Assert.False(verdict.Go);
        Assert.Contains("no longer", verdict.Reason);
    }

    [Fact]
    public void AGuardedOrMinedSectorIsSkippedButOurOwnFightersAreNot()
    {
        Assert.False(ProbeVetting.Vet(Sector(5_000, "belong to Rylos", occupants: Keldon), "Gul Dukat", _ => true).Go);
        Assert.False(ProbeVetting.Vet(Sector(mines: 200, occupants: Keldon), "Gul Dukat", _ => true).Go);
        Assert.True(ProbeVetting.Vet(Sector(5_000, "belong to your Corp", occupants: Keldon), "Gul Dukat", _ => true).Go);
    }

    [Fact]
    public void OnlyALossInTheTargetSectorSaysTheTargetIsGuarded()
    {
        // Corp-a, 2026-12-26 12:40: lost in 19446, beside StarDock, on its way to 13087.
        EtherProbeReport onTheWay = EtherProbeParser.Parse(13087,
            ["Probe entering sector : 6423", "Probe entering sector : 19446", "Probe Destroyed!", "Probe Self Destructs"]);
        Assert.Equal(19446, ProbeVetting.LostIn(onTheWay));
        Assert.DoesNotContain(onTheWay.Sectors, sector => sector.Sector == onTheWay.Target);
        Assert.Null(ProbeVetting.LostIn(EtherProbeParser.Parse(500, ["Probe entering sector : 500", "Probe Self Destructs"])));
    }

    [Fact]
    public void ScoutingStaysOutOfASectorThatDestroyedAProbeForADay()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var lost = new Dictionary<int, DateTimeOffset> { [6493] = now.AddHours(-2), [12314] = now.AddHours(-25) };
        Assert.True(AutonomousTestWorker.ProbeRecentlyLost(lost, 6493, now));
        Assert.False(AutonomousTestWorker.ProbeRecentlyLost(lost, 12314, now));
        Assert.False(AutonomousTestWorker.ProbeRecentlyLost(lost, 500, now));
    }
}
