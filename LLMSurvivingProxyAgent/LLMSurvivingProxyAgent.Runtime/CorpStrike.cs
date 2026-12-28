using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Joint strike on a big alien ship (user, 2026-11-29): the capture pilot's interdictor holds the alien while the defender
/// throws a few large salvos to wear its fighters down, then the defender leaves and the capture pilot takes the rest with
/// capture-sized waves. Both stage in the sector next to the alien and warp in at the same moment.
/// </summary>
public static class CorpStrike
{
    /// <summary>
    /// The share of the Farm 2 treasury the CEO lets one solo hunt cost in fighters (user, 2026-11-30: "the agents/CEO should
    /// make the decision based on how expensive it is ... left to the CEO running the current corp"). Bigger targets wait for
    /// a two-ship strike, which is always allowed.
    /// </summary>
    public const double SoloHuntBudgetShare = 0.03;

    /// <summary>Credits a fighter costs to replace at a Class 0 port.</summary>
    public const int FighterReplacementCost = 200;

    /// <summary>The CEO's solo-hunt budget for a treasury balance.</summary>
    public static long SoloHuntBudget(long treasury, double share = SoloHuntBudgetShare) => (long)(Math.Max(0, treasury) * share);

    /// <summary>
    /// What an alien's own fire destroys during a fight, for each fighter it has: Lokis 1.3, Tebu Qiihuch 1.0, Vannak 1.2, Lous 2.1 (2026-12-26).
    /// Only for a hull whose odds are not known; otherwise <see cref="SoloHuntLosses"/> uses <see cref="CapturePrize.FireRate"/>.
    /// </summary>
    public const double ReturnFirePerFighter = 1.25;

    /// <summary>The Soyuz's shields, which take the first of that fire.</summary>
    public const int ShieldsAgainstReturnFire = 8_000;

    /// <summary>
    /// Fighters an alien's own fire is expected to take, past our shields. Left out of every estimate until corp-a's pilot captured Lous's
    /// Warbird with "lost 30,001" on record and 96,916 fighters gone (2026-12-27 04:23); this and the waves estimate 90,000 for that fight.
    /// </summary>
    public static int ReturnFireLosses(int alienFighters) =>
        Math.Max(0, (int)(Math.Max(0, alienFighters) * ReturnFirePerFighter) - ShieldsAgainstReturnFire);

    /// <summary>
    /// What an alien's own fire takes from the capture pilot in a strike, for each fighter the alien had when it was called. 21 strikes from 2026-12-05 to
    /// 28 took 0 to 0.95, half of them under 0.3 and 19 of them 0.6 or less. Vor'Chas alone took 0 to 0.95: how many fighters an alien throws is chance and
    /// depends on who fires at it, so the totals hide the exact rate per fighter thrown (<see cref="CapturePrize.FireRate"/>).
    /// </summary>
    public const double StrikeFireOnPilot = 0.6;

    /// <summary>The same for the defender, who leaves when its salvos are done: 0 to 0.58 in 19 strikes, 16 of them 0.35 or less.</summary>
    public const double StrikeFireOnDefender = 0.35;

    /// <summary>
    /// The share of its fighters an alien throws at us before our waves have killed the rest: it answers each wave with a random part of what is left, up to
    /// about 15,000, and these are gone too. Mean 0.36 and nine in ten under 0.64 in 55 fights with 10,000 or more; at 0.4 a fight's losses were foretold
    /// within 5,400 fighters on average, where the general formula above missed by 38,000.
    /// </summary>
    public const double ShareThrown = 0.4;

    /// <summary>What a fight may take over the alien's fighters times the worse of the two rates: 73 of 78 fights stayed under it, the others were small.</summary>
    public const double WorstCaseMargin = 1.1;

    /// <summary>Fighters (and shields) a solo fight is expected to cost. <paramref name="fireRate"/> is <see cref="CapturePrize.FireRate"/>, null when unknown.</summary>
    public static double SoloHuntLosses(int alienFighters, double lossPerKill, double? fireRate = null) =>
        fireRate is { } fire
            ? Math.Max(0, alienFighters) * ((1 - ShareThrown) * Math.Max(0, lossPerKill) + ShareThrown * fire)
            : Math.Max(0, alienFighters) * Math.Max(0, lossPerKill) + ReturnFireLosses(alienFighters);

    /// <summary>What a solo fight is expected to cost in replacement fighters: our waves and the alien's fire.</summary>
    public static long SoloHuntCost(int alienFighters, double lossPerKill, double? fireRate = null) =>
        (long)Math.Ceiling(SoloHuntLosses(alienFighters, lossPerKill, fireRate) * FighterReplacementCost);

    /// <summary>
    /// Whether a sighting is worth the trip: unknown strength may go and look (user, 2026-11-30: small unknown hulls such as
    /// the Breen Tradeship are worth capturing to learn their stats); the scan on arrival decides the fight.
    /// </summary>
    public static bool SoloHuntTripAffordable(int reportedFighters, double lossPerKill, long? budget, double? fireRate = null) =>
        budget is not null && (reportedFighters <= 0 || SoloHuntAffordable(reportedFighters, lossPerKill, budget, fireRate));

