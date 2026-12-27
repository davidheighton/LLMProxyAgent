using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FarmSiteTests
{
    [Theory]
    [InlineData("Planets : <<<< (H) Meridian 03-1424-14 >>>> (Shielded)", 'H', "Meridian 03-1424-14", true)]
    [InlineData("          <<<< (M) Farm 1 >>>> (Shielded)", 'M', "Farm 1", true)] // was "Farm 1 >>>> (Shielded)"
    [InlineData("Planets : (M) EchelonEra", 'M', "EchelonEra", false)]
    [InlineData("          (L) Farm 8674-1  ", 'L', "Farm 8674-1", false)]
    public void ShieldMarksAreNotPartOfAPlanetsName(string line, char letter, string name, bool shielded) =>
        Assert.Equal(new SectorPlanetLine(letter, name, shielded), SectorPlanetLine.Parse(line));

    [Theory]
    [InlineData("Ships   : MC Peregrine 02 [Owned by] XenonVark, w/ 752 ftrs,")]
    [InlineData("Traders : Commander VorixEonVark [1], w/ 74,988 ftrs,")]
    public void OtherSectorLinesAreNoPlanets(string line) => Assert.Null(SectorPlanetLine.Parse(line));

    [Fact]
    public void AFullSiteStopsLaunchesButAPlanetWithoutAPlaceIsDealtWithFirst()
    {
        string[] standing = ["F-1", "F-3", "F-5", "F-7", "F-9"];
        Assert.True(AutonomousTestWorker.FarmSiteFull(standing, ["f-1", "F-3", "F-5", "F-7", "F-9"]));
        Assert.False(AutonomousTestWorker.FarmSiteFull(standing, ["F-1", "F-3", "F-5", "F-7"])); // F-9 can be adopted or cleared
        Assert.False(AutonomousTestWorker.FarmSiteFull(standing[..4], standing));
    }

    [Fact]
    public void AShipCalledHomeMayTakeTheLongWay()
    {
        Assert.Equal(16, AutonomousTestWorker.TravelHopLimit(11, calledHome: false));
        Assert.Equal(27, AutonomousTestWorker.TravelHopLimit(11, calledHome: true)); // corp-a 02, 2026-12-27: home was 19 hops away
    }

    [Fact]
    public void APlanetLaunchWithTheHardwareAboardNeedsNoMoney()
    {
        Assert.False(AutonomousTestWorker.PlanetLaunchNeedsMoney(10, 10)); // corp-b 02, 2026-12-27: held at home for want of credits
        Assert.True(AutonomousTestWorker.PlanetLaunchNeedsMoney(10, 0));
        Assert.True(AutonomousTestWorker.PlanetLaunchNeedsMoney(null, 10));
    }

    [Fact]
    public void AFarmNamesPostTellsAShipWithoutAScannerWhereTheCitadelIs()
    {
        string body = AutonomousTestWorker.FormatFarmNames(
            new Dictionary<PlanetProduct, string> { [PlanetProduct.FuelOre] = "Halcyon 03-1318-1" },
            [("Farm 1", 2), ("Halcyon 03-1318-1", 3), ("Farm 1", 2), ("Farm 3", 0)]);
        Assert.Equal("FuelOre=Halcyon 03-1318-1;Citadel=Farm 1|2;Citadel=Halcyon 03-1318-1|3", body);
        Assert.Equal([("Halcyon 03-1318-1", 3), ("Farm 1", 2)], AutonomousTestWorker.CitadelsInFarmNames(body));
        Assert.Empty(AutonomousTestWorker.CitadelsInFarmNames("FuelOre=Halcyon 03-1318-1;Organics=Farm 5")); // an older build's post
    }

    [Fact]
    public void AFullSiteWithAnOpenRoleIsColonizedInsteadOfSeeded()
    {
        PlanetProduct[] two = [PlanetProduct.FuelOre, PlanetProduct.Equipment];
        Assert.True(AutonomousTestWorker.FarmNeedsPlanet(two, siteFull: false));
        Assert.False(AutonomousTestWorker.FarmNeedsPlanet(two, siteFull: true));
        Assert.True(AutonomousTestWorker.FarmNeedsPlanet([], siteFull: true)); // nothing to colonize
        Assert.False(AutonomousTestWorker.FarmNeedsPlanet([.. two, PlanetProduct.Organics], siteFull: false));
    }

    [Fact]
    public void OnlyTheHazardWarningMeansTheSiteIsFull()
    {
        Assert.True(AutonomousTestWorker.GenesisRefusedForRoom(
            "The Genesis torpedo was not launched: WARNING! It is potentially hazardous to place more than / 5 planets in one sector."));
        Assert.False(AutonomousTestWorker.GenesisRefusedForRoom("The Genesis torpedo was not launched: You don't have any Genesis Torpedoes!"));
    }
}
