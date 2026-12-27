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
    /// <summary>
    /// What the capture pilot does now, in words: at 1,020M the strategist reasoned "well above the 60M threshold for earner mode, so the
    /// capture pilot is operating in earner mode" while the pilot was hunting (corp-b, 2026-12-26 14:07).
    /// </summary>
    public static string CapturePilotNow(string? pilot, bool earnerMode) => pilot is null
        ? "The corp has no capture pilot."
        : earnerMode
            ? $"{pilot} is in earner mode: it trades and does not hunt."
            : $"{pilot} is the capture pilot, out hunting (earner mode is off).";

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

    /// <summary>
    /// Whether the outfit priority holds the hunt budget at zero to keep the treasury for a drive. A corp rich enough to hunt pays for
    /// both: corp-b's strategist chose outfit over two short jumps and stopped all solo hunts with 1,056M banked (2026-12-26 23:37).
    /// </summary>
    public static bool OutfitHoldsHunts(string priority, long? treasury) =>
        string.Equals(priority, "outfit", StringComparison.OrdinalIgnoreCase) &&
        treasury is not >= CorpFleetPlanner.FirstCapturePilotTreasury;

    /// <summary>
    /// What a TransWarp refusal means, added to its count. The bare names were read as a fuel shortage of the corp, NoLocatorBeam
    /// included, in nearly every answer of 2026-12-26.
    /// </summary>
    public static string RefusalMeaning(string reason) => reason switch
    {
        nameof(TransWarpOutcome.NotEnoughFuel) => " (that jump was longer than the Fuel Ore aboard reaches; the ship walked or refuelled by itself)",
        nameof(TransWarpOutcome.NoLocatorBeam) => " (no fighter of ours in that sector to lock on; nothing to do with fuel)",
        nameof(TransWarpOutcome.NoDrive) => " (the ship has no TransWarp drive)",
        _ => string.Empty
    };

    public static readonly IReadOnlySet<string> Priorities =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "economy", "defense", "expansion", "capture", "colonize", "outfit" };

    /// <summary>
    /// The answer made safe: knobs clamped to their bounds (an invalid value keeps the current one), lessons and the
    /// corp message trimmed to plain short text, recommendations limited to known members and roles.
    /// </summary>
    public static CorpStrategyDirectives Sanitize(CorpStrategyDirectives raw, CorpStrategySettings current, IEnumerable<string> members)
    {
        var memberSet = members.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A knob asked for among the tunables is the change it wants; the knob itself then repeats the setting in force. Corp-b's
        // strategist asked for a reserve of 10M that way four times (2026-12-26 14:07-17:20), was ignored and kept complaining of 15M.
        double askedShare = KnobAmongTunables(raw, "huntBudgetShare") ?? raw.Settings.HuntBudgetShare;
        double askedReserve = KnobAmongTunables(raw, "treasuryReserve") ?? raw.Settings.TreasuryReserve;
        double share = double.IsFinite(askedShare) && askedShare >= 0
            ? Math.Min(askedShare, MaximumHuntBudgetShare)
            : current.HuntBudgetShare;
        long reserve = askedReserve > 0
            ? (long)Math.Clamp(askedReserve, MinimumTreasuryReserve, MaximumTreasuryReserve)
            : current.TreasuryReserve;
        string[] lessons = raw.Lessons
            .Select(Plain)
            .Where(lesson => lesson.Length >= 10 && StatesAFact(lesson) && !IsPassingState(lesson))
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

    /// <summary>
    /// The same lesson in other words: most of the shorter one's words are in the other. Figures are ignored. Corp-b's ten
    /// lessons were three (2026-12-26), and each answer read them back and wrote them again.
    /// </summary>
    public static bool SameLesson(string one, string other)
    {
        HashSet<string> left = LessonWords(one);
        HashSet<string> right = LessonWords(other);
        int fewest = Math.Min(left.Count, right.Count);
        return fewest == 0
            ? string.Equals(one, other, StringComparison.OrdinalIgnoreCase)
            : left.Count(right.Contains) >= Math.Ceiling(fewest * 0.7);
    }

    /// <summary>The newest wording of each lesson, oldest first.</summary>
    public static IReadOnlyList<string> DistinctLessons(IEnumerable<string> lessons)
    {
        var kept = new List<string>();
        foreach (string lesson in lessons.Reverse())
        {
            if (!ConfusesDrivePriceWithFuel(lesson) && !IsPassingState(lesson) && !kept.Any(known => SameLesson(known, lesson)))
            {
                kept.Add(lesson);
            }
        }
        kept.Reverse();
        return kept;
    }

    /// <summary>
    /// The drive's price, 130,000 credits, taken for a fuel need. The fact it was read from now says credits, but the lesson was sent
    /// back to the strategist with every digest and written down again each time (corp-b, 2026-12-26 11:35 and 12:20).
    /// </summary>
    internal static bool ConfusesDrivePriceWithFuel(string lesson) =>
        lesson.Contains("fuel", StringComparison.OrdinalIgnoreCase) &&
        System.Text.RegularExpressions.Regex.IsMatch(lesson, @"\b130(,?000|k)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
        !lesson.Contains("credit", StringComparison.OrdinalIgnoreCase);

    private static double? KnobAmongTunables(CorpStrategyDirectives raw, string knob) =>
        raw.TunableAdjustments.FirstOrDefault(item => string.Equals(item.Tunable, knob, StringComparison.OrdinalIgnoreCase) && double.IsFinite(item.Value))?.Value;

    /// <summary>
    /// A count or a tank reading of one hour, not a lesson: "blocked x41", "10x failures", "defender has 0 Fuel Ore". Sent back with every
    /// digest, these were written down again in each answer from 10:20 to 17:20 on 2026-12-26, beside signals that said otherwise.
    /// So is the hunt share judged too low or high, a setting changed every hour: from 22:48 corp-a's answers blamed lost strikes on "3%", which
    /// does not limit a strike, and raised it. And so is a rule that "is blocked by" something,
    /// and a farm survey that is out of date: the CEO repeats those every hour, and none is left just after a restart (corp-b, 2026-12-27 02:20).
    /// A sector number or a ship's load is of the moment as well: of 282 lessons of the third Game X, nearly all with a figure were such readings.
    /// </summary>
    internal static bool IsPassingState(string lesson) => System.Text.RegularExpressions.Regex.IsMatch(lesson,
        @"\b(?:outdated|stale|fresh)\b.*\bsurveys?\b|\bsurveys?\b.*\b(?:outdated|stale|missing)\b|\bhunt ?budget\b.*\b(?:too (?:high|low)|insufficient)\b|\bis blocked by\b|\bx\s?\d+\b|\b\d+x\b|\b\d+ (time|failure)s?\b|\b\d+ failed\b|\breserve (?:at|of) [\d,.]+ ?[MK]?\b.*\b(?:excessive|too (?:high|low))\b|\blast hour\b|\bCEO\b.*\b(?:presence|away|absen\w+)\b|\b(?:requires?|needs?) verification\b|\b[a-z_]+\.[a-z_]+ \(\d+\)|\bhas 0\b|\(0\)|\bunsurveyed\b|\bsector \(?\d+|\baboard\b|\bship has \d|\bconfirmed by\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static HashSet<string> LessonWords(string lesson) =>
        System.Text.RegularExpressions.Regex.Matches(lesson.ToLowerInvariant(), @"\b[a-z][a-z_.]{2,}")
            .Select(match => match.Value.TrimEnd('.'))
            // One stem for "requires priority" and "must prioritize", "sell-off" and "sell-offs".
            .Select(word => word.Length > 6 ? word[..6] : word.TrimEnd('s'))
            .Where(word => word is not ("the" or "for" or "and" or "has" or "must" or "are" or "with" or "requir" or "needed" or "need"))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A lesson is kept only when it names a figure or a tunable: Game X collected 460 distinct "lessons" that were rewordings
    /// of "improve fuel management", with nothing to act on.
    /// </summary>
    public static bool StatesAFact(string lesson) =>
        lesson.Any(char.IsAsciiDigit) ||
        PolicyRegistry.Tunables.Any(tunable => lesson.Contains(tunable.Id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Printable plain text on one line (the game's chat input and the bus both want it).</summary>
    /// <summary>
    /// A sighting as the strategist reads it: who, without the sector it already has. A grid report knows no strength, and
    /// "fighters":0 read as an unarmed ship (corp-a, 2026-12-26: one Galaxy StarShip listed eight times with 0 fighters).
    /// </summary>
    public static CorpStrategyThreat Threat(int sector, string text, int fighters, DateTimeOffset at)
    {
        string who = Plain(text[(text.IndexOf('|') + 1)..]);
        bool unknown = fighters == 0 && !who.Contains("0 fighters", StringComparison.OrdinalIgnoreCase);
        return new CorpStrategyThreat(sector, unknown ? who + ", strength unknown" : who, unknown ? null : fighters, at);
    }

    public static string Plain(string? text) =>
        new string((text ?? string.Empty).Select(ch => ch is >= ' ' and <= '~' ? ch : ' ').ToArray()).Trim();
}
