using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Which side a corp plays (user, 2026-12-28: "dedicate this game to learning evil play, both corps"). The launcher sets
/// <c>LLMCONTROL_PLAYSTYLE</c> from the corp's <c>playstyle</c> in corps.json and every member process picks it up; without it a corp
/// plays the good side as before.
/// </summary>
public static class CorpPlaystyle
{
    public const string Variable = "LLMCONTROL_PLAYSTYLE";

    /// <summary>
    /// The alignment an evil member works down to. The classic rule opens Rob and Steal at -100; not yet confirmed on Game X.
    /// </summary>
    public const long StealAlignment = -100;

    /// <summary>Planets made at home raise alignment (+10 each), so an evil corp makes them only with this much to spare.</summary>
    public const long PlanetMakingAlignment = -200;

    /// <summary>Whether this member plays evil: every member of an evil corp, and all but the CEO of a mixed one.</summary>
    public static bool Evil => CorpEvil && !GoodMember;

    /// <summary>Whether the corp has pirates at all.</summary>
    public static bool CorpEvil { get; } = IsEvil(Environment.GetEnvironmentVariable(Variable));

    /// <summary>
    /// A good CEO that colonizes, with the Federation's beams to Terra from 1,000 alignment, and pirates that earn (user, 2026-12-28: "Mixed
    /// alignment corps can be useful. Trans warp/transport colonization + pirate earners is a thing").
    /// </summary>
    public static bool Mixed { get; } = IsMixed(Environment.GetEnvironmentVariable(Variable));

    /// <summary>Set by the worker: this process flies the good member of a mixed corp.</summary>
    public static bool GoodMember { get; set; }

    public static bool IsEvil(string? playstyle) => string.Equals(playstyle?.Trim(), "evil", StringComparison.OrdinalIgnoreCase) || IsMixed(playstyle);

