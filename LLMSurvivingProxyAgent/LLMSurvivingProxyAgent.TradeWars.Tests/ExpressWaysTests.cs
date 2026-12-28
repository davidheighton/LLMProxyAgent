using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ExpressWaysTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);

    // Corp-d's corner: the game's shortest way from Terra (1) home (100) runs over 8, 3202 and the unknown 900; the ship walks 1-10..18-100.
    // 900 also cuts across to 15, so from 3202 the game's course to any far stop on the walked way is unknown, and only Terra is left.
    private static readonly int[][] Lanes =
    [
        [1, 2], [2, 8], [8, 3202], [3202, 900], [900, 100], [900, 15],
        [1, 10], [10, 11], [11, 12], [12, 13], [13, 14], [14, 15], [15, 16], [16, 17], [17, 18], [18, 100]
    ];

    private static readonly int[] WalkHome = [3202, 8, 2, 1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 100];

    private static int[] Course(int from, int to)
    {
        var cameFrom = new Dictionary<int, int> { [from] = from };
        var queue = new Queue<int>([from]);
        while (queue.TryDequeue(out int at))
        {
            foreach (int next in Lanes.Where(lane => lane.Contains(at)).Select(lane => lane[0] == at ? lane[1] : lane[0]).Where(next => cameFrom.TryAdd(next, at)))
            {
                queue.Enqueue(next);
            }
        }
        var course = new List<int> { to };
        while (course[0] != from)
        {
            course.Insert(0, cameFrom[course[0]]);
        }
        return [.. course];
    }

    private static Func<int, Func<IReadOnlyList<int>, bool>, Task<ExpressWarpResult>> Game(List<int> stops, int start)
    {
        int at = start;
        return (to, accept) =>
        {
            int[] course = Course(at, to);
            if (!accept(course))
            {
                return Task.FromResult(new ExpressWarpResult(false, false, course));
            }
            at = to;
            stops.Add(to);
            return Task.FromResult(new ExpressWarpResult(true, true, course));
        };
    }

    private static ExpressWays Walked(params int[] sectors)
    {
        var ways = new ExpressWays();
        foreach (int sector in sectors)
        {
            ways.NoteCrossed(sector, Now);
        }
        return ways;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopWhoseWayOnLeadsBackIsNotFlownAgain(bool wayOnTaken)
    {
        // From 3202 the only way to 100 leads back through 1, where the ship came from.
        var courses = new Dictionary<(int, int), int[]>
        {
            [(1, 100)] = [1, 10, 11, 100], [(1, 3202)] = [1, 2, 8, 3202], [(3202, 100)] = [3202, 8, 2, 1, 10, 11, 100], [(100, 1)] = [100, 11, 10, 1]
        };
        ExpressWays ways = Walked(10, 11, 1, 2, 8, 3202, 100);
        bool danger = true;
        int at = 1;
        var stops = new List<int>();
        Task<ExpressWarpResult> Ask(int to, Func<IReadOnlyList<int>, bool> accept)
        {
            int[] course = courses[(at, to)];
            if (!accept(course))
            {
                return Task.FromResult(new ExpressWarpResult(false, false, course));
            }
            stops.Add(at = to);
            danger &= !(wayOnTaken && to == 3202); // the way is clear again once the ship is there
            return Task.FromResult(new ExpressWarpResult(true, true, course));
        }
        await ways.CrossAsync(1, 100, sector => danger && sector == 10, Ask, Now);
        Assert.Equal(wayOnTaken ? [3202, 100] : [3202], stops);

        danger = false;
        at = 100;
        await ways.CrossAsync(100, 1, _ => false, Ask, Now.AddMinutes(1));
        stops.Clear();
        ExpressCrossing soon = await ways.CrossAsync(1, 100, _ => false, Ask, Now.AddMinutes(2));
        Assert.DoesNotContain(3202, stops);
        Assert.Equal(0, soon.Hops); // the direct way was declined two minutes ago: walked from Terra, not from the side branch
        Assert.Equal(100, (await ways.CrossAsync(1, 100, _ => false, Ask, Now.AddMinutes(20))).At);
        Assert.Equal([100], stops);
    }

    [Fact]
    public async Task AShipNeverReturnsToAStopOfTheSameJourney()
    {
        // The side branch was seen before the first walk home, and again after it: then it lies on "the last way" from 3202 home.
        ExpressWays ways = Walked(3202, 8, 2, 1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 100, 18, 17, 16, 15, 14, 13, 12, 11, 10, 1);
        var stops = new List<int>();
        int at = 1;
        for (int cycle = 0; cycle < 10 && at != 100; cycle++)
        {
            ExpressCrossing crossing = await ways.CrossAsync(at, 100, _ => false, Game(stops, at), Now.AddSeconds(cycle * 2));
            at = crossing.Hops > 0 ? crossing.At : WalkHome[Array.IndexOf(WalkHome, crossing.At) + 1];
            ways.NoteCrossed(at, Now.AddSeconds(cycle * 2));
        }
        Assert.Equal(100, at);
        Assert.Equal(stops.Count, stops.Distinct().Count());
        Assert.DoesNotContain(1, stops);
        Assert.DoesNotContain(3202, stops);
    }

    [Fact]
    public async Task StrandedInTheSideBranchItStillGetsHomeWithoutBouncing()
    {
        ExpressWays ways = Walked(3202, 8, 2, 1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 100, 18, 17, 16, 15, 14, 13, 12, 11, 10, 1, 2, 8, 3202);
        var stops = new List<int>();
        int at = 3202;
        for (int cycle = 0; cycle < 10 && at != 100; cycle++)
        {
            ExpressCrossing crossing = await ways.CrossAsync(at, 100, _ => false, Game(stops, at), Now.AddSeconds(cycle * 2));
            at = crossing.Hops > 0 ? crossing.At : WalkHome[Array.IndexOf(WalkHome, crossing.At) + 1];
            ways.NoteCrossed(at, Now.AddSeconds(cycle * 2));
        }
        Assert.Equal(100, at);
        Assert.Equal(stops.Count, stops.Distinct().Count());
    }

    [Fact]
    public async Task WithNoSafeStopLeftTheShipIsLeftToWalk()
    {
        ExpressWays ways = Walked(3202, 8, 2, 1);
        var stops = new List<int>();
        ExpressCrossing first = await ways.CrossAsync(1, 100, _ => false, Game(stops, 1), Now);
        ExpressCrossing next = await ways.CrossAsync(first.At, 100, _ => false, Game(stops, first.At), Now.AddSeconds(2));
        Assert.Equal(0, next.Hops);
        Assert.True(stops.Count <= 1);
    }
}
