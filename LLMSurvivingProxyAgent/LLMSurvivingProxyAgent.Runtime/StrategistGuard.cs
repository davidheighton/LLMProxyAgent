using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Lets through only the strategist's requests that can take effect (evaluation of 2026-12-27). In the third Game X it asked for the planet
/// sell-off to run earlier 313 times in 437 answers while the rule already had its turn every cycle, and it turned corp-a's sell-off
/// interval back and forth about 50 times. Bigger models and a record of results did not stop that, so the code does.
/// </summary>
public sealed class StrategistGuard
{
    /// <summary>How long a setting stays before it may be turned back: as long as an adjustment lasts.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromHours(3);

    /// <summary>A rule asked in at least this share of the cycles gains nothing from an earlier place.</summary>
    public const double ReachedShare = 0.8;

    /// <summary>Fewer cycles than this, as just after a start, say nothing about a rule. An hour of running scripts has only a few dozen.</summary>
    public const int MinimumCycles = 10;

    private const string CeoRuleGroup = "ceo-planets";

    private static readonly IReadOnlyDictionary<string, string> IntervalRules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["sell_off.interval_minutes"] = "RunPlanetSellOff",
        ["planet_trade.interval_minutes"] = "RunPlanetTrade"
    };

    private sealed record Change(double Value, int Direction, DateTimeOffset At);

    private readonly Dictionary<string, Change> _changes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why a rule may not be lowered or held, or null. The colonists are carried by this one, on the ship whose whole job it is; stopping them is
    /// the "colonizing" setting's business. Corp-c's strategist lowered it because the colonizer spent 96% of its cycles on it (2026-12-27 13:24).
    /// </summary>
    public static string? MayNotBeLowered(string ruleId, RuleLevel level) =>
        level is RuleLevel.Low or RuleLevel.Hold && string.Equals(ruleId, "RunPlanetRoutine", StringComparison.OrdinalIgnoreCase)
            ? "carrying colonists is the colonizer's job; the colonizing setting stops it"
            : level is RuleLevel.Low or RuleLevel.Hold && CorpPlaystyle.Evil && string.Equals(ruleId, "PlayEvil", StringComparison.OrdinalIgnoreCase)
                ? "evil play is what this game is for"
                : null;

    /// <summary>
    /// Why a rule of the capture pilot's cannot be raised, or null: corp-c's strategist raised the hunter's planet errand because the corp has no
    /// capture pilot, who alone runs it (2026-12-27 17:53).
    /// </summary>
    public static string? NeedsACapturePilot(string ruleId, RuleLevel level, string? capturePilot) =>
        level == RuleLevel.High && capturePilot is null && string.Equals(ruleId, "RunHunterPlanetErrand", StringComparison.OrdinalIgnoreCase)
            ? "only a capture pilot runs it, and the corp has none"
            : null;

    /// <summary>
    /// Why running a rule earlier cannot help, or null. Judged only for the rules that run on the CEO alone: the ledger is the CEO's own and
    /// says nothing about how often another member's rules get their turn.
    /// </summary>
    public static string? RuleRequestIsIdle(string ruleId, RuleLevel level, IReadOnlyList<RuleStats> lastHour)
    {
        if (level != RuleLevel.High || PolicyRegistry.Rule(ruleId)?.Group != CeoRuleGroup ||
            lastHour.FirstOrDefault(stats => string.Equals(stats.Rule, ruleId, StringComparison.OrdinalIgnoreCase)) is not { } rule)
        {
            return null;
        }
        int cycles = lastHour.Max(stats => stats.Claimed + stats.Passed);
        int asked = rule.Claimed + rule.Passed;
        return cycles >= MinimumCycles && asked >= cycles * ReachedShare
            ? $"it already had its turn in {asked} of {cycles} cycles"
            : null;
    }

    /// <summary>Why a tunable cannot help, or null: it is in force already, or a shorter interval is asked for a rule its interval does not stop.</summary>
    public static string? TunableRequestIsIdle(string tunable, double value, double inForce, bool changedNow, IReadOnlyList<RuleStats> lastHour)
    {
        if (PolicyRegistry.Tunable(tunable) is not { } definition)
        {
            return null;
        }
        double clamped = Math.Clamp(value, definition.Minimum, definition.Maximum);
        if (clamped == inForce)
        {
            // Asking again for a change that is in force keeps it from expiring; asking for the default does nothing.
            return changedNow ? null : "that is its value already";
        }
        return clamped < inForce && IntervalRules.TryGetValue(tunable, out string? ruleId) &&
               lastHour.FirstOrDefault(stats => string.Equals(stats.Rule, ruleId, StringComparison.OrdinalIgnoreCase)) is { } rule &&
               rule.Claimed + rule.Passed >= MinimumCycles &&
               !rule.Blocked.Any(gate => gate.Key.StartsWith("waiting for the next", StringComparison.OrdinalIgnoreCase))
            ? $"its interval did not stop {ruleId} in the last hour"
            : null;
    }

    /// <summary>
    /// Whether a setting may move to <paramref name="value"/>. A further step the same way is allowed at any time; turning back waits
    /// <see cref="Hold"/> after the last change. An allowed move is remembered.
    /// </summary>
    public bool MayMove(string setting, double inForce, double value, DateTimeOffset now)
    {
        Change? last = _changes.TryGetValue(setting, out Change? known) && now - known.At < Hold ? known : null;
        int direction = value.CompareTo(last?.Value ?? inForce);
        if (direction == 0)
        {
            return true;
        }
        if (last is not null && Math.Sign(direction) != last.Direction)
        {
            return false;
        }
        _changes[setting] = new Change(value, Math.Sign(direction), now);
        return true;
    }

    /// <summary>The three settings of an answer, each kept as it was where the answer turns it back too soon.</summary>
    public CorpStrategySettings Steady(CorpStrategySettings asked, CorpStrategySettings inForce, DateTimeOffset now, ICollection<string> refused)
    {
        double share = Knob("huntBudgetShare", asked.HuntBudgetShare, inForce.HuntBudgetShare);
        double colonizing = Knob("colonizing", asked.Colonizing ? 1 : 0, inForce.Colonizing ? 1 : 0);
        double reserve = Knob("treasuryReserve", asked.TreasuryReserve, inForce.TreasuryReserve);
        return new CorpStrategySettings(share, colonizing > 0, (long)reserve);

        double Knob(string name, double value, double current)
        {
            if (MayMove(name, current, value, now))
            {
                return value;
            }
            refused.Add($"{name}: changed less than {Hold.TotalHours:0} h ago");
            return _changes[name].Value;
        }
    }
}