    public static bool IsMixed(string? playstyle) => string.Equals(playstyle?.Trim(), "mixed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a member is made colonizer. Not a pirate, who earns more; the CEO fetches the colonists.</summary>
    public static bool NamesColonizer(bool colonistsWanted, bool pirates) => colonistsWanted && !pirates;

    /// <summary>Whether the member stays good. Nobody turns before the CEO is known: a turn cannot be taken back cheaply.</summary>
    public static bool StaysGood(bool mixed, string member, string? ceo) =>
        mixed && (string.IsNullOrEmpty(ceo) || string.Equals(member, ceo, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The colonists to jettison at this alignment; null when it is no use. One drop counts, a point for each colonist, and no other after it: four
    /// pilots each had one (21 to -102, 36 to -64, 60 to 1, 71 to 1), then up to twenty full loads for nothing (2026-12-28). So that one is a full
    /// load. At exactly 0 no drop counted.
    /// </summary>
    public static int? ColonistLoad(long alignment, int holds, bool dropSpent) => dropSpent || alignment == 0 || holds < 10 ? null : holds;

    /// <summary>
    /// When the one drop that counts was used, as saved with the agent, or null. It outlives a login: after each of three, four pilots flew another
    /// full load from Terra for nothing (2026-12-28). A new day may bring another, so it is forgotten after 20 hours.
    /// </summary>
    public static DateTimeOffset? ReadDropSpent(string? saved, DateTimeOffset now) =>
        long.TryParse(saved, out long seconds) && seconds <= now.ToUnixTimeSeconds() && seconds > now.AddHours(-20).ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    /// <summary>
    /// The game's yes/no questions on the way to killing colonists: "Do you wish to kill off some Colonists?" follows A for Attack Colonists. Not
    /// knowing it left corp-f's 02 at the question until it was disconnected (2026-12-28 09:35).
    /// </summary>
    public const string KillColonistsQuestion = @"kill off some Colonists|\(Y/N\)|\[Y/N\]|Are you sure";

    /// <summary>
    /// The Grimy Trader's answer. The word can be empty: an empty line at "Great, what is it?" had made it so, and corp-f's 02, told
    /// 'The password today is ""', did not take that for a word (2026-12-28 12:58). An empty reply opens the door then.
    /// </summary>
    public const string PasswordTold = "password today is\\s+\"(?<word>[^\"]*)\"";

    /// <summary>The Grimy Trader's offer, answered with yes; his price comes next.</summary>
    public const string PasswordOffer = @"like to know the password";

    /// <summary>
    /// The fighters that turn a member at <paramref name="alignment"/> to -100 on a planet's colonists: 221 killed 221,000 for 22 points (corp-f's
    /// 02, 2026-12-28 12:26), so ten a point, with a little over. Nine tenths of those aboard at most.
    /// </summary>
    public static int FightersToTurn(long? alignment, int aboard) =>
        (int)Math.Clamp(((alignment ?? 0) + 102) * 10, 1, Math.Max(1, aboard * 9L / 10));

    /// <summary>
    /// The fighters to answer to "How many fighters do you wish to use? 442 [0 to quit]": the number before the bracket is what is aboard. Reading the
    /// one inside it, corp-f's 02 sent 0 twice and killed nobody (2026-12-28 11:50).
    /// </summary>
    public static int FightersToUse(string prompt, int wanted) =>
        System.Text.RegularExpressions.Regex.Match(prompt, @"wish to use\?\s*(?<aboard>[\d,]+)\s*[\[(]") is { Success: true } match &&
        int.TryParse(match.Groups["aboard"].Value.Replace(",", string.Empty, StringComparison.Ordinal), out int aboard)
            ? Math.Clamp(wanted, 0, aboard)
            : 0;

    /// <summary>
    /// The credits the Rob question shows, "The Trade Journals estimate this port has in excess of 123,456 credits": nine tenths of what is there
    /// (Mombot, rob.ts, megarob.ts).
    /// </summary>
    public static long? PortCashShown(IEnumerable<string> lines) =>
        lines.Select(line => System.Text.RegularExpressions.Regex.Match(line, @"in excess of\s+\$?(?<cash>[\d,]+)"))
            .LastOrDefault(match => match.Success) is { } found &&
        long.TryParse(found.Groups["cash"].Value.Replace(",", string.Empty, StringComparison.Ordinal), out long cash) ? cash : null;

    /// <summary>
    /// What to rob of a port showing <paramref name="shown"/> credits. Under MBBS rules, which Game X runs, 3,300,000 to 6,400,000 go in one safe
    /// "mega rob" of everything whatever the robber's experience (Mombot's :mega, megarob.ts); of more, 3,400,000, and the rest after a rob
    /// elsewhere. Less is left alone: the safe amount is then three credits a point of experience, a fraction of what a full steal brings.
    /// </summary>
    public static long RobAmount(long shown)
    {
        long there = shown * 10 / 9 - 1;
        return there < 3_300_000 ? 0 : there <= 6_400_000 ? there : 3_400_000;
    }

    /// <summary>The question which product to steal, whole line.</summary>
    public const string StealProductPrompt = @"^.*(?:which (?:product|item|cargo)|\b1\b.*\b2\b.*\b3\b|\(F\)uel|\(E\)quip).*$";

    /// <summary>
    /// The key for a product at that question: its number, or its letter where the game lists letters. Game X asks "Which product? (1)Fuel Ore,
    /// (2)Organics or (3)Equipment (Q=Quit) ?" and met every E with silence: five steals of corp-f's 03 hung for 90 seconds each (2026-12-28).
    /// </summary>
    public static string StealProductKey(string prompt, int number, string name) =>
        prompt.Contains($"({name[..1]})", StringComparison.OrdinalIgnoreCase) ? name[..1] : number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A number from the game's own settings list ("Steal Factor=70%"); null when it is not there.</summary>
    public static int? GameSetting(IEnumerable<string> lines, string name) => lines
        .Select(line => System.Text.RegularExpressions.Regex.Match(line, $@"\b{name}\s*[=:]\s*(?<value>\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        .Where(match => match.Success)
        .Select(match => (int?)int.Parse(match.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture))
        .LastOrDefault();

    /// <summary>Experience needed for each hold stolen safely: 30 x the game's Steal Factor (Mombot).</summary>
    public static int ExperiencePerHold(int? stealFactorPercent) => stealFactorPercent is > 0 and <= 1_000 ? Math.Max(1, 30 * stealFactorPercent.Value / 100) : 21;

    /// <summary>What lies on the dock of <paramref name="product"/> in the thievery table ("Equipment  Buying  1910  0  0"); null when not shown.</summary>
    public static int? OnDock(IEnumerable<string> lines, string product) => lines
        .Select(line => System.Text.RegularExpressions.Regex.Match(line, $@"^\s*{product}\s+(?:Selling|Buying)\s+[\d,]+\s+(?<dock>[\d,]+)\s+[\d,]+\s*$"))
        .Where(match => match.Success)
        .Select(match => (int?)int.Parse(match.Groups["dock"].Value, System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture))
        .LastOrDefault();

    /// <summary>Whether a member still has to lose alignment.</summary>
    public static bool MustTurn(bool evil, long? alignment) => evil && alignment > StealAlignment;

    /// <summary>
    /// Whether the member may start losing alignment: the corp is founded and joined first (user, 2026-12-28), since a member whose side is
    /// opposite the CEO's is put out of the corporation. A corp that cannot be formed holds nobody back for more than 90 minutes.
    /// </summary>
    public static bool MayTurn(bool hasTeam, bool inCorp, TimeSpan running) => !hasTeam || inCorp || running >= TimeSpan.FromMinutes(90);

    /// <summary>
    /// World Trade comes before turning evil (user, 2026-12-28: "world trade is still the best start to earn credits and experience for becoming a
    /// pirate"). In this game it pays credits and hardly any experience (corp-f's leader: 1,000,000 credits at 1 experience), so either will do.
    /// </summary>
    public static bool BuiltUp(long? experience, long credits) => experience >= 1_000 || credits >= 500_000;

    /// <summary>
    /// Whether this member blows up the corp's planet for killing colonists: the first member after the CEO, once everybody has turned, or once
    /// half an hour has shown that killing colonists turns nobody (user, 2026-12-28: the CEO makes planets, the earners explode them).
    /// </summary>
    public static bool ExplodesPlanet(string member, string? ceo, IReadOnlyDictionary<string, long> alignments, bool killingPays, TimeSpan standing) =>
        !string.Equals(member, ceo, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(member, alignments.Keys.Where(id => !string.Equals(id, ceo, StringComparison.OrdinalIgnoreCase))
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(), StringComparison.OrdinalIgnoreCase) &&
        (alignments.Count >= 2 && alignments.Values.All(alignment => alignment <= StealAlignment) ||
         !killingPays && standing >= TimeSpan.FromMinutes(30));

    /// <summary>
    /// The contract that brings the alignment ten points past <see cref="StealAlignment"/>, at the 250 credits a point tt-buster pays in the
    /// Underground. Null when it does not suit: the door is shut from alignment 200 up, and the credits must leave a working balance. With a word
    /// for the door in hand the Grimy Trader need not be paid: corp-e's CEO, at -84 with 20,641 credits, wanted 206,500 for a contract of 6,500
    /// (2026-12-28 14:57).
    /// </summary>
    public static long? ContractCredits(long alignment, long credits, bool hasWord) =>
        alignment is >= 200 or <= StealAlignment ? null
        : (alignment - StealAlignment + 10) * 250 is var price && credits >= price + (hasWord ? ContractKeepsCredits : ContractPasswordCredits + 100_000) ? price : null;

    public const long ContractKeepsCredits = 5_000;

    public const long ContractPasswordCredits = 100_000;

    /// <summary>The next answer inside the Underground, in tt-buster's order; <see cref="UndergroundAnswer.None"/> before the door's password was given.</summary>
    public static UndergroundAnswer NextUndergroundAnswer(bool replied, bool wantsNewWord, bool posted, bool named, bool paid) =>
        !replied ? UndergroundAnswer.None
        : wantsNewWord ? UndergroundAnswer.NewWord
        : !posted ? UndergroundAnswer.Post
        : !named ? UndergroundAnswer.Trader
        : !paid ? UndergroundAnswer.Credits
        : UndergroundAnswer.Leave;

    /// <summary>
    /// A question that is quoted as a whole: Guido's "Can you give me a new password?" waits for a key though it ends in a quotation mark, and
    /// corp-e's 01 and 02 sat at it for 90 seconds (2026-12-28 10:24). 'asks, "What's the password, eh?"' is only told; its prompt follows.
    /// </summary>
    public static bool IsQuotedQuestion(string text) => text.Trim() is { Length: > 3 } line && line[0] == '"' && line.EndsWith("?\"", StringComparison.Ordinal);

    /// <summary>
    /// The pilot's own trader name, for a contract on itself. The ship reading leaves its owner empty, which kept every contract from being
    /// posted (corp-e's 02 stood at StarDock with 755,559 credits, 2026-12-28 09:55); the corp bus knows the name.
    /// </summary>
    public static string? OwnTrader(string? known, string? shipOwner) =>
        !string.IsNullOrWhiteSpace(known) ? known.Trim() : !string.IsNullOrWhiteSpace(shipOwner) ? shipOwner.Trim() : null;

    /// <summary>The Underground's password in a new game (user, 2026-12-28). The first corp in resets it and tells only its own members.</summary>
    public const string DefaultUndergroundPassword = "BEWARE OF KAL DURAK";

    /// <summary>The password to knock with: the corp's own, then the default, unless that one failed; null is to ask the Grimy Trader.</summary>
    public static string? PasswordToTry(string? corpPassword, IReadOnlySet<string> failed) =>
        new[] { corpPassword, DefaultUndergroundPassword }.FirstOrDefault(word => word is { Length: > 0 } && !failed.Contains(word));

    /// <summary>The word a visit got in with, when the corp does not have it yet; null when there is nothing to tell.</summary>
    public static string? WordToShare(ContractPosting visit, string? corpPassword) =>
        visit is { Entered: true, Word.Length: > 0 } && visit.Word != corpPassword ? visit.Word : null;

    public static string NewUndergroundPassword() =>
        string.Concat(Enumerable.Range(0, 12).Select(_ => (char)('A' + System.Security.Cryptography.RandomNumberGenerator.GetInt32(26))));

    /// <summary>A "bustsite" post: the sector and name of the planet colonists are taken to.</summary>
    public static (int Sector, string Name)? ReadBustSite(string body) =>
        body.Split('|') is [var sector, { Length: > 0 } name] && int.TryParse(sector, out int number) && number > 10 ? (number, name) : null;

    /// <summary>
    /// Whether the ship can make evil trips at all: without a scanner it enters no unexplored sector, so its trips to Terra ended at once, and
    /// the turning kept the scanner from being bought (corp-e, all three ships at StarDock with 59,000 credits, 2026-12-28 08:00).
    /// </summary>
    public static bool ShipReady(GameSnapshot? snapshot) => snapshot?.DensityScannerInstalled is true || snapshot?.HoloScannerInstalled is true;

    /// <summary>
    /// Whether the ship is strong enough to attack ports for alignment (user, 2026-12-28: "you'll need a stronger ship before you start
    /// attacking ports to turn evil"). Until then colonists are dumped in space.
    /// </summary>
    public static bool MayAttackPorts(int? fighters, int? shields) => fighters >= 5_000 && shields >= 500;

    /// <summary>
    /// Where colonists taken for dumping are carried: the nearest known port sector not yet seen to be FedSpace. StarDock and the ports around it
    /// are FedSpace too in this game (2623, 7147 and 17956, 2026-12-28), so StarDock is no such place.
    /// </summary>
    public static int? DumpSector(IEnumerable<AutonomousNearbyPort> ports, int here, int? starDock, IReadOnlySet<int> fedSpace) =>
        ports.Where(port => port.Sector > 10 && port.Sector != here && port.Sector != starDock && !fedSpace.Contains(port.Sector))
            .OrderBy(port => port.Hops).ThenBy(port => port.Sector)
            .Select(port => (int?)port.Sector)
            .FirstOrDefault();

    /// <summary>
    /// The next port of a sell-steal-move circuit (pink-scripts SSM): the nearest one that buys Equipment, never the one we stand at. After a
    /// steal at A the nearest is usually its neighbour B, and from B it is A again, so the ship never steals twice in a row at one port.
    /// </summary>
    /// <remarks>
    /// With no Equipment aboard it is the nearest seller instead: a buyer's dock is empty until somebody sells there, and the game answers a
    /// steal from an empty dock with silence (corp-f's 03, 2026-12-28).
    /// </remarks>
    public static int? NextStealPort(IEnumerable<AutonomousNearbyPort> ports, int here, Func<int, bool> blocked, bool equipmentAboard = true) =>
        ports.Where(port => port.Sector > 10 && port.Sector != here && !blocked(port.Sector) &&
                            (equipmentAboard ? port.PortClass is 2 or 3 or 4 or 8 : port.PortClass is 1 or 5 or 6 or 7))
            .OrderBy(port => port.Hops).ThenBy(port => port.Sector)
            .Select(port => (int?)port.Sector)
            .FirstOrDefault();

    /// <summary>
    /// Whether there is Equipment enough aboard to sell and steal back. A steal takes only what was just sold: corp-f's 03 began its first script run
    /// with one hold, and 40 steals brought 5,102 credits (2026-12-28 15:57).
    /// </summary>
    public static bool HasStealLoad(int? equipment, long holds) => equipment >= Math.Max(1, holds / 2);

    /// <summary>How many holds of Equipment one steal may take: what the experience covers, and no more than the ship has beside its other cargo.</summary>
    public static int StealHolds(GameSnapshot snapshot, int factor) => (int)Math.Max(0, Math.Min(
        (snapshot.HoldsTotal ?? 0) - (snapshot.FuelOre ?? 0) - (snapshot.Organics ?? 0), (snapshot.Experience ?? 0) / factor - 1));

    /// <summary>
    /// A warship as it left the yard arms before it steals: corp-e's CEO flew its new flagship, 65,000 fighters at most and 945 aboard, from one
    /// toll sector to the next (2026-12-28 19:13). A hull of <paramref name="maximum"/> 0 is a trade ship, which carries few.
    /// </summary>
    public static bool HullIsBare(int? fighters, int maximum) => maximum > 0 && fighters < Math.Min(5_000, maximum / 4);

    /// <summary>Whether the port could not fill the first load of a steal circuit: the next seller, then.</summary>
    public static bool PortRanDry(int aboard, int bought, long holds) => !HasStealLoad(aboard + bought, holds);

    /// <summary>
    /// The nearest two neighbouring ports that buy Equipment, with a warp each way, for the sell-steal-move script. It starts at the first, which is
    /// not where the last steal was: twice in a row at one port is a bust.
    /// </summary>
    /// <summary>
    /// Whether the game still remembers a bust recorded as standing until <paramref name="until"/>, a day after it happened. Busts all clear at the
    /// daily reset, 07:00 UTC (user, 2026-12-29); held for a full day, corp-e's 02 had 101 ports shut to it.
    /// </summary>
    public static bool BustStands(DateTimeOffset until, DateTimeOffset now)
    {
        DateTimeOffset bustedAt = until.AddDays(-1).ToUniversalTime();
        var reset = new DateTimeOffset(bustedAt.Year, bustedAt.Month, bustedAt.Day, 7, 0, 0, TimeSpan.Zero);
        return now < until && now < (reset > bustedAt ? reset : reset.AddDays(1));
    }

    /// <summary>Why <see cref="FindStealPairAsync"/> may find nothing: the buying ports the map knows within reach, and how many are blocked.</summary>
    public static async Task<string> DescribeStealPortsAsync(Func<int, int, Task<IReadOnlyList<AutonomousNearbyPort>>> portsWithin, int here, int maxHops,
        Func<int, bool> blocked)
    {
        AutonomousNearbyPort[] buying = (await portsWithin(here, maxHops).ConfigureAwait(false))
            .Where(port => port.Sector > 10 && port.PortClass is (2 or 3 or 4 or 8)).ToArray();
        return $"{buying.Length} buying ports known, {buying.Count(port => blocked(port.Sector))} of them busted or set aside";
    }

    public static async Task<(int First, int Second)?> FindStealPairAsync(Func<int, int, Task<IReadOnlyList<AutonomousNearbyPort>>> portsWithin, int here,
        int maxHops, int? lastSteal, Func<int, bool> blocked)
    {
        bool MaySteal(AutonomousNearbyPort port) => port.Sector > 10 && port.PortClass is (2 or 3 or 4 or 8) && !blocked(port.Sector);
        foreach (AutonomousNearbyPort port in (await portsWithin(here, maxHops).ConfigureAwait(false))
                     .Where(port => MaySteal(port) && port.Sector != lastSteal).OrderBy(port => port.Hops).ThenBy(port => port.Sector))
        {
            foreach (AutonomousNearbyPort neighbour in (await portsWithin(port.Sector, 1).ConfigureAwait(false)).Where(near => near.Hops == 1 && MaySteal(near)))
            {
                if ((await portsWithin(neighbour.Sector, 1).ConfigureAwait(false)).Any(back => back.Sector == port.Sector))
                {
                    return (port.Sector, neighbour.Sector);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The nearest two buying ports two warps apart both ways, for when no neighbouring pair is free: 277 busted ports left corp-e's 02 none of
    /// its 328 pairs, and 241 of these (2026-12-30). <paramref name="route"/> gives the sectors flown, ends included, round what is dangerous.
    /// </summary>
    public static async Task<(int First, int Second, int ViaFirst, int ViaSecond)?> FindStealPairViaAsync(
        Func<int, int, Task<IReadOnlyList<AutonomousNearbyPort>>> portsWithin, Func<int, int, Task<IReadOnlyList<int>>> route, int here, int maxHops,
        int? lastSteal, Func<int, bool> blocked)
    {
        bool MaySteal(AutonomousNearbyPort port) => port.Sector > 10 && port.PortClass is (2 or 3 or 4 or 8) && !blocked(port.Sector);
        foreach (AutonomousNearbyPort port in (await portsWithin(here, maxHops).ConfigureAwait(false))
                     .Where(port => MaySteal(port) && port.Sector != lastSteal).OrderBy(port => port.Hops).ThenBy(port => port.Sector))
        {
            foreach (AutonomousNearbyPort other in (await portsWithin(port.Sector, 2).ConfigureAwait(false)).Where(near => near.Hops == 2 && MaySteal(near)))
            {
                IReadOnlyList<int> there = await route(port.Sector, other.Sector).ConfigureAwait(false);
                IReadOnlyList<int> back = await route(other.Sector, port.Sector).ConfigureAwait(false);
                if (there.Count == 3 && back.Count == 3)
                {
                    return (port.Sector, other.Sector, back[1], there[1]);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Whether a steal emptied the dock below half of what the ship could take: the port is left alone for a while, as nothing refills it but a
    /// sale. Corp-f's 03 went back to 3852 three times for 24, 20 and 18 holds (2026-12-28 10:39).
    /// </summary>
    public static bool DockRanDry(IReadOnlyList<string> lines, int stealable) =>
        lines.Select(line => System.Text.RegularExpressions.Regex.Match(line, @"to swipe\? \[\d+\]\s*(?<holds>\d+)")).LastOrDefault(match => match.Success) is { } swiped &&
        int.TryParse(swiped.Groups["holds"].Value, out int holds) && holds * 2 < stealable;

    /// <summary>Busted ports as saved with the agent ("sector:unix seconds"); a bust older than a week is forgotten.</summary>
    public static Dictionary<int, DateTimeOffset> ReadBusts(string? saved, DateTimeOffset now)
    {
        var busts = new Dictionary<int, DateTimeOffset>();
        foreach (string entry in (saved ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = entry.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[0], out int sector) && long.TryParse(parts[1], out long until) &&
                until > now.ToUnixTimeSeconds() && until <= now.AddDays(8).ToUnixTimeSeconds())
            {
                busts[sector] = DateTimeOffset.FromUnixTimeSeconds(until);
            }
        }
        return busts;
    }

    /// <summary>Whether a port-trade plan docks at a port that busted this trader.</summary>
    public static bool TradesAtBustedPort(AutonomousPortTradeOpportunity plan, int? here, Func<int, bool> busted) =>
        new[] { plan.TradeSector ?? here ?? 0, plan.PartnerSector, plan.FollowUpPartnerSector ?? 0 }.Any(busted);

    public static string WriteBusts(IEnumerable<KeyValuePair<int, DateTimeOffset>> busts) =>
        string.Join(',', busts.Select(bust => $"{bust.Key}:{bust.Value.ToUnixTimeSeconds()}"));

    /// <summary>The game's warning before an attack on any port: "Attacks on Federation ports are prohibited!" The attack is called off and costs nothing.</summary>
    public static bool IsFederationPort(IEnumerable<string> attackLines) =>
        attackLines.Any(line => line.Contains("Attacks on Federation ports", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether routines that raise alignment (planet making) may run.</summary>
    public static bool MayMakePlanets(bool evil, long? alignment) => !evil || alignment <= PlanetMakingAlignment;

    /// <summary>
    /// Whether a member makes planets for the points alone. An evil one gets only the 25 experience, and never reaches the alignment at which the
    /// farm stops: corp-e's 02, with 9,000 experience, made four planets in three minutes (2026-12-28 16:20). Farm planets are the CEO's work.
    /// </summary>
    public static bool FarmsPlanetsForRank(bool evil, long? alignment, long? experience, long enough) =>
        MayMakePlanets(evil, alignment) && (!evil || experience < enough);

    /// <summary>
    /// Whether a member needs no gift to grow. The gift was for members below the commission line, where an evil one stays for good: corp-f's 03
    /// waited five minutes at StarDock for 250,000 and then earned a million in nine (2026-12-28 16:27-16:41).
    /// </summary>
    public static bool EarnsForItself(bool evil, long? alignment, long credits) =>
        evil && alignment <= StealAlignment && credits >= 100_000;

    /// <summary>
    /// Whether an alien's rank makes it prey. The good side hunts criminal ranks. The evil side hunts the others, whose defeat lowers
    /// alignment (Bajoran Chief Warrant Officer -523, Vulcan Lieutenant J.G. -2,500 in earlier games), and never in FedSpace. A pilot
    /// without a rank (Species 8472) raised alignment by thousands, so it is nobody's prey here.
    /// </summary>
    public static bool IsPrey(bool evil, string rank, bool criminal, bool federationSpace) =>
        evil ? !criminal && !federationSpace && !string.IsNullOrWhiteSpace(rank) : criminal;

    /// <summary>
    /// Whether dumping colonists is still worth a trip: untried, or it cost alignment. Two loads that cost none end it, and the port attacks
    /// take over.
    /// </summary>
    public static bool ColonistsWorthDumping(int measuredDumps, long alignmentLost) => measuredDumps < 2 || alignmentLost > 0;

    /// <summary>
    /// Whether an earner goes from one circuit straight to the next. Only an experience that covers less than half the hull sends it to World Trade.
    /// It used to ask for half as much again as the hull, to recover from busts, but stealing recovers faster: a steal gives 1 experience per 11
    /// holds, 36 steals a minute some 270, World Trade 70 to 90; one bust in 48 steals takes a tenth, so below 43 per hold it climbs, and a full
    /// hull asks 21. The rests took 27 to 43% of the pirates' time (2026-12-28 21:00 to 2026-12-29 00:47).
    /// </summary>
    public static bool StealsOn(long safeHolds, int hullHolds, bool earns) => earns && hullHolds > 0 && safeHolds * 2 >= hullHolds;

    /// <summary>
    /// The steal ship: 180 holds, 15,000 fighters, 117,000 credits, no rank or commission asked. A steal takes no longer with more holds, and
    /// gives credits and experience by the hold: 1,261,000 a minute at 120 to 200 holds, 484,000 at 90 to 120 (2026-12-28). It replaces the
    /// second ship of SST, which saves turns, and this game has them without limit. Not the HoloShip, 250 holds behind 500 fighters.
    /// </summary>
    public const string StealShip = "Oberth Courier";

    /// <summary>
    /// A pirate in the steal ship is where it means to be. It has no TransWarp drive, which would otherwise have the CEO stock spare trade ships
    /// for it and send it an escort, as for an earner stuck in a slow hull.
    /// </summary>
    public static bool InStealShip(bool pirates, string? hull) => pirates && hull?.Contains(StealShip, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether a pirate flies the steal ship: from an experience that covers 150 holds, until busts leave it 90, no more than its warship has.
    /// Tried in the all-evil corp only, to compare it with the mixed one (from 2026-12-29).
    /// </summary>
    public static bool WantsStealShip(bool flying, long experience, int factor, bool pirate, bool mixed) =>
        pirate && !mixed && experience / factor - 1 >= (flying ? 90 : 150);

    /// <summary>
    /// How long World Trade takes to earn back what a steal circuit lost: some 90 experience a minute (corp-f's 02: 14,851 to 18,506 in 40 minutes,
    /// 2026-12-28). A bust takes a tenth, so 10,000 rests 10 minutes and 18,000 rests 20.
    /// </summary>
    public static TimeSpan StealRest(long experienceLost) => TimeSpan.FromMinutes(Math.Clamp(experienceLost / 90, 5, 20));

    /// <summary>
    /// The members' alignments with the asking one's own as its ship reads now. Only the evil routine notes them, which a good CEO does not run:
    /// corp-f's strategist was told 36 of a CEO at 2,144 for seven hours (2026-12-28 09:06-16:06).
    /// </summary>
    public static IReadOnlyDictionary<string, long> WithOwn(IReadOnlyDictionary<string, long> alignments, string member, long? alignment) =>
        alignment is not { } own ? alignments
            : new Dictionary<string, long>(alignments, StringComparer.OrdinalIgnoreCase) { [member] = own };

    /// <summary>What the strategist is told about the corp's side; null for a good corp.</summary>
    public static string? Describe(bool evil, IReadOnlyDictionary<string, long> alignments, bool mixed = false, string? ceo = null) => !evil ? null :
        (mixed ? "mixed: the CEO stays good and colonizes, the other members are pirates and earn. Members at or below " : "evil: this game is for learning evil play. The CEO fetches the colonists, the other members steal and trade. Members at or below ") + StealAlignment + " alignment can steal from ports; stealing earns about three times what World Trade does. " +
        (alignments.Count == 0
            ? "No alignment has been read yet."
            : string.Join(", ", alignments.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key} {pair.Value} ({(mixed && string.Equals(pair.Key, ceo, StringComparison.OrdinalIgnoreCase) ? "the CEO, stays good" : pair.Value > StealAlignment ? "still turning" : "evil")})")) + ".");

    /// <summary>
    /// Whether the CEO brings the colonists for the citadels after the first, before it goes to its own farm site. That is a colonizer's work, but a
    /// corp of pirates has none: corp-f's CEO wrote that its runs would go to a home planet 719,000 colonists short of its citadel, everything else
    /// in place, and took its next four loads to the farm site (2026-12-28 20:15 to 20:28).
    /// </summary>
    public static bool CeoFerriesForNextCitadel(bool isCeo, bool pirates, bool mateColonizes) => isCeo && pirates && !mateColonizes;
}

/// <summary>What a pilot answers in the Underground.</summary>
public enum UndergroundAnswer { None, NewWord, Post, Trader, Credits, Leave }
