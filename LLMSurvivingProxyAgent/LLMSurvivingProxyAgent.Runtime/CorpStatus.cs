using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>One corp member as the team channel last described it.</summary>
public sealed record CorpMemberStatus(
    string AgentId,
    string? TraderName,
    string? Role,
    string? ShipType,
    int? Fighters,
    long? Experience,
    string? OrderedShip,
    string? OrderReason,
    int? FarmSite,
    bool? Commissioned,
    bool IsCeo,
    bool IsSoyuzPilot,
    DateTimeOffset? LastShipReportAt)
{
    /// <summary>The member's duties in veteran terms ("Trader + Gridder + Explorer"), from the CEO's bundle post or the role's defaults.</summary>
    public string? Duties { get; init; }
}

/// <summary>A corp planet from the citadel reports.</summary>
public sealed record CorpPlanetStatus(int Number, string Name, string? Class, long? CitadelTreasury, string? Building, DateTimeOffset SeenAt);

/// <summary>A home or backup sector and the corp planets in it.</summary>
public sealed record CorpSectorStatus(int Sector, string Kind, IReadOnlyList<CorpPlanetStatus> Planets, IReadOnlyList<string> AssignedMembers);

/// <summary>An unmanned corp ship (spare or parked in the yard).</summary>
public sealed record CorpShipStatus(string Name, int Sector, string Status, string? Type, DateTimeOffset At);

/// <summary>An alien sighting: who, where, how strong, when.</summary>
public sealed record CorpThreatStatus(int Sector, string Text, int? Fighters, string Source, DateTimeOffset At);

/// <summary>A notable corp event (strikes, escorts, swaps, distress, funding).</summary>
public sealed record CorpEventStatus(DateTimeOffset At, string FromAgentId, string Kind, string Body);

/// <summary>The whole corp, folded from its team channel.</summary>
public sealed record CorpStatusReport(
    string TeamId,
    string? CeoAgentId,
    int? HomeSector,
    int? HomeGate,
    long? Treasury,
    DateTimeOffset? TreasuryAt,
    long? HuntBudget,
    IReadOnlyList<CorpMemberStatus> Members,
    IReadOnlyList<CorpSectorStatus> Sectors,
    IReadOnlyList<CorpShipStatus> Ships,
    IReadOnlyList<CorpThreatStatus> Threats,
    IReadOnlyList<CorpEventStatus> Events,
    IReadOnlyDictionary<int, string> ClassZeroPorts,
    DateTimeOffset? LatestMessageAt);

/// <summary>
/// Builds the Corp Status page's picture of the corp from the team channel (user, 2026-11-30: "a Corp Status page, that shows
/// all the various stats on the corp, with tabs for each home sector and planets, ships etc ... backup home sectors, current
/// roles, current ships"). Pure: the page passes the channel's messages in.
/// </summary>
public static class CorpStatus
{
    private static readonly Regex PlanetSegment = new(
        @"Planet #(?<number>\d+) '(?<name>[^']+)' \(Class (?<class>[A-Z])\)", RegexOptions.Compiled);
    private static readonly Regex CitadelTreasury = new(@"Citadel treasury contains (?<amount>[\d,]+) credits", RegexOptions.Compiled);
    private static readonly Regex TreasuryHas = new(@"Treasury has (?<amount>[\d,]+)", RegexOptions.Compiled);
    private static readonly Regex Building = new(@"You may not upgrade while the (?<what>.+?) is being built", RegexOptions.Compiled);
    private static readonly Regex AwayFarmName = new(@"^Farm (?<sector>\d{3,})-\d+$", RegexOptions.Compiled);
    private static readonly Regex FightersInText = new(@"(?<n>[\d,]+) fighters", RegexOptions.Compiled);

    public const string TreasuryPlanet = "Farm 2";

