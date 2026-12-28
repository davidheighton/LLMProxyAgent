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

    [Fact]
    public void APlanetWithoutATransWarpPowerLineStaysHome()
    {
        // Farm 3, 2026-12-26 17:43: no citadel, 692 Fuel Ore. Meridian 03-1424-14: "TransWarp power = 1918 hops".
        Assert.False(CorpPlanetTrade.HasTransWarp(Farm(Row(PlanetProduct.FuelOre, 692, 250_000))));
        Assert.True(CorpPlanetTrade.HasTransWarp(Farm(Row(PlanetProduct.FuelOre, 767_380, 2_000_000)) with { PowerHops = 1918 }));
    }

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
    public void OnlyAPlanetThatNeedsTheFuelPaysForTheFullUpgrade()
    {
        var sells = new AutonomousNearbyPort(17572, PortClass: 3, Hops: 4, FuelOreAmount: 476, EquipmentAmount: 1_000); // SBB
        var buys = new AutonomousNearbyPort(3871, PortClass: 2, Hops: 1, FuelOreAmount: 900, EquipmentAmount: 1_000);
        (string, int, PlanetReport) full = ("Farm 1", 80, Citadel.Report with { PowerHops = 317 });
        int Upgrade(PlanetTradePlan? plan) => CorpPlanetTrade.FuelUpgradeUnits(plan!, full: 1_000_000, slice: 1_000);

        Assert.Equal(1_000_000, Upgrade(CorpPlanetTrade.Plan([Citadel], [sells], NoPlanets, NoPorts)));
        Assert.Equal(1_000, Upgrade(CorpPlanetTrade.Plan([full], [sells], NoPlanets, NoPorts)));
        Assert.Equal(0, Upgrade(new PlanetTradePlan("Farm 1", 80, buys, new Dictionary<PlanetProduct, int>(), 0, "sells it no Fuel Ore")));
    }

    [Fact]
    public void ASaleTooSmallToPayForItsVisitWaits()
    {
        // Corp-a's CEO, 2026-12-26 22:56: 294 Organics for 21,438 credits.
        var port = new AutonomousNearbyPort(17572, PortClass: 3, Hops: 4, FuelOreAmount: 0, OrganicsAmount: 2_040);
        (string, int, PlanetReport) Planet(long organics) =>
            ("Farm 1", 80, Farm(Row(PlanetProduct.FuelOre, 50_000, 100_000), Row(PlanetProduct.Organics, 1_000 + organics, 100_000)) with { PowerHops = 317 });

        Assert.Null(CorpPlanetTrade.Plan([Planet(294)], [port], NoPlanets, NoPorts));
        Assert.Equal(1_800, CorpPlanetTrade.Plan([Planet(1_800)], [port], NoPlanets, NoPorts)!.Sell[PlanetProduct.Organics]);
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
        var far = new AutonomousNearbyPort(50, PortClass: 3, Hops: CorpPlanetTrade.MaximumHops + 1, FuelOreAmount: 9_000, EquipmentAmount: 1_000);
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

    [Fact]
    public void GoodsThatAHomeCitadelWaitsForAreNotSold()
    {
        var buysBoth = new AutonomousNearbyPort(50, PortClass: 3, Hops: 2, FuelOreAmount: 0, OrganicsAmount: 9_000, EquipmentAmount: 9_000);
        PlanetTradePlan? Plan(params PlanetProduct[] kept) =>
            CorpPlanetTrade.Plan([Citadel], [buysBoth], NoPlanets, NoPorts, keptForHome: kept.ToHashSet());

        Assert.True(Plan()!.Sell.ContainsKey(PlanetProduct.Equipment));
        Assert.Equal([PlanetProduct.Organics], Plan(PlanetProduct.Equipment)!.Sell.Keys);
        Assert.Null(Plan(PlanetProduct.Equipment, PlanetProduct.Organics));
    }

    [Fact]
    public void APlanetWithNothingToSellDoesNotTravelForFuel()
    {
        // Corp-c's Meridian 01-0947-2 (Class K), 2026-12-27 21:10.
        (string, int, PlanetReport) Depot(long equipment) => ("Meridian 01-0947-2", 10, Farm(
            Row(PlanetProduct.FuelOre, 6_495, 500_000), Row(PlanetProduct.Organics, 0, 100_000), Row(PlanetProduct.Equipment, equipment, 20_000)) with { PowerHops = 16 });
        var buysNothingItHas = new AutonomousNearbyPort(1644, PortClass: 3, Hops: 2, FuelOreAmount: 9_948, OrganicsAmount: 2_000, EquipmentAmount: 0);

        Assert.Null(CorpPlanetTrade.Plan([Depot(0)], [buysNothingItHas], NoPlanets, NoPorts));
        // With goods for a later port it may take fuel on here.
        Assert.Equal(9_948, CorpPlanetTrade.Plan([Depot(5_000)], [buysNothingItHas], NoPlanets, NoPorts)!.FuelUnits);
    }

    [Fact]
    public void AWellFuelledPlanetDoesNotTravelForFuelButTopsUpWhereItSells()
    {
        // Corp-a's Farm 1 on 2026-12-26: 317 hops in store, 40 Organics to sell, thousands of Fuel Ore on offer.
        (string, int, PlanetReport) Planet(long organics) => ("Farm 1", 80, Farm(
            Row(PlanetProduct.FuelOre, 127_000, 200_000), Row(PlanetProduct.Organics, organics, 200_000)) with { PowerHops = 317 });
        var port = new AutonomousNearbyPort(50, PortClass: 3, Hops: 3, FuelOreAmount: 32_760, OrganicsAmount: 2_000, EquipmentAmount: 0);

        Assert.Null(CorpPlanetTrade.Plan([Planet(2_040)], [port], NoPlanets, NoPorts));
        PlanetTradePlan? plan = CorpPlanetTrade.Plan([Planet(4_000)], [port], NoPlanets, NoPorts);
        Assert.Equal(2_000, plan!.Sell[PlanetProduct.Organics]);
        Assert.Equal(CorpPlanetTrade.WellFuelledTopUp, plan.FuelUnits);
    }
}