    /// <summary>A solo fight goes ahead only on a target of known strength whose expected cost fits the CEO's budget.</summary>
    public static bool SoloHuntAffordable(int alienFighters, double lossPerKill, long? budget, double? fireRate = null) =>
        budget is { } allowed && alienFighters > 0 && SoloHuntCost(alienFighters, lossPerKill, fireRate) <= allowed;

    /// <summary>
    /// Interdictor tactic 4: the capture pilot's hull holds at least twice the alien's fighters, and the expected losses at the
    /// hull's own rate, and to the alien's fire, leave the defender's reserve intact. With the alien's fire rate known that is its worst case: every fighter
    /// it has costs us one of the two rates, whether our wave kills it or it is thrown at us. Such a fight needs no defender and no solo-hunt budget.
    /// </summary>
    public static bool SoloCaptureByStrength(int ourFighters, int alienFighters, double lossPerKill, double? fireRate = null) =>
        alienFighters > 0 && lossPerKill > 0 && ourFighters >= alienFighters * 2L &&
        (fireRate is { } fire
            ? alienFighters * Math.Max(lossPerKill, fire) * WorstCaseMargin
            : SoloHuntLosses(alienFighters, lossPerKill)) <= ourFighters - DefenderReserve;

    /// <summary>Why no strike goes to an alien of this size: it is the pilot's own to take, or beyond both ships.</summary>
    public static string NotStruckBecause(int alienFighters, int capturerFighters, double lossPerKill, double? fireRate = null) =>
        alienFighters < MinimumTargetFighters || SoloCaptureByStrength(capturerFighters, alienFighters, lossPerKill, fireRate)
            ? "the capture pilot can hunt it alone"
            : "too many for two ships";

    /// <summary>
    /// An alien the sector display shows with 0 fighters: a disabled prize with only its shields left. A solo-hunt budget
    /// calls 0 "strength unknown", which is right for a grid report and wrong for a display (observed 2026-12-26 07:06-10:07:
    /// Koz'ket's B'rel Bird of Prey sat with 0 fighters one jump from corp-b's home while the 92,594-fighter capture pilot
    /// scanned it for three hours and never fired). Only a pilot that captures takes it: other roles fight to destroy.
    /// </summary>
    public static bool UnarmedPrize(int shownFighters, int ourFighters, bool capturePilot) =>
        capturePilot && shownFighters == 0 && ourFighters >= MinimumCapturerFighters;

    /// <summary>
    /// The unarmed criminal alien next door that the capture pilot should go and take, from a holo scan: never in FedSpace,
    /// at StarDock or in an avoided sector, and never where an armed alien waits beside it.
    /// </summary>
    public static (int Sector, SectorAlien Alien)? UnarmedPrizeNextDoor(
        IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> holo,
        int here,
        int? starDock,
        IReadOnlySet<int> avoid,
        int ourFighters,
        bool capturePilot,
        Func<SectorAlien, bool> worthTaking) =>
        holo.Where(pair => pair.Key > 10 && pair.Key != here && pair.Key != starDock && !avoid.Contains(pair.Key) &&
                           pair.Value.All(alien => alien.Fighters == 0))
            .SelectMany(pair => pair.Value.Select(alien => (Sector: pair.Key, Alien: alien)))
            .Where(found => UnarmedPrize(found.Alien.Fighters, ourFighters, capturePilot) && worthTaking(found.Alien))
            .Select(found => ((int, SectorAlien)?)found)
            .FirstOrDefault();

    /// <summary>The smallest alien fleet worth a two-ship strike; anything smaller the capture pilot fights alone.</summary>
    public const int MinimumTargetFighters = 30_000;

    /// <summary>
    /// A capture pilot this weak calls no strike: the defender would have to strip the alien to a few hundred fighters
    /// (observed 2026-11-30 09:21: the Soyuz, left with 2,589 after four solo fights, called one on a 90k Marauder).
    /// </summary>
    public const int MinimumCapturerFighters = 20_000;

    /// <summary>Fighters the defender keeps aboard after its salvos, to leave the sector safely.</summary>
    public const int DefenderReserve = 5_000;

    /// <summary>A big hull of unknown odds is finished only at this many times its remaining fighters.</summary>
    public const int UnknownHullFinishOdds = 3;

    /// <summary>How long the caller waits for the defender to reach the staging sector.</summary>
    public static readonly TimeSpan ReadyWait = TimeSpan.FromMinutes(4);

    /// <summary>How long both ships wait in the alien's sector for the salvos before calling the strike off.</summary>
    public static readonly TimeSpan EngageWait = TimeSpan.FromMinutes(2);

