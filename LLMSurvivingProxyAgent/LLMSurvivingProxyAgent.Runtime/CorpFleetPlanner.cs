using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>One hull from the game computer's ship catalog (Computer C), as the CEO researched it.</summary>
public sealed record ShipSpec(
    string Name,
    long Cost,
    int MaxHolds,
    int MaxFighters,
    int MaxShields,
    int TurnsPerWarp,
    bool TransWarp,
    double OffensiveOdds,
    long ExperienceRequired,
    double DefensiveOdds = 1.0,
    string Source = ShipSpec.CatalogSource,
    // The ship's own stats show an "Interdictor ON : Yes|No" line only when it carries an Interdictor Generator: that line
    // decides the interdictor rule, not the hull's name (user, 2026-12-05).
    bool Interdictor = false)
{
    /// <summary>A StarDock hull from the game computer's catalog: the only kind the corp can buy.</summary>
    public const string CatalogSource = "catalog";
    /// <summary>An alien hull the corp captured or fought: figures observed in play, never bought.</summary>
    public const string CapturedSource = "captured";

    public bool Buyable => Source == CatalogSource && Cost > 0;

    /// <summary>Fighting strength: how many fighters it carries times how hard they hit.</summary>
    public double CombatScore => MaxFighters * OffensiveOdds;
}

/// <summary>A corp member as the CEO sees it on the corp bus.</summary>
/// <param name="Commissioned">False once the Federation refused the member a commission-only hull.</param>
public sealed record FleetMember(string Id, string ShipType, long Experience, bool Commissioned = true);

/// <summary>The CEO's order for one member: its role and the hull it should fly (null: keep the current one).</summary>
public sealed record FleetAssignment(string Role, string? Ship, string Reason);

/// <summary>
/// The CEO's fleet research and assignment (user, 2026-11-27): earners fly the biggest-hold trade hull they can
/// (a Colonial HoloShip or a captured Breen Tradeship earns about twice an Enterprise), the corp's capture ship hunts
/// to capture, a member who qualifies for a far bigger warship flies it as the defender (destroy), and the CEO flies
/// the strongest hull its experience allows. While colonizing is paused, earning comes first.
/// </summary>
public static class CorpFleetPlanner
{
    public const string RoleOps = "ops";
    public const string RoleCapturer = "capturer";
    public const string RoleDefender = "defender";
    public const string RoleColonizer = "colonizer";
    public const string RoleEarner = "earner";

    /// <summary>Page 1 of Game X's catalog has 17 hulls; fewer specs than this means the research is unfinished.</summary>
    public const int FirstPageHulls = 17;
    public const long TradeHullBudget = 2_000_000;
    public const long TradeHullFloorBudget = 160_000;
    public const long WarshipBudgetCap = 12_000_000;
    /// <summary>A warship order only for a hull at least this much stronger than the one flown now.</summary>
    public const double WarshipUpgradeFactor = 1.3;

    // The Soyuz cannot land on planets (user, 2026-11-26): it is the capture ship, never the CEO's or defender's.
    private static readonly string[] CaptureOnlyHulls = ["Soyuz Destroyer"];
    // Alien trade hulls captured by the corp: the Breen Tradeship "makes credits very quickly" (user, 2026-11-25).
    private static readonly string[] CapturedTradeHulls = ["Tradeship", "TradeShip"];

    private static readonly Regex SpecHeader = new(@"^Ship spec:\s*(?<name>.+?)\s*$", RegexOptions.Compiled);

    /// <summary>Parses the catalog reader's output: a "Ship spec: NAME" line before each hull's spec sheet.</summary>
    public static IReadOnlyList<ShipSpec> ParseShipSpecs(IEnumerable<string> lines)
    {
        var specs = new List<ShipSpec>();
        string? name = null;
        var block = new List<string>();
        void Finish()
        {
            if (name is not null && ParseSheet(name, string.Join(" | ", block)) is { } spec)
            {
                specs.RemoveAll(existing => string.Equals(existing.Name, spec.Name, StringComparison.OrdinalIgnoreCase));
                specs.Add(spec);
            }
            block.Clear();
        }
        foreach (string line in lines)
        {
            if (SpecHeader.Match(line) is { Success: true } header)
            {
                Finish();
                name = header.Groups["name"].Value.Trim();
                continue;
            }
            if (name is not null)
            {
                block.Add(line);
            }
        }
        Finish();
        return specs;
    }

    /// <summary>
    /// The computer's "Scan Current Ship" sheet (C then ";") for a captured hull: the catalog's labels, read as the hull's
    /// real spec. A hull the shipyards do not sell may show no base cost; the spec is marked captured either way.
    /// </summary>
    public static ShipSpec? ParseScannedSheet(string name, IEnumerable<string> lines) =>
        ParseSheet(name, string.Join(" | ", lines), requireCost: false) is { } spec
            ? spec with { Cost = 0, Source = ShipSpec.CapturedSource }
            : null;

