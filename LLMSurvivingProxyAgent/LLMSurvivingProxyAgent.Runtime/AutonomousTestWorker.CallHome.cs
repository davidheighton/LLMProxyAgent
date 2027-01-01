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
    /// Whether a ship with no safe route may plot one through avoided sectors. A Peregrine Courier carries 5,000 fighters at most: at 4,603 corp-e's
    /// 03 waited in 4271 behind one closed exit and held up the whole corp's restart (2026-12-28 11:50).
    /// </summary>
    internal static bool MayDetourThroughAvoided(int? fighters) => fighters is >= 4_000;

    private DateTimeOffset _nextTopUpAskAt = DateTimeOffset.MinValue;

    /// <summary>What the home sector held after the old ship dropped its fighters there; 0 when not known (a restart in between).</summary>
    private int _handOffFightersAtHome;

    /// <summary>
    /// The fighters that stay at home when a ship is handed over: never more than half of what is there, or the new ship leaves bare. Corp-f's CEO
    /// dropped its 2,232 with a guard of 10,000 wanted, left all of them and flew on with none (2026-12-28 10:34).
    /// </summary>
    internal static int HandOffHomeGuard(int wanted, int atHome) => atHome > 0 ? Math.Min(wanted, Math.Max(1, atHome / 2)) : wanted;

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

    /// <summary>
    /// Where a called member docks: home, or StarDock while the corp has none. A corp in its first minutes looked for its home until the
    /// launcher gave up (corp-e, 2026-12-28 08:07 to 08:14).
    /// </summary>
    public static int? CallHomeSector(int? home, int? starDock) => home ?? starDock;

    /// <summary>
    /// Whether a called member banks at StarDock on its way home. The first login of each day is taxed 5% of the credits on hand, and the tax raises
    /// the alignment by about a point per 30,000 credits: dear for anybody, and it can take an evil pilot back over the line (user, 2026-12-28).
    /// </summary>
    /// <remarks>
    /// The user's order: "Bank it, transfer to ceo, or put it in a treasury. If nothing else buy holds fighters and shields". What the account cannot
    /// take goes to the treasury at home; without one it buys holds, fighters and shields here. A hand-over to the CEO alone would only move the tax.
    /// </remarks>
    public static bool BanksOnTheWayHome(long? credits, long? bankBalance, bool treasury, bool dayShiftsSoon) =>
        credits >= BankWorkingCash + BankMinimumDeposit && (!treasury && dayShiftsSoon || (bankBalance ?? 0) <= 500_000 - BankMinimumDeposit);

    /// <summary>
    /// The hours before the game's day changes, when money no bank or treasury takes is better spent: the tax comes once a day, so a restart at
    /// any other hour costs nothing (corp-f: taxed at 08:56, not again at 09:33 UTC, 2026-12-28). The change itself was not seen: it is the server's
    /// midnight, 07:00 UTC, or shortly before 08:56, so the window covers both.
    /// </summary>
    public static bool DayShiftsSoon(DateTimeOffset now) => now.UtcDateTime.Hour is >= 4 and < 9;

    private DateTimeOffset _callHomeBankedFor = DateTimeOffset.MinValue;
    private DateTimeOffset _callHomeSpentFor = DateTimeOffset.MinValue;
    private DateTimeOffset _callHomeTreasuryFor = DateTimeOffset.MinValue;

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
            home = CallHomeSector((await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false))?.HomeSector, _lastKnownStarDockSector);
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
        bool treasury = CorpHasFarms && !HomeHasNoCitadelYet;
        bool banks = _callHomeSpentFor != _callHomeSince && _lastKnownStarDockSector is not null && gameScriptRunner is IAutonomousPlanetOperations &&
                     BanksOnTheWayHome(situation.Snapshot?.SynchronizedCredits, _bankBalance, treasury, DayShiftsSoon(DateTimeOffset.UtcNow));
        if (banks && here == _lastKnownStarDockSector)
        {
            if (!IsCommandPromptEligible(situation))
            {
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            sessionState.Travel = null;
            if (_callHomeBankedFor != _callHomeSince)
            {
                _callHomeBankedFor = _callHomeSince; // once a call, whatever comes of it
                _bankBlockedUntil = DateTimeOffset.MinValue;
                if (await TryBankSavingsAsync(currentAgentId, sessionState, situation, here, _lastKnownStarDockSector, cancellationToken).ConfigureAwait(false) is { } banked)
                {
                    return banked;
                }
            }
            _callHomeSpentFor = _callHomeSince;
            if (!treasury && DayShiftsSoon(DateTimeOffset.UtcNow) && allowGameActions && gameScriptRunner is IAutonomousPlanetOperations shipyard &&
                situation.Snapshot is { SynchronizedCredits: { } rest } shopper && rest >= BankWorkingCash + BankMinimumDeposit &&
                !GameplayRewardCalculator.IsEscapePod(shopper))
            {
                try
                {
                    IReadOnlyList<string> bought = await shipyard.BuyStarDockDefensesAsync(currentAgentId, rest - BankWorkingCash, cancellationToken,
                        includeHolds: true, holdsFirst: true).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Called home: holds, fighters and shields before the day's tax", "OutfitShip",
                        $"Spent up to {rest - BankWorkingCash:N0} credits that no bank or treasury could take: " +
                        string.Join(" | ", bought.Where(line => line.Contains("You have", StringComparison.OrdinalIgnoreCase)).TakeLast(3)));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Purchases before the call home failed for agent {AgentId}.", currentAgentId);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
            }
        }
        else if (banks)
        {
            home = _lastKnownStarDockSector;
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
            if (await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, origin, target, banks ? "StarDock" : "home",
                    banks ? "Called home: bank the credits before the day's tax." : "Called home: fly home so the corp can shut down.", cancellationToken).ConfigureAwait(false) is { } trip)
            {
                return trip;
            }
            if (banks && sessionState.Travel is null)
            {
                // No way to the bank now: straight home rather than wait for it (corp-f's 03 stood in 3981 for minutes, 2026-12-28 09:41).
                _callHomeSpentFor = _callHomeSince;
            }
            statusStore?.SetActivity(currentAgentId, $"Called home: no way to sector {target} yet", situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }

        if (treasury && _callHomeTreasuryFor != _callHomeSince && IsCommandPromptEligible(situation))
        {
            _callHomeTreasuryFor = _callHomeSince;
            _pilotBanksUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            if (await TryBankInCitadelAsync(currentAgentId, sessionState, situation, here, cancellationToken).ConfigureAwait(false) is { } deposited)
            {
                return deposited;
            }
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
