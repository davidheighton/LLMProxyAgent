namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Veteran TradeWars corp roles (user, 2026-12-01): a role is a responsibility, not a technique or a ship. World Trade
/// is a Trader's activity, armid deployment a Miner's, tracking a Hunter's. Small corps combine several roles in one
/// player, so each member carries a bundle. None of these are hard rules: the CEO assigns bundles, the defaults below
/// follow the common pairings, and a solo player holds every duty.
/// </summary>
public enum CorpDuty
{
    Ceo,
    Xo,
    Intel,
    Explorer,
    Trader,
    Pirate,
    Colonizer,
    Builder,
    Gridder,
    Miner,
    Hunter,
    Killer,
    Capper,
    Flagger
}

public static class CorpDuties
{
    /// <summary>Every duty: a solo player is the whole corp.</summary>
    public static readonly IReadOnlySet<CorpDuty> All = Enum.GetValues<CorpDuty>().ToHashSet();

    /// <summary>Duties the worker has no routines for yet; they become learning tracks (evil play, mining, planet capture).</summary>
    public static readonly IReadOnlySet<CorpDuty> NotYetAvailable = new HashSet<CorpDuty> { CorpDuty.Pirate, CorpDuty.Miner };

    /// <summary>The veteran name of a duty, as players say it.</summary>
    public static string Name(CorpDuty duty) => duty switch
    {
        CorpDuty.Ceo => "CEO",
        CorpDuty.Xo => "XO",
        CorpDuty.Intel => "Intel Officer",
        _ => duty.ToString()
    };

    /// <summary>A bundle in the corp's words: "Trader + Gridder + Explorer".</summary>
    public static string Format(IEnumerable<CorpDuty> duties) => string.Join(" + ", duties.Order().Select(Name));

    /// <summary>The bus form: "Trader,Gridder,Explorer".</summary>
    public static string Serialize(IEnumerable<CorpDuty> duties) => string.Join(",", duties.Order());

    /// <summary>Reads the bus form; unknown names are skipped, so newer duties do not break older members.</summary>
    public static IReadOnlySet<CorpDuty> Parse(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => Enum.TryParse(name, ignoreCase: true, out CorpDuty duty) ? (CorpDuty?)duty : null)
            .OfType<CorpDuty>()
            .ToHashSet();

    /// <summary>
    /// The default bundle for each legacy role, following the veteran pairings. Their permissions equal the old
    /// role table exactly (see <see cref="Allows"/>), so moving to bundles changes no member's work by itself.
    /// </summary>
    public static IReadOnlySet<CorpDuty> DefaultBundle(string? role) => role switch
    {
        null => All,
        // The corp's brain: leadership, operations and intelligence (CEO + Intel is the classic pairing), plus the
        // Explorer's CIM work done from home.
        CorpFleetPlanner.RoleOps => new HashSet<CorpDuty> { CorpDuty.Ceo, CorpDuty.Xo, CorpDuty.Intel, CorpDuty.Explorer },
        // World Trade income; the toll fighters dropped along the way are the corp's grid; Class 0 and port finds.
        CorpFleetPlanner.RoleEarner => new HashSet<CorpDuty> { CorpDuty.Trader, CorpDuty.Gridder, CorpDuty.Explorer },
        // Colonizer + Builder: the classic infrastructure pair.
        CorpFleetPlanner.RoleColonizer => new HashSet<CorpDuty> { CorpDuty.Colonizer, CorpDuty.Builder },
        // The biggest stick: home defense and strikes.
        CorpFleetPlanner.RoleDefender => new HashSet<CorpDuty> { CorpDuty.Flagger, CorpDuty.Killer, CorpDuty.Colonizer },
        // The capture pilot finds the alien, fights it down and takes the ship; between hunts it farms planets.
        CorpFleetPlanner.RoleCapturer or "hunter" =>
            new HashSet<CorpDuty> { CorpDuty.Hunter, CorpDuty.Killer, CorpDuty.Capper, CorpDuty.Colonizer },
        _ => All
    };

