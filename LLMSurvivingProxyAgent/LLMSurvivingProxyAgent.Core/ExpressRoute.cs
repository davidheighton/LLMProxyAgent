using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>The outcome of an express move: the route the game offered, and whether it was taken and the ship arrived.</summary>
public sealed record ExpressWarpResult(bool Arrived, bool Engaged, IReadOnlyList<int> Route);

/// <summary>
/// The game's own course to a distant sector, shown before it offers the autopilot. Taken "Express", 7 hops pass in 2 seconds (Mass Upgrade,
/// 2026-12-27), against 2.7 seconds a hop for a ship that looks around at each one.
/// </summary>
public static partial class ExpressRoute
{
    [GeneratedRegex(@"^\s*The shortest path \((?<hops>\d+) hops?,", RegexOptions.IgnoreCase)]
    private static partial Regex Heading();

    [GeneratedRegex(@"^[\s\d()>]+$")]
    private static partial Regex CourseLine();

    /// <summary>
    /// The sectors of the last course shown, origin first. Sectors not explored stand in brackets, and a long course runs over several lines.
    /// Empty when it is not whole: its length must be the one the heading gives, and it must end at the target.
    /// </summary>
    public static IReadOnlyList<int> Parse(IEnumerable<string> lines, int target)
    {
        int hops = -1;
        var route = new List<int>();
        bool reading = false;
        foreach (string line in lines)
        {
            if (Heading().Match(line) is { Success: true } heading)
            {
                hops = int.Parse(heading.Groups["hops"].Value, CultureInfo.InvariantCulture);
                route.Clear();
                reading = true;
            }
            else if (reading && line.Contains('>') && CourseLine().IsMatch(line))
            {
                route.AddRange(Regex.Matches(line, @"\d+").Select(number => int.Parse(number.Value, CultureInfo.InvariantCulture)));
            }
            else if (reading && route.Count > 0 && !string.IsNullOrWhiteSpace(line))
            {
                reading = false;
            }
        }
        return hops > 0 && route.Count == hops + 1 && route[^1] == target ? route : [];
    }

    /// <summary>Fewer hops than this are walked: asking for the course costs about as much.</summary>
    public const int MinimumHops = 3;

    /// <summary>
    /// Where to go by express instead, best first, when the game's course to the target was declined at <paramref name="unsafeAt"/>: the last safe
    /// sector on that course, then points on the way this ship last went between the two. The game takes the shortest way, and the ship had a
    /// reason to go another: corp-c's 02 walks 13 hops by StarDock to Terra, past the 10 that cross corp-d's toll fighters (2026-12-27).
    /// The last safe sector counts only when it is on the ship's own way: corp-d's lay in a side branch (2026-12-27 19:54).
    /// </summary>
    public static IReadOnlyList<int> StopsToTry(IReadOnlyList<int> route, int? unsafeAt, IReadOnlyList<int> walked, int from, int to)
    {
        var stops = new List<int>();
        int safeHops = unsafeAt is { } hop ? route.ToList().IndexOf(hop) - 1 : 0;
        IReadOnlyList<int> way = LastWay(walked, from, to);
        if (safeHops >= MinimumHops && (way.Count == 0 || way.Contains(route[safeHops])))
        {
            stops.Add(route[safeHops]);
        }
        int hops = way.Count - 1;
        foreach (int at in new[] { hops * 3 / 4, hops / 2, hops / 4 })
        {
            if (at >= MinimumHops && !stops.Contains(way[at]))
            {
                stops.Add(way[at]);
            }
        }
        return stops;
    }

    /// <summary>The latest stretch of the sectors walked that joins the two, in either direction, given from the first to the second.</summary>
    public static IReadOnlyList<int> LastWay(IReadOnlyList<int> walked, int from, int to)
    {
        int end = -1;
        for (int index = walked.Count - 1; index >= 0; index--)
        {
            if (walked[index] != from && walked[index] != to)
            {
                continue;
            }
            if (end >= 0 && walked[index] != walked[end])
            {
                int[] way = walked.Skip(index).Take(end - index + 1).ToArray();
                return way[0] == from ? way : way.Reverse().ToArray();
            }
            end = index;
        }
        return [];
    }

    /// <summary>
    /// The first sector that forbids crossing the route unseen, or null when all of it may be crossed: this ship passed each sector on the way
    /// within <paramref name="fresh"/>, and none is known for an alien or hostile fighters.
    /// </summary>
    public static int? FirstUnsafe(IReadOnlyList<int> route, IReadOnlyDictionary<int, DateTimeOffset> crossedAt, Func<int, bool> dangerous,
        DateTimeOffset now, TimeSpan fresh)
    {
        foreach (int sector in route.Skip(1))
        {
            if (dangerous(sector) || !crossedAt.TryGetValue(sector, out DateTimeOffset at) || now - at > fresh)
            {
                return sector;
            }
        }
        return null;
    }
}
