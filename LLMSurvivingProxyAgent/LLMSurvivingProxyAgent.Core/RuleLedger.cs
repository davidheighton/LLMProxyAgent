namespace LLMSurvivingProxyAgent.Core;

/// <summary>One rule's record over a window: how often it claimed the cycle, how often it passed, and why it was blocked.</summary>
/// <param name="Rule">The rule's id (the routine's name without Try and Async).</param>
/// <param name="Claimed">Cycles the rule took (it returned an action).</param>
/// <param name="Passed">Cycles the rule was asked and took nothing.</param>
/// <param name="Blocked">The gates that stopped it, with how often, most frequent first.</param>
public sealed record RuleStats(string Rule, int Claimed, int Passed, IReadOnlyList<KeyValuePair<string, int>> Blocked)
{
    /// <summary>The minute (Unix time) the rule last ran, or null.</summary>
    public long? LastClaimed { get; init; }

    /// <summary>The minute (Unix time) each gate last stopped it.</summary>
    public IReadOnlyDictionary<string, long> LastBlocked { get; init; } = new Dictionary<string, long>();

    /// <summary>
    /// Whether a gate is behind the rule: it ran since, or another gate (not a mere wait) has stopped it later. Corp-b's strategist was told
    /// "blocked by no fresh survey of Farm 5" just as the sell-off ran without it, and made it the corp's news (2026-12-27 00:30).
    /// </summary>
    public bool IsPast(string gate) =>
        LastBlocked.TryGetValue(gate, out long met) &&
        (LastClaimed > met ||
         LastBlocked.Any(other => other.Value > met && !RuleLedger.IsNormalWait(other.Key)));
}

/// <summary>
/// The per-rule ledger (2026-12-06, step 1 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md). The decision cascade tries about forty
/// routines in a fixed order and most return nothing without saying why. The ledger counts, per rule, the cycles it claimed
/// and the cycles it passed, plus the gate that stopped it when the routine names one. It changes no behaviour: the strategist's
/// digest and the developer feedback file read it, so a starved rule shows within the hour.
/// </summary>
public sealed class RuleLedger
{
    /// <summary>How long counts are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(3);

    /// <summary>The planet sell-off's gate while its goods are the price of the first citadel.</summary>
    public const string WaitingForFirstCitadel = "waiting for the first citadel";

    private const int MaximumReasonsPerRule = 12;
    private const int MaximumReasonLength = 100;

    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<long, Bucket>> _rules = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Bucket
    {
        public int Claimed;
        public int Passed;
        public readonly Dictionary<string, int> Blocked = new(StringComparer.OrdinalIgnoreCase);
    }

    private static long Minute(DateTimeOffset at) => at.ToUnixTimeSeconds() / 60;

    /// <summary>Counts one cycle for a rule: it claimed the cycle or passed.</summary>
    public void Record(string rule, bool claimed, DateTimeOffset at)
    {
        lock (_gate)
        {
            Bucket bucket = BucketFor(rule, at);
            if (claimed)
            {
                bucket.Claimed++;
            }
            else
            {
                bucket.Passed++;
            }
        }
    }

    /// <summary>Counts a gate that stopped a rule (a short, stable phrase, so the counts add up).</summary>
    public void NoteBlocked(string rule, string reason, DateTimeOffset at)
    {
        string key = reason.Length > MaximumReasonLength ? reason[..MaximumReasonLength] : reason;
        lock (_gate)
        {
            Bucket bucket = BucketFor(rule, at);
            if (bucket.Blocked.ContainsKey(key) || bucket.Blocked.Count < MaximumReasonsPerRule)
            {
                bucket.Blocked[key] = bucket.Blocked.GetValueOrDefault(key) + 1;
            }
        }
    }

    private Bucket BucketFor(string rule, DateTimeOffset at)
    {
        if (!_rules.TryGetValue(rule, out Dictionary<long, Bucket>? buckets))
        {
            buckets = [];
            _rules[rule] = buckets;
        }
        long minute = Minute(at);
        if (!buckets.TryGetValue(minute, out Bucket? bucket))
        {
            bucket = new Bucket();
            buckets[minute] = bucket;
            long oldest = Minute(at - Retention);
            foreach (long stale in buckets.Keys.Where(key => key < oldest).ToArray())
            {
                buckets.Remove(stale);
            }
        }
        return bucket;
    }

