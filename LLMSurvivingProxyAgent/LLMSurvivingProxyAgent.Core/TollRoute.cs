namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// The cheapest way when some sectors cost more than a hop. A single toll fighter asks 5 credits, but counted as a wall: corp-d's earner, with
/// 14,000,000 for its CEO, went round two of them for more than 45 hops instead of the 20 through them, and gave up (2026-12-27 14:12).
/// </summary>
public static class TollRoute
{
    /// <summary>The hops a sector with a small toll counts for: the question and the payment take about as long as two moves.</summary>
    public const int TollHops = 4;

    /// <summary>
    /// The sectors from one to the other, both included, or empty. <paramref name="cost"/> gives a sector's hops, or null for a closed one; the
    /// two ends are never closed. The same costs give the same way from every sector on it, so a trip planned anew at each hop never turns back.
    /// </summary>
    public static IReadOnlyList<int> Find(int from, int to, Func<int, IEnumerable<int>> warps, Func<int, int?> cost)
    {
        if (from == to)
        {
            return [from];
        }
        var spent = new Dictionary<int, int> { [from] = 0 };
        var previous = new Dictionary<int, int>();
        var done = new HashSet<int>();
        var open = new PriorityQueue<int, (int Spent, int Sector)>();
        open.Enqueue(from, (0, from));
        while (open.TryDequeue(out int sector, out _))
        {
            if (!done.Add(sector))
            {
                continue;
            }
            if (sector == to)
            {
                var way = new List<int> { to };
                while (way[^1] != from)
                {
                    way.Add(previous[way[^1]]);
                }
                way.Reverse();
                return way;
            }
            foreach (int next in warps(sector))
            {
                if (done.Contains(next) || (next == to ? 1 : cost(next)) is not { } hops)
                {
                    continue;
                }
                int total = spent[sector] + hops;
                if (!spent.TryGetValue(next, out int known) || total < known)
                {
                    spent[next] = total;
                    previous[next] = sector;
                    open.Enqueue(next, (total, next));
                }
            }
        }
        return [];
    }
}
