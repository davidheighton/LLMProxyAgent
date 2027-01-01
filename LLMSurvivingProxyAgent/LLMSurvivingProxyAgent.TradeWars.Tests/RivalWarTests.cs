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

    [Theory]
    [InlineData("", true)] // dropped before joining a corporation, 2026-12-27
    [InlineData("yours", true)]
    [InlineData("belong to your Corp", true)]
    [InlineData("belong to TanionDraion", true)] // the CEO's own, at the way out of corp-d's home
    [InlineData("belong to XENONEX", false)] // the other corp's
    [InlineData("belong to TanionDraion2", false)]
    [InlineData("The Cardassians", false)]
    [InlineData("Unknown", false)]
    public void OnlyOurOwnAndOurMatesFightersAreFriendly(string owner, bool friendly) =>
        Assert.Equal(friendly, SectorOwners.IsFriendly(owner, ["TanionDraion", "XenonKdx"]));

    [Theory]
    [InlineData(1, true, false, true)] // corp-d's 02 at sector 22727, 2026-12-27
    [InlineData(25, true, false, true)]
    [InlineData(26, true, false, false)]
    [InlineData(1, false, false, false)] // defensive or offensive: no toll to pay
    [InlineData(1, true, true, false)]
    [InlineData(0, true, false, false)]
    public void ATripPassesOnlyASmallTollGuard(int fighters, bool toll, bool mines, bool passes) =>
        Assert.Equal(passes, SectorOwners.IsSmallToll(fighters, toll, mines));

    [Theory]
    [InlineData("The Breen", 1, 886, false, true)] // sector 8363, 2026-12-28
    [InlineData("The Breen", 1, 442, false, false)]
    [InlineData("The Breen", 1, 886, true, false)] // mines
    [InlineData("The Klingons", 25, 900, false, false)]
    [InlineData("The Klingons", 2_000, 90_000, false, false)]
    [InlineData("belong to Corp#2, Halcyon Syndicate", 1, 5_000, false, false)] // the other corp is not attacked
    [InlineData("The Federation", 1, 5_000, false, false)]
    public void AShipBreaksThroughOnlyARacesFewFighters(string owner, long guards, long ours, bool mines, bool breaks) =>
        Assert.Equal(breaks, SectorOwners.IsSmallRaceGuard(owner, guards, ours, mines));

    [Theory]
    [InlineData(1, 886, 53)]
    [InlineData(25, 1_200, 125)]
    [InlineData(1_000, 5_000, 3_050)] // as before
    public void TheWaveAgainstGuardsLeavesFightersAboard(int guards, int ours, int wave) =>
        Assert.Equal(wave, SectorOwners.GuardWave(guards, ours));

    [Theory]
    [InlineData("There isn't a planet in this sector.", true)]
    [InlineData("You can create one with a Genesis Torpedo.", false)]
    [InlineData("There isn't room on the planet for that many!", false)]
    public void ASectorWithoutPlanetsIsRecognised(string line, bool none) =>
        Assert.Equal(none, PlanetLanding.SaysNoPlanets(line));

    [Fact]
    public void AHomeWithoutPlanetsIsTriedAgainSoon()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), AutonomousTestWorker.DepotShunnedFor(
            PlanetLanding.NoPlanetsFailure("Farm 2")));
        // It is not taken for a planet that left: that would strike the farm from the corp's records.
        Assert.Null(AutonomousTestWorker.PlanetMissingFromLandingList(PlanetLanding.NoPlanetsFailure("Farm 2")));
        Assert.Equal(TimeSpan.FromHours(6), AutonomousTestWorker.DepotShunnedFor("Halcyon 1 is not in the landing list. Planets listed: <  12> Farm"));
    }

    [Theory]
    [InlineData("XENONEX", true)] // corp-c, 2026-12-27 08:29: 02's own fighter, reported by 01 and 03
    [InlineData("belong to XENONEX", true)]
    [InlineData("Zed", false)]
    public void ACorpMatesFighterIsNoRivalSite(string owner, bool mate)
    {
        var scan = new SectorAlienScan(17956, false, Now, []) { RivalGuard = new SectorRivalGuard(1, owner, "Toll") };

        SectorAlienScan seen = AutonomousTestWorker.WithoutMatesGuard(scan, ["", "XenonVolkovIsnsiy", "XENONEX"]);

        Assert.Equal(mate, AutonomousTestWorker.SiteFromScan(seen, Ours) is null);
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