    private static readonly HashSet<string> EventKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "strike", "strike-ready", "strike-go", "strike-softened", "strike-cancel",
        "escort-need", "escort-ack", "escort-done", "escort-cancel", "handover",
        "swap-need", "swap-ack", "swap-ready", "swap-done", "swap-cancel",
        "distress", "distress-failed", "need", "funded", "claim", "unclaim", "soyuz", "commission", "villain", "yard"
    };

    /// <summary>The sector an away farm's planet belongs to ("Farm 22367-2" is in 22367); home farms ("Farm 2") have none.</summary>
    public static int? FarmSector(string planetName) =>
        AwayFarmName.Match(planetName.Trim()) is { Success: true } match &&
        int.TryParse(match.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector)
            ? sector
            : null;

    public static CorpStatusReport Build(string teamId, IReadOnlyList<AgentTeamMessage> messages, int maxEvents = 60, int maxThreats = 40)
    {
        var traderNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var duties = new Dictionary<string, (string Role, string Names)>(StringComparer.OrdinalIgnoreCase);
        var ships = new Dictionary<string, (string Type, int? Fighters, long? Experience, DateTimeOffset At)>(StringComparer.OrdinalIgnoreCase);
        var orders = new Dictionary<string, (string Ship, string Reason)>(StringComparer.OrdinalIgnoreCase);
        var farmSites = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var commissions = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var planets = new Dictionary<string, CorpPlanetStatus>(StringComparer.OrdinalIgnoreCase);
        var spares = new Dictionary<string, CorpShipStatus>(StringComparer.OrdinalIgnoreCase);
        var threats = new List<CorpThreatStatus>();
        var events = new List<CorpEventStatus>();
        var classZero = new Dictionary<int, string>();
        string? ceo = null;
        string? soyuzPilot = null;
        int? home = null;
        int? gate = null;
        long? treasury = null;
        DateTimeOffset? treasuryAt = null;
        long? huntBudget = null;

        foreach (AgentTeamMessage message in messages.OrderBy(message => message.Id))
        {
            string body = message.Body ?? string.Empty;
            string[] parts = body.Split('|');
            switch (message.Kind)
            {
                case "trader":
                    if (body.Trim().Length > 0)
                    {
                        traderNames[message.FromAgentId] = body.Trim();
                    }
                    break;
                case "role" when parts.Length >= 2:
                    roles[parts[0]] = parts[1];
                    ceo = message.FromAgentId;
                    break;
                case "duties" when parts.Length >= 3:
                    duties[parts[0]] = (parts[1], CorpDuties.Format(CorpDuties.Parse(parts[2])));
                    break;
                case "fleet" when parts.Length >= 2:
                    orders[parts[0]] = (parts[1], parts.Length >= 3 ? string.Join("|", parts.Skip(2)) : string.Empty);
                    ceo = message.FromAgentId;
                    break;
                case "ship" when parts.Length >= 1:
                    ships[message.FromAgentId] = (parts[0].Trim(),
                        parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fighters) ? fighters : null,
                        parts.Length >= 3 && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long experience) ? experience : null,
                        message.SentAt);
                    break;
                case "farm-site" when CorpFarmSites.Parse(body) is { } site:
                    farmSites[site.Member] = site.Sector;
                    break;
                case "home" when parts.Length == 2 &&
                                 int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int homeSector) &&
                                 int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int homeGate):
                    home ??= homeSector; // the first home posted is the corp's (members never split between bubbles)
                    gate ??= homeGate;
                    break;
                case "home-move" when parts.Length == 2 &&
                                      int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int movedHome) &&
                                      int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int movedGate):
                    (home, gate) = (movedHome, movedGate);
                    break;
                case "citadel":
                    foreach (string segment in body.Split(" || "))
                    {
                        if (PlanetSegment.Match(segment) is not { Success: true } planet)
                        {
                            continue;
                        }
                        string name = planet.Groups["name"].Value;
                        long? amount = CitadelTreasury.Match(segment) is { Success: true } held
                            ? long.Parse(held.Groups["amount"].Value.Replace(",", string.Empty), CultureInfo.InvariantCulture)
                            : null;
                        string? building = Building.Match(segment) is { Success: true } build ? build.Groups["what"].Value : null;
                        planets[name] = new CorpPlanetStatus(int.Parse(planet.Groups["number"].Value, CultureInfo.InvariantCulture),
                            name, planet.Groups["class"].Value, amount, building, message.SentAt);
                        if (string.Equals(name, TreasuryPlanet, StringComparison.OrdinalIgnoreCase) && amount is { } farmTreasury)
                        {
                            treasury = farmTreasury;
                            treasuryAt = message.SentAt;
                        }
                    }
                    break;
                case "treasury":
                    if (TreasuryHas.Matches(body).LastOrDefault() is { } has)
                    {
                        treasury = long.Parse(has.Groups["amount"].Value.Replace(",", string.Empty), CultureInfo.InvariantCulture);
                        treasuryAt = message.SentAt;
                    }
                    break;
                case "hunt-budget" when long.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out long budget):
                    huntBudget = budget;
                    break;
                case "commission":
                    commissions[message.FromAgentId] = !string.Equals(body.Trim(), "no", StringComparison.OrdinalIgnoreCase);
                    break;
                case "soyuz":
                    soyuzPilot = body.Trim().Length > 0 ? body.Trim() : message.FromAgentId;
                    break;
                case "spare" when parts.Length >= 3 &&
                                  int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int spareSector):
                    if (string.Equals(parts[2], "gone", StringComparison.OrdinalIgnoreCase))
                    {
                        spares.Remove(parts[0]);
                    }
                    else
                    {
                        spares[parts[0]] = new CorpShipStatus(parts[0], spareSector, parts[2], spares.GetValueOrDefault(parts[0])?.Type, message.SentAt);
                    }
                    break;
                case "yard" when parts.Length >= 3 &&
                                 int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int yardSector):
                    spares[parts[0]] = new CorpShipStatus(parts[0], yardSector, spares.GetValueOrDefault(parts[0])?.Status ?? "parked", parts[2], message.SentAt);
                    break;
                case "class0" when parts.Length >= 2 &&
                                   int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int portSector):
                    classZero[portSector] = parts[1];
                    break;
                case "threat" when parts.Length >= 2 &&
                                   int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int threatSector):
                    string threatText = string.Join("|", parts.Skip(1));
                    threats.Add(new CorpThreatStatus(threatSector, threatText, FightersIn(threatText), "sighting", message.SentAt));
                    break;
                case "grid-sighting" when parts.Length >= 3 &&
                                          int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int gridSector):
                    threats.Add(new CorpThreatStatus(gridSector, $"{parts[1]} ({parts[2]})", null, "grid fighter", message.SentAt));
                    break;
            }
            if (message.Kind == "villain" && parts.Length >= 5 &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int villainSector))
            {
                threats.Add(new CorpThreatStatus(villainSector, $"{parts[1]} {parts[2]} ({parts[3]})".Replace("  ", " "),
                    int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int villainFighters) ? villainFighters : null,
                    "fought", message.SentAt));
            }
            if (EventKinds.Contains(message.Kind))
            {
                events.Add(new CorpEventStatus(message.SentAt, message.FromAgentId, message.Kind, body));
            }
        }

        var memberIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        memberIds.UnionWith(ships.Keys);
        memberIds.UnionWith(roles.Keys);
        memberIds.UnionWith(orders.Keys);
        memberIds.UnionWith(traderNames.Keys);
        memberIds.UnionWith(commissions.Keys);
        CorpMemberStatus[] members = memberIds
            .OrderBy(id => string.Equals(id, ceo, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
            .Select(id =>
            {
                ships.TryGetValue(id, out var ship);
                orders.TryGetValue(id, out var order);
                return new CorpMemberStatus(id, traderNames.GetValueOrDefault(id), roles.GetValueOrDefault(id),
                    ship.Type, ship.Fighters, ship.Experience,
                    string.IsNullOrWhiteSpace(order.Ship) ? null : order.Ship, string.IsNullOrWhiteSpace(order.Reason) ? null : order.Reason,
                    farmSites.TryGetValue(id, out int site) && site > 0 ? site : null,
                    commissions.TryGetValue(id, out bool commissioned) ? commissioned : null,
                    string.Equals(id, ceo, StringComparison.OrdinalIgnoreCase),
                    string.Equals(id, soyuzPilot, StringComparison.OrdinalIgnoreCase) ||
                    ship.Type?.Contains("Soyuz", StringComparison.OrdinalIgnoreCase) == true,
                    ship.Type is null ? null : ship.At)
                {
                    // The posted bundle while it matches the member's current role, else that role's defaults.
                    Duties = duties.TryGetValue(id, out var posted) &&
                             string.Equals(posted.Role, roles.GetValueOrDefault(id), StringComparison.OrdinalIgnoreCase)
                        ? posted.Names
                        : roles.GetValueOrDefault(id) is { } role ? CorpDuties.Format(CorpDuties.DefaultBundle(role)) : null
                };
            })
            .ToArray();

        // Home first, then every backup home: the away farm sites (from planet names and the CEO's site assignments).
        var sectorPlanets = new Dictionary<int, List<CorpPlanetStatus>>();
        foreach (CorpPlanetStatus planet in planets.Values)
        {
            int? sector = FarmSector(planet.Name) ?? home;
            if (sector is { } placed)
            {
                (sectorPlanets.TryGetValue(placed, out var list) ? list : sectorPlanets[placed] = []).Add(planet);
            }
        }
        var sectorIds = new List<int>();
        if (home is { } homeId)
        {
            sectorIds.Add(homeId);
        }
        sectorIds.AddRange(sectorPlanets.Keys.Concat(farmSites.Values).Where(id => id > 0 && id != home).Distinct().OrderBy(id => id));
        CorpSectorStatus[] sectors = sectorIds
            .Select(id => new CorpSectorStatus(id, id == home ? "Home" : "Backup home",
                (sectorPlanets.GetValueOrDefault(id) ?? []).OrderBy(planet => planet.Number).ToArray(),
                farmSites.Where(pair => pair.Value == id).Select(pair => pair.Key).OrderBy(member => member).ToArray()))
            .ToArray();

        // A yard entry is a tow target the CEO saw; after six hours it is history (towed home, boarded or lost).
        DateTimeOffset newest = messages.Count > 0 ? messages.Max(message => message.SentAt) : DateTimeOffset.MinValue;
        CorpShipStatus[] unmanned = spares.Values
            .Where(ship => ship.Status != "parked" || newest - ship.At < TimeSpan.FromHours(6))
            .OrderBy(ship => ship.Sector).ThenBy(ship => ship.Name)
            .ToArray();
        return new CorpStatusReport(teamId, ceo, home, gate, treasury, treasuryAt, huntBudget, members, sectors,
            unmanned,
            threats.OrderByDescending(threat => threat.At).Take(maxThreats).ToArray(),
            events.OrderByDescending(entry => entry.At).Take(maxEvents).ToArray(),
            classZero,
            messages.Count > 0 ? messages.Max(message => message.SentAt) : null);
    }

    private static int? FightersIn(string text) =>
        FightersInText.Matches(text).LastOrDefault() is { } match &&
        int.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out int fighters)
            ? fighters
            : null;
}