    /// <summary>The lead time of a "go": both members warp into the alien's sector at this moment.</summary>
    public static readonly TimeSpan GoLead = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The plan, or null when a strike does not fit: the capture pilot is strong enough to take the alien alone whatever the solo budget
    /// (<see cref="SoloCaptureByStrength"/>), or the two fleets together are not enough. A pilot that could win alone but has not twice the
    /// alien's fighters used to get neither a strike nor a solo fight. <c>Leave</c> is what the defender's salvos stop at: half, or what the
    /// pilot can finish at its hunt margin after the alien's own fire; and <c>DefenderSpend</c> what wearing the rest down should cost the defender.
    /// </summary>
    public static StrikePlan? Plan(
        int alienFighters,
        int capturerFighters,
        int defenderFighters,
        (double Rate, bool Calculated) loss,
        int capturerReserve,
        double? defenderRate = null,
        double? fireRate = null)
    {
        // The alien fires from the moment both ships arrive, with all it has. Left out of the pilot's share, corp-d's was left 65,280 of N'pok's 67,216
        // fighters and lost its Soyuz (2026-12-28 04:55).
        int fireOnPilot = (int)(alienFighters * StrikeFireOnPilot), fireOnDefender = (int)(alienFighters * StrikeFireOnDefender);
        if (alienFighters < MinimumTargetFighters || capturerFighters < MinimumCapturerFighters ||
            capturerFighters <= capturerReserve || loss.Rate <= 0)
        {
            return null;
        }
        int leave = loss.Calculated
            ? (int)Math.Floor((capturerFighters - capturerReserve) / (loss.Rate * 1.3))
            : capturerFighters / UnknownHullFinishOdds;
        if (leave >= alienFighters && SoloCaptureByStrength(capturerFighters, alienFighters, loss.Rate, fireRate))
        {
            return null; // the capture pilot's own hunt can take it
        }
        int pilotCan = Math.Min(leave, (int)Math.Floor((capturerFighters - capturerReserve - fireOnPilot) / (loss.Rate * 1.3)));
        // The defender works at its own odds: a Galaxy lost half of what the pilot's Soyuz would have.
        double defenderCost = (defenderRate ?? loss.Rate) * 1.15;
        int defenderCan = (int)Math.Floor((defenderFighters - DefenderReserve - fireOnDefender) / defenderCost);
        // Half each; more for the pilot only when the defender cannot do its half.
        leave = Math.Min(pilotCan, Math.Max(alienFighters / 2, alienFighters - defenderCan));
        int spend = (int)Math.Ceiling((alienFighters - leave) * defenderCost);
        return leave > 0 && alienFighters - leave is > 0 and var worn && worn <= defenderCan
            ? new StrikePlan(alienFighters, leave, spend)
            : null;
    }

    /// <summary>
    /// The defender's next salvo: enough to bring the alien down to <paramref name="leave"/>, never cutting into the
    /// reserve. Zero when the work is done or no fighters are left to send.
    /// </summary>
    public static int DefenderSalvo(int theirs, int leave, int ours, double lossPerKill)
    {
        if (theirs <= leave)
        {
            return 0;
        }
        int wanted = (int)Math.Ceiling((theirs - leave) * lossPerKill);
        return Math.Max(0, Math.Min(wanted, ours - DefenderReserve));
    }
}

/// <summary>A joint strike's numbers: the alien's fleet, what the salvos leave for the capture pilot, the defender's cost.</summary>
public sealed record StrikePlan(int AlienFighters, int Leave, int DefenderSpend);

/// <summary>The game's deployed-fighter display (G): the sectors listed under its "=====" rule, up to "Total".</summary>
public static class DeployedFighterList
{
    public static IReadOnlyList<int> Parse(IEnumerable<string> lines)
    {
        var sectors = new List<int>();
        bool listing = false;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("====", StringComparison.Ordinal))
            {
                listing = true;
                continue;
            }
            if (!listing)
            {
                continue;
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^[\d,.]+[TMB]?\s+Total\b"))
            {
                break;
            }
            string first = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (int.TryParse(first, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int sector) &&
                sector > 0 && !sectors.Contains(sector))
            {
                sectors.Add(sector);
            }
        }
        return sectors;
    }

    /// <summary>Ship types worth a two-ship strike when a grid fighter reports them (user, 2026-11-29: Breen, Klingon ...).</summary>
    public static readonly IReadOnlyList<string> StrikeHullWords =
    [
        "Interdictor", "Warship", "Cruiser", "Marauder", "Dreadnaught", "Dreadnought", "Keldon", "Galor", "Vor'Cha",
        "Warbird", "D'deridex", "Battleship", "Destroyer"
    ];

    /// <summary>Whether a grid report's ship type is a big hull worth calling a strike on.</summary>
    public static bool IsStrikeHull(string? ship) =>
        ship is { Length: > 0 } hull && StrikeHullWords.Any(word => hull.Contains(word, StringComparison.OrdinalIgnoreCase));
}
