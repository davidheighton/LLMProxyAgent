using System.Globalization;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Phase 2 (user, 2026-12-01): the CEO's strategist. The model reads a compact corp digest and answers in a fixed
/// vocabulary; this class keeps every answer inside safe bounds and carries the settings on the corp bus, so every
/// member (and every restart) applies the same ones.
/// </summary>
public static class CorpStrategist
{
    /// <summary>How often the CEO (or a solo player) asks the strategist.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(45);

    /// <summary>The first call waits for the corp's state to settle after a start.</summary>
    public static readonly TimeSpan FirstCallDelay = TimeSpan.FromMinutes(10);

    public const double MaximumHuntBudgetShare = 0.05;
    public const long MinimumTreasuryReserve = 1_000_000;
    public const long MaximumTreasuryReserve = 20_000_000;
    public const int MaximumLessons = 3;
    public const int MaximumLessonLength = 200;
    public const int MaximumMessageLength = 150;

    /// <summary>The settings before any strategist answer: today's hand-tuned values.</summary>
    public static CorpStrategySettings Defaults(double huntBudgetShare, long treasuryReserve) =>
        new(huntBudgetShare, Colonizing: true, treasuryReserve);

    public static readonly IReadOnlySet<string> Priorities =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "economy", "defense", "expansion", "capture", "colonize", "outfit" };

    /// <summary>
    /// The answer made safe: knobs clamped to their bounds (an invalid value keeps the current one), lessons and the
    /// corp message trimmed to plain short text, recommendations limited to known members and roles.
    /// </summary>
    public static CorpStrategyDirectives Sanitize(CorpStrategyDirectives raw, CorpStrategySettings current, IEnumerable<string> members)
    {
        var memberSet = members.ToHashSet(StringComparer.OrdinalIgnoreCase);
        double share = double.IsFinite(raw.Settings.HuntBudgetShare) && raw.Settings.HuntBudgetShare >= 0
            ? Math.Min(raw.Settings.HuntBudgetShare, MaximumHuntBudgetShare)
            : current.HuntBudgetShare;
        long reserve = raw.Settings.TreasuryReserve > 0
            ? Math.Clamp(raw.Settings.TreasuryReserve, MinimumTreasuryReserve, MaximumTreasuryReserve)
            : current.TreasuryReserve;
        string[] lessons = raw.Lessons
            .Select(Plain)
            .Where(lesson => lesson.Length >= 10 && StatesAFact(lesson))
            .Select(lesson => lesson.Length <= MaximumLessonLength ? lesson : lesson[..MaximumLessonLength])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaximumLessons)
            .ToArray();
        string? message = raw.CorpMessage is { } said && Plain(said) is { Length: > 0 } plain
            ? plain.Length <= MaximumMessageLength ? plain : plain[..MaximumMessageLength]
            : null;
        string[] roles = ["keep", CorpFleetPlanner.RoleOps, CorpFleetPlanner.RoleEarner, CorpFleetPlanner.RoleColonizer,
            CorpFleetPlanner.RoleDefender, CorpFleetPlanner.RoleCapturer];
        CorpRoleRecommendation[] recommendations = raw.RoleRecommendations
            .Where(item => memberSet.Contains(item.Member) && roles.Contains(item.Role, StringComparer.OrdinalIgnoreCase))
            .Select(item => item with { Why = Plain(item.Why) is var why && why.Length > 200 ? why[..200] : Plain(item.Why) })
            .Take(5)
            .ToArray();
        string assessment = Plain(raw.Assessment);
        return raw with
        {
            Assessment = assessment.Length <= 600 ? assessment : assessment[..600],
            Priority = Priorities.Contains(raw.Priority) ? raw.Priority.ToLowerInvariant() : "economy",
            Settings = new CorpStrategySettings(share, raw.Settings.Colonizing, reserve),
            RivalPosture = RivalDoctrine.Parse(raw.RivalPosture)?.ToString().ToLowerInvariant(),
            Lessons = lessons,
            CorpMessage = message,
            RoleRecommendations = recommendations,
            TunableAdjustments = raw.TunableAdjustments
                .Where(item => PolicyRegistry.Tunable(item.Tunable) is { Adjustable: true } && double.IsFinite(item.Value))
                .Select(item => item with { Why = Plain(item.Why) is { Length: > 200 } why ? why[..200] : Plain(item.Why) })
                .DistinctBy(item => item.Tunable, StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToArray(),
            RuleAdjustments = raw.RuleAdjustments
                .Where(item => PolicyRegistry.Rule(item.Rule) is { Class: RuleClass.Work } &&
                               Enum.TryParse<RuleLevel>(item.Level, ignoreCase: true, out _))
                .Select(item => item with { Why = Plain(item.Why) is { Length: > 200 } why ? why[..200] : Plain(item.Why) })
                .DistinctBy(item => item.Rule, StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToArray()
        };
    }

    /// <summary>The bus form of the settings: "share|colonizing|reserve|priority|message".</summary>
    public static string Encode(CorpStrategySettings settings, string priority, string? message) =>
        string.Join('|',
            settings.HuntBudgetShare.ToString("0.####", CultureInfo.InvariantCulture),
            settings.Colonizing ? "1" : "0",
            settings.TreasuryReserve.ToString(CultureInfo.InvariantCulture),
            priority,
            (message ?? string.Empty).Replace('|', '/'));

    /// <summary>Reads a strategy post; null when it is malformed.</summary>
    public static (CorpStrategySettings Settings, string Priority, string? Message)? Decode(string body) =>
        body.Split('|') is [var shareText, var colonizingText, var reserveText, var priority, .. var rest] &&
        double.TryParse(shareText, NumberStyles.Float, CultureInfo.InvariantCulture, out double share) &&
        long.TryParse(reserveText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long reserve) &&
        colonizingText is "0" or "1"
            ? (new CorpStrategySettings(Math.Clamp(share, 0, MaximumHuntBudgetShare), colonizingText == "1",
                   Math.Clamp(reserve, MinimumTreasuryReserve, MaximumTreasuryReserve)),
               priority,
               rest.Length > 0 && string.Join('|', rest) is { Length: > 0 } said ? said : null)
            : null;

    /// <summary>Printable plain text on one line (the game's chat input and the bus both want it).</summary>
    /// <summary>
    /// A lesson is kept only when it names a figure or a tunable: Game X collected 460 distinct "lessons" that were rewordings
    /// of "improve fuel management", with nothing to act on.
    /// </summary>
    public static bool StatesAFact(string lesson) =>
        lesson.Any(char.IsAsciiDigit) ||
        PolicyRegistry.Tunables.Any(tunable => lesson.Contains(tunable.Id, StringComparison.OrdinalIgnoreCase));

    public static string Plain(string? text) =>
        new string((text ?? string.Empty).Select(ch => ch is >= ' ' and <= '~' ? ch : ' ').ToArray()).Trim();
}
