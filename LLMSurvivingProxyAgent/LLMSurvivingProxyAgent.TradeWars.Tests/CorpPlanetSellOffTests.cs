using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpPlanetSellOffTests
{
    private static PlanetReport Farm(string name, long fuel, long fuelMax, long organics, long organicsMax, long equipment, long equipmentMax) =>
        new(1, 20784, name, 'M', "Earth",
        [
            new PlanetProductionRow(PlanetProduct.FuelOre, 1_000, 3, fuel, fuelMax),
            new PlanetProductionRow(PlanetProduct.Organics, 1_000, 6, organics, organicsMax),
            new PlanetProductionRow(PlanetProduct.Equipment, 1_000, 13, equipment, equipmentMax)
        ]);

    [Theory]
    [InlineData(1, false, true, false)] // BBS
    [InlineData(2, true, false, false)] // BSB
    [InlineData(3, true, true, true)]   // SBB
    [InlineData(4, true, false, true)]  // SSB
    [InlineData(5, false, true, true)]  // SBS
    [InlineData(6, false, false, false)] // BSS
    [InlineData(7, false, false, true)] // SSS
    [InlineData(8, true, true, false)]  // BBB
    public void PortClassesSayWhatTheyBuyAndSell(int portClass, bool buysEquipment, bool buysOrganics, bool sellsFuel)
    {
        Assert.Equal(buysEquipment, CorpPlanetSellOff.Buys(portClass, PlanetProduct.Equipment));
        Assert.Equal(buysOrganics, CorpPlanetSellOff.Buys(portClass, PlanetProduct.Organics));
        Assert.Equal(sellsFuel, CorpPlanetSellOff.SellsFuelOre(portClass));
    }

    [Fact]
    public void OnlyAFullEnoughStoreIsSoldAndItKeepsAReserve()
    {
        // 50% full: below the sell line, nothing to spare.
        Assert.Equal(0, CorpPlanetSellOff.Surplus(new PlanetProductionRow(PlanetProduct.Equipment, 1, 13, 5_000, 10_000)));
        // 90% full: sold down to the 40% kept for citadel upgrades.
        Assert.Equal(5_000, CorpPlanetSellOff.Surplus(new PlanetProductionRow(PlanetProduct.Equipment, 1, 13, 9_000, 10_000)));
        // Unknown maximum: never sold.
        Assert.Equal(0, CorpPlanetSellOff.Surplus(new PlanetProductionRow(PlanetProduct.Equipment, 1, 13, 9_000, 0)));
    }

    [Fact]
    public void ASmallSurplusAgainstTheHoldsIsNotWorthATrip()
    {
        // 250 Equipment spare (650 of 1,000, keep 400) against 1,000 holds: under half a load.
        var farms = new[] { ("Farm 2", Farm("Farm 2", 0, 10_000, 0, 10_000, 650, 1_000)) };
        AutonomousNearbyPort[] ports = [new(101, 3, 1)];
        Assert.Null(CorpPlanetSellOff.Plan(farms, ports, holds: 1_000));
        // The same surplus fills most of a 300-hold ship: worth it.
        Assert.NotNull(CorpPlanetSellOff.Plan(farms, ports, holds: 300));
        Assert.Null(CorpPlanetSellOff.Plan(farms, ports, holds: 300,
            keptForHome: new HashSet<PlanetProduct> { PlanetProduct.Organics, PlanetProduct.Equipment }));
        Assert.Null(CorpPlanetSellOff.Plan(farms, ports, holds: 0));
    }

    [Fact]
    public void AnSbbPortThatBuysBothAndSellsFuelBeatsACloserSingleBuyer()
    {
        var farms = new[]
        {
            ("Farm 2", Farm("Farm 2", 1_000, 100_000, 9_000, 10_000, 0, 10_000)),
            ("Farm 3", Farm("Farm 3", 100_000, 100_000, 0, 10_000, 9_000, 10_000))
        };
        AutonomousNearbyPort[] ports =
        [
            new(201, 2, 1), // BSB: Equipment only, one hop
            new(202, 3, 2)  // SBB: both, and Fuel Ore for the farms, two hops
        ];
        SellOffPlan? plan = CorpPlanetSellOff.Plan(farms, ports, holds: 1_000);
        Assert.NotNull(plan);
        Assert.Equal(202, plan!.Port.Sector);
        // Equipment (worth more) first, the rest Organics; the holds are full.
        Assert.Equal(new SellOffLoad("Farm 3", PlanetProduct.Equipment, 1_000), plan.Loads.Single());
        // Fuel Ore for the farm with the most room in its store.
        Assert.Equal("Farm 2", plan.FuelPlanet);
        Assert.Equal(1_000, plan.FuelUnits);
    }

    [Fact]
    public void HoldsAreSplitWhenOneProductCannotFillThem()
    {
        var farms = new[] { ("Farm 2", Farm("Farm 2", 100_000, 100_000, 9_000, 10_000, 700, 1_000)) };
        SellOffPlan? plan = CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(301, 8, 1)], holds: 1_000);
        Assert.NotNull(plan);
        Assert.Equal(
            [new SellOffLoad("Farm 2", PlanetProduct.Equipment, 300), new SellOffLoad("Farm 2", PlanetProduct.Organics, 700)],
            plan!.Loads);
        // BBB sells no Fuel Ore, and the fuel store is full anyway.
        Assert.Null(plan.FuelPlanet);
        Assert.Equal(0, plan.FuelUnits);
    }

    [Fact]
    public void APortBuyingTooLittleOrSkippedOrTooFarIsPassedOver()
    {
        var farms = new[] { ("Farm 2", Farm("Farm 2", 0, 10_000, 0, 10_000, 9_000, 10_000)) };
        // Its last report shows it taking only 100 more Equipment: not half a load.
        Assert.Null(CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(401, 2, 1, EquipmentAmount: 100)], holds: 1_000));
        // A port it failed at is skipped.
        Assert.Null(CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(402, 2, 1)], holds: 1_000, new HashSet<int> { 402 }));
        // Beyond the trip limit.
        Assert.Null(CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(403, 2, CorpPlanetSellOff.MaximumHops + 1)], holds: 1_000));
        // A port that buys neither product.
        Assert.Null(CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(404, 7, 1)], holds: 1_000));
    }

    [Fact]
    public void ACloserPortWinsAmongEquals()
    {
        var farms = new[] { ("Farm 2", Farm("Farm 2", 0, 10_000, 0, 10_000, 9_000, 10_000)) };
        SellOffPlan? plan = CorpPlanetSellOff.Plan(farms, [new AutonomousNearbyPort(502, 4, 3), new AutonomousNearbyPort(501, 4, 1)], holds: 500);
        Assert.Equal(501, plan?.Port.Sector);
    }

    [Theory]
    [InlineData(0, 300_000, 1_000, 0)]
    [InlineData(95, 300_000, 1_000, 10)]  // 10 units add 100 capacity
    [InlineData(5_000, 300_000, 1_000, 300)] // the budget caps it
    [InlineData(100, 500, 1_000, 0)]      // cannot pay for one unit
    public void UnsoldCargoSizesThePortUpgrade(int unsold, long budget, int unitCost, int expected) =>
        Assert.Equal(expected, CorpPlanetSellOff.UpgradeUnitsForUnsold(unsold, budget, unitCost));
}