    /// <summary>The worker routines each duty is responsible for.</summary>
    public static IReadOnlySet<AutonomousTestWorker.CorpTask> TasksFor(CorpDuty duty) => duty switch
    {
        // The CEO directs everything at home except trading away from it.
        CorpDuty.Ceo => new HashSet<AutonomousTestWorker.CorpTask>
        {
            AutonomousTestWorker.CorpTask.Defense, AutonomousTestWorker.CorpTask.Hunt, AutonomousTestWorker.CorpTask.Citadel,
            AutonomousTestWorker.CorpTask.CollectFighters, AutonomousTestWorker.CorpTask.PortUpgrade,
            AutonomousTestWorker.CorpTask.Colonize
        },
        CorpDuty.Xo => new HashSet<AutonomousTestWorker.CorpTask>
        {
            AutonomousTestWorker.CorpTask.Citadel, AutonomousTestWorker.CorpTask.PortUpgrade, AutonomousTestWorker.CorpTask.Colonize
        },
        CorpDuty.Trader => new HashSet<AutonomousTestWorker.CorpTask> { AutonomousTestWorker.CorpTask.WorldTrade },
        CorpDuty.Gridder => new HashSet<AutonomousTestWorker.CorpTask> { AutonomousTestWorker.CorpTask.Defense },
        CorpDuty.Miner => new HashSet<AutonomousTestWorker.CorpTask> { AutonomousTestWorker.CorpTask.Defense },
        CorpDuty.Colonizer => new HashSet<AutonomousTestWorker.CorpTask> { AutonomousTestWorker.CorpTask.Colonize },
        CorpDuty.Builder => new HashSet<AutonomousTestWorker.CorpTask>
        {
            AutonomousTestWorker.CorpTask.Citadel, AutonomousTestWorker.CorpTask.PortUpgrade
        },
        CorpDuty.Hunter or CorpDuty.Killer or CorpDuty.Capper => new HashSet<AutonomousTestWorker.CorpTask> { AutonomousTestWorker.CorpTask.Hunt },
        // The Flagger defends the corp's critical assets with the biggest ship.
        CorpDuty.Flagger => new HashSet<AutonomousTestWorker.CorpTask>
        {
            AutonomousTestWorker.CorpTask.Hunt, AutonomousTestWorker.CorpTask.Defense,
            AutonomousTestWorker.CorpTask.CollectFighters, AutonomousTestWorker.CorpTask.Citadel
        },
        _ => new HashSet<AutonomousTestWorker.CorpTask>()
    };

    /// <summary>
    /// Whether the corp has no home or no planets there yet. The first planets cost 1M: corp-d's CEO, left with 650,158 credits after founding
    /// the corporation, waited at its empty home for money from mates who had none (2026-12-27 09:04). What stands at the home is known
    /// only once this ship has read its farm records.
    /// </summary>
    public static bool IsStartingOut(bool postsRead, bool hasHome, bool farmsRead, bool hasFarms) =>
        postsRead && (!hasHome || (farmsRead && !hasFarms));

    /// <summary>
    /// The duties while the corp is starting out: whatever the role, the ship also trades. The CEO's work is all at home, so corp-c's
    /// stood in open space "holding on duty" from the minute it founded the corporation (2026-12-27 08:34).
    /// </summary>
    public static IReadOnlySet<CorpDuty> StartingOut(IReadOnlySet<CorpDuty> duties) =>
        duties.Contains(CorpDuty.Trader) ? duties : new HashSet<CorpDuty>(duties) { CorpDuty.Trader };

    /// <summary>Whether a bundle includes a duty responsible for this routine.</summary>
    public static bool Allows(IEnumerable<CorpDuty> duties, AutonomousTestWorker.CorpTask task) =>
        duties.Any(duty => TasksFor(duty).Contains(task));

    /// <summary>
    /// The CEO's bundle for a member: its role's defaults, and Flagger + Killer for the member flying the corp's
    /// strongest combat hull, whatever its role ("Flagger" is the biggest stick, not a ship class).
    /// </summary>
    public static IReadOnlySet<CorpDuty> Assign(string role, bool fliesStrongestCombatHull)
    {
        var bundle = new HashSet<CorpDuty>(DefaultBundle(role));
        if (fliesStrongestCombatHull && role != CorpFleetPlanner.RoleOps)
        {
            bundle.Add(CorpDuty.Flagger);
            bundle.Add(CorpDuty.Killer);
        }
        return bundle;
    }
}
