using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Call home (user, 2026-12-10: "call home to shut down so I can end the game without leaving members stranded in space").
/// The operator posts "callhome" to the corp channel; each member finishes the job it is in the middle of, stops World Trade,
/// flies home, posts "docked", and waits there until the operator closes MTC or posts "resume".
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private DateTimeOffset _callHomeSince = DateTimeOffset.MinValue;
    private DateTimeOffset _callHomeDockedFor = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCallHomePeekAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCallHomeLookAt = DateTimeOffset.MinValue;

    /// <summary>
    /// The call-home time after a corp post: a live "callhome" starts it, a later live "resume" ends it. Posts from before this
    /// worker started are history (replayed at start-up) and change nothing, so a restart after a shutdown plays on.
    /// </summary>
    public static DateTimeOffset ApplyCallHomePost(DateTimeOffset current, string kind, DateTimeOffset sentAt, DateTimeOffset workerStartedAt)
    {
        if (!IsLiveTeamPost(sentAt, workerStartedAt))
        {
            return current;
        }
        return kind switch
        {
            "callhome" => sentAt > current ? sentAt : current,
            "resume" when sentAt > current => DateTimeOffset.MinValue,
            _ => current
        };
    }

    /// <summary>
    /// While called home: finish the multi-step job in hand (a planet away, a tow, a swap), stop World Trade, fly home and hold
    /// there. Null means the member plays on as usual (not called, or a job or trip is still running).
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryCallHomeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (_callHomeSince == DateTimeOffset.MinValue)
        {
            // World Trade never reads the channel between runs: peek for the call while the script trades.
            if (!sessionState.WorldTradeModeStarted || teamStore is null || string.IsNullOrWhiteSpace(teamId) ||
                DateTimeOffset.UtcNow < _nextCallHomePeekAt)
            {
                return null;
            }
            _nextCallHomePeekAt = DateTimeOffset.UtcNow.AddSeconds(20);
            foreach (AgentTeamMessage post in await teamStore.GetMessagesAsync(teamId, _team.LastMessageId, cancellationToken).ConfigureAwait(false))
            {
                _callHomeSince = ApplyCallHomePost(_callHomeSince, post.Kind, post.SentAt, _workerStartedAt);
            }
            if (_callHomeSince == DateTimeOffset.MinValue)
            {
                return null;
            }
        }

        // A planet away from home, a tow, a ship swap or a hand-off must end first: leaving any of them half done strands a planet or a ship.
        // The away marker is one file every member reads: only the CEO owns the planet (all five waited 25 min on the CEO's Farm 5 on 2026-12-12 and none docked).
        if (_planetTradeStage != PlanetTradeStage.None || (IsCorpCeo(currentAgentId) && CurrentPlanetAway() is not null) || _fuelDepotStage != "None" || TowActive ||
            _yardStage != "None" || _swapJob is not null || _escortJob is not null || _errandStage != "None")
        {
            statusStore?.SetActivity(currentAgentId, "Called home: finishing the job in hand first", situation);
            return null;
        }

        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            try
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                logger.LogInformation("World Trade stop deferred for the call home, agent {AgentId}: {Reason}", currentAgentId, exception.Message);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = null;
            statusStore?.SetActivity(currentAgentId, "Called home: World Trade stopped", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        int? here = LatestPromptSector(situation) ?? situation.Snapshot?.CurrentSector;
        // A planet's temporary trade or search sector is not a safe shutdown destination.
        int? home = _team.BaseHomeSector ?? _home?.HomeSector;
        if (home is null)
        {
            // The home is loaded on demand (the first call home found no member with one: all five waited "to find out where the ship is").
            home = (await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false))?.HomeSector;
        }
        if (here is null || home is null)
        {
            // Never dock on a guess (first live call home, 2026-12-10 04:42: members with no known sector posted "docked" at sector "?" while
            // still in World Trade): ask the game where the ship is, and wait for the answer.
            if (DateTimeOffset.UtcNow >= _nextCallHomeLookAt && IsCommandPromptEligible(situation))
            {
                _nextCallHomeLookAt = DateTimeOffset.UtcNow.AddSeconds(15);
                await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.RequestShipInformation), cancellationToken).ConfigureAwait(false);
            }
            statusStore?.SetActivity(currentAgentId, here is null ? "Called home: finding out where the ship is" : "Called home: finding out where home is", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (here is { } origin && home is { } target && origin != target)
        {
            if (sessionState.Travel is not null)
            {
                return null; // the trip in hand carries on
            }
            if (await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, origin, target, "home",
                    "Called home: fly home so the corp can shut down.", cancellationToken).ConfigureAwait(false) is { } trip)
            {
                return trip;
            }
            statusStore?.SetActivity(currentAgentId, $"Called home: no way to sector {target} yet", situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }

        if (_callHomeDockedFor != _callHomeSince && teamStore is not null && !string.IsNullOrWhiteSpace(teamId))
        {
            _callHomeDockedFor = _callHomeSince;
            await teamStore.PostMessageAsync(teamId, currentAgentId, null, "docked", here.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
        }
        statusStore?.SetActivity(currentAgentId, $"Docked at home (sector {here.Value}): safe to close", situation);
        return AutonomousTestActionResult.ScriptModeRunning;
    }
}
