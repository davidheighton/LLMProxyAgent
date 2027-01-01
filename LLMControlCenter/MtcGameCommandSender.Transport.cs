using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace MTC;

internal sealed partial class MtcGameCommandSender
{
    // ---------------------------------------------------------------------------------------------------------------
    // Alien combat: read the encounter, attack one wave at a time, and parse the server's report. Only Ferrengi or
    // other aliens are ever attacked.
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly Regex SectorAlienGuardLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\((?:the Ferrengi|[^)]*\baliens?\b)[^)]*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SectorRaceGuardLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\((?<who>The [^)]*)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RivalFightersLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\((?<who>[^)]*)\)\s*(?:\[(?<mode>[^\]]+)\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatOddsLine =
        new(@"Your fighters:\s*(?<ours>[\d,]+)\s*vs\.\s*theirs:\s*(?<theirs>[\d,]+)", RegexOptions.Compiled);
    private static readonly Regex AlienShipLine =
        new(@"^\s*(?<kind>Ferrengi|Aliens)\s*:\s*(?<name>.+?),\s*(?:with|w/)\s*(?<fighters>[\d,]+)\s*ftrs", RegexOptions.Compiled);
    private static readonly Regex AlienShipTypeLine =
        new(@"^\s*in\s+(?<ship>.+?)\s*\((?<type>[^)]+)\)\s*$", RegexOptions.Compiled);
    private static readonly Regex CombatShieldLine =
        new(@"Combat scanners show enemy shields at\s*(?<pct>\d+)%", RegexOptions.Compiled);
    private static readonly Regex CombatWavePrompt =
        new(@"How many fighters do you wish to use \(0 to (?<max>[\d,]+)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatLostLine =
        new(@"You lost\s*(?<lost>[\d,]+)\s*fighter\(s\),\s*(?<left>[\d,]+)\s*remain", RegexOptions.Compiled);
    private static readonly Regex CombatKilledLine =
        new(@"You destroyed\s*(?<killed>[\d,]+)\s*enemy fighters,\s*(?<left>[\d,]+)\s*remain", RegexOptions.Compiled);
    private static readonly Regex CombatBountyLine =
        new(@"received\s*(?<credits>[\d,]+)\s*Bounty Credits", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatLootLine =
        new(@"credits worth\s*(?<credits>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatExperienceLine =
        new(@"you receive\s*(?<exp>[\d,]+)\s*experience point", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatAlignmentLine =
        new(@"alignment went (?<dir>up|down) by\s*(?<n>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // A 100-fighter probe on an empty Breen Scout only made it warp out ("Ripa Ciavon warps out of the sector!"), so
    // wear-down capture does not work; an empty ship's force-shield absorbed 630-982 fighters, so 2,500 kills it
    // (salvage, bounty, alignment) without spending a full wave.
    private const int ZeroFighterProbe = 2_500;
    private static readonly Regex FledToSectorLine =
        new(@"You fled (?:from .+?|in your Escape Pod) to sector (?<sector>\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AttackOddsPattern =
        new(@"\((?<ours>[\d,]+)-(?<theirs>[\d,]+)\)", RegexOptions.Compiled);
    private static readonly Regex AttackTargetPrompt =
        new(@"Attack\s.+\(Y/N\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static int? ParseCombatNumber(string text) =>
        int.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None,
            CultureInfo.InvariantCulture, out int value)
            ? value
            : null;

    public CombatEncounterState ReadCombatEncounter(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-2);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        int? ours = null;
        int? theirs = null;
        string? name = null;
        string? type = null;
        bool alien = false;
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string text = lines[index].Text;
            if (ours is null && CombatOddsLine.Match(text) is { Success: true } odds)
            {
                ours = ParseCombatNumber(odds.Groups["ours"].Value);
                theirs = ParseCombatNumber(odds.Groups["theirs"].Value);
            }
            if (name is null && AlienShipLine.Match(text) is { Success: true } ship)
            {
                alien = true;
                name = ship.Groups["name"].Value.Trim();
                theirs ??= ParseCombatNumber(ship.Groups["fighters"].Value);
                if (index + 1 < lines.Length && AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } shipType)
                {
                    type = shipType.Groups["type"].Value.Trim();
                }
            }
            if (text.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase))
            {
                alien = true;
            }
            if (ours is not null && name is not null)
            {
                break;
            }
        }

        return new CombatEncounterState(ours, theirs, name, type, alien);
    }

    // Game X sector displays list alien pilots under their race ("Bajoran : ...", "Maquis  : ..."), players under
    // "Traders", Federation patrols under "Federals". Continuation pilots are indented without a label.
    private static readonly Regex SectorPilotLine =
        new(@"^(?:(?<label>[A-Za-z' ]+?)\s*:\s*)?(?<pilot>[A-Z][^,]*?),\s*w/\s*(?<fighters>[\d,]+)\s*ftrs", RegexOptions.Compiled);
    private static readonly Regex SectorHeaderLine =
        new(@"^Sector\s*:\s*(?<sector>\d+)\s+in\s+(?<region>.+?)\.?\s*$", RegexOptions.Compiled);
    private static readonly HashSet<string> NonAlienSectorLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Traders", "Federals", "Ports", "Planets", "Fighters", "Mines", "Beacon", "NavHaz", "Ships"
    };
    private static readonly string[] PilotRanks =
    [
        // Longer ranks first so "Menace 1st Class" wins over "Menace".
        "Nuisance 3rd Class", "Nuisance 2nd Class", "Nuisance 1st Class", "Menace 3rd Class", "Menace 2nd Class",
        "Menace 1st Class", "Smuggler 3rd Class", "Smuggler 2nd Class", "Smuggler 1st Class", "Smuggler Savant",
        "Galactic Scourge", "Enemy of the State", "Enemy of the People", "Enemy of Humankind", "Heinous Overlord",
        "Prime Evil", "Robber", "Terrorist", "Pirate", "Infamous", "Notorious", "Dread", "Annoyance", "Menace",
        "Nuisance", "Smuggler", "Civilian", "Private 1st Class", "Private", "Lance Corporal", "Corporal",
        "Staff Sergeant", "Gunnery Sergeant", "1st Sergeant", "Sergeant Major", "Sergeant", "Chief Warrant Officer",
        "Warrant Officer", "Ensign", "Lieutenant J.G.", "Lieutenant Commander", "Lieutenant", "Commander",
        "Captain", "Commodore", "Rear Admiral", "Vice Admiral", "Fleet Admiral", "Admiral"
    ];

    // "[Offensive]" race fighters attack on entry (observed 2026-11-27: "Fighters: 2,000 (The Klingons) [Offensive]" in
    // a holo scan, then a HoloShip warped in and was destroyed); "[Defensive]" ones block. Both mark a race's territory.
    private static readonly Regex RaceSpaceHeader =
        new(@"^\s*Sector\s*:\s*\d+\s+in\s+(?!uncharted\b)(?!The Federation\b)[A-Za-z' -]+?\s+Space\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DefensiveAlienFightersLine =
        new(@"^\s*Fighters\s*:\s*(?<count>[\d,]+)\s*\((?<owner>[^)]+)\)\s*\[(?:Defensive|Offensive)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PortInvestPrompt =
        new(@"How many units do you want to invest\?\s*\((?<max>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeSellPrompt =
        // "How many units of Organics do you want to sell [2970]?" - the game's own wording. The old pattern excluded "do you want", so this
        // prompt fell through to the buy rule and every planetary sale was answered 0 (found 2026-12-08 when the user sold the Organics by hand).
        new(@"How many units of (?<product>Fuel Ore|Organics|Equipment) do you want to sell(?:[^\[\r\n]*\[(?<max>[\d,]+)\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeBuyPrompt =
        new(@"How many units of (?<product>Fuel Ore|Organics|Equipment) do you want(?! to sell)(?:[^\[\r\n]*\[(?<max>[\d,]+)\])?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeAgreedLine =
        new(@"Agreed,\s*(?<units>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeBuyingPercent =
        new(@"(?<product>Fuel Ore|Organics|Equipment)\s+Buying\s+(?:\S+\s+)?(?<pct>\d+)\s*%", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static PlanetProduct PlanetProductFromName(string name) => name.ToUpperInvariant() switch
    {
        "FUEL ORE" => PlanetProduct.FuelOre,
        "ORGANICS" => PlanetProduct.Organics,
        _ => PlanetProduct.Equipment
    };

    public async Task<PlanetPortTradeResult> NegotiatePlanetTradeAsync(
        string agentId,
        int planetNumber,
        IReadOnlyDictionary<PlanetProduct, int> sell,
        IReadOnlyDictionary<PlanetProduct, int> buy,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (planetNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(planetNumber));
        }

        EnsureAtCommandPromptFor("Planetary trade agreement");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Planetary trade agreement");
        // Each product question answered, in the order the game asked it: the "Agreed, N" lines follow the same order.
        var answered = new List<(PlanetProduct Product, bool Buying)>();
        string Answer(Match match, IReadOnlyDictionary<PlanetProduct, int> wanted, bool buying)
        {
            PlanetProduct product = PlanetProductFromName(match.Groups["product"].Value);
            int quantity = wanted.TryGetValue(product, out int requested) ? Math.Max(0, requested) : 0;
            if (match.Groups["max"].Success)
            {
                int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
                quantity = Math.Min(quantity, max);
            }
            if (quantity > 0)
            {
                answered.Add((product, buying));
            }
            return quantity.ToString(CultureInfo.InvariantCulture);
        }

        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Planetary trade agreement",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"Registry# and Planet Name", RegexOptions.IgnoreCase),
                    (_, _) => planetNumber.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true),
                // The prompt itself reads "Negotiate agreement with which planet <Q to abort> ?" under the registry list: the header above
                // is not a prompt, so the planet number was never sent and the run backed out (01 at 02:24, 2026-12-08).
                new(new Regex(@"with which planet", RegexOptions.IgnoreCase),
                    (_, _) => planetNumber.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true, MaxUses: 2),
                new(PlanetTradeSellPrompt, (match, _) => Answer(match, sell, buying: false), AppendEnter: true, MaxUses: 4),
                new(PlanetTradeBuyPrompt, (match, _) => Answer(match, buy, buying: true), AppendEnter: true, MaxUses: 4),
                // Anything else the agreement asks (a percentage, a confirmation) is declined.
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\[N\]\s*\?", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 3),
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken,
            TimeSpan.FromSeconds(45)).ConfigureAwait(false);

        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        var sold = new Dictionary<PlanetProduct, int>();
        var bought = new Dictionary<PlanetProduct, int>();
        var percent = new Dictionary<PlanetProduct, int>();
        // The agreement lists each product's buying percentage before its questions.
        foreach (string text in lines)
        {
            if (PlanetTradeBuyingPercent.Match(text) is { Success: true } percentMatch)
            {
                percent[PlanetProductFromName(percentMatch.Groups["product"].Value)] =
                    int.Parse(percentMatch.Groups["pct"].Value, CultureInfo.InvariantCulture);
            }
        }
        // "Agreed, N" follows each answered question: the i-th agreed line belongs to the i-th answered product.
        string[] agreed = lines.Where(text => PlanetTradeAgreedLine.IsMatch(text)).ToArray();
        if (agreed.Length == answered.Count)
        {
            for (int i = 0; i < agreed.Length; i++)
            {
                int units = int.Parse(PlanetTradeAgreedLine.Match(agreed[i]).Groups["units"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture);
                var target = answered[i].Buying ? bought : sold;
                target[answered[i].Product] = target.GetValueOrDefault(answered[i].Product) + units;
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetTrade] planet {planetNumber}: sold {string.Join(", ", sold.Select(pair => $"{pair.Value} {pair.Key}"))}; " +
            $"bought {string.Join(", ", bought.Select(pair => $"{pair.Value} {pair.Key}"))}; " +
            $"answered {answered.Count}: {string.Join(" / ", lines.TakeLast(10))}\n");
        return new PlanetPortTradeResult(sold, bought, percent, lines);
    }

    public async Task<TransWarpOutcome> PlanetaryTransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (targetSector <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSector));
        }

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult? result = null;
        try
        {
        result = await RunPlanetDialogAsync(
            $"Planetary TransWarp to {targetSector}",
            "C",
            false,
            [
                // Citadel menu: P is Planetary TransWarp; the second citadel prompt (after the jump) is left with Q.
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) => "P", MaxUses: 1),
                // "What sector do you want to warp this planet to? (Q to Abort)" ends in a bracket, which the old pattern never
                // matched: every planetary trade on 2026-12-06 stopped here and backed out with Q.
                new(new Regex(@"warp this planet to|\bsector\b.*[?:\])]\s*$", RegexOptions.IgnoreCase),
                    (_, _) => targetSector.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true, MaxUses: 2),
                // Only a planet without a citadel asks this, so it is not the planet meant (01 landed on "Farm 20520-1", 2026-12-12): back out.
                new(new Regex(@"Do you wish to construct", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                // No locating beam at the target: never jump blind.
                new(new Regex(@"blind", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                // A locked beam: "All Systems Ready, shall we engage?" - one key, as for the ship's own beam. Eight planetary
                // trades on 2026-12-07 stopped here with no answer sent.
                new(new Regex(@"shall we engage", RegexOptions.IgnoreCase), (_, _) => PlanetDialogKeyOnly + "Y", MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\[N\]\s*\?|\[Y\]\s*\?", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                // Settled first: a redisplayed Citadel line got a Q that aborted the "What sector" question, and each further one
                // went on to leave the planet and then ask to quit the game (2026-12-12 18:22 and 18:24; Farm 2 stayed away).
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 3, SettleFirst: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken,
            TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or TimeoutException)
        {
            // The planet jumped at 06:23 on 2026-12-08 ("Planet is now in sector 4477") and the dialog then stopped at a repeated Citadel
            // prompt: the run took it for a failed jump and never knew where the planet was. The game's own words decide.
            bool jumped = (getRecentServerLines?.Invoke() ?? [])
                .Any(line => line.Timestamp >= startedAt &&
                             Regex.IsMatch(line.Text, $@"(?:moved to sector|is now in sector)\s*{targetSector}"));
            if (!jumped)
            {
                throw;
            }
        }

        string[] lines = (result?.Lines ?? getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => line.Text.Trim())
            .Where(text => text.Length > 0)
            .ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetTransWarp] to {targetSector}: {string.Join(" / ", lines.TakeLast(6))}\n");
        if (lines.Any(text => text.Contains("does not have a Planetary TransWarp", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("does not have a Citadel on it", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NoDrive;
        }
        if (lines.Any(text => text.Contains("not have enough Fuel Ore", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NotEnoughFuel;
        }
        if (lines.Any(text => text.Contains("fighters must be", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("No locating beam", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("do not have any fighters in Sector", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NoLocatorBeam;
        }
        // pgrid2 and ram-pgrid-driver wait for "Planetary TransWarp Drive Engaged!" (success) and "You are already in that sector!".
        return lines.Any(text => Regex.IsMatch(text, $@"(?:moved to sector|is now in sector)\s*{targetSector}\b") ||
                                 text.Contains("Planetary TransWarp Drive Engaged", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("already in that sector", StringComparison.OrdinalIgnoreCase))
            ? TransWarpOutcome.Arrived
            : TransWarpOutcome.Refused;
    }
    public async Task<PortUpgradeResult> UpgradePortAsync(
        string agentId,
        int product,
        int units,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (product is < 1 or > 3 || units < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(product));
        }

        EnsureAtCommandPromptFor("Upgrading a port");
        bool productSent = false;
        bool amountSent = false;
        bool noPort = false;
        int invested = 0;
        int? maximum = null;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Port upgrade",
            "O",
            false,
            [
                // No port here: this would start building one; decline (construction is probed separately).
                new(new Regex(@"initiate construction", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noPort = true;
                    return "N";
                }, MaxUses: 2),
                // The build menu that follows a construction offer: never answer it with a product number (the catch-all
                // below sent "1" to it, corp-b's CEO 2026-12-21, and the dialog then sat at the construction question).
                new(new Regex(@"What Class of port do you want to build", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noPort = true;
                    return "Q";
                }, MaxUses: 2),
                new(PortInvestPrompt, (match, _) =>
                {
                    if (amountSent)
                    {
                        return "0";
                    }
                    amountSent = true;
                    maximum = ParseCombatNumber(match.Groups["max"].Value);
                    invested = Math.Clamp(units, 0, maximum ?? units);
                    return invested.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                // The product menu (and its return after investing): the product once, then Q to leave.
                new(new Regex(@"\?\s*$|:\s*$", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!productSent)
                    {
                        productSent = true;
                        return product.ToString(CultureInfo.InvariantCulture);
                    }
                    return "Q";
                }, MaxUses: 4)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PortUpgrade] product {product} units {units} (max {maximum}) invested {invested} noPort={noPort}: {string.Join(" / ", lines.TakeLast(12))}\n");
        return new PortUpgradeResult(invested, maximum, noPort, lines);
    }

    public async Task<bool> AcceptAvoidedWarpAsync(string agentId, int sector, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        string marked = $"marked sector {sector.ToString(CultureInfo.InvariantCulture)} to be avoided";
        bool namesSector = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => latestPrompt is null || line.Timestamp >= latestPrompt.Timestamp.AddSeconds(-5))
            .Any(line => line.Text.Contains(marked, StringComparison.OrdinalIgnoreCase));
        if (latestPrompt is null ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase) ||
            !namesSector ||
            // The question was already answered (the watchdog declines within seconds): a "Y" now lands on the Command
            // prompt and opens a menu (2026-12-18: 06's NavPoint screens).
            isAtCommandPrompt())
        {
            return false;
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[WarpConfirmation] entering avoided sector {sector} for a yard fetch." + "\n");
        MtcRpcActionResult result = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    private static readonly Regex DeployedFighterRow =
        new(@"^\s*(?<sector>\d+)\s+[\d,.]+[TMB]?\s+(?:Corp|Personal)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DeployedFighterTotal =
        new(@"^\s*[\d,.]+[TMB]?\s+Total\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<IReadOnlyList<int>> ReadDeployedFighterSectorsAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("The deployed fighter display");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("The deployed fighter display requires MTC action approval.");
        }
        // The list runs to well over a thousand lines, far past the recent-line buffer (observed 2026-11-29 23:10: the whole
        // display arrived, but the header and every early row had scrolled out by the "Total" line, and 0 sectors were read).
        // Collect the rows while they stream in instead.
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult sent = await submitCommand("G", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!sent.Success)
        {
            throw new InvalidOperationException($"MTC rejected the deployed fighter display: {sent.Message}");
        }
        var sectors = new HashSet<int>();
        DateTimeOffset readTo = startedAt;
        DateTimeOffset pauseAnsweredAt = DateTimeOffset.MinValue;
        bool totalSeen = false;
        DateTimeOffset keepAliveAt = startedAt;
        DateTimeOffset lastRowAt = startedAt;
        // The display pages at [Pause] and runs to 4,000+ sectors: a 60-second limit left the listing half read and the session parked
        // mid-display, and TWGS returned the ship to its menu four minutes later (observed 2026-12-06 on every refresh: 05 at 18:37 -> 18:41,
        // 19:03 -> 19:07, 19:23 -> 19:27). The read pages through to the end, and the session is left at the Command prompt.
        while (!totalSeen && DateTimeOffset.UtcNow - startedAt < TimeSpan.FromSeconds(720))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            MtcServerPrompt[] fresh = (getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= readTo)
                .ToArray();
            foreach (MtcServerPrompt line in fresh)
            {
                if (DeployedFighterRow.Match(line.Text) is { Success: true } row &&
                    int.TryParse(row.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector) && sector > 0)
                {
                    sectors.Add(sector);
                    lastRowAt = DateTimeOffset.UtcNow;
                }
                totalSeen |= DeployedFighterTotal.IsMatch(line.Text);
            }
            if (fresh.Length > 0)
            {
                readTo = fresh.Max(line => line.Timestamp);
            }
            // Rows that stop coming mean the list is over or the session is gone: waiting out the full limit held 05 at the game
            // menu through four reconnects (2026-12-13 00:35-00:40).
            if (!totalSeen && DateTimeOffset.UtcNow - lastRowAt > TimeSpan.FromSeconds(90))
            {
                break;
            }
            // The grid lists fighters in ~24,000 sectors as one unpaged dump (2026-12-08: 3,000 rows a minute, ~7 minutes), and TWGS drops a
            // session that sends nothing for ~4 minutes (01 at 00:37 and 01:25, 05 at 01:57). A bare space every minute keeps it alive.
            if (DateTimeOffset.UtcNow - keepAliveAt > TimeSpan.FromSeconds(60))
            {
                keepAliveAt = DateTimeOffset.UtcNow;
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            MtcServerPrompt? waiting = GetRecentPromptObservations()
                .Where(prompt => prompt.Timestamp > pauseAnsweredAt && prompt.Timestamp >= startedAt)
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            if (waiting is not null && Regex.IsMatch(waiting.Text, @"\[Pause\]|Hit any key|--More--", RegexOptions.IgnoreCase))
            {
                pauseAnsweredAt = waiting.Timestamp;
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        // Past the "Total" line the display may still wait on a [Pause]: answer until the Command prompt is back.
        DateTimeOffset drainUntil = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < drainUntil)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            MtcServerPrompt? last = GetRecentPromptObservations()
                .Where(prompt => !prompt.IsPresenceHeartbeat)
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            if (last is null || IsMainCommandPromptText(last))
            {
                break;
            }
            if (Regex.IsMatch(last.Text, @"\[Pause\]|Hit any key|--More--", RegexOptions.IgnoreCase))
            {
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[DeployedFighters] {sectors.Count} sectors listed (end of list {(totalSeen ? "seen" : "not seen")})." + "\n");
        return sectors.ToArray();
    }

    public IReadOnlyList<(DateTimeOffset At, string Text)> ReadRecentServerLines(string agentId)
    {
        ValidateAgentId(agentId);
        return (getRecentServerLines?.Invoke() ?? []).Select(line => (line.Timestamp, line.Text)).ToArray();
    }

    public IReadOnlyList<int> ReadHostileTerritorySectors(string agentId) =>
        ReadHostileTerritoryEvidence(agentId).Select(evidence => evidence.Sector).ToArray();

    public IReadOnlyList<HostileTerritoryEvidence> ReadHostileTerritoryEvidence(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-5);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        var hostile = new Dictionary<int, HostileTerritoryEvidence>();
        for (int index = 0; index < lines.Length; index++)
        {
            Match header = SectorHeaderLine.Match(lines[index].Text.Trim());
            if (!header.Success)
            {
                continue;
            }
            int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
            bool mined = lines.Skip(Math.Max(0, index - 5)).Take(Math.Min(5, index))
                .Any(line => line.Text.Contains("mine(s) detonate", StringComparison.OrdinalIgnoreCase));
            bool guarded = false;
            long raceFighters = 0;
            for (int next = index + 1; next < lines.Length && next <= index + 12; next++)
            {
                string text = lines[next].Text.Trim();
                // A holo scan lists every neighbour in one block with a single "Warps to Sector" at the end: the next
                // sector's header ends this one (observed 2026-11-28 12:32: one sector's 1,991 Dominion fighters marked
                // all five exits of 5380 as alien territory, and the CEO sat there with a ship in tow for half an hour).
                if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                    SectorHeaderLine.IsMatch(text))
                {
                    break;
                }
                if (DefensiveAlienFightersLine.Match(text) is { Success: true } fighters &&
                    fighters.Groups["owner"].Value.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
                {
                    guarded = true; // "(The Vulcans)", "(The Bajorans)": a race's territory, not a trader's.
                    if (long.TryParse(fighters.Groups["count"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out long count))
                    {
                        raceFighters = Math.Max(raceFighters, count);
                    }
                }
            }
            // "Sector  : 24989 in Klingons Space." - a race's own space, announced by "The Klingons are on the move!"
            // (Maniac's alien-hunt script marks these for the corp; observed 2026-11-27: a HoloShip died entering one).
            bool raceSpace = RaceSpaceHeader.IsMatch(lines[index].Text);
            if (mined || guarded || raceSpace)
            {
                // The most lasting reason wins; a later display of the same sector replaces an earlier one.
                hostile[sector] = raceSpace
                    ? new HostileTerritoryEvidence(sector, AvoidKind.RaceSpace, raceFighters)
                    : mined
                        ? new HostileTerritoryEvidence(sector, AvoidKind.Mines, raceFighters)
                        : new HostileTerritoryEvidence(sector, AvoidKind.RaceFighters, raceFighters);
            }
        }
        return hostile.Values.ToArray();
    }

    // "B" shows "Your Interdictor generator is now ON|OFF" then "Do you wish to change it? (Y/N)" (ls_Dock_Shopper's
    // ig_turn_it_on). A ship without one says "is not equipped with an Interdictor Generator!". User guidance
    // (2026-11-26): switch it on to hunt and off when not using it.
    private static readonly Regex InterdictorStateLine = new(
        @"Your Interdictor generator is now (?<state>ON|OFF)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<bool?> SetInterdictorAsync(string agentId, bool on, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Setting the Interdictor Generator");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool? before = null;
        bool changed = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Interdictor Generator",
            "B",
            false,
            [
                new(new Regex(@"Do you wish to change it\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    Match? state = (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= startedAt)
                        .Select(line => InterdictorStateLine.Match(line.Text))
                        .LastOrDefault(match => match.Success);
                    before = state is null ? null : string.Equals(state.Groups["state"].Value, "ON", StringComparison.OrdinalIgnoreCase);
                    changed = before is { } current && current != on;
                    return changed ? "Y" : "N";
                }),
                // Not the interdictor menu after all (a beam prompt) or a confirmation it should not answer yes to.
                new(new Regex(@"Beam to what sector\?", RegexOptions.IgnoreCase), (_, _) => "Q"),
                new(new Regex(@"ARE YOU SURE CAPTAIN", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Interdictor] want={(on ? "ON" : "OFF")} before={before} changed={changed}: {string.Join(" / ", lines.TakeLast(8))}\n");
        if (lines.Any(line => line.Contains("not equipped with an Interdictor", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        Match? after = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => InterdictorStateLine.Match(line.Text))
            .LastOrDefault(match => match.Success);
        // The state line comes before the question; after a "Y" the generator is the opposite of what it showed.
        return before is { } known
            ? (changed ? !known : known)
            : after is null ? null : string.Equals(after.Groups["state"].Value, "ON", StringComparison.OrdinalIgnoreCase);
    }

    // Computer V with sector 0 clears every avoid (TWX scripts send "cv0*yyq"); the caller re-adds the ones still
    // dangerous. Used when a previously avoided sector scans safe (user report, 2026-11-25).
    public async Task<IReadOnlyList<string>> ClearAvoidedSectorsAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await KeyTiming.WithinAsync(isAtCommandPrompt, KeyTiming.PromptGrace, cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Clearing avoided sectors");
        bool computerOpened = false;
        bool computerQuitSent = false;
        bool zeroSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Clear avoids",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!computerOpened)
                    {
                        computerOpened = true;
                        return "V";
                    }
                    // Leave once the answer is in, and only once: a reprint (a corp radio message mid-dialog, observed
                    // 2026-11-28 19:36) used to use up the quit and leave the HoloShip idle at the Computer prompt; a
                    // second Q would reach the main Command prompt (Quit).
                    if (zeroSent && !computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: 8),
                // "Which sector do you want to avoid? [0 clears voids]" comes first: its "clears" once matched the Y/N
                // step below, so Y went to the sector question and the dialog hung (observed 2026-11-28 after every
                // login; the stray Y then landed in the reconnect's name prompt and mangled the login).
                new(new Regex(@"Which sector do you want to avoid|clears voids", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (zeroSent)
                    {
                        return PlanetDialogSkip;
                    }
                    zeroSent = true;
                    return "0";
                }, AppendEnter: true, MaxUses: 4),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|clear|sure", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            // Done only once the Computer was opened, as with the silence setting: a Command prompt reprinted by a toll flood
            // before the Computer menu must not end the visit.
            prompt => computerOpened && IsMainCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] cleared all: {string.Join(" / ", lines.TakeLast(10))}\n");
        return lines;
    }

    /// <summary>
    /// One Computer visit that avoids several sectors: V and a sector for each, then Q. The Computer prompt comes back
    /// after each answer, and the next V goes only then.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetAvoidSectorsAsync(
        string agentId,
        IReadOnlyList<int> sectors,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        int[] pending = sectors.Where(sector => sector > 0).Distinct().ToArray();
        if (pending.Length == 0)
        {
            return [];
        }
        if (pending.Length == 1)
        {
            return await SetAvoidSectorAsync(agentId, pending[0], cancellationToken).ConfigureAwait(false);
        }

        EnsureAtCommandPromptFor("Setting avoided sectors");
        int asked = 0;      // V sent this many times
        int answered = 0;   // sector numbers sent
        bool computerQuitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Avoid sectors",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    // A reprint before the sector question was answered asks for nothing new.
                    if (asked > answered)
                    {
                        return PlanetDialogSkip;
                    }
                    if (asked < pending.Length)
                    {
                        asked++;
                        return "V";
                    }
                    if (!computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: pending.Length * 3 + 6),
                new(new Regex(@"Which sector do you want to avoid", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (answered >= asked)
                    {
                        return PlanetDialogSkip;
                    }
                    return pending[answered++].ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: pending.Length * 2 + 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] {answered}/{pending.Length} sectors: {string.Join(" / ", lines.TakeLast(6))}" + "\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> SetAvoidSectorAsync(
        string agentId,
        int sector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (sector < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sector));
        }

        EnsureAtCommandPromptFor("Setting an avoided sector");
        bool avoidSent = false;
        bool computerOpened = false;
        bool computerQuitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Avoid sector",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!computerOpened)
                    {
                        computerOpened = true;
                        return "V";
                    }
                    // Leave once the answer is in, and only once: a reprint (a corp radio message mid-dialog, observed
                    // 2026-11-28 19:36) used to use up the quit and leave the HoloShip idle at the Computer prompt; a
                    // second Q would reach the main Command prompt (Quit).
                    if (avoidSent && !computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: 8),
                new(new Regex(@"avoid|sector", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (avoidSent)
                    {
                        return PlanetDialogSkip;
                    }
                    avoidSent = true;
                    return sector.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] sector {sector}: {string.Join(" / ", lines.TakeLast(8))}\n");
        return lines;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>>> HoloScanAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Holographic scan");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Holo scan",
            "S",
            false,
            [
                // Game X: "Select (H)olo Scan or (D)ensity Scan or (Q)uit? [D]" — "Holo" alone never matched "(H)olo",
                // so every scan backed out with Q (observed in every debug log since 2026-11-16).
                new(new Regex(@"\(H\)olo|Holo-?Scan or", RegexOptions.IgnoreCase), (_, _) => "H", MaxUses: 1),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] texts = result.Lines.Select(line => line.Text).ToArray();
        var bySector = new Dictionary<int, IReadOnlyList<SectorAlien>>();
        for (int index = 0; index < texts.Length; index++)
        {
            Match header = SectorHeaderLine.Match(texts[index].Trim());
            if (header.Success)
            {
                int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
                bySector[sector] = ParseSectorAliensFrom(texts, index + 1);
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Holo] {bySector.Count} sector(s): " + string.Join("; ", bySector.Select(entry =>
                $"{entry.Key}={string.Join(",", entry.Value.Select(alien => $"{alien.Race} {alien.Name} {alien.Fighters}"))}")) + "\n");
        return bySector;
    }

    /// <summary>
    /// A lone hunter's fighter surround (rin-surround.ts: "m{exit}* ... fZ{n}*zc o* &lt; ..." for each exit but StarDock and
    /// 1-10). Done one verified step at a time rather than as one burst: a move that meets fighters, a one-way warp, or a
    /// threat next door stops it with the ship where the game left it.
    /// </summary>
    public async Task<FighterSurroundResult> SurroundSectorAsync(
        string agentId,
        int sector,
        int fightersPerExit,
        int ourFighters,
        IReadOnlyCollection<int> excludedSectors,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (fightersPerExit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fightersPerExit));
        }
        EnsureAtCommandPromptFor("A fighter surround");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("A fighter surround requires MTC action approval.");
        }
        // The warps come from this sector's own display, read before the holo scan prints its neighbours' headers.
        SectorAlienScan here = ReadSectorAliens(agentId);
        if (here.Sector != sector || here.Warps.Count == 0 || LatestCommandSector() != sector)
        {
            return FighterSurroundResult.Refused($"no fresh display of sector {sector} with its warps");
        }
        IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> holo = await HoloScanAsync(agentId, cancellationToken).ConfigureAwait(false);
        FighterSurroundPlan plan = FighterSurround.PlanExits(sector, here.Warps, holo, ourFighters, excludedSectors);
        if (plan.Threat is { } threat)
        {
            return FighterSurroundResult.Refused(
                $"{threat.Race} {threat.Name} with {threat.Fighters:N0} fighters next door in sector {plan.ThreatSector}");
        }
        if (plan.Exits.Count == 0)
        {
            return FighterSurroundResult.Refused("no exit to cover");
        }

        var covered = new List<int>();
        var lines = new List<string>();
        string? stopped = null;
        int carried = ourFighters;
        foreach (int exit in plan.Exits)
        {
            if (carried - fightersPerExit < 1)
            {
                stopped = "fighters ran low";
                break;
            }
            await MoveToSectorAsync(exit, cancellationToken).ConfigureAwait(false);
            if (LatestCommandSector() != exit)
            {
                stopped = $"the move to {exit} ended in sector {LatestCommandSector()?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}";
                break;
            }
            SectorAlienScan there = ReadSectorAliens(agentId);
            if (there.Sector == exit && there.Aliens.FirstOrDefault(alien => FighterSurround.IsThreat(alien, carried)) is { } arrived)
            {
                stopped = $"{arrived.Race} {arrived.Name} ({arrived.Fighters:N0} fighters) arrived in {exit}";
            }
            else if (there.Sector == exit && there.Warps.Count > 0 && !there.Warps.Contains(sector))
            {
                stopped = $"sector {exit} has no warp back to {sector}";
            }
            else
            {
                bool quantityAnswered = false;
                PlanetDialogResult drop = await RunPlanetDialogAsync(
                    "Surround fighter drop",
                    "F",
                    false,
                    [
                        new(new Regex(@"How many fighters do you want defending this sector", RegexOptions.IgnoreCase),
                            (_, _) =>
                            {
                                quantityAnswered = true;
                                return fightersPerExit.ToString(CultureInfo.InvariantCulture);
                            },
                            AppendEnter: true,
                            FromServerLine: true),
                        new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                        // Offensive fighters attack whatever enters: the prey's way out.
                        new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase), (_, _) => "O", FromServerLine: true)
                    ],
                    IsCommandPromptText,
                    cancellationToken).ConfigureAwait(false);
                string[] dropLines = drop.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
                lines.AddRange(dropLines);
                if (quantityAnswered && !FighterSurround.DeploymentRefused(dropLines))
                {
                    covered.Add(exit);
                    carried -= fightersPerExit;
                }
            }
            if (LatestCommandSector() == exit)
            {
                await MoveToSectorAsync(sector, cancellationToken).ConfigureAwait(false);
                if (LatestCommandSector() != sector)
                {
                    stopped = (stopped is null ? string.Empty : stopped + "; ") + $"could not return to {sector} from {exit}";
                    break;
                }
            }
            if (stopped is not null)
            {
                break;
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Surround] sector {sector}: {covered.Count}/{plan.Exits.Count} exits covered ({string.Join(",", covered)}) with {fightersPerExit} each" +
            $"{(stopped is null ? string.Empty : $"; stopped: {stopped}")}.\n");
        return new FighterSurroundResult(covered, stopped, lines);
    }

    /// <summary>The sector in the newest Command prompt ("Command [TL=..]:[1234]"), or null when none shows one.</summary>
    private int? LatestCommandSector() =>
        GetRecentPromptObservations()
            .OrderByDescending(prompt => prompt.Timestamp)
            .Select(prompt => CommandSectorPrompt.Match(prompt.Text))
            .FirstOrDefault(match => match.Success) is { } match &&
        int.TryParse(match.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int current)
            ? current
            : null;

    private static List<SectorAlien> ParseSectorAliensFrom(string[] texts, int first)
    {
        var aliens = new List<SectorAlien>();
        string? label = null;
        for (int index = first; index < texts.Length; index++)
        {
            string raw = texts[index];
            string text = raw.Trim();
            if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Command [", StringComparison.OrdinalIgnoreCase) ||
                SectorHeaderLine.IsMatch(text))
            {
                break;
            }
            Match pilot = SectorPilotLine.Match(text);
            if (!pilot.Success)
            {
                int colon = text.IndexOf(':');
                if (colon > 0 && !text.StartsWith("in ", StringComparison.Ordinal))
                {
                    label = text[..colon].Trim();
                }
                continue;
            }
            if (pilot.Groups["label"].Success)
            {
                label = pilot.Groups["label"].Value.Trim();
            }
            else if (!raw.StartsWith("   ", StringComparison.Ordinal))
            {
                label = null;
            }
            if (label is null || NonAlienSectorLabels.Contains(label))
            {
                continue;
            }
            string pilotText = pilot.Groups["pilot"].Value.Trim();
            string rank = PilotRanks.FirstOrDefault(candidate =>
                pilotText.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            string name = rank.Length > 0 ? pilotText[rank.Length..].Trim() : pilotText;
            name = Regex.Replace(name, @"\s*\[\d+\]$", string.Empty);
            string? shipType = index + 1 < texts.Length &&
                AlienShipTypeLine.Match(texts[index + 1]) is { Success: true } typeMatch
                    ? typeMatch.Groups["type"].Value.Trim()
                    : null;
            aliens.Add(new SectorAlien(label, rank, name, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, shipType));
        }
        return aliens;
    }

    public SectorAlienScan ReadSectorAliens(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-2);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        // Shots are reported even when no sector display is recent (observed: a Breen warped in during a long CIM
        // refresh and fired 33 waves while the scan, finding no sector header, reported nothing at all).
        DateTimeOffset? warningAt = lines
            .Where(line => line.Text.Contains("powering up weapons", StringComparison.OrdinalIgnoreCase) ||
                           line.Text.Contains("launches a wave of fighters at", StringComparison.OrdinalIgnoreCase) ||
                           line.Text.Contains("Shipboard Computers", StringComparison.OrdinalIgnoreCase) &&
                           line.Text.Contains(" destroyed ", StringComparison.OrdinalIgnoreCase))
            .Select(line => (DateTimeOffset?)line.Timestamp)
            .LastOrDefault();
        int start = Array.FindLastIndex(lines, line => SectorHeaderLine.IsMatch(line.Text.Trim()));
        if (start < 0)
        {
            return new SectorAlienScan(null, false, DateTimeOffset.MinValue, []) { WeaponsWarningAt = warningAt };
        }

        // A game-forced retreat after the last display ("You fled from Breen Loshu Shuathoj to sector 8343") makes that
        // display stale: report the new sector with no alien knowledge, so the flee reflex does not "escape" into the
        // sector the ship is already in (observed: "You are already in that sector!" while the Breen followed and fired).
        int fledIndex = Array.FindLastIndex(lines, line => FledToSectorLine.IsMatch(line.Text));
        if (fledIndex > start &&
            FledToSectorLine.Match(lines[fledIndex].Text) is { Success: true } fled &&
            int.TryParse(fled.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int fledTo))
        {
            return new SectorAlienScan(fledTo, false, lines[fledIndex].Timestamp, []) { WeaponsWarningAt = warningAt };
        }

        Match header = SectorHeaderLine.Match(lines[start].Text.Trim());
        int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
        bool federation = header.Groups["region"].Value.Contains("Federation", StringComparison.OrdinalIgnoreCase);
        var aliens = new List<SectorAlien>();
        var rivals = new List<SectorRival>();
        string? label = null;
        for (int index = start + 1; index < lines.Length; index++)
        {
            string raw = lines[index].Text;
            string text = raw.Trim();
            if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Command [", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            Match pilot = SectorPilotLine.Match(text);
            if (!pilot.Success)
            {
                // A labelled line of another kind (Ports, Planets, ...) ends the previous label's continuation.
                int colon = text.IndexOf(':');
                if (colon > 0 && !text.StartsWith("in ", StringComparison.Ordinal))
                {
                    label = text[..colon].Trim();
                }
                continue;
            }
            if (pilot.Groups["label"].Success)
            {
                label = pilot.Groups["label"].Value.Trim();
            }
            else if (!raw.StartsWith("   ", StringComparison.Ordinal))
            {
                label = null;
            }
            if (string.Equals(label, "Traders", StringComparison.OrdinalIgnoreCase))
            {
                string traderText = pilot.Groups["pilot"].Value.Trim();
                int? corpTag = Regex.Match(traderText, @"\[(?<n>\d+)\]\s*$") is { Success: true } tag
                    ? ParseCombatNumber(tag.Groups["n"].Value)
                    : null;
                string traderName = Regex.Replace(traderText, @"\s*\[\d+\]\s*$", string.Empty);
                string? traderShip = index + 1 < lines.Length &&
                    AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } traderShipMatch
                        ? traderShipMatch.Groups["type"].Value.Trim()
                        : null;
                rivals.Add(new SectorRival(traderName, corpTag, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, traderShip));
                continue;
            }
            if (label is null || NonAlienSectorLabels.Contains(label))
            {
                continue;
            }
            string pilotText = pilot.Groups["pilot"].Value.Trim();
            string rank = PilotRanks.FirstOrDefault(candidate =>
                pilotText.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            string name = rank.Length > 0 ? pilotText[rank.Length..].Trim() : pilotText;
            name = Regex.Replace(name, @"\s*\[\d+\]$", string.Empty);
            string? shipType = index + 1 < lines.Length &&
                AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } typeMatch
                    ? typeMatch.Groups["type"].Value.Trim()
                    : null;
            aliens.Add(new SectorAlien(label, rank, name, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, shipType));
        }

        int[] warps = lines.Skip(start + 1)
            .Select(line => line.Text.Trim())
            .FirstOrDefault(text => text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase)) is { } warpText
                ? Regex.Matches(warpText[(warpText.IndexOf(':') + 1)..], @"\d+")
                    .Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture))
                    .ToArray()
                : [];
        SectorRivalGuard? rivalGuard = null;
        var planetNames = new List<string>();
        var shieldedPlanets = new List<string>();
        bool inPlanetList = false;
        foreach (MtcServerPrompt displayLine in lines.Skip(start + 1))
        {
            string shown = displayLine.Text;
            if (shown.TrimStart().StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                shown.TrimStart().StartsWith("Command [", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (RivalFightersLine.Match(shown) is { Success: true } guard &&
                FighterAssault.IsRivalGuardOwner(guard.Groups["who"].Value))
            {
                rivalGuard = new SectorRivalGuard(
                    ParseCombatNumber(guard.Groups["n"].Value) ?? 0,
                    Regex.Replace(guard.Groups["who"].Value, @"^\s*belong(?:s)? to\s+", string.Empty, RegexOptions.IgnoreCase).Trim(),
                    guard.Groups["mode"].Success ? guard.Groups["mode"].Value.Trim() : null);
            }
            if (shown.TrimStart().StartsWith("Planets", StringComparison.OrdinalIgnoreCase))
            {
                inPlanetList = true;
            }
            else if (!shown.StartsWith(' '))
            {
                inPlanetList = false;
            }
            if (inPlanetList && SectorPlanetLine.Parse(shown) is { } planetEntry)
            {
                planetNames.Add(planetEntry.Name);
                if (planetEntry.Shielded)
                {
                    shieldedPlanets.Add(planetEntry.Name);
                }
            }
        }
        return new SectorAlienScan(sector, federation, lines[start].Timestamp, aliens)
        {
            RivalGuard = rivalGuard,
            PlanetNames = planetNames,
            ShieldedPlanetNames = shieldedPlanets,
            Warps = warps,
            Rivals = rivals,
            WeaponsWarningAt = warningAt
        };
    }

    public Task<CombatRoundResult> AttackAlienAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default,
        string? targetName = null,
        int? expectedEnemyFighters = null) =>
        AttackOfferedShipAsync(agentId, fighters, cancellationToken, targetName, expectedEnemyFighters, accepts: null);

    public Task<CombatRoundResult> AttackUnmannedAsync(string agentId, string owner, string hull, int fighters, CancellationToken cancellationToken = default) =>
        AttackOfferedShipAsync(agentId, fighters, cancellationToken, targetName: null, expectedEnemyFighters: null,
            accepts: offer => LLMSurvivingProxyAgent.Core.FurbTarget.Matches(offer, owner, hull));

    private async Task<CombatRoundResult> AttackOfferedShipAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken,
        string? targetName,
        int? expectedEnemyFighters,
        Func<string, bool>? accepts)
    {
        ValidateAgentId(agentId);
        if (fighters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fighters));
        }

        bool AtCombatPrompt()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MtcServerPrompt? latest = GetRecentPromptObservations()
                .Where(prompt => prompt.Timestamp <= now && !prompt.IsPresenceHeartbeat)
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            return latest is not null &&
                   TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latest.Text, out string latestSurface) &&
                   latestSurface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase);
        }
        // The prompt may be a moment behind: the attack on Gul'Poklok's Galor, worn down to 21,357 fighters for 29,956 of ours, was refused
        // 0.1 s after a line of corp radio went out (corp-b, 2026-12-27 00:52:43).
        for (int waited = 0; waited < 50 && !AtCombatPrompt() && !isAtCommandPrompt(); waited++)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        bool fromCombatPrompt = AtCombatPrompt();
        if (!fromCombatPrompt)
        {
            EnsureAtCommandPromptFor("Attacking an alien");
        }

        int sent = 0;
        int? maximumWave = null;
        bool waveSent = false;
        bool attackedAlien = false;
        int? theirsAtPrompt = null;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Alien attack",
            "A",
            false,
            [
                new(CombatWavePrompt,
                    (match, _) =>
                    {
                        maximumWave = ParseCombatNumber(match.Groups["max"].Value);
                        sent = Math.Clamp(
                            CombatWaveSizing.ScaleToShownFighters(fighters, expectedEnemyFighters, theirsAtPrompt),
                            0, maximumWave ?? fighters);
                        if (targetName is { Length: > 0 } && theirsAtPrompt == 0)
                        {
                            // The target has spent every fighter (observed "Attack Dafo Xuoqez's Scout (55,000-0)"):
                            // only its force-shield remains, so probe instead of obliterating it.
                            sent = Math.Min(sent, ZeroFighterProbe);
                        }
                        waveSent = true;
                        return sent.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true),
                // The server draws the combat prompt in pieces ("Choose your action, Captain : (" then the full line);
                // the A this dialog sent answers it, so a redraw seen before the wave prompt is skipped.
                new(new Regex(@"Choose your action, Captain", RegexOptions.IgnoreCase),
                    (_, _) => waveSent ? null : PlanetDialogSkip,
                    MaxUses: 3),
                // From the Command prompt the game offers each ship in turn; only an alien target is accepted.
                new(AttackTargetPrompt,
                    (match, _) =>
                    {
                        // A named target (an alien pilot read from the sector display) is matched by name only.
                        // Titles we do not know ("Merchant Prince Montor") stay in the parsed name while the prompt
                        // says "Attack Montor's Ruby Dagger": fall back to the name's last word.
                        bool alien = accepts is not null ? accepts(match.Value) : targetName is { Length: > 0 }
                            ? match.Value.Contains(targetName + "'s", StringComparison.OrdinalIgnoreCase) ||
                              match.Value.Contains(targetName.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1] + "'s", StringComparison.OrdinalIgnoreCase)
                            : match.Value.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase) ||
                              match.Value.Contains("Alien", StringComparison.OrdinalIgnoreCase);
                        attackedAlien |= alien;
                        if (alien && AttackOddsPattern.Match(match.Value) is { Success: true } odds)
                        {
                            theirsAtPrompt = ParseCombatNumber(odds.Groups["theirs"].Value);
                        }
                        return alien ? "Y" : "N";
                    },
                    MaxUses: 10)
            ],
            prompt =>
                waveSent &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
                (surface.Equals("Command", StringComparison.OrdinalIgnoreCase) ||
                 surface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase)) ||
                !waveSent && !fromCombatPrompt && IsCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);

        if (!waveSent)
        {
            throw new InvalidOperationException(
                attackedAlien ? "The attack ended before a wave could be sent." : "No alien target was offered; nothing was attacked.");
        }

        string[] lines = result.Lines.Select(line => line.Text).ToArray();
        int? Find(Regex regex, string group) =>
            lines.Select(text => regex.Match(text)).Where(match => match.Success)
                .Select(match => ParseCombatNumber(match.Groups[group].Value)).LastOrDefault();
        // Game X reports a kill in two parts ("For attacking this slimeball ... +2659 alignment" then "For defeating
        // this villain ... +1031"), so experience and alignment are summed over the round.
        int alignmentChange = lines.Select(text => CombatAlignmentLine.Match(text)).Where(match => match.Success)
            .Sum(match => (ParseCombatNumber(match.Groups["n"].Value) ?? 0) * (match.Groups["dir"].Value == "up" ? 1 : -1));
        int experienceGained = lines.Select(text => CombatExperienceLine.Match(text)).Where(match => match.Success)
            .Sum(match => ParseCombatNumber(match.Groups["exp"].Value) ?? 0);
        int loot = (Find(CombatBountyLine, "credits") ?? 0) + (Find(CombatLootLine, "credits") ?? 0);
        bool stillInCombat =
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(result.FinalPrompt.Text, out string finalSurface) &&
            finalSurface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase);
        var round = new CombatRoundResult(
            Find(CombatShieldLine, "pct"),
            sent,
            maximumWave,
            Find(CombatLostLine, "lost"),
            Find(CombatLostLine, "left"),
            Find(CombatKilledLine, "killed"),
            Find(CombatKilledLine, "left") ?? (theirsAtPrompt == 0 ? 0 : null),
            loot,
            experienceGained,
            alignmentChange,
            LLMSurvivingProxyAgent.Core.CombatText.TargetWarpedOut(lines, targetName),
            LLMSurvivingProxyAgent.Core.CombatText.EnemyDestroyed(lines),
            LLMSurvivingProxyAgent.Core.CombatText.Captured(lines),
            stillInCombat,
            lines.Select(text => text.Trim()).Where(text => text.Length > 0).TakeLast(30).ToArray());
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Combat] sent={sent} max={maximumWave} shields={round.ShieldPercentBefore}% lost={round.FightersLost} killed={round.EnemyFightersKilled} left={round.EnemyFightersRemaining} bounty={round.BountyCredits} exp={round.ExperienceGained} align={round.AlignmentChange} warped={round.EnemyWarpedOut} destroyed={round.EnemyDestroyed} captured={round.Captured} inCombat={stillInCombat}.\n");
        return round;
    }
}