    /// <summary>The stats of every rule seen in the window, rules that never claimed a cycle first.</summary>
    public IReadOnlyList<RuleStats> Snapshot(DateTimeOffset now, TimeSpan window)
    {
        long from = Minute(now - window);
        var result = new List<RuleStats>();
        lock (_gate)
        {
            foreach ((string rule, Dictionary<long, Bucket> buckets) in _rules)
            {
                int claimed = 0;
                int passed = 0;
                var blocked = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                long? lastClaimed = null;
                var lastBlocked = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach ((long minute, Bucket bucket) in buckets)
                {
                    if (minute < from)
                    {
                        continue;
                    }
                    claimed += bucket.Claimed;
                    passed += bucket.Passed;
                    if (bucket.Claimed > 0)
                    {
                        lastClaimed = Math.Max(lastClaimed ?? minute, minute);
                    }
                    foreach ((string reason, int count) in bucket.Blocked)
                    {
                        blocked[reason] = blocked.GetValueOrDefault(reason) + count;
                        lastBlocked[reason] = Math.Max(lastBlocked.GetValueOrDefault(reason), minute);
                    }
                }
                if (claimed + passed + blocked.Count == 0)
                {
                    continue;
                }
                result.Add(new RuleStats(rule, claimed, passed, blocked.OrderByDescending(pair => pair.Value).ToArray())
                {
                    LastClaimed = lastClaimed,
                    LastBlocked = lastBlocked
                });
            }
        }
        return result
            .OrderBy(stats => stats.Claimed == 0 ? 0 : 1)
            .ThenByDescending(stats => stats.Passed + stats.Blocked.Sum(pair => pair.Value))
            .ToArray();
    }

    /// <summary>
    /// A gate met once or twice by a rule that otherwise runs: "no fresh survey" x1 beside nine runs became "the farm survey is outdated,
    /// causing sell-offs to stall" (corp-a, 2026-12-26 20:46).
    /// </summary>
    private static bool OnceInPassing(RuleStats stats, int count) => stats.Claimed > 0 && count <= 2 && stats.Passed >= 50;

    /// <summary>
    /// The gate of a rule that looked, found nothing that pays and rests before it looks again. As "waiting for the next interval" it was proposed
    /// to shorten the interval, and corp-c's strategist did so for the sell-off and the trade, with nothing to sell (2026-12-28 02:22).
    /// </summary>
    public const string FoundNothing = "looked and found nothing that pays";

    /// <summary>
    /// A gate that is only the rule's clock, or the CEO out on its work. Listed as "blocked by", corp-a's strategist called the CEO's absence
    /// the corp's main problem and set the same two rules high at every review (2026-12-26 18:20 and 19:06).
    /// </summary>
    public static bool IsNormalWait(string reason) =>
        reason.StartsWith("waiting for the next", StringComparison.OrdinalIgnoreCase) ||
        reason.Equals(WaitingForFirstCitadel, StringComparison.OrdinalIgnoreCase) ||
        reason.Equals(FoundNothing, StringComparison.OrdinalIgnoreCase) ||
        reason.Equals("CEO not in the home sector", StringComparison.OrdinalIgnoreCase) ||
        // A planet gets its drive with a later citadel level. Told to "lift the rule", corp-c's strategist wrote that the corp was "stuck in a
        // sell-off loop due to unmet TransWarp requirements" (2026-12-27 14:36).
        reason.StartsWith("no TransWarp drive on", StringComparison.OrdinalIgnoreCase) ||
        // Colonists or fuel on their way: "stalled due to holds being full", said corp-a's strategist (2026-12-26 19:47).
        reason.Equals("holds not empty", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Plain lines for the strategist and the developers. Only rules worth a look are listed: those that never claimed a cycle
    /// while a gate stopped them, then the rules that did run (with their counts), capped at <paramref name="maximumLines"/>.
    /// </summary>
    public IReadOnlyList<string> Lines(DateTimeOffset now, TimeSpan window, int maximumLines = 12)
    {
        var lines = new List<string>();
        foreach (RuleStats stats in Snapshot(now, window))
        {
            if (lines.Count >= maximumLines)
            {
                break;
            }
            KeyValuePair<string, int>[] gates = stats.Blocked.Where(pair => !IsNormalWait(pair.Key) && !OnceInPassing(stats, pair.Value) && !stats.IsPast(pair.Key)).Take(3).ToArray();
            int waits = stats.Blocked.Where(pair => IsNormalWait(pair.Key)).Sum(pair => pair.Value);
            bool foundNothing = stats.Blocked.Any(pair => pair.Key.Equals(FoundNothing, StringComparison.OrdinalIgnoreCase));
            string blocked = (foundNothing ? $"; {FoundNothing}, and looks again by itself" : string.Empty) + (gates.Length == 0
                    ? string.Empty
                    : "; blocked by " + string.Join(", ", gates.Select(pair => $"'{pair.Key}' x{pair.Value}"))) +
                (waits == 0 ? string.Empty : $"; normal waits x{waits} (its interval, a planet without its drive yet, or the CEO away or carrying cargo){(stats.Claimed > 0 || foundNothing ? ", no action needed" : string.Empty)}");
            if (stats.Claimed == 0 && stats.Blocked.Count == 0)
            {
                continue; // passed quietly with no named gate: nothing to say yet
            }
            lines.Add($"Rule {stats.Rule}: ran {stats.Claimed}, passed {stats.Passed}{blocked}.");
        }
        return lines;
    }
}
