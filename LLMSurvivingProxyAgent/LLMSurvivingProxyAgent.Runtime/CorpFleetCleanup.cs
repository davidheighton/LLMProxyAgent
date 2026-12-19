using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>One unmanned corp ship from the transporter's fleet listing.</summary>
/// <param name="Personal">True for a ship still owned by a member ("Pers" in the listing), not yet made corporate.</param>
public sealed record FleetShip(int Number, int Sector, string Name, int Fighters, int Shields, int Hops, string Type, bool Personal = false);

public enum FleetJobKind
{
    Sell,
    Rename,
    Move
}

/// <summary>
/// One piece of fleet housekeeping: sell a ship at StarDock, re-register it under a unique name (and park it at
/// <see cref="Destination"/>), or move it to a backup home sector.
/// </summary>
public sealed record FleetJob(FleetJobKind Kind, int Number, string Name, string Type, int Fighters, string? NewName, int Destination,
    int Origin = 0);

/// <summary>
/// Fleet housekeeping (user, 2026-11-28): "make sure useless ships + pods get sold off at stardock", "empty all of the
/// fighters and sell the enterprises with the least amount of shields", "make sure all of ships get unique useful
/// names", and "move the duplicate warships into separate home sectors" within transport range of the primary home.
/// </summary>
public static class CorpFleetCleanup
{
    /// <summary>Captured hulls weaker than StarDock's own ships, already in the stats database: sold.</summary>
    // Sydney Shuttles: members' first hulls, made corporate by their owners once they fly better ships (user, 2026-12-02).
    public static readonly IReadOnlyList<string> SmallHulls = ["B'rel Bird of Prey", "Hideki", "Freighter", "Defiant Escort", "Sydney Shuttle"];

    /// <summary>Enterprises kept: the Soyuz errand's planet lander and a backup. The rest (fewest shields first) are sold.</summary>
    public const int KeptEnterprises = 2;

    /// <summary>A ship being sold with at least this many fighters has them dropped at home first.</summary>
    public const int StripFightersAtLeast = 50;

    /// <summary>Ship lists show names in a 15-character column; names must differ within it.</summary>
    public const int ListedNameWidth = 15;

    private static readonly Regex Row = new(
        @"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+(?<name>.{1,15}?)\s+(?<owner>Corp|Pers\w*)\s+(?<fighters>\S+)\s+(?<shields>\S+)\s+(?<hops>\d+)\s+(?<type>\S.*?)\s*$",
        RegexOptions.Compiled);

