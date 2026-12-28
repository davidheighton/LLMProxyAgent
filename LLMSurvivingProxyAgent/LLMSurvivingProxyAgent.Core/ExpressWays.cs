namespace LLMSurvivingProxyAgent.Core;

/// <summary>What came of one try to cross towards a target by express.</summary>
/// <param name="At">Where the ship is now.</param>
/// <param name="Hops">Sectors crossed by express.</param>
/// <param name="Halted">The autopilot was engaged and stopped on the way: something stands there.</param>
public sealed record ExpressCrossing(int At, int Hops, bool Halted);

/// <summary>
/// What a ship knows of the ways it flies again and again, and how it crosses them on the game's autopilot, in stages where the game's own
/// course is not known to be safe.
/// </summary>
public sealed class ExpressWays
{
    public static readonly TimeSpan CrossedLately = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan DeclinedRests = TimeSpan.FromMinutes(15);

    /// <summary>A course costs about half a second to ask for.</summary>
    private const int QuestionsAtMost = 6;

    private readonly Dictionary<int, DateTimeOffset> _crossedAt = [];
    private readonly List<int> _walked = [];
    private readonly Dictionary<(int From, int To), int> _stops = [];
    private readonly Dictionary<(int From, int To), DateTimeOffset> _declined = [];
    private readonly HashSet<int> _been = [];
    private int _target;

    public void NoteCrossed(int sector, DateTimeOffset now)
    {
        _crossedAt[sector] = now;
        if (_walked.Count == 0 || _walked[^1] != sector)
        {
            _walked.Add(sector);
            if (_walked.Count > 400)
            {
                _walked.RemoveRange(0, 100);
            }
        }
    }

    public bool CrossedOf(int sector, DateTimeOffset now) =>
        _crossedAt.TryGetValue(sector, out DateTimeOffset at) && now - at <= CrossedLately;

    public void Forget()
    {
        _crossedAt.Clear();
        _walked.Clear();
        _stops.Clear();
        _declined.Clear();
        _been.Clear();
    }

    /// <summary>
    /// When the way on from here leads back through a place where a stage of this journey began, that stage was a detour: it is not flown again.
    /// Corp-d's colonizer flew 1 > 3202 each trip while the way on from there, 3202 > 8 > 2 > 1 > home, was not taken, and walked all 20 hops
    /// home, 95 seconds a trip for 30 (2026-12-28 00:59-01:08).
    /// </summary>
    private void LeaveOutDetours(int at, int target, ExpressWarpResult result, DateTimeOffset now)
    {
        foreach (int passed in result.Route.Skip(1).Where(hop => hop != at && _been.Contains(hop)))
        {
            if (_stops.Remove((passed, target), out int stop) && !result.Arrived)
            {
                _declined[(passed, stop)] = now + DeclinedRests;
            }
        }
    }

    /// <summary>
    /// Crosses as far towards the target as the known sectors allow. A sector where a stage of this journey began or ended is never a stop again:
    /// corp-d's colonizer flew 1 > 3202 > 1 > 3202 for 14 minutes, each being the best stop seen from the other (2026-12-27 19:54).
    /// The journey lasts until the target changes, over walked legs too.
    /// </summary>
    /// <param name="ask">Asks the game for its course to a sector and engages when the course is accepted.</param>
    public async Task<ExpressCrossing> CrossAsync(int from, int target, Func<int, bool> dangerous,
        Func<int, Func<IReadOnlyList<int>, bool>, Task<ExpressWarpResult>> ask, DateTimeOffset now, Action<int, int, ExpressWarpResult, int?>? declined = null)
    {
        if (_target != target)
        {
            _target = target;
            _been.Clear();
        }
        foreach (var expired in _declined.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
        {
            _declined.Remove(expired);
        }
        int at = from;
        int hops = 0;
        _been.Add(from);
        int Known(int here) => _stops.TryGetValue((here, target), out int stop) && !_been.Contains(stop) ? stop : target;
        var stops = new Queue<int>([Known(at)]);
        void OfferOthers(IReadOnlyList<int> route, int? unsafeAt)
        {
            foreach (int other in ExpressRoute.StopsToTry(route, unsafeAt, _walked, at, target)
                         .Where(other => !_been.Contains(other) && !_declined.ContainsKey((at, other)) && !stops.Contains(other)))
            {
                stops.Enqueue(other);
            }
        }
        for (int asked = 0; asked < QuestionsAtMost && at != target && stops.TryDequeue(out int stop);)
        {
            if (_declined.ContainsKey((at, stop)))
            {
                if (stop == target)
                {
                    OfferOthers([], null); // the stops that the last visit had no question left for
                }
                continue;
            }
            asked++;
            int? unsafeAt = null;
            ExpressWarpResult result = await ask(stop, route =>
            {
                unsafeAt = ExpressRoute.FirstUnsafe(route, _crossedAt, dangerous, now, CrossedLately);
                return unsafeAt is null;
            }).ConfigureAwait(false);
            if (stop == target)
            {
                LeaveOutDetours(at, target, result, now);
            }
            if (result.Arrived)
            {
                foreach (int hop in result.Route)
                {
                    NoteCrossed(hop, now);
                }
                _stops[(at, target)] = stop;
                hops += result.Route.Count - 1;
                at = stop;
                _been.Add(at);
                stops.Clear();
                stops.Enqueue(Known(at));
                continue;
            }
            declined?.Invoke(at, stop, result, unsafeAt);
            if (result.Engaged)
            {
                // Something stands on the way: walk it again before trusting it.
                Forget();
                return new ExpressCrossing(at, hops, true);
            }
            _declined[(at, stop)] = now + DeclinedRests;
            _stops.Remove((at, target));
            if (stops.Count == 0)
            {
                OfferOthers(result.Route, unsafeAt);
            }
        }
        return new ExpressCrossing(at, hops, false);
    }
}
