using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class TrappedPilotTests
{
    [Theory]
    [InlineData(3L, 29974, 20, true)]
    [InlineData(3L, 29974, 5, false)]      // just arrived
    [InlineData(5_000L, 29974, 20, false)] // can pay its way
    [InlineData(3L, 25361, 20, false)]     // at home
    [InlineData(null, 29974, 20, false)]
    public void OnlyABrokePilotStuckAwayFromHomeIsStranded(long? credits, int sector, int minutes, bool stranded) =>
        Assert.Equal(stranded, AutonomousTestWorker.IsStranded(credits, sector, 25361, TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void ItsOwnShipAtHomeIsBoardedBeforeACorpShip()
    {
        string[] scan =
        [
            "Ship  Sect Name                  Fighters Shields Hops Type",
            "   9 25361 HS Daedalus 02  Corp        0      3T   12  Daedalus GunStar",
            "   5 25361 HS Peregrine 01             0     795   12  Peregrine Courier",
            "   7  4000 HS Far Away                 0     795    3  Peregrine Courier",
        ];
        Assert.Equal("5", AutonomousTestWorker.ShipToBeamHome(scan, 25361));
        Assert.Equal("9", AutonomousTestWorker.ShipToBeamHome(scan.Take(2), 25361));
        Assert.Null(AutonomousTestWorker.ShipToBeamHome(scan, 12));
    }
}
