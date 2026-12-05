using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpPlanetTradeTests
{
    private static PlanetReport Farm(params PlanetProductionRow[] rows) =>
        new(2, 40, "Farm 2", 'O', "Oceanic", rows);

    private static PlanetProductionRow Row(PlanetProduct product, long amount, long maximum) =>
        new(product, 0, null, amount, maximum);

    private static readonly (string Planet, int PlanetNumber, PlanetReport Report) Citadel = (
        "Farm 2",
        2,
        Farm(
            Row(PlanetProduct.FuelOre, 5_000, 10_000),
            Row(PlanetProduct.Equipment, 8_000, 10_000),
            Row(PlanetProduct.Organics, 2_000, 10_000)));

    private static readonly IReadOnlySet<string> NoPlanets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlySet<int> NoPorts = new HashSet<int>();

    [Fact]
    public void PlansTheSBBPortThatBuysSurplusEquipmentAndSellsFuel()
    {
        var port = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 9_000, OrganicsAmount: 0, EquipmentAmount: 1_000);

        PlanetTradePlan? plan = CorpPlanetTrade.Plan([Citadel], [port], NoPlanets, NoPorts);

        Assert.NotNull(plan);
        Assert.Equal(50, plan!.Port.Sector);
        Assert.Equal(1_000, plan.Sell[PlanetProduct.Equipment]);
        Assert.False(plan.Sell.ContainsKey(PlanetProduct.Organics));
        Assert.Equal(5_000, plan.FuelUnits);
        Assert.Equal(2, plan.PlanetNumber);
    }

    [Fact]
    public void APlanetWithoutTransWarpFuelIsNotSentAnywhere()
    {
        var lowFuel = ("Farm 2", 2, Farm(Row(PlanetProduct.FuelOre, 100, 10_000), Row(PlanetProduct.Equipment, 8_000, 10_000)));
        var port = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 9_000, EquipmentAmount: 1_000);

        Assert.Null(CorpPlanetTrade.Plan([lowFuel], [port], NoPlanets, NoPorts));
    }

    [Fact]
    public void APlanetWithoutADriveIsHeldBack()
    {
        var port = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 9_000, EquipmentAmount: 1_000);
        var noDrive = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Farm 2" };

        Assert.Null(CorpPlanetTrade.Plan([Citadel], [port], noDrive, NoPorts));
    }

    [Fact]
    public void PortsBeyondTheHopLimitAndSkippedPortsAreNotPlanned()
    {
        var far = new AutonomousNearbyPort(50, PortClass: 3, Hops: CorpPlanetSellOff.MaximumHops + 1, FuelOreAmount: 9_000, EquipmentAmount: 1_000);
        var skipped = new AutonomousNearbyPort(51, PortClass: 3, Hops: 1, FuelOreAmount: 9_000, EquipmentAmount: 1_000);

        Assert.Null(CorpPlanetTrade.Plan([Citadel], [far], NoPlanets, NoPorts));
        Assert.Null(CorpPlanetTrade.Plan([Citadel], [skipped], NoPlanets, new HashSet<int> { 51 }));
    }

    [Fact]
    public void APortThatBuysNeitherSurplusNorFuelIsPassedOver()
    {
        // Class 1 (BBS) buys Fuel Ore and Organics and sells Equipment: it takes the planet's Equipment surplus not at all.
        var port = new AutonomousNearbyPort(50, PortClass: 1, Hops: 1, FuelOreAmount: 0, OrganicsAmount: 0, EquipmentAmount: 0);

        Assert.Null(CorpPlanetTrade.Plan([Citadel], [port], NoPlanets, NoPorts));
    }

    [Fact]
    public void ATinyTradeIsNotWorthTheWarps()
    {
        var port = new AutonomousNearbyPort(50, PortClass: 2, Hops: 1, FuelOreAmount: 0, OrganicsAmount: 0, EquipmentAmount: 40);
        var noFuelRoom = ("Farm 2", 2, Farm(Row(PlanetProduct.FuelOre, 5_000, 5_000), Row(PlanetProduct.Equipment, 8_000, 10_000)));

        // 40 Equipment is worth 80, below the 100 minimum.
        Assert.Null(CorpPlanetTrade.Plan([noFuelRoom], [port], NoPlanets, NoPorts));
    }

    [Fact]
    public void APortWithALaidBeaconIsPreferredAndNeedsNoBeaconTrip()
    {
        // Same value, same hops: the port where our grid fighter is already laid wins, and the ship lays nothing.
        var fresh = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 9_000, EquipmentAmount: 1_000);
        var laid = new AutonomousNearbyPort(51, PortClass: 3, Hops: 2, FuelOreAmount: 9_000, EquipmentAmount: 1_000);

        PlanetTradePlan? plan = CorpPlanetTrade.Plan([Citadel], [fresh, laid], NoPlanets, NoPorts, new HashSet<int> { 51 });

        Assert.NotNull(plan);
        Assert.Equal(51, plan!.Port.Sector);
        Assert.True(plan.BeaconLaid);
    }

    [Fact]
    public void AnUnlaidPortOneHopAwayStillBeatsALaidPortThreeAway()
    {
        // The unlaid port 1 hop out costs one short beacon trip; the laid port 3 hops out costs the long warp instead.
        var near = new AutonomousNearbyPort(50, PortClass: 3, Hops: 1, FuelOreAmount: 9_000, EquipmentAmount: 1_000);
        var laid = new AutonomousNearbyPort(51, PortClass: 3, Hops: 3, FuelOreAmount: 9_000, EquipmentAmount: 1_000);

        PlanetTradePlan? plan = CorpPlanetTrade.Plan([Citadel], [near, laid], NoPlanets, NoPorts, new HashSet<int> { 51 });

        Assert.NotNull(plan);
        Assert.Equal(50, plan!.Port.Sector);
        Assert.False(plan.BeaconLaid);
    }

    [Fact]
    public void FuelBoughtAtThePortIsCappedAtItsStock()
    {
        // The planet has room for 5,000 Fuel Ore, but the SBB port has only 1,200 in stock.
        var port = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 1_200, EquipmentAmount: 1_000);

        PlanetTradePlan? plan = CorpPlanetTrade.Plan([Citadel], [port], NoPlanets, NoPorts);

        Assert.NotNull(plan);
        Assert.Equal(1_200, plan!.FuelUnits);
        Assert.False(plan.BeaconLaid);
    }
}