    /// <summary>Rows of a transporter or tow listing: "  22 20343 MC Spare 2  Corp  462  1T  11  Colonial HoloShip".</summary>
    public static IReadOnlyList<FleetShip> Parse(IEnumerable<string> lines)
    {
        var ships = new Dictionary<int, FleetShip>();
        foreach (string line in lines)
        {
            if (Row.Match(line) is not { Success: true } row ||
                !int.TryParse(row.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                !int.TryParse(row.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector) ||
                !int.TryParse(row.Groups["hops"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hops))
            {
                continue;
            }
            string type = row.Groups["type"].Value.Trim().Trim('*').Trim();
            ships[number] = new FleetShip(number, sector, row.Groups["name"].Value.Trim(), Amount(row.Groups["fighters"].Value),
                Amount(row.Groups["shields"].Value), hops, type,
                Personal: row.Groups["owner"].Value.StartsWith("Pers", StringComparison.OrdinalIgnoreCase));
        }
        return ships.Values.OrderBy(ship => ship.Number).ToArray();
    }

    /// <summary>The lines of a transport dialog up to the beam: the listing printed from the ship we left.</summary>
    public static IReadOnlyList<string> BeforeBeam(IReadOnlyList<string> lines)
    {
        int beam = lines.ToList().FindIndex(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase));
        return beam < 0 ? lines : lines.Take(beam).ToArray();
    }

    /// <summary>The strongest corp ship in our sector other than <paramref name="parked"/>: the ship we came in.</summary>
    public static int? OwnShipNextToUs(IReadOnlyList<FleetShip> listed, int parked) =>
        listed.Where(ship => ship.Hops == 0 && ship.Number != parked && ship.Fighters > 0)
            .OrderByDescending(ship => ship.Fighters)
            .Select(ship => (int?)ship.Number)
            .FirstOrDefault();

    /// <summary>The nearest parked ship of the ordered hull with a real fighter load, or null.</summary>
    public static FleetShip? ParkedFlagship(IReadOnlyList<FleetShip> listed, string orderedHull, int minimumFighters) =>
        listed.Where(ship => ship.Type.Contains(orderedHull, StringComparison.OrdinalIgnoreCase) && ship.Fighters >= minimumFighters)
            .OrderBy(ship => ship.Hops)
            .ThenByDescending(ship => ship.Fighters)
            .FirstOrDefault();

    /// <summary>
    /// The registrar took the name: the game echoed it in a line that is not our own dialog report (observed 2026-11-29
    /// 04:25: "Ship registration (MC Lander 1) did not finish within 25 seconds." was taken for success).
    /// </summary>
    public static bool RenameConfirmed(IEnumerable<string> lines, string name)
    {
        // The fee was accepted and the name entered; the clerk's read-back ("... is what you want?") is a prompt and does not
        // appear among the lines (observed 2026-11-29 05:22 and 05:51: renamed, 10,000 paid, read-back missing).
        string[] all = lines.Select(line => line.Trim()).ToArray();
        return all.Any(line => line.Contains("Still interested?\" Yes", StringComparison.OrdinalIgnoreCase)) &&
               all.Any(line => string.Equals(line, name, StringComparison.OrdinalIgnoreCase) ||
                               line.Contains(name + " is what you want", StringComparison.OrdinalIgnoreCase) &&
                               line.EndsWith("Yes", StringComparison.OrdinalIgnoreCase)) &&
               !all.Any(line => line.Contains("did not finish", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The sectors named by our farm planets in a citadel post: "Planet #380 'Farm 22199-2' (Class K)".</summary>
    public static IReadOnlySet<int> FarmSectors(string body) =>
        System.Text.RegularExpressions.Regex.Matches(body, @"'Farm (\d+)-\d+'")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToHashSet();

    /// <summary>
    /// Our fighters must be at least this many times the defenders' to enter alien territory for a ship: the fight costs
    /// about the defenders' count, so at 4 to 1 at least three quarters of our fighters come out (user, 2026-12-05: the
    /// captured D'deridex Warbird sat behind 23,387 Ferengi fighters while the 111,143-fighter Galaxy was refused at 10 to 1).
    /// </summary>
    public const int EntryOdds = 4;

    /// <summary>The least fighters a ship may carry into alien territory at all.</summary>
    public const int EntryMinimumFighters = 20_000;

    /// <summary>
    /// The defense the latest scan of <paramref name="sector"/> shows: fighters not ours, and whether mines were listed.
    /// Seen is false when no scan of the sector is among the lines.
    /// </summary>
    public static (bool Seen, int Fighters, bool Mines) SectorDefense(IReadOnlyList<string> lines, int sector)
    {
        int start = -1;
        for (int index = lines.Count - 1; index >= 0; index--)
        {
            if (Regex.IsMatch(lines[index], $@"^\s*Sector\s*:\s*{sector}\b"))
            {
                start = index;
                break;
            }
        }
        if (start < 0)
        {
            return (false, 0, false);
        }
        int fighters = 0;
        bool mines = false;
        for (int index = start + 1; index < lines.Count && index <= start + 14; index++)
        {
            string text = lines[index].Trim();
            if (Regex.IsMatch(text, @"^Sector\s*:") || text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (Regex.Match(text, @"^Fighters\s*:\s*(?<count>[\d,]+)\s*\((?<owner>[^)]+)\)") is { Success: true } line &&
                !line.Groups["owner"].Value.Contains("your Corp", StringComparison.OrdinalIgnoreCase) &&
                !line.Groups["owner"].Value.Contains("yours", StringComparison.OrdinalIgnoreCase))
            {
                fighters += Amount(line.Groups["count"].Value);
            }
            if (text.StartsWith("Mines", StringComparison.OrdinalIgnoreCase))
            {
                mines = true;
            }
        }
        return (true, fighters, mines);
    }

    /// <summary>
    /// The user's rule (2026-11-29): fetch a ship out of alien territory only when we heavily outnumber the defenders.
    /// </summary>
    public static bool HeavilyOutnumbers(int ourFighters, (bool Seen, int Fighters, bool Mines) defense) =>
        defense.Seen && !defense.Mines && ourFighters >= EntryMinimumFighters &&
        (long)ourFighters >= (long)defense.Fighters * EntryOdds;

    /// <summary>"55T" is 55,000; "409" is 409.</summary>
    public static int Amount(string text)
    {
        string plain = text.Replace(",", string.Empty, StringComparison.Ordinal);
        if (plain.EndsWith('T') &&
            int.TryParse(plain[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int thousands))
        {
            return thousands * 1_000;
        }
        return int.TryParse(plain, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }

    public static bool IsPod(FleetShip ship) => ship.Type.Contains("Escape Pod", StringComparison.OrdinalIgnoreCase);

    public static bool IsSmallHull(FleetShip ship) =>
        SmallHulls.Any(hull => string.Equals(ship.Type, hull, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A hull type the corp may sell: a small hull or an Enterprise. Pods are sold without a scan; any other hull is sold only
    /// after its computer scan (";") has been read (user, 2026-12-05: "it shouldn't sell any ship that hasn't been inventoried").
    /// </summary>
    public static bool IsSaleCandidate(string type) =>
        SmallHulls.Any(hull => string.Equals(type, hull, StringComparison.OrdinalIgnoreCase)) ||
        type.Contains("Enterprise", StringComparison.OrdinalIgnoreCase);

    public static bool IsEnterprise(FleetShip ship) => ship.Type.Contains("Enterprise", StringComparison.OrdinalIgnoreCase);

    public static bool IsTradeShip(FleetShip ship) => ship.Type.Contains("HoloShip", StringComparison.OrdinalIgnoreCase);

    /// <summary>Spares kept of each surplus hull type (the one with the most fighters): a stopgap ship, never a fleet of them.</summary>
    public const int KeptSurplusHulls = 1;

    /// <summary>
    /// The ships the corp sells: pods, small captured hulls, the Enterprises beyond the kept ones and, of each surplus type
    /// (captured hulls the computer scan showed too weak to fly), all but one spare (user, 2026-12-04: "a lot of those smaller
    /// cargo vessels that don't seem to be needed ... sell off smaller ships that are no longer useful").
    /// </summary>
    public static IReadOnlyList<FleetShip> ToSell(IReadOnlyList<FleetShip> fleet, int home, IReadOnlyCollection<string>? surplusTypes = null,
        IReadOnlyList<ShipSpec>? specs = null)
    {
        // The CEO keeps the best owned ship at each job and any ship near the catalog's best (see CorpShipRoles).
        IReadOnlySet<int> keep = specs is null ? new HashSet<int>() : CorpShipRoles.ProtectedNumbers(fleet, specs);
        // A personal ship is never sold: its owner makes it corporate first (CorpFleetManagement asks), then the yard sells it.
        FleetShip[] atHome = fleet.Where(ship => ship.Sector == home && (IsPod(ship) || !ship.Personal && !keep.Contains(ship.Number))).ToArray();
        var sell = atHome.Where(ship => IsPod(ship) || IsSmallHull(ship)).ToList();
        if (surplusTypes is { Count: > 0 })
        {
            foreach (IGrouping<string, FleetShip> hull in atHome
                         .Where(ship => !IsPod(ship) && !IsSmallHull(ship) &&
                                        surplusTypes.Contains(ship.Type, StringComparer.OrdinalIgnoreCase))
                         .GroupBy(ship => ship.Type, StringComparer.OrdinalIgnoreCase))
            {
                sell.AddRange(hull.OrderByDescending(ship => ship.Fighters).ThenByDescending(ship => ship.Shields)
                    .ThenBy(ship => ship.Number).Skip(KeptSurplusHulls));
            }
        }
        sell.AddRange(atHome
            .Where(IsEnterprise)
            .OrderByDescending(ship => ship.Shields)
            .ThenByDescending(ship => ship.Fighters)
            .ThenBy(ship => ship.Number)
            .Skip(KeptEnterprises)
            .OrderBy(ship => ship.Shields));
        return sell;
    }

    /// <summary>
    /// The next jobs, in order: sales (pods first), then renames, then moves. A warship hull kept twice or more at home
    /// stays once (the most fighters) and the others go to separate backup homes. A ship is renamed when its name repeats
    /// among the kept ships (within the 15 listed characters) or is not a corp name ("MC ..." or "Meridian ...").
    /// </summary>
    public static IReadOnlyList<FleetJob> Plan(
        IReadOnlyList<FleetShip> fleet,
        int home,
        IReadOnlyList<int> backupHomes,
        IReadOnlyCollection<string> reservedNames,
        IReadOnlyCollection<int>? skip = null,
        Func<FleetShip, bool>? canRename = null,
        IReadOnlyCollection<string>? surplusTypes = null,
        IReadOnlyList<ShipSpec>? specs = null,
        IReadOnlyDictionary<string, FleetCall>? calls = null)
    {
        skip ??= [];
        IReadOnlyList<FleetShip> sold = ToSell(fleet, home, surplusTypes, specs);
        if (calls is { Count: > 0 })
        {
            // The CEO's keep/sell decisions (CorpFleetManagement) by ship name: a kept ship is never sold, and a ship the
            // decision sells is sold even when the hull rules above would keep it.
            sold = sold.Where(ship => calls.GetValueOrDefault(ship.Name) != FleetCall.Keep).ToArray();
            sold = sold.Concat(fleet.Where(ship => calls.GetValueOrDefault(ship.Name) == FleetCall.Sell &&
                                                   !ship.Personal && sold.All(existing => existing.Number != ship.Number)))
                .ToArray();
        }
        var soldNumbers = sold.Select(ship => ship.Number).ToHashSet();
        var jobs = new List<FleetJob>(sold
            .Where(ship => !skip.Contains(ship.Number))
            .OrderByDescending(IsPod)
            .Select(ship => new FleetJob(FleetJobKind.Sell, ship.Number, ship.Name, ship.Type, ship.Fighters, null, home)));

        FleetShip[] kept = fleet.Where(ship => !soldNumbers.Contains(ship.Number) && !IsPod(ship)).ToArray();

        // One of each hull type per sector (user, 2026-12-06): the home sector and each backup home keep one; the other
        // copies move to a backup home with none of that type. With no free backup home a copy stays where it is.
        IReadOnlyDictionary<int, int> destination = SpreadDuplicates(kept, home, backupHomes);

        var listed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (FleetShip ship in kept)
        {
            listed[Listed(ship.Name)] = listed.GetValueOrDefault(Listed(ship.Name)) + 1;
        }
        var taken = new HashSet<string>(reservedNames.Select(Listed), StringComparer.OrdinalIgnoreCase);
        var renamed = new List<FleetShip>();
        foreach (FleetShip ship in kept)
        {
            // A hull our pilot may not captain cannot be renamed (observed 2026-11-29 05:43: "You need at least 65536
            // experience to captain this ship. Access denied!" for a Nebula); it keeps its name and may still be moved.
            if (ship.Sector == home && NeedsRename(ship, listed) && (canRename?.Invoke(ship) ?? true))
            {
                renamed.Add(ship);
            }
            else
            {
                taken.Add(Listed(ship.Name));
            }
        }
        foreach (FleetShip ship in renamed.Where(ship => !skip.Contains(ship.Number)))
        {
            string name = NewName(ship, taken);
            taken.Add(Listed(name));
            jobs.Add(new FleetJob(FleetJobKind.Rename, ship.Number, ship.Name, ship.Type, ship.Fighters, name,
                destination.GetValueOrDefault(ship.Number, home)));
        }
        foreach ((int number, int sector) in destination)
        {
            if (renamed.Any(ship => ship.Number == number) || skip.Contains(number))
            {
                continue;
            }
            FleetShip ship = kept.First(candidate => candidate.Number == number);
            jobs.Add(new FleetJob(FleetJobKind.Move, ship.Number, ship.Name, ship.Type, ship.Fighters, null, sector, ship.Sector));
        }
        return jobs;
    }

    /// <summary>
    /// The duplicate limit (user, 2026-12-06, and the earlier rule of separate home sectors for warships): the home sector
    /// keeps one copy of each hull type, and each backup home holds one warship whatever its type. The strongest keeps
    /// each slot; every other warship at home or in a backup home is moved, strongest first, to a backup home with no
    /// warship. Returns ship number to its destination sector. A copy with no free backup home is not in the result and
    /// stays put. Trade ships, Enterprises, pods and ships elsewhere are not touched.
    /// </summary>
    public static IReadOnlyDictionary<int, int> SpreadDuplicates(IReadOnlyList<FleetShip> kept, int home, IReadOnlyList<int> backupHomes)
    {
        var moves = new Dictionary<int, int>();
        int[] backups = backupHomes.Where(sector => sector != home).Distinct().ToArray();
        FleetShip[] warships = kept.Where(ship => !IsPod(ship) && !IsTradeShip(ship) && !IsEnterprise(ship)).ToArray();
        var surplus = new List<FleetShip>();
        foreach (IGrouping<string, FleetShip> hull in warships.Where(ship => ship.Sector == home)
                     .GroupBy(ship => ship.Type, StringComparer.OrdinalIgnoreCase))
        {
            surplus.AddRange(Strongest(hull).Skip(1));
        }
        var occupied = new HashSet<int>();
        foreach (IGrouping<int, FleetShip> sector in warships.Where(ship => backups.Contains(ship.Sector)).GroupBy(ship => ship.Sector))
        {
            occupied.Add(sector.Key);
            surplus.AddRange(Strongest(sector).Skip(1));
        }
        foreach (FleetShip extra in Strongest(surplus))
        {
            int? free = backups.Cast<int?>().FirstOrDefault(sector => !occupied.Contains(sector!.Value));
            if (free is not { } target)
            {
                break;
            }
            occupied.Add(target);
            moves[extra.Number] = target;
        }
        return moves;
    }

    private static IEnumerable<FleetShip> Strongest(IEnumerable<FleetShip> ships) =>
        ships.OrderByDescending(ship => ship.Fighters).ThenByDescending(ship => ship.Shields).ThenBy(ship => ship.Number);

    private static string Listed(string name) =>
        (name.Length > ListedNameWidth ? name[..ListedNameWidth] : name).Trim();

    private static bool NeedsRename(FleetShip ship, IReadOnlyDictionary<string, int> listed) =>
        listed.GetValueOrDefault(Listed(ship.Name)) > 1 ||
        !(ship.Name.StartsWith(CorpIdentity.ShipPrefix + " ", StringComparison.OrdinalIgnoreCase) ||
          ship.Name.StartsWith(CorpIdentity.PlanetWord + " ", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The word that names a hull: the one before its category ("Mammongam Nova StarShip Ported=559" is a "Nova",
    /// "Colonial HoloShip" a "Colonial", "Soyuz Destroyer" a "Soyuz"); a one-word hull ("Hideki") is itself. The Info
    /// display puts the maker in front (observed 2026-11-29: the CEO's flagship was to be renamed "MC Mammongam 01").
    /// </summary>
    public static string HullWord(string? shipType)
    {
        string hull = shipType ?? "Ship";
        int counters = hull.IndexOf(" Ported=", StringComparison.OrdinalIgnoreCase);
        if (counters >= 0)
        {
            hull = hull[..counters];
        }
        string[] words = hull.Replace("*", string.Empty, StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => new string(word.Where(character => character is >= '!' and <= '~').ToArray()))
            .Where(word => word.Length > 0)
            .ToArray();
        return words.Length switch
        {
            0 => "Ship",
            1 => words[0],
            _ => words[^2]
        };
    }

    /// <summary>
    /// A name that says what the ship is for: HoloShips are swap spares ("MC Spare 3"), Enterprises are planet landers
    /// ("MC Lander 1"), warships are reserves ("MC Nebula R1"). At most 15 characters and unique among <paramref name="taken"/>.
    /// </summary>
    public static string NewName(FleetShip ship, IReadOnlySet<string> taken)
    {
        string stem;
        string prefix;
        if (IsTradeShip(ship))
        {
            stem = CorpIdentity.ShipPrefix + " Spare";
            prefix = string.Empty;
        }
        else if (IsEnterprise(ship))
        {
            stem = CorpIdentity.ShipPrefix + " Lander";
            prefix = string.Empty;
        }
        else
        {
            string word = HullWord(ship.Type);
            stem = CorpIdentity.ShipPrefix + " " + (word.Length > 8 ? word[..8] : word);
            prefix = "R";
        }
        for (int number = 1; ; number++)
        {
            string name = $"{stem} {prefix}{number}";
            if (name.Length <= ListedNameWidth && !taken.Contains(name))
            {
                return name;
            }
        }
    }
}
