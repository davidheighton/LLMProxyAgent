using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Other corporations' ships (<see cref="RivalDoctrine"/>): a player's ship in our sector is a rival unless it is ours or
/// carries our corporation's tag. The CEO's posture decides whether a fight is allowed; the fight itself is the alien fight
/// loop with kill-sized waves (a player's ship cannot be captured). Planets and fighter-held sectors of a rival are not
/// attacked yet.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan RivalRetryAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProvocationLasts = TimeSpan.FromMinutes(10);
    private static readonly Regex ShotAtUsLine = new(
        @"\b(?:attacks?|fires? on|launches a wave of fighters at|opens fire|destroyed)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<string, DateTimeOffset> _rivalAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _rivalProvokedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The players' ships in a sector display that belong to no one of ours.</summary>
    public static IReadOnlyList<SectorRival> RivalShips(
        IEnumerable<SectorRival> traders, string? ownName, int? ownCorp, IEnumerable<string> mateNames)
    {
        var mates = new HashSet<string>(mateNames.Where(name => name.Length > 0), StringComparer.OrdinalIgnoreCase);
        return traders
            .Where(trader =>
                !(ownCorp is { } corp && trader.CorpNumber == corp) &&
                !NamesMatch(trader.Name, ownName) &&
                !mates.Any(mate => NamesMatch(trader.Name, mate)))
            .ToArray();
    }

    // The display shows "Captain Zed" where the player's own name is "Zed": either contains the other.
    private static bool NamesMatch(string shown, string? known) =>
        !string.IsNullOrWhiteSpace(known) &&
        (shown.Contains(known.Trim(), StringComparison.OrdinalIgnoreCase) || known.Contains(shown.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The weakest rival the posture allows us to fight now; null when none qualifies.</summary>
    public static SectorRival? ChooseRival(
        RivalPosture posture, IEnumerable<SectorRival> rivals, long ourFighters, Func<SectorRival, bool> provoked,
        Func<SectorRival, bool> oddsAcceptable) =>
        rivals
            .Where(rival => RivalDoctrine.MayEngage(posture, RivalTargetKind.Ship, ourFighters, rival.Fighters, provoked(rival)) &&
                            oddsAcceptable(rival))
            .OrderBy(rival => rival.Fighters)
            .FirstOrDefault();

    /// <summary>Remembers which rivals fired on us lately: the server's text names the attacker.</summary>
    private void NoteRivalProvocation(string currentAgentId, IAutonomousCombatOperations combat, IReadOnlyList<SectorRival> rivals)
    {
        if (rivals.Count == 0)
        {
            return;
        }
        DateTimeOffset since = DateTimeOffset.UtcNow - ProvocationLasts;
        foreach ((DateTimeOffset at, string text) in combat.ReadRecentServerLines(currentAgentId).Where(line => line.At >= since))
        {
            if (!ShotAtUsLine.IsMatch(text))
            {
                continue;
            }
            foreach (SectorRival rival in rivals)
            {
                if (rival.Name.Length > 2 && text.Contains(rival.Name, StringComparison.OrdinalIgnoreCase))
                {
                    _rivalProvokedAt[rival.Name] = at;
                }
            }
        }
    }

    private bool RivalProvoked(SectorRival rival) =>
        _rivalProvokedAt.TryGetValue(rival.Name, out DateTimeOffset at) && DateTimeOffset.UtcNow - at < ProvocationLasts;

    /// <summary>
    /// At a Command prompt with a rival's ship in the sector: fights it when the CEO's posture allows and the odds are
    /// there. Only a combat role fights; traders and colonizers carry cargo and stay out of it.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryEngageRivalAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        IAutonomousCombatOperations combat,
        GameSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (!IsCommandPromptEligible(situation) ||
            sector <= LastSolFedSpaceSector ||
            FightRole is RoleEarner or RoleColonizer ||
            snapshot.Ship?.Fighters is not { } shipFighters)
        {
            return null;
        }
        SectorAlienScan scan = WithoutBeaten(combat.ReadSectorAliens(currentAgentId), _beatenAliens);
        if (scan.Sector == sector && DateTimeOffset.UtcNow - scan.SeenAt <= TimeSpan.FromSeconds(90))
        {
            await NoteRivalSiteAsync(currentAgentId, scan, cancellationToken).ConfigureAwait(false);
        }
        if (scan.Sector != sector || scan.FederationSpace || scan.Rivals.Count == 0 ||
            DateTimeOffset.UtcNow - scan.SeenAt > TimeSpan.FromSeconds(90))
        {
            return await TryWarOnRivalAsync(currentAgentId, sessionState, situation, sector, combat, snapshot, scan, cancellationToken)
                .ConfigureAwait(false);
        }
        IReadOnlyList<SectorRival> rivals = RivalShips(
            scan.Rivals, _team.OwnTraderName, _team.CorpNumber, _team.TraderNames.Values);
        NoteRivalProvocation(currentAgentId, combat, rivals);
        int usable = Math.Max(0, shipFighters - CombatFighterReserve);
        SectorRival? target = ChooseRival(
            _team.RivalPosture,
            // A truce covers their ships too, but not one that fires on us.
            rivals.Where(rival => (!AtTruce(rival.CorpNumber) || RivalProvoked(rival)) &&
                                   (!_rivalAttempts.TryGetValue(rival.Name, out DateTimeOffset retryAt) || DateTimeOffset.UtcNow >= retryAt)),
            usable,
            RivalProvoked,
            rival => HuntOddsAcceptable(shipFighters, rival.Fighters, LossPerKillAgainst(currentAgentId, rival.ShipType)));
        if (target is null)
        {
            return await TryWarOnRivalAsync(currentAgentId, sessionState, situation, sector, combat, snapshot, scan, cancellationToken)
                .ConfigureAwait(false);
        }
        _rivalAttempts[target.Name] = DateTimeOffset.UtcNow + RivalRetryAfter;
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        string why = RivalProvoked(target) ? "it fired on us" : "the CEO's posture allows it";
        statusStore?.SetActivity(currentAgentId,
            $"Rival {_team.RivalPosture.ToString().ToLowerInvariant()}: attacking {target.Name} ({target.ShipType ?? "ship"}, " +
            $"{target.Fighters:N0} fighters) in sector {sector}; {why}", situation);
        await JournalCombatAsync(currentAgentId,
            $"Engaging rival {target.Name} [{target.CorpNumber?.ToString(CultureInfo.InvariantCulture) ?? "no corp"}] " +
            $"({target.ShipType ?? "unknown ship"}, {target.Fighters:N0} fighters) in sector {sector}: {why}; " +
            $"posture {_team.RivalPosture.ToString().ToLowerInvariant()}, our fighters {shipFighters:N0}.", cancellationToken).ConfigureAwait(false);
        try
        {
            await ResolveCombatAsync(
                currentAgentId, sessionState, sector, TimeSpan.Zero, cancellationToken,
                new CombatEncounterState(shipFighters, target.Fighters, target.Name, target.ShipType, true),
                target.Name, rival: true).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(teamId))
            {
                await PostTeamAsync(currentAgentId, "rival-fight",
                    $"{sector}|{target.Name}|{target.CorpNumber}|{target.ShipType}|{target.Fighters}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Attack on rival {Target} failed for agent {AgentId}.", target.Name, currentAgentId);
        }
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    // ------------------------------------------------------------------------------------------------------------
    // War: a rival's planets and the fighters that hold its sectors. Built from the script archive (the macro guide's
    // lawnmower "m <sector> z a <n>" and ls-invader's land-and-attack burst); the prompts a hostile planet shows are to be
    // confirmed and refined in play. Only the war posture goes here, and only with a big, healthy fleet ship.
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Fighters a ship must be able to commit before it goes after a planet: a planet's own defenders are unknown until landing.</summary>
    public const int PlanetAssaultMinimumFighters = 20_000;

    private static readonly TimeSpan SiteIntelLasts = TimeSpan.FromHours(24);
    private static readonly TimeSpan PlanetRetryAfter = TimeSpan.FromMinutes(45);

    /// <summary>What we know of a sector where a rival has planets or fighters.</summary>
    public sealed record RivalSite(
        int Sector, int GuardFighters, string? GuardOwner, IReadOnlyList<string> Planets, IReadOnlyList<int> Warps, DateTimeOffset SeenAt);

    private readonly Dictionary<int, RivalSite> _rivalSites = [];
    private readonly Dictionary<string, DateTimeOffset> _planetAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, DateTimeOffset> _siteSharedAt = [];
    private DateTimeOffset _nextWarStepAt;

    // The Planet Scanner (Hardware Emporium F) shows a planet's defenses before landing; a planet assault needs it, and every
    // planet role gains from it (user, 2026-12-20: colonizers, the CEO and yard roles too). The game has no ship-info field
    // for it in our snapshot, so a purchase that went through, or an "already installed" answer, is remembered per ship.
    public const long PlanetScannerBuyMinimumCredits = 150_000;
    public const long PlanetScannerWarMinimumCredits = 50_000;
    private string? _planetScannerShip;
    private string? _planetScannerUnsupportedShip;
    private DateTimeOffset _planetScannerBlockedUntil;

    private static string ShipKey(GameSnapshot snapshot) => $"{snapshot.Ship?.ShipType}|{snapshot.Ship?.Name}";

    private bool PlanetScannerAboard(GameSnapshot snapshot) =>
        string.Equals(_planetScannerShip, ShipKey(snapshot), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a refusal or confirmation from the Hardware Emporium means this ship is settled (has it, or cannot carry it).</summary>
    public static bool PlanetScannerSettled(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("bought", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("installed", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("already", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("don't need", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("can't carry", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("cannot carry", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the Emporium said this hull cannot carry a Planet Scanner: settled, but there is none aboard.</summary>
    public static bool PlanetScannerUnsupported(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("can't carry", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("cannot carry", StringComparison.OrdinalIgnoreCase));

    private bool PlanetScannerCannotFit(GameSnapshot snapshot) =>
        string.Equals(_planetScannerUnsupportedShip, ShipKey(snapshot), StringComparison.OrdinalIgnoreCase);

    /// <summary>At StarDock: buys the Planet Scanner for a ship that lacks it, once the ship can spare the credits.</summary>
    private async Task<AutonomousTestActionResult?> TryBuyPlanetScannerAsync(
        string currentAgentId,
        GameSituationReport situation,
        int sector,
        int dock,
        GameSnapshot snapshot,
        long credits,
        IAutonomousPlanetOperations shipyard,
        CancellationToken cancellationToken)
    {
        bool warShip = _team.RivalPosture != RivalPosture.Defensive && FightRole is not (RoleEarner or RoleColonizer or RoleOps);
        if (string.IsNullOrWhiteSpace(teamId) || sector != dock || PlanetScannerAboard(snapshot) || PlanetScannerCannotFit(snapshot) ||
            GameplayRewardCalculator.IsEscapePod(snapshot) || DateTimeOffset.UtcNow < _planetScannerBlockedUntil ||
            snapshot.Ship?.Fighters is < OutfitMinimumFighters || snapshot.Shields is < OutfitMinimumShields ||
            // A hull order comes first: the scanner is bought from what is left.
            (MyShipOrder is not null && !warShip) ||
            credits < (warShip ? PlanetScannerWarMinimumCredits : PlanetScannerBuyMinimumCredits))
        {
            return null;
        }
        _planetScannerBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
        IReadOnlyList<string> reply = await shipyard.BuyEmporiumEquipmentAsync(currentAgentId, 'F', cancellationToken).ConfigureAwait(false);
        if (PlanetScannerUnsupported(reply))
        {
            _planetScannerUnsupportedShip = ShipKey(snapshot);
        }
        else if (PlanetScannerSettled(reply))
        {
            _planetScannerShip = ShipKey(snapshot);
        }
        return RecordPlanetStep(currentAgentId, situation, "Planet scanner bought", "BuyPlanetScanner",
            "Asked the Hardware Emporium for a Planet Scanner: " + string.Join(" | ", reply.TakeLast(3)));
    }

    private bool IsOurPlanetName(string name) =>
        name.StartsWith(CorpIdentity.PlanetWord + " ", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Farm", StringComparison.OrdinalIgnoreCase) ||
        _sharedFarmNames.Values.Any(farm => string.Equals(farm, name, StringComparison.OrdinalIgnoreCase)) ||
        _planetFarm.Roles.Values.Any(farm => string.Equals(farm, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The rival site a sector display shows, or null when it shows neither rival planets nor rival guard fighters.</summary>
    public static RivalSite? SiteFromScan(SectorAlienScan scan, Func<string, bool> isOurPlanet)
    {
        if (scan.Sector is not { } sector || scan.FederationSpace)
        {
            return null;
        }
        string[] planets = scan.PlanetNames.Where(name => !isOurPlanet(name)).ToArray();
        if (planets.Length == 0 && scan.RivalGuard is null)
        {
            return null;
        }
        return new RivalSite(sector, scan.RivalGuard?.Fighters ?? 0, scan.RivalGuard?.Owner, planets, scan.Warps, scan.SeenAt);
    }

    /// <summary>
    /// The scan without a guard that belongs to a corp mate. Before the corporation is founded a mate's fighter shows under its own name, and
    /// corp-c's 01 and 03 both reported 02's as a rival's site (2026-12-27 08:29, sector 17956).
    /// </summary>
    public static SectorAlienScan WithoutMatesGuard(SectorAlienScan scan, IEnumerable<string> mates) =>
        scan.RivalGuard?.Owner is { } owner && SectorOwners.IsFriendly(owner, mates.ToArray())
            ? scan with { RivalGuard = null }
            : scan;

    /// <summary>The bus form of a site: "sector|guard|owner|planet;planet|warp,warp".</summary>
    public static string EncodeSite(RivalSite site) => string.Join('|',
        site.Sector.ToString(CultureInfo.InvariantCulture),
        site.GuardFighters.ToString(CultureInfo.InvariantCulture),
        (site.GuardOwner ?? string.Empty).Replace('|', '/'),
        string.Join(';', site.Planets.Select(planet => planet.Replace('|', '/').Replace(';', ','))),
        string.Join(',', site.Warps));

    public static RivalSite? DecodeSite(string body, DateTimeOffset sentAt) =>
        body.Split('|') is [var sectorText, var guardText, var owner, var planetText, var warpText] &&
        int.TryParse(sectorText, NumberStyles.None, CultureInfo.InvariantCulture, out int sector) &&
        int.TryParse(guardText, NumberStyles.None, CultureInfo.InvariantCulture, out int guard)
            ? new RivalSite(sector, guard, owner.Length > 0 ? owner : null,
                planetText.Split(';', StringSplitOptions.RemoveEmptyEntries),
                warpText.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(warp => int.TryParse(warp, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0)
                    .Where(value => value > 0).ToArray(),
                sentAt)
            : null;

    /// <summary>
    /// The site worth taking now: a fresh one with planets whose guard fighters the war rule allows (the planet's own defense is
    /// unknown, so the fleet ship must also be able to commit <see cref="PlanetAssaultMinimumFighters"/>). Unguarded sites first,
    /// then the weakest guard.
    /// </summary>
    public static RivalSite? ChooseWarTarget(IEnumerable<RivalSite> sites, long usableFighters, DateTimeOffset now, IReadOnlySet<int> avoid) =>
        usableFighters < PlanetAssaultMinimumFighters
            ? null
            : sites
                .Where(site => site.Planets.Count > 0 && now - site.SeenAt < SiteIntelLasts && !avoid.Contains(site.Sector) &&
                               RivalDoctrine.MayEngage(RivalPosture.War, RivalTargetKind.FixedDefense, usableFighters,
                                   Math.Max(site.GuardFighters, 1), provoked: false))
                .OrderBy(site => site.GuardFighters)
                .ThenByDescending(site => site.Planets.Count)
                .FirstOrDefault();

    /// <summary>Notes and shares what the current sector shows of a rival's planets and fighters (any posture: intel is free).</summary>
    private async Task NoteRivalSiteAsync(string currentAgentId, SectorAlienScan scan, CancellationToken cancellationToken)
    {
        if (SiteFromScan(WithoutMatesGuard(scan, _team.TraderNames.Values), IsOurPlanetName) is not { } site)
        {
            return;
        }
        _rivalSites[site.Sector] = site;
        if (!string.IsNullOrWhiteSpace(teamId) &&
            (!_siteSharedAt.TryGetValue(site.Sector, out DateTimeOffset sharedAt) || DateTimeOffset.UtcNow - sharedAt > TimeSpan.FromMinutes(30)))
        {
            _siteSharedAt[site.Sector] = DateTimeOffset.UtcNow;
            await PostTeamAsync(currentAgentId, "rival-site", EncodeSite(site), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// War posture only: lands on a rival planet in the sector we are in, or heads for the best known rival site (clearing its
    /// guard fighters on arrival). One step per two minutes; a combat-role fleet ship only.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryWarOnRivalAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        IAutonomousCombatOperations combat,
        GameSnapshot snapshot,
        SectorAlienScan scan,
        CancellationToken cancellationToken)
    {
        if (_team.RivalPosture != RivalPosture.War ||
            DateTimeOffset.UtcNow < _nextWarStepAt ||
            !IsCommandPromptEligible(situation) ||
            FightRole is RoleEarner or RoleColonizer or RoleOps ||
            sessionState.Travel is not null ||
            snapshot.Ship?.Fighters is not { } shipFighters)
        {
            return null;
        }
        long usable = Math.Max(0, shipFighters - CombatFighterReserve);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // A planet assault needs the Planet Scanner, which shows a planet's defenses before landing: fetch it from StarDock first.
        if (!PlanetScannerAboard(snapshot) && usable >= PlanetAssaultMinimumFighters && _rivalSites.Values.Any(site => site.Planets.Count > 0))
        {
            // A hull that cannot carry one assaults no planet, and makes no trips for it.
            if (!PlanetScannerCannotFit(snapshot) && _lastKnownStarDockSector is { } stardock && sector != stardock)
            {
                _nextWarStepAt = now.AddMinutes(2);
                return await StartPlanetTravelAsync(currentAgentId, sessionState, situation, sector, stardock, "StarDock",
                    "War: fetching the Planet Scanner that a planet assault needs", cancellationToken).ConfigureAwait(false);
            }
            return null;
        }

        // In a site with rival planets and no rival guard left standing: land and fight.
        if (scan.Sector == sector && !_team.Truces.Values.Any(truce => truce.Status == TruceStatus.Agreed) && scan.RivalGuard is null && usable >= PlanetAssaultMinimumFighters)
        {
            string? planet = scan.PlanetNames.FirstOrDefault(name =>
                // The assault's odds count fighters only, not shields.
                !IsOurPlanetName(name) && !scan.ShieldedPlanetNames.Contains(name) && (!_planetAttempts.TryGetValue(name, out DateTimeOffset retry) || now >= retry));
            if (planet is not null)
            {
                _planetAttempts[planet] = now + PlanetRetryAfter;
                _nextWarStepAt = now.AddMinutes(2);
                statusStore?.SetActivity(currentAgentId, $"War: assaulting the planet {planet} in sector {sector} with {usable:N0} usable fighters", situation);
                try
                {
                    PlanetAssaultResult result = await combat.AssaultPlanetAsync(
                        currentAgentId, planet, (int)Math.Min(usable, int.MaxValue), RivalDoctrine.WarFixedDefenseMargin, cancellationToken)
                        .ConfigureAwait(false);
                    string summary =
                        $"Assaulted the planet {planet} in sector {sector}: " +
                        (result.Landed ? "landed" : result.Retreated ? "retreated" : "did not land") +
                        $"; sent {result.FightersSent:N0}, ours left {result.OurFightersLeft?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}, " +
                        $"theirs last seen {result.TheirFightersLast?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}. " +
                        string.Join(" / ", result.Lines.TakeLast(6));
                    await JournalCombatAsync(currentAgentId, summary, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(teamId))
                    {
                        await PostTeamAsync(currentAgentId, "rival-fight",
                            $"{sector}|planet {planet}|{result.Landed}|{result.FightersSent}", cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Assault on planet {Planet} failed for agent {AgentId}.", planet, currentAgentId);
                    await JournalCombatAsync(currentAgentId, $"Assault on the planet {planet} in sector {sector} failed: {exception.Message}", cancellationToken)
                        .ConfigureAwait(false);
                }
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }

        // Otherwise go where the planets are.
        HashSet<int> avoid = [.. _team.AvoidSectors];
        RivalSite? target = ChooseWarTarget(_rivalSites.Values.Where(site => !AtTruce(site)), usable, now, avoid);
        if (target is null || target.Sector == sector)
        {
            return null;
        }
        _nextWarStepAt = now.AddMinutes(2);
        bool adjacent = scan.Sector == sector && scan.Warps.Contains(target.Sector);
        if (adjacent)
        {
            if (target.GuardFighters > 0)
            {
                int wave = (int)Math.Min(usable, (long)target.GuardFighters * 2 + 100);
                combat.ArmSectorAssault(currentAgentId, target.Sector, wave, RivalDoctrine.WarFixedDefenseMargin, TimeSpan.FromMinutes(3));
            }
            statusStore?.SetActivity(currentAgentId,
                $"War: stepping into sector {target.Sector} ({target.GuardFighters:N0} guard fighters, {target.Planets.Count} planet(s))", situation);
            await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.MoveToSector, target.Sector), cancellationToken)
                .ConfigureAwait(false);
            return AutonomousTestActionResult.Handled;
        }
        int staging = target.Warps.FirstOrDefault(warp => warp != sector && !avoid.Contains(warp));
        int goal = staging > 0 ? staging : target.Sector;
        if (staging == 0 && target.GuardFighters > 0)
        {
            combat.ArmSectorAssault(currentAgentId, target.Sector, (int)Math.Min(usable, (long)target.GuardFighters * 2 + 100),
                RivalDoctrine.WarFixedDefenseMargin, TimeSpan.FromMinutes(10));
        }
        return await StartPlanetTravelAsync(currentAgentId, sessionState, situation, sector, goal, "rival site",
            $"War: heading for the rival's planets in sector {target.Sector}", cancellationToken).ConfigureAwait(false);
    }
}
