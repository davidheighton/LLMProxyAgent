namespace LLMSurvivingProxyAgent.Core;

/// <summary>One thing the pilot can have its ship do now, and the verified facts for it.</summary>
/// <param name="Id">The id the pilot answers with (<see cref="PilotMenu"/>).</param>
/// <param name="Facts">What it is and what it brings now.</param>
public sealed record PilotMenuEntry(string Id, string Facts);

/// <summary>What the pilot is told when it chooses its ship's next work.</summary>
public sealed record PilotChoiceContext(string You, string Ship, long Credits, IReadOnlyList<string> Lately, IReadOnlyList<PilotMenuEntry> Menu)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string AgentId { get; init; } = string.Empty;
}

/// <summary>The pilot's choice: an id from the menu and why.</summary>
public sealed record PilotChoice(string Choice, string Reason, string? InteractionId = null);

/// <summary>The model that chooses a ship's next work from a menu.</summary>
public interface IPilotChoiceProvider
{
    Task<PilotChoice> ChooseAsync(ModelConfiguration configuration, PilotChoiceContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// The pilot's menu (user, 2026-12-27: "is there a way to keep the pilot involved?"). The routines ran by their own clocks and the pilot was asked
/// only when none was due: once in six hours. Now it chooses among the work its ship could start, and its choice ends that routine's wait.
/// The menu holds only work that is possible and brings something. With idle entries on it qwen3:1.7b chose well 6 times in 10; without them it
/// took the best of the list 24 times in 32 (chance: 13), and what it takes otherwise is useful too.
/// </summary>
public static class PilotMenu
{
    public const string Gather = "gather";
    public const string Citadels = "citadels";
    public const string Sell = "sell";
    public const string Bank = "bank";
    public const string Defend = "defend";
    public const string PlanetTrade = "planet-trade";
    public const string Colonists = "colonists";

    /// <summary>
    /// How long a CEO fetches colonists for one choice. With all four citadels building, corp-c's stood at home with 175 empty holds, the corp's
    /// largest, while the Equipment farm had 425 of the thousands it needs (2026-12-28 00:51).
    /// </summary>
    public static readonly TimeSpan ColonistRunsLast = TimeSpan.FromMinutes(20); // as long as the choice rests: at 15 the CEO held at home for the five between

    /// <summary>
    /// The planet worth taking to a port, and its goods to sell: it has power for the jump out and back, and a load worth it. Null for none.
    /// </summary>
    public static (string Planet, long Goods)? PlanetToTrade(IEnumerable<(string Planet, int? PowerHops, long Goods)> planetsWithDrive) =>
        planetsWithDrive.Where(planet => planet.PowerHops is >= 4 && planet.Goods >= 5_000).OrderByDescending(planet => planet.Goods)
            .Select(planet => ((string, long)?)(planet.Planet, planet.Goods)).FirstOrDefault();
    public const string CarryOn = "carry-on";
    private const string FarmPrefix = "farm-";

    /// <summary>The colonizer's choice of the farm that gets its next loads (<see cref="FarmLasts"/>).</summary>
    public static string Farm(PlanetProduct product) => FarmPrefix + product.ToString().ToLowerInvariant();

    public static PlanetProduct? FarmOf(string choice) =>
        choice.StartsWith(FarmPrefix, StringComparison.Ordinal) && Enum.TryParse(choice[FarmPrefix.Length..], ignoreCase: true, out PlanetProduct product)
            ? product : null;

    private const string HuntPrefix = "hunt-";

    /// <summary>The choice of the alien to hunt, by the sector it was seen in.</summary>
    public static string Hunt(int sector) => HuntPrefix + sector.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static int? HuntOf(string choice) =>
        choice.StartsWith(HuntPrefix, StringComparison.Ordinal) &&
        int.TryParse(choice.AsSpan(HuntPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int sector)
            ? sector : null;

    /// <summary>How long a hunt waits for its pilot's choice; then the rule's order decides. The model answers in half a second once it is loaded.</summary>
    public static readonly TimeSpan HuntChoiceWait = TimeSpan.FromSeconds(5);

    /// <summary>The most aliens on one hunt menu.</summary>
    public const int HuntsShown = 4;

    /// <summary>
    /// An alien's facts for its hunter. How old the trail is comes first, in words: that is what the rule's order hardly weighs. qwen3:1.7b left a cold trail
    /// for a fresh one 12 times in 12 and otherwise took the first alien listed, so the list goes best first (trial of 2026-12-28).
    /// </summary>
    /// <param name="fighters">0 when nobody has counted them.</param>
    public static string HuntFacts(string who, TimeSpan seen, string worth, int fighters, long cost) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Hunt {who}. {(seen < TimeSpan.FromMinutes(4) ? "Fresh trail" : "Trail going cold")}, seen {Math.Max(1, Math.Round(seen.TotalMinutes)):0} minutes ago. {worth}. {(fighters > 0 ? $"{fighters:N0} fighters, about {cost:N0} credits of ours to take it" : "Its fighters are not counted")}.");

    /// <summary>The days a farm takes to make what is asked of it as it stands; null while its output is not known.</summary>
    public static double? DaysToMake(long asked, long daily) => daily > 0 ? (double)asked / daily : null;

    /// <summary>
    /// The farms that colonists would help, the one that takes longest first: asked for goods that it does not make within a day by itself. Corp-c's
    /// pilot sent 20 minutes of loads to a farm that made the 2,849 missing Fuel Ore in three hours; the 26,000 Equipment would take a thousand days
    /// (2026-12-27 23:25). qwen3:1.7b does not see that from the figures (right 3 times in 12, chance is 4) and mostly takes the first farm
    /// listed (10 times in 12), so the order says it.
    /// </summary>
    public static IReadOnlyList<PlanetProduct> FarmsWorthLoads(IEnumerable<(PlanetProduct Farm, long Asked, long Daily)> farms) =>
        farms.Where(farm => farm.Asked > 0 && DaysToMake(farm.Asked, farm.Daily) is null or > 1)
            .OrderByDescending(farm => DaysToMake(farm.Asked, farm.Daily) ?? 5).Select(farm => farm.Farm).ToArray();

    /// <summary>A farm's facts, the need first, in words before the figures. The days count what every home planet makes
    /// (<paramref name="homeDaily"/>), not this farm alone.</summary>
    public static string FarmFacts(PlanetProduct product, string planet, long colonists, long daily, long asked, long homeDaily = 0) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{product} for the home citadels: {DaysToMake(asked, Math.Max(daily, homeDaily)) switch
            {
                null => "more colonists would help",
                > 10 => "far too slow alone, it needs these colonists",
                _ => "slow, more colonists would help"
            }}. {asked:N0} short{(DaysToMake(asked, Math.Max(daily, homeDaily)) is { } days ? $", made in {days:N0} days" : string.Empty)}. {planet}: {colonists:N0} thousand colonists{(daily > 0 ? $", {daily:N0} {product} a day" : string.Empty)}.");

    /// <summary>How long the loads go to the farm the pilot chose: about twenty at a colonizer's pace.</summary>
    public static readonly TimeSpan FarmLasts = TimeSpan.FromMinutes(20);

    /// <summary>
    /// The farm for the next load: the pilot's while it still grows, else one that grows and makes what the home citadels ask for, the least crowded
    /// first; when all have peaked, the least crowded. The pilot's choice ends with the need it was made for: corp-c's loads went on to a Fuel Ore
    /// farm for 17 minutes after the citadels had their fuel (2026-12-27 22:45).
    /// </summary>
    public static PlanetProduct FarmForLoad(IEnumerable<PlanetProduct> farms, IReadOnlySet<PlanetProduct> peaked,
        IReadOnlyDictionary<PlanetProduct, long> colonists, PlanetProduct? chosen, IReadOnlySet<PlanetProduct>? askedFor = null)
    {
        PlanetProduct[] known = farms.ToArray();
        PlanetProduct[] needed = known.Where(farm => !peaked.Contains(farm) && askedFor?.Contains(farm) == true).ToArray();
        return chosen is { } pilots && known.Contains(pilots) && !peaked.Contains(pilots) && (needed.Length == 0 || needed.Contains(pilots))
            ? pilots
            : known.OrderBy(farm => peaked.Contains(farm) ? 1 : 0).ThenBy(farm => needed.Contains(farm) ? 0 : 1)
                .ThenBy(farm => colonists.GetValueOrDefault(farm)).FirstOrDefault(PlanetProduct.FuelOre);
    }

    /// <summary>
    /// What a farm is said to hold. After a restart the count is not known yet, and "makes Equipment with 0 thousand" was untrue of both corps'
    /// treasury planets (2026-12-28 02:35 and 02:42).
    /// </summary>
    public static string FarmStands(string planet, PlanetProduct product, long colonistsThousands) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{planet} makes {product}{(colonistsThousands > 0 ? $" with {colonistsThousands:N0} thousand" : string.Empty)}.");

    /// <summary>How often a ship's pilot is asked while there is something to choose.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(4);

    /// <summary>Work the pilot chose is not offered again for this long, so that it cannot run one routine in a circle.</summary>
    public static readonly TimeSpan RestAfterChoice = TimeSpan.FromMinutes(20);

    /// <summary>A wait shorter than this is left alone.</summary>
    public static readonly TimeSpan ShortestWait = TimeSpan.FromMinutes(2);

    /// <summary>The least a deposit the pilot orders brings to the treasury.</summary>
    public const long SmallestDeposit = 1_500_000;

    /// <summary>The focus (rule order) that goes with a choice, null for none.</summary>
    public static string? Focus(string choice) => choice switch
    {
        Gather or Citadels => "home",
        Sell or Bank or PlanetTrade => "income",
        Defend => "defense",
        Colonists => "growth",
        _ => null
    };

    /// <summary>The rule a choice starts: not offered while the strategist holds or lowers it.</summary>
    public static string Rule(string choice) => choice switch
    {
        Gather or Citadels => "WorkHomeCitadel",
        Sell => "RunPlanetSellOff",
        PlanetTrade => "RunPlanetTrade",
        Bank => "BankInCitadel",
        Colonists => "RunPlanetRoutine",
        _ when FarmOf(choice) is not null => "RunPlanetRoutine",
        _ => "RunHomeDefense"
    };

    /// <summary>
    /// Until when nothing gathers goods by itself: the script's rest, or the next look at the citadels, which starts it. With only the rest asked
    /// about, corp-d's CEO stood at home for four and a half minutes, 2M aboard and Equipment short, and its pilot was offered nothing
    /// (2026-12-27 23:17).
    /// </summary>
    public static DateTimeOffset GatherWaitsUntil(DateTimeOffset restsUntil, DateTimeOffset nextVisitAt) =>
        restsUntil > nextVisitAt ? restsUntil : nextVisitAt;

    /// <summary>
    /// Whether a look at the home citadels is worth offering: the next is a good while off and the last one was not just now. Corp-c's pilot was
    /// offered it 17 seconds after a visit that found all four planets still building, and the CEO went round again (2026-12-28 00:22:55).
    /// </summary>
    /// <param name="allBuilding">Every home citadel was building its next level when last seen: corp-c's pilot was sent round them for nothing
    /// at 01:14 (2026-12-28).</param>
    public static bool VisitWorthOffering(DateTimeOffset nextVisitAt, DateTimeOffset now, bool allBuilding = false) =>
        !allBuilding && nextVisitAt - now >= TimeSpan.FromMinutes(15) && nextVisitAt - now <= TimeSpan.FromMinutes(60);

    /// <summary>Whether a routine's wait is long enough to be worth ending.</summary>
    public static bool Waits(DateTimeOffset until, DateTimeOffset now) => until - now >= ShortestWait;

    /// <summary>The entries to show: without those chosen lately or that the strategist lowered; empty when nothing but carry-on is left.</summary>
    public static IReadOnlyList<PilotMenuEntry> Offer(
        IEnumerable<PilotMenuEntry> possible,
        PilotMenuEntry carryOn,
        IReadOnlyDictionary<string, DateTimeOffset> chosenAt,
        IReadOnlyDictionary<string, RuleLevel> levels,
        DateTimeOffset now,
        IReadOnlySet<string>? due = null)
    {
        PilotMenuEntry[] open = possible
            .Where(entry => !chosenAt.TryGetValue(entry.Id, out DateTimeOffset at) || now - at >= RestAfterChoice)
            .Where(entry => !levels.TryGetValue(Rule(entry.Id), out RuleLevel level) || level is not (RuleLevel.Hold or RuleLevel.Low))
            .ToArray();
        // Work that is due goes ahead by itself: it is there to be weighed against work that would wait. All 22 menus of CEOs and earners up to
        // 2026-12-28 held one job and carry-on, and the job was taken each time.
        if (due is not null && open.All(entry => due.Contains(entry.Id)))
        {
            return [];
        }
        // A load goes to some farm anyway: with carry-on on that menu qwen3:1.7b took it and left the choice to the rule (2026-12-27 20:18).
        return open.Length == 0 ? [] : open.Any(entry => FarmOf(entry.Id) is not null) ? open : [.. open, carryOn];
    }
}
