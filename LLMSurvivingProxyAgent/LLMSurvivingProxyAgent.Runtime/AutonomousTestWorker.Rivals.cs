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
        SectorAlienScan scan = combat.ReadSectorAliens(currentAgentId);
        if (scan.Sector != sector || scan.FederationSpace || scan.Rivals.Count == 0 ||
            DateTimeOffset.UtcNow - scan.SeenAt > TimeSpan.FromSeconds(90))
        {
            return null;
        }
        IReadOnlyList<SectorRival> rivals = RivalShips(
            scan.Rivals, _team.OwnTraderName, _team.CorpNumber, _team.TraderNames.Values);
        NoteRivalProvocation(currentAgentId, combat, rivals);
        int usable = Math.Max(0, shipFighters - CombatFighterReserve);
        SectorRival? target = ChooseRival(
            _team.RivalPosture,
            rivals.Where(rival => !_rivalAttempts.TryGetValue(rival.Name, out DateTimeOffset retryAt) || DateTimeOffset.UtcNow >= retryAt),
            usable,
            RivalProvoked,
            rival => HuntOddsAcceptable(shipFighters, rival.Fighters, LossPerKillAgainst(currentAgentId, rival.ShipType)));
        if (target is null)
        {
            return null;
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
}
