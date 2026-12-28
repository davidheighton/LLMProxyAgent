using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Phase 2 (user, 2026-12-01): the CEO's strategist. The model reads a compact corp digest and answers in a fixed
/// vocabulary; this class keeps every answer inside safe bounds and carries the settings on the corp bus, so every
/// member (and every restart) applies the same ones.
/// </summary>
public static partial class CorpStrategist
{
    /// <summary>
    /// What the capture pilot does now, in words: at 1,020M the strategist reasoned "well above the 60M threshold for earner mode, so the
    /// capture pilot is operating in earner mode" while the pilot was hunting (corp-b, 2026-12-26 14:07).
    /// </summary>
    public static string CapturePilotNow(string? pilot, bool earnerMode) => pilot is null
        ? "The corp has no capture pilot. It is given its first by itself at a treasury of 60,000,000; until then only the CEO and a defender hunt, small prey that pays, and nothing needs doing about it."
        : earnerMode
            ? $"{pilot} is in earner mode: it trades and does not hunt."
            : $"{pilot} is the capture pilot, out hunting (earner mode is off).";

    /// <summary>
    /// A home planet in words. The strategist knew of the planets only that a level was finished: with 49 million and every citadel under
    /// construction it could tell neither what the corp lacked nor that nothing could be started (corp-c, 2026-12-28 01:37).
    /// </summary>
    public static string HomePlanet(string name, int level, PlanetReport? seen)
    {
        string makes = string.Join(", ", (seen?.Production ?? []).Where(row => row.DailyProduct > 0)
            .Select(row => $"{row.DailyProduct.ToString("N0", CultureInfo.InvariantCulture)} {(row.Product == PlanetProduct.FuelOre ? "Fuel Ore" : row.Product.ToString())}"));
        return $"{name}: {(level > 0 ? $"citadel level {level}{(level >= 6 ? ", the highest" : string.Empty)}" : "no citadel")}" +
               (seen?.UnderConstruction is { } building ? $", building {building}" : string.Empty) +
               (makes.Length > 0 ? $"; makes {makes} a day." : ".");
    }

    /// <summary>What the home citadels lack, by the CEO's last asks; null when it has not asked, or no citadel is known.</summary>
    public static string? HomeNeeds(string? asked, bool allBuilding, bool anyCitadel)
    {
        if (!anyCitadel)
        {
            return null;
        }
        if (allBuilding)
        {
            return "Every home citadel is building or complete: no goods are needed until one is done. Keep colonizing: the levels after these take millions more colonists.";
        }
        string lacks = string.Join(", ", new[] { PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment }
            .Select(product => (Name: product == PlanetProduct.FuelOre ? "Fuel Ore" : product.ToString(), Short: AutonomousTestWorker.AskedOf(asked, product),
                Daily: AutonomousTestWorker.HomeDailyOf(asked, product)))
            .Where(need => need.Short > 0)
            .Select(need => $"{need.Short.ToString("N0", CultureInfo.InvariantCulture)} {need.Name}" +
                            (need.Daily > 0 ? $" (the home planets make {need.Daily.ToString("N0", CultureInfo.InvariantCulture)} a day)" : string.Empty)));
        return lacks.Length > 0 ? $"The next citadel levels lack {lacks}." : asked is null ? null : "The next citadel levels lack no goods.";
    }

    /// <summary>
    /// What the treasury is, in words. A new corp has none, and with the figure simply missing the strategist called the CEO's own credits
    /// "a treasury of 1000181 credits" and the members' together 1,137,882 (corp-d and corp-c, 2026-12-27).
    /// </summary>
    public static string TreasuryNow(long? balance, bool solo, bool? earnerMode, long onBelow = 6_000_000, long offAbove = 15_000_000) =>
        TreasuryNow(balance, solo) + (balance is null || solo || earnerMode is not { } on ? string.Empty
            : on && balance >= offAbove ? " Earner mode is on, and ends by itself within two hours: the treasury has recovered."
            : on ? $" Earner mode is on; it ends above {offAbove.ToString("N0", CultureInfo.InvariantCulture)}."
            : $" Earner mode is off; it is only for a treasury under {onBelow.ToString("N0", CultureInfo.InvariantCulture)}.");

