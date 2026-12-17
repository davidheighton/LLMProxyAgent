using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpColonistsTests
{
    private static PlanetReport Farm(string name, params PlanetProductionRow[] rows) => new(1, 20784, name, 'M', "Earth", rows);

    [Fact]
    public void AGroupPastItsPeakIsMeasuredByItsDailyOutput()
    {
        // Fuel Ore at 3k colonists per unit: 34,430k colonists make 5,570/day, which needs only (5,570 + 1) * 3 = 16,713k.
        var fuel = new PlanetProductionRow(PlanetProduct.FuelOre, 34_430, 3, 50_000, 1_000_000, 5_570);
        Assert.Equal(34_430 - 16_713, CorpColonists.Excess(fuel));
        Assert.False(CorpColonists.StillProductive(fuel));
        var organics = new PlanetProductionRow(PlanetProduct.Organics, 6_000, 6, 10_000, 100_000, 1_000);
        Assert.Equal(0, CorpColonists.Excess(organics));
        Assert.True(CorpColonists.StillProductive(organics));
    }

    [Fact]
    public void SurplusMovesToAProductiveGroupOnTheSamePlanetFirst()
    {
        PlanetReport farm2 = Farm("Farm 2",
            new PlanetProductionRow(PlanetProduct.FuelOre, 34_430, 3, 900_000, 1_000_000, 5_570), // overfull, store 90% full
            new PlanetProductionRow(PlanetProduct.Organics, 6_000, 6, 80_000, 100_000, 1_000),   // productive, 80% full
            new PlanetProductionRow(PlanetProduct.Equipment, 2_600, 13, 5_000, 100_000, 200));   // productive, 5% full
        ColonistRebalance? move = CorpColonists.Plan([("Farm 2", farm2)], emptyHolds: 0);
        Assert.NotNull(move);
        Assert.True(move!.SamePlanet);
        Assert.Equal((PlanetProduct.FuelOre, PlanetProduct.Equipment), (move.FromProduct, move.ToProduct)); // the emptiest store
        Assert.Equal((int)(34_430 * CorpColonists.MaximumShareMoved), move.Thousands); // a quarter at a time
    }

    [Fact]
    public void AFarmPastItsPeakEverywhereSendsColonistsToAnotherFarm()
    {
        PlanetReport full = Farm("Farm 3",
            new PlanetProductionRow(PlanetProduct.FuelOre, 3_000, 3, 0, 100_000, 500),
            new PlanetProductionRow(PlanetProduct.Organics, 6_000, 6, 0, 100_000, 400));
        PlanetReport growing = Farm("Farm 5",
            new PlanetProductionRow(PlanetProduct.FuelOre, 900, 3, 10_000, 100_000, 300));
        ColonistRebalance? move = CorpColonists.Plan([("Farm 3", full), ("Farm 5", growing)], emptyHolds: 180);
        Assert.NotNull(move);
        Assert.Equal(("Farm 3", "Farm 5"), (move!.FromPlanet, move.ToPlanet));
        Assert.True(move.Thousands <= 180); // what the holds carry
        Assert.Null(CorpColonists.Plan([("Farm 3", full), ("Farm 5", growing)], emptyHolds: 0)); // no room aboard
    }

    [Fact]
    public void NothingMovesWhileEveryGroupStillGrows()
    {
        PlanetReport farm = Farm("Farm 2", new PlanetProductionRow(PlanetProduct.FuelOre, 3_000, 3, 0, 100_000, 1_000));
        Assert.Null(CorpColonists.Plan([("Farm 2", farm)], emptyHolds: 180));
    }
}
