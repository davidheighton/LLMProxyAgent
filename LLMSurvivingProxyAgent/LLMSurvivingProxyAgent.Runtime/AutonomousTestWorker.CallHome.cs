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
    private long _callHomeReadThrough;

    /// <summary>Called home: no new fetch, swap, fleet job or World Trade starts until the operator posts "resume".</summary>
    private bool CalledHome => _callHomeSince != DateTimeOffset.MinValue;

    /// <summary>
    /// Whether a mate that asked for credits is no longer where it asked for them. A restart reads the asks of the last forty minutes again: corp-c's
    /// earner flew to a port its CEO had left 22 minutes before and waited there (2026-12-27 21:55). A new ask gets three minutes, as its sender
    /// may still be on the way to the place it named.
    /// </summary>
    internal static bool AskerHasLeft(DateTimeOffset askedAt, int askedFrom, int? askerNow, DateTimeOffset now) =>
        askerNow is { } sector && sector != askedFrom && now - askedAt > TimeSpan.FromMinutes(3);

    /// <summary>
    /// Whether a member flies to a mate that asked for credits, and waits for it there. Not once called home, as the mate is called too: corp-c's
    /// earner waited at port 12106 for a CEO that had docked at home minutes before, and held up the shutdown (2026-12-27 21:37).
    /// </summary>
    internal static bool GoesToFundAMate(DateTimeOffset calledHomeSince, string member, IEnumerable<string> askers) =>
        calledHomeSince == DateTimeOffset.MinValue && askers.Any(asker => !string.Equals(asker, member, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a ship-yard fetch at this stage is dropped for a call home. Before the tractor beam locks nothing is in tow, so
    /// leaving the job strands nothing; "Home" has a ship in tow and is finished first.
    /// </summary>
    public static bool CallHomeDropsYardFetch(string yardStage) => yardStage is "Fuel" or "Out" or "Beam";

    /// <summary>
    /// Whether a Fuel Ore run at this stage is dropped for a call home: "Buy" has nothing aboard yet, also between two loads (a
    /// refuel is up to 40 of them); a load already bought ("Deliver") is taken home first.
    /// </summary>
    public static bool CallHomeDropsFuelRun(string fuelDepotStage) => fuelDepotStage == "Buy";

    private DateTimeOffset _callHomeTripsClearedFor = DateTimeOffset.MinValue;

    /// <summary>
    /// Whether the trip in hand is dropped for a call home: one to anywhere else, once a call. A trip set after that is a leg of
    /// the flight home. Letting trips run on chained them: corp-b 03 finished a hunt trip and set out for Sol (2026-12-26).
    /// </summary>
    public static bool CallHomeDropsTrip(int? destination, int home, DateTimeOffset clearedFor, DateTimeOffset calledSince) =>
        destination is { } sector && sector != home && clearedFor != calledSince;

    /// <summary>
    /// The call-home state after every post since <paramref name="readThrough"/>, and the last post read. Reads page after page:
    /// the store returns at most 500 posts a call, and a long World Trade run or a docked wait outlasts that.
    /// </summary>
    public static async Task<(DateTimeOffset Since, long ReadThrough)> ReadCallHomePostsAsync(
        IAgentTeamStore store, string team, DateTimeOffset current, long readThrough, DateTimeOffset workerStartedAt,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentTeamMessage> page;
        do
        {
            page = await store.GetMessagesAsync(team, readThrough, cancellationToken).ConfigureAwait(false);
            foreach (AgentTeamMessage post in page)
            {
                current = ApplyCallHomePost(current, post.Kind, post.SentAt, workerStartedAt);
                readThrough = post.Id;
            }
        }
        while (page.Count >= TeamMessageBatchSize);
        return (current, readThrough);
    }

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

    /// <summary>Whether the member is called home now, from the posts since the last look. Also asked while a script flies the ship.</summary>
    private async Task<bool> HearCallHomeAsync(CancellationToken cancellationToken)
    {
        if (teamStore is not null && !string.IsNullOrWhiteSpace(teamId) && (CalledHome || DateTimeOffset.UtcNow >= _nextCallHomePeekAt))
        {
            _nextCallHomePeekAt = DateTimeOffset.UtcNow.AddSeconds(20);
            (_callHomeSince, _callHomeReadThrough) = await ReadCallHomePostsAsync(
                teamStore, teamId, _callHomeSince, Math.Max(_callHomeReadThrough, _team.LastMessageId), _workerStartedAt, cancellationToken)
                .ConfigureAwait(false);
        }
        return CalledHome;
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
        // World Trade never reads the channel between runs, and a docked member returns before the channel is read: without this
        // a member never heard a second call home or a "resume" (corp-a, 2026-12-25: a shutdown after a call home waited on
        // three members that were already docked). Every cycle while called, otherwise every 20 seconds.
        if (!await HearCallHomeAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // World Trade stops before the job in hand is looked at: jobs wait while the script runs, so a member with both sat in
        // World Trade "finishing the job in hand" for good (corp-a 02, 2026-12-25).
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

        if (CallHomeDropsYardFetch(_yardStage))
        {
            // Nothing is in tow yet: the ship stays parked where it is and the next yard scan after the call finds it again.
            logger.LogInformation("Agent {AgentId} dropped the fetch of {Ship} for the call home.", currentAgentId, _yardShip?.Name);
            _yardStage = "None";
            _yardShip = null;
            _yardBeamed = false;
            _yardNoRouteSince = null;
            sessionState.Travel = null;
        }

        if (CallHomeDropsFuelRun(_fuelDepotStage))
        {
            logger.LogInformation("Agent {AgentId} dropped its Fuel Ore run for the call home.", currentAgentId);
            _fuelDepotStage = "None";
            _fuelDepotLoadsLeft = 0;
            sessionState.Travel = null;
        }

        // A planet away from home, a tow, a ship swap or a hand-off must end first: leaving any of them half done strands a planet or a ship.
        // The away marker is one file every member reads: only the CEO owns the planet (all five waited 25 min on the CEO's Farm 5 on 2026-12-12 and none docked).
        if (_planetTradeStage != PlanetTradeStage.None || (IsCorpCeo(currentAgentId) && CurrentPlanetAway() is not null) || _fuelDepotStage != "None" || TowActive ||
            _yardStage != "None" || _swapJob is not null || _escortJob is not null || _errandStage != "None")
        {
            statusStore?.SetActivity(currentAgentId, "Called home: finishing the job in hand first", situation);
            return null;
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
            if (CallHomeDropsTrip(sessionState.Travel?.Destination.Sector, target, _callHomeTripsClearedFor, _callHomeSince))
            {
                logger.LogInformation("Agent {AgentId} dropped its trip to {Label} {Sector} for the call home.",
                    currentAgentId, sessionState.Travel!.Destination.Label, sessionState.Travel.Destination.Sector);
                sessionState.Travel = null;
            }
            _callHomeTripsClearedFor = _callHomeSince;
            if (sessionState.Travel is not null)
            {
                return null; // on the way home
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