    [GeneratedRegex(@"earner mode\W+(?:(?:is|was|now|has|been|should|be)\W+)*(?<state>activated|active|on|enabled|deactivated|inactive|off|disabled)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EarnerModeClaim();

    /// <summary>
    /// Whether a text says earner mode is what it is not. "Earner mode activated: focus on profitable hunts" went to corp-c's members and into
    /// their pilots' prompts while it was off, at a treasury of 30,376,837 (2026-12-27 18:53).
    /// </summary>
    public static bool MisstatesEarnerMode(string? text, bool earnerMode) =>
        text is not null && EarnerModeClaim().Match(text) is { Success: true } claim &&
        (claim.Groups["state"].Value.ToLowerInvariant() is "activated" or "active" or "on" or "enabled") != earnerMode;

    public static string TreasuryNow(long? balance, bool solo) => (balance, solo) switch
    {
        ({ } credits, _) => $"The treasury holds {credits.ToString("N0", CultureInfo.InvariantCulture)} credits.",
        (null, true) => "No savings are on record beyond the player's own credits.",
        _ => "No treasury balance is on record: a corp has none until its home has a citadel. The members' credits are their own, not a treasury."
    };

    /// <summary>Whether "capture" is asked of a corp that has no capture pilot and is too poor to be given one (corp-d, 2026-12-27 08:52).</summary>
    public static bool CapturePriorityIsIdle(string priority, string? pilot, long? treasury) =>
        string.Equals(priority, "capture", StringComparison.OrdinalIgnoreCase) && pilot is null &&
        treasury is not >= CorpFleetPlanner.FirstCapturePilotTreasury;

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
            if (!ConfusesDrivePriceWithFuel(lesson) && !BlamesAStall(lesson) && !IsPassingState(lesson) && !kept.Any(known => SameLesson(known, lesson)))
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

    /// <summary>
    /// A deposit in one line with the balance it left: the post quotes the citadel's screens, and cut at 160 characters it ended in "and the Treasu"
    /// just before the figure (all six deposits in corp-d's list, 2026-12-27 23:45).
    /// </summary>
    internal static string EventText(string kind, string body) =>
        kind.Equals("treasury", StringComparison.OrdinalIgnoreCase) &&
        System.Text.RegularExpressions.Regex.Match(body, @"deposited (?<n>[\d,]+) credits:") is { Success: true } deposit
            ? $"deposited {deposit.Groups["n"].Value} credits{(CitadelTreasury.LastBalance(body.Split("How much to transfer?").Skip(1)) is { } balance ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; the treasury then held {balance:N0}") : string.Empty)}."
            : (kind.ToLowerInvariant(), body.Split(kind.Equals("ship-odds", StringComparison.OrdinalIgnoreCase) ? ';' : '|')) switch
            {
                // As posted these are for the program: "Romulen Science Vessel;1.565;488" told the strategist nothing of a won fight (2026-12-28 03:57).
                ("ship-odds", [var hull, var odds, var downed]) => $"fought a {hull}: {downed} of its fighters shot down, its defense counts {odds} to 1.",
                ("villain", [var sector, _, var alien, var hull, var fighters]) => $"fought the alien {alien.Trim()} ({hull}, {fighters} fighters) in sector {sector}.",
                ("alien-gone", _) => $"beat the alien {body.Trim()}: its ship is captured or destroyed.",
                ("soyuz", _) => "took over the corp's Soyuz, the capture ship.",
                _ => body
            };

    /// <summary>
    /// A lesson drawn from stalled cycles, which no setting causes. Corp-d's strategist cut the sell-off interval over them, and read its own
    /// lesson back with every digest (2026-12-27 20:02 and 20:31).
    /// </summary>
    internal static bool BlamesAStall(string lesson) =>
        System.Text.RegularExpressions.Regex.IsMatch(lesson, @"\bstall(s|ed|ing)?\b.*\bcycles?\b|\bcycles?\b.*\bstall", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static double? KnobAmongTunables(CorpStrategyDirectives raw, string knob) =>
        raw.TunableAdjustments.FirstOrDefault(item => string.Equals(item.Tunable, knob, StringComparison.OrdinalIgnoreCase) && double.IsFinite(item.Value))?.Value;

    /// <summary>
    /// A count or a tank reading of one hour, not a lesson: "blocked x41", "10x failures", "defender has 0 Fuel Ore". Sent back with every
    /// digest, these were written down again in each answer from 10:20 to 17:20 on 2026-12-26, beside signals that said otherwise.
    /// So is the hunt share judged too low or high, a setting changed every hour: from 22:48 corp-a's answers blamed lost strikes on "3%", which
    /// does not limit a strike, and raised it. And so is a rule that "is blocked by" something,
    /// and a farm survey that is out of date: the CEO repeats those every hour, and none is left just after a restart (corp-b, 2026-12-27 02:20).
    /// A sector number or a ship's load is of the moment as well: of 282 lessons of the third Game X, nearly all with a figure were such readings.
    /// A member's credits or missing fighters and the treasury's level too: "the earner has 147,897 credits with no fighters" was sent back
    /// beside a member list that gave it 1,622,943 and 1,775, and was believed (corp-c, 2026-12-27 09:35).
    /// What the corp does not have yet is said by its own facts: "lacks a treasury balance until a citadel is built" went out for an hour after
    /// the citadel stood, beside a treasury of 10,763,192 (corp-c, 2026-12-27 14:36). A clock time marks a reading ("lacks 40,000 Equipment
    /// units at 16:00 UTC", corp-d). No citadel is paid in fighters: the deposits' guard was read as a part of its price (corp-c, 16:31).
    /// What a citadel lacks today, and a drive a ship "needs", go the same way: "requires 10,000 Fuel Ore" was read back when 2,000 were short, and
    /// "a fitted TransWarp drive is needed for the CEO's ship" beside the fact that it is fitted (corp-c, 2026-12-27 22:25). An empty fuel hold is
    /// filled on the next haul, and "no need for change" beside today's treasury teaches nothing (corp-c, 2026-12-28 00:52): "the CEO's ship lacks Fuel Ore for TransWarp" was a lesson while the CEO was buying it (corp-d, 23:12).
    /// </summary>
    internal static bool IsPassingState(string lesson) => System.Text.RegularExpressions.Regex.IsMatch(lesson,
        @"\b(?:outdated|stale|fresh)\b.*\bsurveys?\b|\bsurveys?\b.*\b(?:outdated|stale|missing)\b|\bhunt ?budget\b.*\b(?:too (?:high|low)|insufficient)\b|\bis blocked by\b|\(current(?:ly)?\b|\bx\s?\d+\b|\b\d+x\b|\b\d+ (time|failure)s?\b|\b\d+ failed\b|\breserve (?:at|of) [\d,.]+ ?[MK]?\b.*\b(?:excessive|too (?:high|low))\b|\blast hour\b|\bCEO\b.*\b(?:presence|away|absen\w+)\b|\b(?:requires?|needs?) verification\b|\b[a-z_]+\.[a-z_]+ \(\d+\)|\bhas 0\b|\(0\)|\bunsurveyed\b|\bsector \(?\d+|\baboard\b|\bship has \d|\bconfirmed by\b|\bhas (?:only )?[\d,.]+ ?[MK]? credits\b|\b(?:has|with) no fighters\b|\btreasury is (?:currently )?(?:below|above|under|over|at)\b|\b(?:lacks?|no|without)\b[^.]*\btreasury (?:balance|until)\b|\bno capture pilot\b|\bTransWarp drives? (?:is|are) missing\b|\blacks? a capture pilot\b|\b\d{1,2}:\d\d(?: UTC)?\b|\bcitadel\b[^.]*\b(?:requires?|needs?|lacks?)\b[^.]*\bfighters\b|\b(?:requires?|needs?|lacks?|short of) [\d,.]+ ?[MK]? (?:more |units? of )?(?:fuel|organics|equipment|colonists)\b|\bdrive\b.*\b(?:is|are) needed\b|\bship\b[^.]*\b(?:lacks?|has no|without)\b[^.]*\bfuel\b|\btreasury \([\d,.]+ ?[MK]?\)|\bcitadels? (?:are|is) (?:all )?(?:actively )?building\b|\b(?:is|are) (?:still )?(?:building|finishing)\b|\bno (?:immediate |urgent )?goods\b|\bno (?:urgent )?(?:need for )?changes?\b",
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
