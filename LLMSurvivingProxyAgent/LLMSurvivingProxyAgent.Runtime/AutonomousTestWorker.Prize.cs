using System.Globalization;
using Microsoft.Extensions.Logging;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The prize call: a capture pilot whose hull cannot read shields holds an emptied alien ship with its interdictor and calls a mate
/// whose hull can (<see cref="CapturePrize"/>). The mate TransWarps onto the pilot's one-fighter beacon and takes the ship.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private sealed record PrizeCall(string Caller, int Sector, string Alien, string? Hull, DateTimeOffset At, string? AnsweredBy = null, string? Mate = null);

    private PrizeCall? _prizeCall;
    private (string Alien, int Sector, DateTimeOffset Until)? _prizeHold;
    private (string Alien, int Sector, DateTimeOffset Until)? _prizeAnswer;
    private readonly Dictionary<string, DateTimeOffset> _prizeCalled = new(StringComparer.OrdinalIgnoreCase);

    private bool PrizeAnswerFor(string? alien) =>
        alien is not null && _prizeAnswer is { } answer && DateTimeOffset.UtcNow < answer.Until &&
        string.Equals(answer.Alien, alien, StringComparison.OrdinalIgnoreCase);

    /// <summary>A mate to call for this ship, or null when none can come or it was called for already.</summary>
    private string? MateWhoReadsShields(string currentAgentId, string? alien) =>
        string.IsNullOrWhiteSpace(teamId) || alien is null ||
        CapturePrize.ReadsShields(_team.ShipTypes.GetValueOrDefault(currentAgentId)) ||
        _prizeCalled.Any(called => alien.Contains(called.Key, StringComparison.OrdinalIgnoreCase) &&
                                   DateTimeOffset.UtcNow - called.Value < TimeSpan.FromMinutes(30))
            ? null
            : _team.ShipTypes
                .Where(pair => !string.Equals(pair.Key, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                               CapturePrize.ReadsShields(pair.Value) && HullCanTransWarp(pair.Value) &&
                               _team.ShipFighters.GetValueOrDefault(pair.Key) >= CapturePrize.AnswerMinimumFighters)
                .Select(pair => pair.Key)
                .FirstOrDefault();

    /// <summary>Whether this pilot is waiting beside a ship it called a mate to take.</summary>
    private bool HoldsPrize(int sector) => _prizeHold is { } hold && HoldsPrizeAt(hold.Sector, hold.Until, sector, DateTimeOffset.UtcNow);

    public static bool HoldsPrizeAt(int heldSector, DateTimeOffset until, int sector, DateTimeOffset now) => heldSector == sector && now < until;

    private async Task CallForPrizeAsync(string currentAgentId, int sector, string alien, string? hull, CancellationToken cancellationToken)
    {
        string? mate = MateWhoReadsShields(currentAgentId, alien); // named in the call, so that not two of them come
        _prizeCalled[alien] = DateTimeOffset.UtcNow;
        _villainAttempts.Remove(alien, out _); // if nobody comes, the pilot goes on alone when the hold ends
        if (gameScriptRunner is not IAutonomousPlanetOperations planets)
        {
            return;
        }
        try
        {
            await planets.DeployFightersAsync(currentAgentId, 1, cancellationToken).ConfigureAwait(false); // the TransWarp's locator beam
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Agent {AgentId} could not drop a beacon beside {Alien}.", currentAgentId, alien);
            return;
        }
        _prizeHold = (alien, sector, DateTimeOffset.UtcNow + CapturePrize.HoldFor);
        await PostTeamAsync(currentAgentId, "prize",
            string.Create(CultureInfo.InvariantCulture, $"{sector}|{alien.Replace("|", "/")}|{(hull ?? string.Empty).Replace("|", "/")}|{mate}"),
            cancellationToken).ConfigureAwait(false);
    }

    private void ApplyPrizePost(AgentTeamMessage message)
    {
        string[] parts = message.Body.Split('|');
        switch (message.Kind)
        {
            case "prize" when parts is [var sectorText, var alien, var hull, ..] &&
                              int.TryParse(sectorText, NumberStyles.None, CultureInfo.InvariantCulture, out int sector):
                _prizeCall = new PrizeCall(message.FromAgentId, sector, alien, hull.Length > 0 ? hull : null, message.SentAt,
                    Mate: parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null);
                break;
            case "prize-answer" when _prizeCall is { } open && message.SentAt >= open.At:
                _prizeCall = open with { AnsweredBy = message.FromAgentId };
                break;
            case "prize-done":
                if (_prizeCall is { } finished && message.SentAt >= finished.At)
                {
                    _prizeCall = null;
                    _prizeHold = null;
                }
                break;
        }
    }

    /// <summary>The pilot's wait beside the ship, and the mate's flight to it.</summary>
    private async Task<AutonomousTestActionResult?> TryPrizeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (_prizeHold is { } hold)
        {
            if (currentSector == hold.Sector && DateTimeOffset.UtcNow < hold.Until)
            {
                statusStore?.SetActivity(currentAgentId,
                    $"Holding {hold.Alien} in sector {hold.Sector} for a mate who can read its shields", situation);
                return AutonomousTestActionResult.Handled;
            }
            _prizeHold = null;
        }
        if (_prizeAnswer is { } answer)
        {
            if (DateTimeOffset.UtcNow < answer.Until && currentSector == answer.Sector)
            {
                return await TryHuntVillainAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken).ConfigureAwait(false);
            }
            _prizeAnswer = null;
        }
        if (_prizeCall is not { } call ||
            string.Equals(call.Caller, currentAgentId, StringComparison.OrdinalIgnoreCase) ||
            !allowGameActions || !RoleAllows(CorpTask.Hunt) ||
            situation.Snapshot is not { } snapshot || currentSector is not { } sector ||
            !CapturePrize.Answers(DateTimeOffset.UtcNow - call.At, call.AnsweredBy is not null,
                CapturePrize.ReadsShields(snapshot.Ship?.ShipType), HullCanTransWarp(snapshot.Ship?.ShipType),
                snapshot.Ship?.Fighters ?? 0, call.Mate is { } named
                    ? !string.Equals(named, currentAgentId, StringComparison.OrdinalIgnoreCase)
                    : IsCorpCeo(currentAgentId)) ||
            TowActive || _swapJob is not null || _escortJob is not null || _strike is not null ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        _prizeCall = call with { AnsweredBy = currentAgentId };
        if (sector != call.Sector)
        {
            if (sessionState.WorldTradeModeStarted)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
            }
            TransWarpOutcome outcome = await planets.TransWarpAsync(currentAgentId, call.Sector, cancellationToken).ConfigureAwait(false);
            if (outcome != TransWarpOutcome.Arrived)
            {
                await JournalCombatAsync(currentAgentId,
                    $"Could not come for {CorpMateName(call.Caller)}'s prize {call.Alien} in sector {call.Sector}: TransWarp {outcome}.",
                    cancellationToken).ConfigureAwait(false);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            sessionState.Travel = null;
        }
        _prizeAnswer = (call.Alien, call.Sector, DateTimeOffset.UtcNow.AddMinutes(2));
        _distressTarget = (call.Alien, DateTimeOffset.UtcNow.AddMinutes(2));
        await PostTeamAsync(currentAgentId, "prize-answer", $"{call.Caller}|{call.Sector}", cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Came for a held prize", "TransWarp",
            $"In sector {call.Sector} to take {call.Alien}, which {CorpMateName(call.Caller)} holds.");
    }
}
