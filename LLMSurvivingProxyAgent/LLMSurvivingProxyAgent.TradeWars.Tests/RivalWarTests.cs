using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class RivalWarTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static bool Ours(string name) => name.StartsWith("Meridian ", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void OnlyPlanetsThatAreNotOursMakeARivalSite()
    {
        var scan = new SectorAlienScan(500, false, Now, [])
        {
            PlanetNames = ["Meridian 02-1530-1", "Halcyon Prime"],
            RivalGuard = new SectorRivalGuard(8_000, "Zed", "Defensive"),
            Warps = [499, 501]
        };

        AutonomousTestWorker.RivalSite? site = AutonomousTestWorker.SiteFromScan(scan, Ours);

        Assert.NotNull(site);
        Assert.Equal(["Halcyon Prime"], site.Planets);
        Assert.Equal((500, 8_000, "Zed"), (site.Sector, site.GuardFighters, site.GuardOwner));
        Assert.Null(AutonomousTestWorker.SiteFromScan(new SectorAlienScan(7, false, Now, []) { PlanetNames = ["Meridian 02-1530-2"] }, Ours));
        Assert.Null(AutonomousTestWorker.SiteFromScan(new SectorAlienScan(7, true, Now, []) { PlanetNames = ["Halcyon Prime"] }, Ours));
    }

    [Fact]
    public void ASiteSurvivesTheBusRoundTrip()
    {
        var site = new AutonomousTestWorker.RivalSite(500, 8_000, "Zed", ["Halcyon Prime", "Halcyon Two"], [499, 501], Now);

        AutonomousTestWorker.RivalSite? decoded = AutonomousTestWorker.DecodeSite(AutonomousTestWorker.EncodeSite(site), Now);

        Assert.NotNull(decoded);
        Assert.Equal(site.Planets, decoded.Planets);
        Assert.Equal(site.Warps, decoded.Warps);
        Assert.Equal((500, 8_000, "Zed"), (decoded.Sector, decoded.GuardFighters, decoded.GuardOwner));
        Assert.Null(AutonomousTestWorker.DecodeSite("garbage", Now));
    }

    [Fact]
    public void AShipTooSmallForAPlanetChoosesNothing()
    {
        var site = new AutonomousTestWorker.RivalSite(500, 0, null, ["Halcyon Prime"], [], Now);
        Assert.Null(AutonomousTestWorker.ChooseWarTarget([site], 19_999, Now, new HashSet<int>()));
        Assert.Equal(site, AutonomousTestWorker.ChooseWarTarget([site], 40_000, Now, new HashSet<int>()));
    }

    [Fact]
    public void TheWeakestGuardGoesFirstAndOutdatedOrAvoidedSitesAreSkipped()
    {
        var strong = new AutonomousTestWorker.RivalSite(1, 15_000, "Zed", ["A"], [], Now);
        var weak = new AutonomousTestWorker.RivalSite(2, 3_000, "Zed", ["B"], [], Now);
        var stale = new AutonomousTestWorker.RivalSite(3, 0, null, ["C"], [], Now.AddDays(-2));
        var avoided = new AutonomousTestWorker.RivalSite(4, 0, null, ["D"], [], Now);
        var noPlanets = new AutonomousTestWorker.RivalSite(5, 0, "Zed", [], [], Now);

        var chosen = AutonomousTestWorker.ChooseWarTarget([strong, weak, stale, avoided, noPlanets], 60_000, Now, new HashSet<int> { 4 });

        Assert.Equal(weak, chosen);
        Assert.Null(AutonomousTestWorker.ChooseWarTarget([strong], 20_000, Now, new HashSet<int>())); // 20,000 is not 2x 15,000
    }
}

public sealed class PlanetScannerTests
{
    [Theory]
    [InlineData("Planet Scanner installed.", true)]
    [InlineData("You already have a Planet Scanner.", true)]
    [InlineData("Sorry, your ship can't carry a Planet Scanner.", true)]
    [InlineData("You don't have enough credits.", false)]
    public void TheEmporiumsAnswerSettlesTheShipOnlyWhenItWentThrough(string line, bool settled) =>
        Assert.Equal(settled, AutonomousTestWorker.PlanetScannerSettled([line]));

    [Theory]
    [InlineData("Planet Scanner installed.", false)]
    [InlineData("You already have a Planet Scanner.", false)]
    [InlineData("Sorry, your ship can't carry a Planet Scanner.", true)]
    [InlineData("Your ship cannot carry one of those.", true)]
    public void AHullThatCannotCarryAScannerIsNotTakenToHaveOne(string line, bool unsupported) =>
        Assert.Equal(unsupported, AutonomousTestWorker.PlanetScannerUnsupported([line]));

    [Fact]
    public void NothingSaidLeavesTheShipUnsettled() => Assert.False(AutonomousTestWorker.PlanetScannerSettled([]));
}
