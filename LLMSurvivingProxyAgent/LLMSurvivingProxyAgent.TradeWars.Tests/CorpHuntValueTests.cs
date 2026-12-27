using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpHuntValueTests
{
    [Fact]
    public void AnUnknownHullIsNotLearnedAtAnyPrice()
    {
        Assert.Equal(HuntClass.Skip, CorpHuntValue.Assess("Mystery Warship", 60_000, 1.0, Specs, NothingParked, GalaxyFlown).Class);
        Assert.Equal(HuntClass.Worthwhile, CorpHuntValue.Assess("Mystery Warship", 0, 1.0, Specs, NothingParked, GalaxyFlown).Class); // go and look
    }

    // Catalog hulls carry a price; captured hulls are never bought, so they carry none.
    private static readonly ShipSpec Galaxy = new("Galaxy StarShip", 1_000_000, 250, 5_000, 1_000, 3, true, 1.0, 0);
    private static readonly ShipSpec Scout = new("Scout Marauder", 200_000, 20, 500, 100, 1, true, 1.0, 0);
    private static readonly ShipSpec Keldon = new("Keldon Warship", 0, 120, 40_000, 2_000, 4, false, 2.5, 0, 1.0, ShipSpec.CapturedSource);
    private static readonly ShipSpec[] Specs = [Galaxy, Scout, Keldon];

    private static readonly string[] NothingParked = [];
    private static readonly string[] GalaxyFlown = ["Galaxy StarShip"];

    [Fact]
    public void AHullAlreadyCapturedAndParkedIsSkipped()
    {
        HuntAssessment assessment = CorpHuntValue.Assess("Keldon Warship", 5_000, 1.0, Specs, ["Keldon Warship"], GalaxyFlown);

        Assert.Equal(HuntClass.Skip, assessment.Class);
    }

    [Fact]
    public void AnUnknownHullIsAValidTargetToLearnAndInventory()
    {
        HuntAssessment assessment = CorpHuntValue.Assess("Mystery Warship", 5_000, 1.0, Specs, NothingParked, GalaxyFlown);

        Assert.Equal(HuntClass.Worthwhile, assessment.Class);
    }

    [Fact]
    public void AHullStrongerThanAnyFlownIsHighValueEvenIfCostlyToTake()
    {
        // 40,000 fighters at 2.5 offense is far above the Galaxy's 5,000; the 20M of fighters it costs does not matter.
        HuntAssessment assessment = CorpHuntValue.Assess("Keldon Warship", 40_000, 2.5, Specs, NothingParked, GalaxyFlown);

        Assert.Equal(HuntClass.HighValue, assessment.Class);
    }

    [Fact]
    public void AHullOfTheSameTypeAsOneInUseIsHighValue()
    {
        HuntAssessment assessment = CorpHuntValue.Assess("Galaxy StarShip", 100, 1.0, Specs, NothingParked, GalaxyFlown);

        Assert.Equal(HuntClass.HighValue, assessment.Class);
    }

    [Fact]
    public void AHullThatSellsForMoreThanItCostsToTakeIsWorthwhile()
    {
        // Sells for 50% of 200,000 = 100,000; 500 fighters at 0.5 loss a kill cost 50,000 to take.
        HuntAssessment assessment = CorpHuntValue.Assess("Scout Marauder", 500, 0.5, Specs, NothingParked, GalaxyFlown);

        Assert.Equal(HuntClass.Worthwhile, assessment.Class);
        Assert.True(assessment.Margin > 0);
    }

    [Fact]
    public void AHullThatCostsMoreToTakeThanItSellsForIsSkipped()
    {
        // 5,000 fighters at 1.0 loss a kill cost 1,000,000 to take against 100,000 at StarDock.
        HuntAssessment assessment = CorpHuntValue.Assess("Scout Marauder", 5_000, 1.0, Specs, NothingParked, GalaxyFlown);

        Assert.Equal(HuntClass.Skip, assessment.Class);
    }

    [Fact]
    public void AnUnidentifiedHullIsSkipped()
    {
        Assert.Equal(HuntClass.Skip, CorpHuntValue.Assess(null, 5_000, 1.0, Specs, NothingParked, GalaxyFlown).Class);
    }

    [Fact]
    public void HighValueOutranksWorthwhileWhichOutranksSkip()
    {
        Assert.True(CorpHuntValue.Rank(new HuntAssessment(HuntClass.HighValue, "", 0, 0)) >
                    CorpHuntValue.Rank(new HuntAssessment(HuntClass.Worthwhile, "", 0, 0)));
        Assert.True(CorpHuntValue.Rank(new HuntAssessment(HuntClass.Worthwhile, "", 0, 0)) >
                    CorpHuntValue.Rank(new HuntAssessment(HuntClass.Skip, "", 0, 0)));
    }
}
