namespace LLMSurvivingProxyAgent.Core;

/// <summary>One rule's record over a window: how often it claimed the cycle, how often it passed, and why it was blocked.</summary>
/// <param name="Rule">The rule's id (the routine's name without Try and Async).</param>
/// <param name="Claimed">Cycles the rule took (it returned an action).</param>
/// <param name="Passed">Cycles the rule was asked and took nothing.</param>
/// <param name="Blocked">The gates that stopped it, with how often, most frequent first.</param>
public sealed record RuleStats(string Rule, int Claimed, int Passed, IReadOnlyList<KeyValuePair<string, int>> Blocked);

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
                foreach ((long minute, Bucket bucket) in buckets)
                {
                    if (minute < from)
                    {
                        continue;
                    }
                    claimed += bucket.Claimed;
                    passed += bucket.Passed;
                    foreach ((string reason, int count) in bucket.Blocked)
                    {
                        blocked[reason] = blocked.GetValueOrDefault(reason) + count;
                    }
                }
                if (claimed + passed + blocked.Count == 0)
                {
                    continue;
                }
                result.Add(new RuleStats(rule, claimed, passed, blocked.OrderByDescending(pair => pair.Value).ToArray()));
            }
        }
        return result
            .OrderBy(stats => stats.Claimed == 0 ? 0 : 1)
            .ThenByDescending(stats => stats.Passed + stats.Blocked.Sum(pair => pair.Value))
            .ToArray();
    }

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
            string blocked = stats.Blocked.Count == 0
                ? string.Empty
                : "; blocked by " + string.Join(", ", stats.Blocked.Take(3).Select(pair => $"'{pair.Key}' x{pair.Value}"));
            if (stats.Claimed == 0 && stats.Blocked.Count == 0)
            {
                continue; // passed quietly with no named gate: nothing to say yet
            }
            lines.Add($"Rule {stats.Rule}: ran {stats.Claimed}, passed {stats.Passed}{blocked}.");
        }
        return lines;
    }
}
