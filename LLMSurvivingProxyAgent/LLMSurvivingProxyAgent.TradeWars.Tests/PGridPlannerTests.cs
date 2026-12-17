using LLMSurvivingProxyAgent.Core;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PGridPlannerTests
{
    // A line of sectors 100..120; the distance is the difference.
    private static PGridMap Map(int planet, int power, int[] beacons, int[]? avoid = null, Dictionary<int, int>? density = null) =>
        new(planet, power, beacons.ToHashSet(), (avoid ?? []).ToHashSet(), density ?? [],
            (a, b) => Math.Abs(a - b), sector => sector <= 10 || sector == 5);

    private static readonly PGridSettings Settings = new(499, 0.25, true);

    [Fact]
    public void AJumpToABeaconInRangeGoes() =>
        Assert.Equal(PGridVerdict.Go, PGridPlanner.Evaluate(Map(100, 40, [110]), 110, 100, Settings).Verdict);

    [Fact]
    public void FedSpaceAndAvoidedAndDenseSectorsAreRefused()
    {
        Assert.Equal(PGridVerdict.Forbidden, PGridPlanner.Evaluate(Map(100, 40, [8]), 8, null, Settings).Verdict);
        Assert.Equal(PGridVerdict.Forbidden, PGridPlanner.Evaluate(Map(100, 40, [110], [110]), 110, null, Settings).Verdict);
        Assert.Equal(PGridVerdict.TooDense, PGridPlanner.Evaluate(Map(100, 40, [110], null, new() { [110] = 499 }), 110, null, Settings).Verdict);
        Assert.Equal(PGridVerdict.Go, PGridPlanner.Evaluate(Map(100, 40, [110], null, new() { [110] = 498 }), 110, null, Settings).Verdict);
    }

    [Fact]
    public void ASectorWithoutOurFighterNeedsABeacon() =>
        Assert.Equal(PGridVerdict.NeedBeacon, PGridPlanner.Evaluate(Map(100, 40, [110]), 111, null, Settings).Verdict);

    [Fact]
    public void ATradeJumpKeepsTheHopsToComeHome()
    {
        // 40 power, 25% reserve = 30 usable. 20 out + 20 back = 40: too far. 12 out + 12 back = 24: fine.
        Assert.Equal(PGridVerdict.TooFar, PGridPlanner.Evaluate(Map(100, 40, [120]), 120, 100, Settings).Verdict);
        Assert.Equal(PGridVerdict.Go, PGridPlanner.Evaluate(Map(100, 40, [112]), 112, 100, Settings).Verdict);
        Assert.Equal(PGridVerdict.Go, PGridPlanner.Evaluate(Map(100, 40, [120]), 120, null, Settings).Verdict);
    }

    [Fact]
    public void ALongRouteIsBrokenAtBeacons()
    {
        // Power 12, 25% reserve = 9 usable; the destination 130 is 30 away. Beacons every 8.
        PGridMap map = Map(100, 12, [108, 116, 124, 130]);
        IReadOnlyList<PGridJump> legs = PGridPlanner.PlanLegs(map, 130, null, Settings with { FuelReserveShare = 0 });
        Assert.NotEmpty(legs);
        Assert.All(legs, leg => Assert.Equal(PGridVerdict.Go, leg.Verdict));
        Assert.Equal(108, legs[0].Target);
    }

    [Fact]
    public void ThePlannerStopsWhenNoBeaconGetsCloser()
    {
        PGridMap map = Map(100, 12, [90]);
        Assert.Empty(PGridPlanner.PlanLegs(map, 130, null, Settings));
    }
}