    public static ShipSpec? ParseSheet(string name, string sheet, bool requireCost = true)
    {
        long? Number(string pattern) =>
            Regex.Match(sheet, pattern, RegexOptions.IgnoreCase) is { Success: true } match &&
            long.TryParse(match.Groups[1].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                ? value
                : null;
        long? baseCost = Number(@"Ship Base Cost:\s*([\d,]+)");
        if (requireCost && baseCost is null || Number(@"Maximum Holds:\s*([\d,]+)") is not { } holds)
        {
            return null;
        }
        long cost = baseCost ?? 0;
        double Odds(string label) =>
            Regex.Match(sheet, label + @":\s*([\d.]+)\s*:\s*1", RegexOptions.IgnoreCase) is { Success: true } oddsMatch &&
            double.TryParse(oddsMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedOdds)
                ? parsedOdds
                : 1.0;
        double odds = Odds("Offensive Odds");
        return new ShipSpec(
            name,
            cost,
            (int)holds,
            (int)(Number(@"Max Fighters:\s*([\d,]+)") ?? 0),
            (int)(Number(@"Maximum Shields:\s*([\d,]+)") ?? 0),
            (int)(Number(@"Turns Per Warp:\s*(\d+)") ?? 0),
            Regex.IsMatch(sheet, @"TransWarp Drive:\s*Yes", RegexOptions.IgnoreCase),
            odds,
            // "Ensign Class StarShip: 4,096 Exp. Required."
            Requirement(name, Number(@"([\d,]+)\s*Exp\.?\s*Required") ?? 0),
            Odds("Defensive Odds"),
            ShipSpec.CatalogSource,
            // "Interdictor ON : Yes|No" is printed only by a ship that carries an Interdictor Generator.
            Regex.IsMatch(sheet, @"Interdictor ON\s*:\s*(Yes|No)\b", RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// The Nova's sheet prints no requirement, but the yard says "You need at least 32768 experience to fly the Nova StarShip!" (2026-11-27). Read as
    /// 0, it was named to corp-f's CEO as the strongest hull its 4,868 experience allows (2026-12-29).
    /// </summary>
    private static long Requirement(string hull, long printed) =>
        printed == 0 && hull.Contains("Nova StarShip", StringComparison.OrdinalIgnoreCase) ? 32_768 : printed;

    /// <summary>
    /// Compact form for the corp bus: "Name;cost;holds;fighters;shields;tpw;tw;offense;exp;defense;source" joined by
    /// "|" (posts from before 2026-11-27 have only the first nine fields).
    /// </summary>
    public static string FormatSpecs(IEnumerable<ShipSpec> specs) =>
        string.Join("|", specs.Select(spec => string.Join(";",
            spec.Name.Replace(";", ",").Replace("|", "/"), spec.Cost, spec.MaxHolds, spec.MaxFighters, spec.MaxShields, spec.TurnsPerWarp,
            spec.TransWarp ? "1" : "0", spec.OffensiveOdds.ToString(CultureInfo.InvariantCulture), spec.ExperienceRequired,
            spec.DefensiveOdds.ToString(CultureInfo.InvariantCulture), spec.Source, spec.Interdictor ? "1" : "0")));

    /// <summary>
    /// The hulls the yard scan found parked (the "parked-hulls" post): names joined by "|", or "none" when there are none.
    /// Every member reads it back, so the CEO's fleet plan sees the same list as the member that scanned the yard.
    /// </summary>
    public static string FormatParkedHulls(IEnumerable<string> hulls)
    {
        string[] names = hulls.Select(name => name.Replace("|", "/").Trim()).Where(name => name.Length > 0).ToArray();
        return names.Length == 0 ? "none" : string.Join("|", names);
    }

    public static IReadOnlyList<string> ParseParkedHulls(string body) =>
        body.Trim() == "none"
            ? []
            : body.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<ShipSpec> ParseSpecPost(string body)
    {
        var specs = new List<ShipSpec>();
        foreach (string entry in body.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = entry.Split(';');
            if (f.Length is 9 or 11 or 12 &&
                long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out long cost) &&
                int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out int holds) &&
                int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out int fighters) &&
                int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out int shields) &&
                int.TryParse(f[5], NumberStyles.None, CultureInfo.InvariantCulture, out int tpw) &&
                double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double odds) &&
                long.TryParse(f[8], NumberStyles.None, CultureInfo.InvariantCulture, out long experience))
            {
                double defense = f.Length >= 11 &&
                                 double.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDefense)
                    ? parsedDefense
                    : 1.0;
                specs.Add(new ShipSpec(f[0], cost, holds, fighters, shields, tpw, f[6] == "1", odds, Requirement(f[0], experience), defense,
                    f.Length >= 11 && f[10].Length > 0 ? f[10] : ShipSpec.CatalogSource,
                    f.Length == 12 && f[11] == "1"));
            }
        }
        return specs;
    }

    /// <summary>The catalog hull a flown ship type is ("Antarian Enterprise StarShip" is an "Enterprise StarShip").</summary>
    public static ShipSpec? SpecFor(string shipType, IReadOnlyList<ShipSpec> specs) =>
        specs.Where(spec => shipType.Contains(spec.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(spec => spec.Name.Length)
            .FirstOrDefault();

    private static bool FlownHullUnknown(FleetMember member, IReadOnlyList<ShipSpec> specs) =>
        !string.IsNullOrWhiteSpace(member.ShipType) && !IsPod(member.ShipType) && SpecFor(member.ShipType, specs) is null;

    public static bool IsCapturedTradeHull(string shipType) =>
        CapturedTradeHulls.Any(hull => shipType.Contains(hull, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The interdictor rule (user, 2026-12-05: "there will be Alien hulls with Interdictors in the future, so it should be an
    /// interdictor rule instead of a Soyuz rule"). Any hull with an Interdictor generator is a capture ship: its pilot hunts
    /// to capture, and no other member is ordered into it. The generator is read from the ship's stats ("Interdictor ON"
    /// line) into the spec; the hull's name is only the fallback while no spec is known.
    /// </summary>
    public static bool IsInterdictorHull(string shipType, IReadOnlyList<ShipSpec> specs) =>
        SpecFor(shipType, specs) is { } spec && spec.Interdictor || IsInterdictorHull(shipType);

    private static bool IsInterdictorHull(string name) =>
        name.Contains("Interdictor", StringComparison.OrdinalIgnoreCase) ||
        CaptureOnlyHulls.Any(hull => name.Contains(hull, StringComparison.OrdinalIgnoreCase));

    // A spec that carries an Interdictor generator is a capture ship; the name only backs up a spec with no stats read yet.
    private static bool IsCaptureOnly(ShipSpec spec) => spec.Interdictor || IsInterdictorHull(spec.Name);

    private static bool IsPod(string name) => name.Contains("Escape Pod", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A trade hull must defend its cargo (user, 2026-11-30: "Its getting more expensive to keep losing those holoships with
    /// full holds ... go back to trading in fully outfitted enterprise or better starships"; observed 05:00: 03's 188-fighter
    /// HoloShip died to 158 Breen offensive fighters at the port World Trade sent it to).
    /// Lowered from 20,000 on 2026-12-17: on a fresh server it left only the Constellation affordable, the slowest trader per
    /// warp, and ruled out the Daedalus (13,000 fighters, 2 turns a warp).
    /// </summary>
    public const int TradeHullMinimumFighters = 10_000;

    /// <summary>
    /// Hulls StarDock sells only to Federation-commissioned players (observed 2026-11-30 06:00: "Hey! You're not commissioned by
    /// the Federation to fly the Enterprise StarShip!" for 03, reborn in a shuttle).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> LearnedCommissionHulls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remembers a hull the Federation refused an uncommissioned member (Nebula, 2026-12-18: another StarDock hull behind the commission).</summary>
    public static void LearnCommissionHull(string hull)
    {
        if (!string.IsNullOrWhiteSpace(hull))
        {
            LearnedCommissionHulls[hull.Trim()] = true;
        }
    }

    public static bool RequiresCommission(string hull) =>
        hull.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) || hull.Contains("Imperial", StringComparison.OrdinalIgnoreCase) ||
        // Game X, 2026-12-18: "You're not commissioned by the Federation to fly the Nova StarShip" for 03, three orders and treasury draws.
        hull.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
        // Refused on 2026-12-18 and, forgotten with that game, again to corp-c's earner with 5,309,094 credits (2026-12-27 22:00).
        hull.Contains("Nebula", StringComparison.OrdinalIgnoreCase) || LearnedCommissionHulls.ContainsKey(hull.Trim());

    /// <summary>
    /// A hull only the corp's CEO may board: "Your retinal scan does not match that of the CEO. Access denied!" Corp-a's defender, ordered
    /// into a captured Negh'Var FlagShip, was refused each time and stayed in its Enterprise (2026-12-26 18:11 and 18:14).
    /// </summary>
    public static bool CeoOnly(string hull) => hull.Contains("FlagShip", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fighters plus shields at which a trade hull counts as fully defended: more adds nothing to its score.</summary>
    public const int TradeDefenceCeiling = 50_000;

    /// <summary>
    /// Holds per turn of warping (what a trade hull earns for the time it spends), weighted up to double by the fighters and
    /// shields it can carry to keep that cargo (user, 2026-12-17).
    /// </summary>
    public static double TradeScore(ShipSpec spec) =>
        (double)spec.MaxHolds / Math.Max(1, spec.TurnsPerWarp) *
        (1 + (double)Math.Min(spec.MaxFighters + spec.MaxShields, TradeDefenceCeiling) / TradeDefenceCeiling);

    /// <summary>The best trade hull this member may fly (see <see cref="TradeScore"/>).</summary>
    public static ShipSpec? BestTradeHull(long experience, IReadOnlyList<ShipSpec> specs, bool commissioned = true, long budget = TradeHullBudget,
        IReadOnlyCollection<string>? ownedParked = null)
    {
        ShipSpec[] eligible = specs.Where(spec => (spec.Buyable && !IsPod(spec.Name) && !IsCaptureOnly(spec) &&
                                                   spec.ExperienceRequired <= experience && spec.Cost <= Math.Min(budget, TradeHullBudget) &&
                                                   (commissioned || !RequiresCommission(spec.Name))) ||
                                                  OwnedCaptured(spec, ownedParked))
            .ToArray();
        ShipSpec[] armed = eligible.Where(spec => spec.MaxFighters >= TradeHullMinimumFighters).ToArray();
        return BestTrader(armed.Length > 0 ? armed : eligible);
    }

    /// <summary>
    /// A captured alien hull the corp owns, parked and unmanned (user, 2026-12-02: the captured D'Kora Marauder "looks like a
    /// great ship with no experience requirements ... inventory it and use it where possible"): free to fly for anyone.
    /// </summary>
    public static bool OwnedCaptured(ShipSpec spec, IReadOnlyCollection<string>? ownedParked) =>
        spec.Source == ShipSpec.CapturedSource && !IsPod(spec.Name) && !IsCaptureOnly(spec) && spec.MaxHolds > 0 &&
        ownedParked is { Count: > 0 } &&
        ownedParked.Any(hull => hull.Contains(spec.Name, StringComparison.OrdinalIgnoreCase) ||
                                spec.Name.Contains(hull, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The captured hull a member should take from the hangar for its role (user, 2026-12-05: "the pod should look for the
    /// best ship for his role, not the first ship"). Earners, colonizers and ops take the biggest-hold hull that can defend
    /// its cargo; a defender takes the strongest in combat; the capture pilot never takes one (its Soyuz is its own flow).
    /// Null when no captured hull the corp owns fits the role.
    /// </summary>
    public static ShipSpec? BestHangarHull(string role, IReadOnlyList<ShipSpec> specs, IReadOnlyCollection<string>? parked)
    {
        if (role == RoleCapturer)
        {
            return null;
        }
        // An interdictor is a capture ship, never a trade or defence hull (the interdictor rule).
        ShipSpec[] owned = specs.Where(spec => OwnedCaptured(spec, parked) && !IsCaptureOnly(spec) &&
                                                (role == RoleOps || !CeoOnly(spec.Name))).ToArray();
        if (role == RoleDefender)
        {
            return owned.OrderByDescending(spec => spec.CombatScore).ThenByDescending(spec => spec.MaxHolds).FirstOrDefault();
        }
        ShipSpec[] armed = owned.Where(spec => spec.MaxFighters >= TradeHullMinimumFighters).ToArray();
        return BestTrader(armed.Length > 0 ? armed : owned);
    }

    private static ShipSpec? BestTrader(IEnumerable<ShipSpec> specs) =>
        specs
            .OrderByDescending(TradeScore)
            .ThenByDescending(spec => spec.TransWarp)
            .ThenByDescending(spec => spec.MaxHolds)
            .ThenBy(spec => spec.Cost)
            .FirstOrDefault();

    /// <summary>Credits the CEO keeps back when it buys its own flagship: the outfit (TransWarp drive, fighters) comes after the hull.</summary>
    public const long CeoFlagshipReserve = 150_000;

    /// <summary>
    /// The FlagShip the CEO can pay for from its own credits, when it beats the hull it flies by the usual margin (the
    /// Merced FlagShip is 235,000 with no experience requirement, long before the corp has a treasury).
    /// </summary>
    public static ShipSpec? EarlyFlagship(FleetMember member, IReadOnlyList<ShipSpec> specs, bool researchComplete, long budget,
        IReadOnlyCollection<string>? parkedFree = null)
    {
        if (!researchComplete || IsCapturedTradeHull(member.ShipType) || FlownHullUnknown(member, specs))
        {
            return null;
        }
        ShipSpec? best = specs
            .Where(spec => spec.Buyable && spec.TransWarp && !IsPod(spec.Name) && !IsCaptureOnly(spec) &&
                           spec.Name.Contains("FlagShip", StringComparison.OrdinalIgnoreCase) &&
                           spec.ExperienceRequired <= member.Experience && spec.Cost <= budget &&
                           (member.Commissioned || !RequiresCommission(spec.Name)))
            .OrderByDescending(spec => spec.CombatScore)
            .ThenBy(spec => spec.Cost)
            .FirstOrDefault();
        if (best is null)
        {
            return null;
        }
        if (member.ShipType.Contains(best.Name, StringComparison.OrdinalIgnoreCase))
        {
            return best;
        }
        double current = SpecFor(member.ShipType, specs)?.CombatScore ?? 0;
        return best.CombatScore >= current * WarshipUpgradeFactor ? best : null;
    }

    /// <summary>The strongest TransWarp warship this member may fly that can land (so never the Soyuz).</summary>
    public static ShipSpec? BestWarship(long experience, IReadOnlyList<ShipSpec> specs, long budget, bool commissioned = true,
        IReadOnlyCollection<string>? ownedParked = null) =>
        specs.Where(spec => (spec.Buyable && !IsPod(spec.Name) && !IsCaptureOnly(spec) && spec.TransWarp &&
                             spec.ExperienceRequired <= experience && spec.Cost <= budget &&
                             (commissioned || !RequiresCommission(spec.Name))) ||
                            OwnedCaptured(spec, ownedParked) && spec.TransWarp)
            .OrderByDescending(spec => spec.CombatScore)
            .ThenBy(spec => spec.Cost)
            .FirstOrDefault();

    /// <summary>
    /// The treasury at which a corp without a capture pilot gets its first one (user, 2026-12-26). Until then nothing named one: corp-b
    /// held 990M and neither three-member corp had ever had a pilot, so no strike or patrol ever ran.
    /// </summary>
    public const long FirstCapturePilotTreasury = 60_000_000;

    /// <summary>
    /// The treasury under which a capture pilot may be sent back to earning. With one amount for both, corp-a's pilot was sent back at
    /// 58.7M, eight minutes after it captured a Negh'Var FlagShip (2026-12-26 13:49): re-arming after a fight costs millions.
    /// </summary>
    public const long KeepCapturePilotTreasury = 30_000_000;

    /// <summary>
    /// Roles and hulls for the whole corp. Warship orders wait until the research covers more than the first catalog
    /// page (the big hulls are on page 2); trade-hull orders need only page 1.
    /// </summary>
    public static IReadOnlyDictionary<string, FleetAssignment> PlanCorpFleet(
        string ceo,
        IReadOnlyList<FleetMember> members,
        IReadOnlyList<ShipSpec> specs,
        bool colonizingNeeded,
        string? capturePilot,
        long corpFunds,
        IReadOnlyCollection<string>? parkedHulls = null,
        IReadOnlyCollection<string>? outOfStock = null,
        bool earnerMode = false,
        IReadOnlyCollection<string>? driveRefused = null,
        string? currentDefender = null,
        long ceoCredits = 0,
        long? treasury = null)
    {
        var plan = new Dictionary<string, FleetAssignment>(StringComparer.OrdinalIgnoreCase);
        // Hulls the corp already owns, unmanned: boarding one costs nothing, so the warship budget does not apply to it.
        var parkedFree = new List<string>(parkedHulls ?? []);
        bool researchComplete = specs.Count(spec => spec.Buyable) > FirstPageHulls;
        long warshipBudget = Math.Min(WarshipBudgetCap, Math.Max(0, corpFunds / 3));

        // The Enterprise is the corp's standard capital ship: a warship order must beat it (and the hull flown now) by
        // a clear margin, or an earner in a 500-fighter HoloShip would be drafted into an Enterprise "upgrade".
        double baseline = specs.FirstOrDefault(spec => spec.Name.Contains("Enterprise", StringComparison.OrdinalIgnoreCase))?.CombatScore ?? 0;
        ShipSpec[] membersMayFly = specs.Where(spec => !CeoOnly(spec.Name)).ToArray();
        ShipSpec? Upgrade(FleetMember member)
        {
            IReadOnlyList<ShipSpec> open = string.Equals(member.Id, ceo, StringComparison.OrdinalIgnoreCase) ? specs : membersMayFly;
            if (!researchComplete || IsCapturedTradeHull(member.ShipType) || FlownHullUnknown(member, specs))
            {
                return null;
            }
            // A captured hull is the corp's while someone flies it too, not only while it is parked. Counted parked only, the Vor'Cha dropped out of
            // the plan as XenonVark boarded it: the 150,000-fighter defender became the pilot, and the pilot a defender in a Nebula of
            // 100,000 (corp-a, 2026-12-27 00:33).
            string[] ownHulls = [.. parkedFree, member.ShipType];
            // The budget limits what is bought, never what is flown: a member in the strongest warship its experience
            // allows keeps it however low the treasury runs (observed 2026-11-30 04:30: a 15M refill draw left 1.7M, a third
            // of it bought no warship, and the CEO ordered VORTEXCLIMB out of its Galaxy into a HoloShip).
            if (BestWarship(member.Experience, open, long.MaxValue, member.Commissioned, ownHulls) is { } earned &&
                earned.CombatScore >= baseline * WarshipUpgradeFactor)
            {
                if (member.ShipType.Contains(earned.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return earned;
                }
                // The corp's own parked hull of that type (observed 2026-11-30 04:54: VORTEXCLIMB, moved out of its Galaxy by
                // a low-treasury plan, would have stayed in a HoloShip while the Galaxy sat parked at StarDock).
                if (parkedFree.FindIndex(hull => hull.Contains(earned.Name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var parkedIndex &&
                    earned.CombatScore >= Math.Max(baseline, SpecFor(member.ShipType, specs)?.CombatScore ?? 0) * WarshipUpgradeFactor)
                {
                    return earned;
                }
            }
            if (BestWarship(member.Experience, open, warshipBudget, member.Commissioned, ownHulls) is not { } best)
            {
                return null;
            }
            // Already flying it: keep naming it, so the hull is not taken for a stopgap and swapped back.
            if (member.ShipType.Contains(best.Name, StringComparison.OrdinalIgnoreCase))
            {
                return best.CombatScore >= baseline * WarshipUpgradeFactor ? best : null;
            }
            ShipSpec? flown = SpecFor(member.ShipType, specs);
            double current = Math.Max(baseline, flown?.CombatScore ?? 0);
            if (best.CombatScore >= current * WarshipUpgradeFactor)
            {
                return best;
            }
            // A slightly better hull is no reason to change ships, and none to forget the warship flown: once the captured Marauder's figures were
            // read, corp-c's strike partner counted as having no warship, was made an earner and put into the Marauder, which had no TransWarp
            // drive yet. The next strike was called off for it (2026-12-28 04:48-04:51).
            return baseline > 0 && flown is { TransWarp: true } && !IsCaptureOnly(flown) && flown.CombatScore >= baseline * WarshipUpgradeFactor
                ? flown
                : null;
        }

        foreach (FleetMember member in members.Where(member => string.Equals(member.Id, ceo, StringComparison.OrdinalIgnoreCase)))
        {
            // Before any treasury exists the CEO still gets a flagship it can pay for itself (user, 2026-12-18: the Merced and
            // Defiant FlagShips are open to it early, and members can then fund the base through it).
            ShipSpec? flagship = Upgrade(member) ?? EarlyFlagship(member, specs, researchComplete, Math.Max(warshipBudget, ceoCredits - CeoFlagshipReserve), parkedFree);
            plan[member.Id] = new FleetAssignment(RoleOps, flagship?.Name,
                flagship is null
                    ? "operations center at home"
                    : $"operations center; the {flagship.Name} ({flagship.MaxFighters:N0} fighters) is the strongest hull its {member.Experience:N0} experience allows");
        }

        // One defender, experience first (user, 2026-11-30: "the CEO should consider experience first when selecting
        // federation ships. the Galaxy puts it on par with some of the alien ships we are trying to capture"): the member
        // whose experience buys the strongest warship, the Soyuz pilot included. A member already flying the warship it
        // would be given keeps the role unless another's is clearly stronger (observed 2026-11-28 15:32: an earner's
        // experience passed the colonizer's by 1,400, the roles swapped, both were sent to change ships, and the earner
        // left its swap beacon with 10.6M aboard). The Soyuz pilot counts only when its warship clearly beats the Soyuz.
        bool soyuzFlown = members.Any(member => IsInterdictorHull(member.ShipType, specs));
        var candidates = members.Where(member => !plan.ContainsKey(member.Id))
            .Select(member => (member, ship: Upgrade(member)))
            .Where(pair => pair.ship is not null)
            .Select(pair => (pair.member, ship: pair.ship!))
            .ToList();
        var incumbent = candidates
            .Where(pair => pair.member.ShipType.Contains(pair.ship.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair => pair.ship.CombatScore)
            .ThenByDescending(pair => pair.member.Experience)
            .FirstOrDefault();
        var strongest = candidates
            .OrderByDescending(pair => pair.ship.CombatScore)
            .ThenByDescending(pair => pair.member.Experience)
            .FirstOrDefault();
        // The member holding the defender role now keeps it unless another's warship is clearly stronger: the plan's inputs (the parked hulls) change as members
        // board them, and the role flipped between 02 and 03 every half hour, each swap sending both to change hulls (2026-12-09 07:27-08:08).
        var held = currentDefender is null ? default : candidates.FirstOrDefault(pair => string.Equals(pair.member.Id, currentDefender, StringComparison.OrdinalIgnoreCase));
        var chosen = held.member is not null && strongest.ship.CombatScore < held.ship.CombatScore * WarshipUpgradeFactor
            ? held
            : incumbent.member is not null && strongest.ship.CombatScore < incumbent.ship.CombatScore * WarshipUpgradeFactor
            ? incumbent
            : strongest;
        if (chosen is { member: { } defender, ship: { } warship })
        {
            plan[defender.Id] = new FleetAssignment(colonizingNeeded && warship.MaxHolds >= 100 ? RoleColonizer : RoleDefender,
                warship.Name,
                $"{defender.Experience:N0} experience qualifies for the {warship.Name} ({warship.MaxFighters:N0} fighters, " +
                $"{warship.MaxHolds} holds): defends home and destroys threats" +
                (colonizingNeeded && warship.MaxHolds >= 100 ? "; colonizes while the farms take colonists" : string.Empty));
        }

        // The capture ship's pilot keeps it and hunts to capture: whoever flies the Soyuz; the recorded pilot only while
        // nobody does (observed 2026-11-27: the record still named a member whose Soyuz was lost, and the corp's
        // 119k-experience veteran was made a second capture pilot). When the pilot moves up to defender, the Soyuz passes
        // to the most experienced member left (user, 2026-11-30: "giving all members a chance at the soyuz role").
        FleetMember? pilot =
            members.FirstOrDefault(member => !plan.ContainsKey(member.Id) && IsInterdictorHull(member.ShipType, specs)) ??
            (soyuzFlown ? null : members.FirstOrDefault(member => !plan.ContainsKey(member.Id) &&
                                                                  string.Equals(member.Id, capturePilot, StringComparison.OrdinalIgnoreCase)));
        bool handedOn = false;
        if (pilot is null && (soyuzFlown || !string.IsNullOrWhiteSpace(capturePilot)))
        {
            pilot = members.Where(member => !plan.ContainsKey(member.Id)).OrderByDescending(member => member.Experience).FirstOrDefault();
            handedOn = pilot is not null;
        }
        // The first capture pilot: the most experienced member still free, once the treasury can carry the hunting and there is a
        // warship to strike with and a Soyuz that can TransWarp to buy. Three members are enough: the CEO, the defender and the pilot.
        bool firstPilot = false;
        if (pilot is null && !earnerMode && treasury >= FirstCapturePilotTreasury && chosen.member is not null &&
            SpecFor(CaptureOnlyHulls[0], specs) is { Buyable: true, TransWarp: true } &&
            !(outOfStock ?? []).Concat(driveRefused ?? []).Any(hull => hull.Contains(CaptureOnlyHulls[0], StringComparison.OrdinalIgnoreCase)))
        {
            pilot = members.Where(member => !plan.ContainsKey(member.Id)).OrderByDescending(member => member.Experience).FirstOrDefault();
            firstPilot = pilot is not null;
        }
        // Earner mode (user, 2026-12-06): no capture role is assigned; the pilot falls through to the earners below.
        if (pilot is not null && !earnerMode)
        {
            // The pilot keeps the interdictor it already flies; the Soyuz is the default when it flies none. An interdictor
            // without a TransWarp drive (a captured Keldon) is kept only while the corp cannot pay for a Soyuz: the Soyuz can
            // TransWarp to a strike, the Keldon cannot (user, 2026-12-06: the pilot looped between ships, never choosing).
            bool flownInterdictor = IsInterdictorHull(pilot.ShipType, specs);
            bool noTransWarp = SpecFor(pilot.ShipType, specs) is { TransWarp: false };
            // A Soyuz StarDock has run out of is not ordered (user, 2026-12-06: the CEO ordered one with none in stock).
            bool soyuzInStock = outOfStock is null ||
                                !outOfStock.Any(hull => CaptureOnlyHulls[0].Contains(hull, StringComparison.OrdinalIgnoreCase) ||
                                                        hull.Contains(CaptureOnlyHulls[0], StringComparison.OrdinalIgnoreCase));
            // A Soyuz the Emporium refused a drive for walks like the Keldon without one, and only the Soyuz costs more: it is no
            // upgrade (user, 2026-12-07: 05 flew a driveless Soyuz while a Keldon with a drive sat parked).
            bool soyuzRefused = driveRefused?.Any(hull => hull.Contains(CaptureOnlyHulls[0], StringComparison.OrdinalIgnoreCase) ||
                                                          CaptureOnlyHulls[0].Contains(hull, StringComparison.OrdinalIgnoreCase)) == true;
            bool soyuzAffordable = soyuzInStock && !soyuzRefused && SpecFor(CaptureOnlyHulls[0], specs) is { Buyable: true } soyuzSpec &&
                                   corpFunds >= soyuzSpec.Cost * 2;
            bool flyingSoyuz = pilot.ShipType.Contains("Soyuz", StringComparison.OrdinalIgnoreCase);
            string? altInterdictor = soyuzRefused
                ? parkedFree.FirstOrDefault(hull => IsInterdictorHull(hull, specs) &&
                                                    !hull.Contains("Soyuz", StringComparison.OrdinalIgnoreCase))
                : null;
            // With no interdictor flown and no Soyuz to buy, a parked interdictor hull (the Keldon) is the capture ship.
            string? parkedInterdictor = flownInterdictor || (soyuzInStock && !soyuzRefused)
                ? altInterdictor
                : parkedFree.FirstOrDefault(hull => IsInterdictorHull(hull, specs));
            plan[pilot.Id] = new FleetAssignment(RoleCapturer,
                flownInterdictor && !(noTransWarp && soyuzAffordable) && !(flyingSoyuz && altInterdictor is not null)
                    ? pilot.ShipType
                    : parkedInterdictor ?? CaptureOnlyHulls[0],
                firstPilot
                    ? $"capture pilot: the treasury, {treasury:N0}, carries the corp's first Soyuz; interdictor ON, capture-sized attacks on aliens outside FedSpace"
                : handedOn
                    ? "capture pilot: takes over the corp's Soyuz from the new defender; interdictor ON, capture-sized attacks on aliens outside FedSpace"
                    : "capture pilot: interdictor ON, capture-sized attacks on aliens outside FedSpace");
        }

        // Everyone else earns, in the biggest-hold hull they can fly; a captured trade hull is kept.
        var earnerIds = members.Where(member => !plan.ContainsKey(member.Id)).Select(member => member.Id).ToList();
        foreach (FleetMember member in members.Where(member => !plan.ContainsKey(member.Id)))
        {
            if (IsCapturedTradeHull(member.ShipType))
            {
                plan[member.Id] = new FleetAssignment(RoleEarner, null, $"earner in its captured {member.ShipType}");
                continue;
            }
            // A new trade hull is one the corp can pay for now: a third of the treasury, never less than a cheap hull's price
            // (observed 2026-11-30 07:59-10:17: an escape pod was ordered a 1,145,000 Intrepid against a 1.1M treasury that
            // could not spare it, and flew the pod for over two hours).
            ShipSpec? hull = BestTradeHull(member.Experience, membersMayFly, member.Commissioned, Math.Max(TradeHullFloorBudget, corpFunds / 3), parkedFree);
            ShipSpec? current = SpecFor(member.ShipType, specs);
            int currentHolds = current?.MaxHolds ?? 0;
            double currentScore = current is null ? 0 : TradeScore(current);
            // The best trade hull stays named once flown, so the earner is never moved back into a parked Enterprise; a hull
            // that cannot defend its cargo is replaced even by one with fewer holds.
            bool currentUnarmed = current is not null && current.MaxFighters < TradeHullMinimumFighters &&
                                  hull is { MaxFighters: >= TradeHullMinimumFighters };
            // A hull flown that the catalog has no sheet for is an alien or captured hull whose stats are not in hand (right after a restart, or
            // with the hangar out of reach): never order a purchase over it (user, 2026-12-08: the CEO recommended Nebulas to members already in better alien hulls).
            string? order = hull is not null && (TradeScore(hull) >= currentScore || currentUnarmed) && !FlownHullUnknown(member, specs) ? hull.Name : null;
            bool flying = order is not null && member.ShipType.Contains(order, StringComparison.OrdinalIgnoreCase);
            plan[member.Id] = new FleetAssignment(RoleEarner, order,
                order is null ? "earner: World Trade"
                : flying ? $"earner: World Trade in its {hull!.Name} ({hull.MaxHolds} holds)"
                : currentUnarmed
                    ? $"earner: the {hull!.Name} ({hull.MaxFighters:N0} fighters, {hull.MaxHolds} holds) defends its cargo, the {current!.Name} ({current.MaxFighters:N0}) cannot"
                    : $"earner: the {hull!.Name} scores {TradeScore(hull):0} for holds per warp turn and defence against the current {currentScore:0}");
        }
        // A colonizer is named as soon as colonists are wanted and nobody holds the role (user, 2026-12-18: the CEO was making
        // the colonist runs while holding the corp's credits): the earner whose hull carries the most holds.
        if (colonizingNeeded && !plan.Values.Any(assignment => assignment.Role == RoleColonizer))
        {
            FleetMember? colonizer = members
                .Where(member => earnerIds.Contains(member.Id, StringComparer.OrdinalIgnoreCase) &&
                                 plan.TryGetValue(member.Id, out FleetAssignment? assignment) && assignment.Role == RoleEarner)
                .Select(member => (member, spec: SpecFor(plan[member.Id].Ship ?? member.ShipType, specs)))
                .Where(pair => pair.spec is { MaxHolds: >= 100 })
                .OrderByDescending(pair => pair.spec!.TransWarp)
                .ThenByDescending(pair => pair.spec!.MaxHolds)
                // Twins in the same hull swapped the role every few minutes as their experience moved (2026-12-19): the member
                // already colonizing keeps it on a tie.
                .ThenByDescending(pair => currentDefender is not null &&
                                          string.Equals(pair.member.Id, currentDefender, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(pair => pair.member.Experience)
                .Select(pair => pair.member)
                .FirstOrDefault();
            if (colonizer is not null)
            {
                FleetAssignment earner = plan[colonizer.Id];
                plan[colonizer.Id] = earner with { Role = RoleColonizer, Reason = earner.Reason + "; colonizes while the farms take colonists" };
            }
        }
        // One owned captured hull per pilot: the first planned (the CEO, then the defender) keeps it; a later order for the
        // same parked hull falls back to the ship flown now.
        var claimed = new List<string>();
        foreach ((string memberId, FleetAssignment assignment) in plan.ToArray())
        {
            if (assignment.Ship is not { } ordered ||
                SpecFor(ordered, specs) is not { Source: ShipSpec.CapturedSource } captured ||
                members.Any(member => member.Id == memberId && member.ShipType.Contains(captured.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            int owned = parkedFree.Count(hull => hull.Contains(captured.Name, StringComparison.OrdinalIgnoreCase) ||
                                                 captured.Name.Contains(hull, StringComparison.OrdinalIgnoreCase));
            if (claimed.Count(name => string.Equals(name, captured.Name, StringComparison.OrdinalIgnoreCase)) >= owned)
            {
                plan[memberId] = assignment with { Ship = null, Reason = assignment.Reason + $" (the parked {captured.Name} is taken)" };
                continue;
            }
            claimed.Add(captured.Name);
        }
        return plan;
    }

    /// <summary>
    /// Expected fighters lost per enemy fighter killed: the enemy hull's defensive odds over our hull's offensive odds
    /// (catalog sheets give both; for alien hulls the defensive odds are learned from the corp's fights). Null when
    /// either is unknown, so the caller keeps its learned rate.
    /// </summary>
    public static double? LossPerKill(ShipSpec? ours, double? theirDefensiveOdds) =>
        ours is { OffensiveOdds: > 0 } && theirDefensiveOdds is > 0 and { } defense
            ? Math.Clamp(defense / ours.OffensiveOdds, 0.3, 5.0)
            : null;

    /// <summary>The enemy hull's defensive odds implied by one fight: our losses per kill times our offensive odds.</summary>
    public static double ImpliedDefensiveOdds(long lost, long killed, double ourOffensiveOdds) =>
        killed > 0 ? lost / (double)killed * ourOffensiveOdds : 0;
}
