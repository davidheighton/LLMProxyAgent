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
    string Source = ShipSpec.CatalogSource)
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
public sealed record FleetMember(string Id, string ShipType, long Experience);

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

    public static ShipSpec? ParseSheet(string name, string sheet)
    {
        long? Number(string pattern) =>
            Regex.Match(sheet, pattern, RegexOptions.IgnoreCase) is { Success: true } match &&
            long.TryParse(match.Groups[1].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                ? value
                : null;
        if (Number(@"Ship Base Cost:\s*([\d,]+)") is not { } cost || Number(@"Maximum Holds:\s*([\d,]+)") is not { } holds)
        {
            return null;
        }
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
            Number(@"([\d,]+)\s*Exp\.?\s*Required") ?? 0,
            Odds("Defensive Odds"));
    }

    /// <summary>
    /// Compact form for the corp bus: "Name;cost;holds;fighters;shields;tpw;tw;offense;exp;defense;source" joined by
    /// "|" (posts from before 2026-11-27 have only the first nine fields).
    /// </summary>
    public static string FormatSpecs(IEnumerable<ShipSpec> specs) =>
        string.Join("|", specs.Select(spec => string.Join(";",
            spec.Name.Replace(";", ",").Replace("|", "/"), spec.Cost, spec.MaxHolds, spec.MaxFighters, spec.MaxShields, spec.TurnsPerWarp,
            spec.TransWarp ? "1" : "0", spec.OffensiveOdds.ToString(CultureInfo.InvariantCulture), spec.ExperienceRequired,
            spec.DefensiveOdds.ToString(CultureInfo.InvariantCulture), spec.Source)));

    public static IReadOnlyList<ShipSpec> ParseSpecPost(string body)
    {
        var specs = new List<ShipSpec>();
        foreach (string entry in body.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = entry.Split(';');
            if (f.Length is 9 or 11 &&
                long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out long cost) &&
                int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out int holds) &&
                int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out int fighters) &&
                int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out int shields) &&
                int.TryParse(f[5], NumberStyles.None, CultureInfo.InvariantCulture, out int tpw) &&
                double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double odds) &&
                long.TryParse(f[8], NumberStyles.None, CultureInfo.InvariantCulture, out long experience))
            {
                double defense = f.Length == 11 &&
                                 double.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDefense)
                    ? parsedDefense
                    : 1.0;
                specs.Add(new ShipSpec(f[0], cost, holds, fighters, shields, tpw, f[6] == "1", odds, experience, defense,
                    f.Length == 11 && f[10].Length > 0 ? f[10] : ShipSpec.CatalogSource));
            }
        }
        return specs;
    }

    /// <summary>The catalog hull a flown ship type is ("Antarian Enterprise StarShip" is an "Enterprise StarShip").</summary>
    public static ShipSpec? SpecFor(string shipType, IReadOnlyList<ShipSpec> specs) =>
        specs.Where(spec => shipType.Contains(spec.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(spec => spec.Name.Length)
            .FirstOrDefault();

    public static bool IsCapturedTradeHull(string shipType) =>
        CapturedTradeHulls.Any(hull => shipType.Contains(hull, StringComparison.OrdinalIgnoreCase));

    private static bool IsCaptureOnly(string name) =>
        CaptureOnlyHulls.Any(hull => name.Contains(hull, StringComparison.OrdinalIgnoreCase));

    private static bool IsPod(string name) => name.Contains("Escape Pod", StringComparison.OrdinalIgnoreCase);

    /// <summary>The biggest-hold hull this member may fly (ties: TransWarp, then fewer turns per warp).</summary>
    public static ShipSpec? BestTradeHull(long experience, IReadOnlyList<ShipSpec> specs) =>
        specs.Where(spec => spec.Buyable && !IsPod(spec.Name) && !IsCaptureOnly(spec.Name) &&
                            spec.ExperienceRequired <= experience && spec.Cost <= TradeHullBudget)
            .OrderByDescending(spec => spec.MaxHolds)
            .ThenByDescending(spec => spec.TransWarp)
            .ThenBy(spec => spec.TurnsPerWarp)
            .ThenBy(spec => spec.Cost)
            .FirstOrDefault();

    /// <summary>The strongest TransWarp warship this member may fly that can land (so never the Soyuz).</summary>
    public static ShipSpec? BestWarship(long experience, IReadOnlyList<ShipSpec> specs, long budget) =>
        specs.Where(spec => spec.Buyable && !IsPod(spec.Name) && !IsCaptureOnly(spec.Name) && spec.TransWarp &&
                            spec.ExperienceRequired <= experience && spec.Cost <= budget)
            .OrderByDescending(spec => spec.CombatScore)
            .ThenBy(spec => spec.Cost)
            .FirstOrDefault();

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
        long corpFunds)
    {
        var plan = new Dictionary<string, FleetAssignment>(StringComparer.OrdinalIgnoreCase);
        bool researchComplete = specs.Count(spec => spec.Buyable) > FirstPageHulls;
        long warshipBudget = Math.Min(WarshipBudgetCap, Math.Max(0, corpFunds / 3));

        // The Enterprise is the corp's standard capital ship: a warship order must beat it (and the hull flown now) by
        // a clear margin, or an earner in a 500-fighter HoloShip would be drafted into an Enterprise "upgrade".
        double baseline = specs.FirstOrDefault(spec => spec.Name.Contains("Enterprise", StringComparison.OrdinalIgnoreCase))?.CombatScore ?? 0;
        ShipSpec? Upgrade(FleetMember member)
        {
            if (!researchComplete ||
                IsCapturedTradeHull(member.ShipType) ||
                BestWarship(member.Experience, specs, warshipBudget) is not { } best)
            {
                return null;
            }
            // Already flying it: keep naming it, so the hull is not taken for a stopgap and swapped back.
            if (member.ShipType.Contains(best.Name, StringComparison.OrdinalIgnoreCase))
            {
                return best.CombatScore >= baseline * WarshipUpgradeFactor ? best : null;
            }
            double current = Math.Max(baseline, SpecFor(member.ShipType, specs)?.CombatScore ?? 0);
            return best.CombatScore >= current * WarshipUpgradeFactor ? best : null;
        }

        foreach (FleetMember member in members.Where(member => string.Equals(member.Id, ceo, StringComparison.OrdinalIgnoreCase)))
        {
            ShipSpec? flagship = Upgrade(member);
            plan[member.Id] = new FleetAssignment(RoleOps, flagship?.Name,
                flagship is null
                    ? "operations center at home"
                    : $"operations center; the {flagship.Name} ({flagship.MaxFighters:N0} fighters) is the strongest hull its {member.Experience:N0} experience allows");
        }

        // The capture ship's pilot keeps it and hunts to capture.
        // Whoever flies the Soyuz; the recorded pilot only while nobody does (observed 2026-11-27: the record still named
        // a member whose Soyuz was lost, and the corp's 119k-experience veteran was made a second capture pilot).
        bool soyuzFlown = members.Any(member => member.ShipType.Contains("Soyuz", StringComparison.OrdinalIgnoreCase));
        foreach (FleetMember member in members.Where(member => !plan.ContainsKey(member.Id) &&
                     (member.ShipType.Contains("Soyuz", StringComparison.OrdinalIgnoreCase) ||
                      !soyuzFlown && string.Equals(member.Id, capturePilot, StringComparison.OrdinalIgnoreCase))))
        {
            plan[member.Id] = new FleetAssignment(RoleCapturer, CaptureOnlyHulls[0],
                "capture pilot: interdictor ON, capture-sized attacks on aliens outside FedSpace");
        }

        // One defender: the most experienced remaining member that qualifies for a far stronger warship.
        if (members.Where(member => !plan.ContainsKey(member.Id))
                .OrderByDescending(member => member.Experience)
                .Select(member => (member, ship: Upgrade(member)))
                .FirstOrDefault(pair => pair.ship is not null) is { member: { } defender, ship: { } warship })
        {
            plan[defender.Id] = new FleetAssignment(colonizingNeeded && warship.MaxHolds >= 100 ? RoleColonizer : RoleDefender,
                warship.Name,
                $"{defender.Experience:N0} experience qualifies for the {warship.Name} ({warship.MaxFighters:N0} fighters, " +
                $"{warship.MaxHolds} holds): defends home and destroys threats" +
                (colonizingNeeded && warship.MaxHolds >= 100 ? "; colonizes while the farms take colonists" : string.Empty));
        }

        // Everyone else earns, in the biggest-hold hull they can fly; a captured trade hull is kept.
        foreach (FleetMember member in members.Where(member => !plan.ContainsKey(member.Id)))
        {
            if (IsCapturedTradeHull(member.ShipType))
            {
                plan[member.Id] = new FleetAssignment(RoleEarner, null, $"earner in its captured {member.ShipType}");
                continue;
            }
            ShipSpec? hull = BestTradeHull(member.Experience, specs);
            int currentHolds = SpecFor(member.ShipType, specs)?.MaxHolds ?? 0;
            // The best trade hull stays named once flown, so the earner is never moved back into a parked Enterprise.
            string? order = hull is not null && hull.MaxHolds >= currentHolds ? hull.Name : null;
            bool flying = order is not null && member.ShipType.Contains(order, StringComparison.OrdinalIgnoreCase);
            plan[member.Id] = new FleetAssignment(RoleEarner, order,
                order is null ? "earner: World Trade"
                : flying ? $"earner: World Trade in its {hull!.Name} ({hull.MaxHolds} holds)"
                : $"earner: the {hull!.Name} carries {hull.MaxHolds} holds against the current {currentHolds}");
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
