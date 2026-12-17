using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FedSpaceProtectionTests
{
    private const int StarDockSector = 23005;

    [Theory]
    // StarDock's FedSpace: a haven only for good players under 1,000 experience.
    [InlineData(0L, 0L, StarDockSector, true)]
    [InlineData(500L, 999L, StarDockSector, true)]
    // Veterans (the Soyuz pilot had 143,182 exp at 109,651 alignment) and evil players are attackable there.
    [InlineData(109_651L, 143_182L, StarDockSector, false)]
    [InlineData(100L, 1_000L, StarDockSector, false)]
    [InlineData(-1L, 10L, StarDockSector, false)]
    // Sectors 1-10 follow the same rule (user, 2026-12-01): safer than open space, but a veteran is attackable there by
    // aliens that wander in and by other players.
    [InlineData(109_651L, 143_182L, 1, false)]
    [InlineData(0L, 1_000_000L, 10, false)]
    [InlineData(500L, 999L, 1, true)]
    [InlineData(100L, null, 5, false)]
    [InlineData(-1L, 10L, 1, false)]
    [InlineData(109_651L, 143_182L, 11, false)]
    // Unknown alignment or experience is treated as unprotected, never as safe.
    [InlineData(null, 10L, StarDockSector, false)]
    [InlineData(null, 10L, 1, false)]
    [InlineData(100L, null, StarDockSector, false)]
    public void FedSpaceProtectsOnlyNewGoodPlayers(
        long? alignment, long? experience, int sector, bool protects)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(sector, 1_000_000, 0, new Ship("Meridian Interdictor", "Learner", "Soyuz Destroyer", sector, 90_000, now), now)
        {
            Alignment = alignment,
            Experience = experience
        };

        Assert.Equal(protects, AutonomousTestWorker.FedSpaceProtects(snapshot, sector));
    }

    [Theory]
    [InlineData(109_651L, true)]  // a good veteran may flee to Sol (user, 2026-12-01), though it must not stay there
    [InlineData(0L, true)]
    [InlineData(-1L, false)]      // an evil player has no refuge in FedSpace
    [InlineData(null, false)]
    public void SolIsAFleeRefugeForGoodPlayersOnly(long? alignment, bool refuge)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(5_000, 1_000_000, 0, null, now) { Alignment = alignment, Experience = 143_182 };
        Assert.Equal(refuge, AutonomousTestWorker.SolIsFleeRefuge(snapshot));
    }
}
