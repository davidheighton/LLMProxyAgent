using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed class AutonomousTestWorker(
    string agentId,
    string modelName,
    Uri modelEndpoint,
    ProxyGameEventHub eventHub,
    IGameSituationProvider situationProvider,
    IAutonomousTestActionProvider actionProvider,
    IGameCommandSender commandSender,
    ILogger<AutonomousTestWorker> logger,
    IAutonomousMoveTargetProvider? moveTargetProvider = null,
    bool allowGameActions = false,
    int maximumActionsPerSession = 1,
    IAutonomousActionKnowledgeProvider? actionKnowledgeProvider = null,
    IAutonomousActionObjectiveProvider? actionObjectiveProvider = null,
    IAutonomousMoveApprovalGate? moveApprovalGate = null,
    AutonomousTestWorkerStatusStore? statusStore = null,
    IAutonomousGameLoginCredentialProvider? loginCredentialProvider = null,
    IAutonomousGameLoginInputSender? loginInputSender = null,
    bool requireMovementApproval = true,
    IAutonomousGameWorldProvider? gameWorldProvider = null,
    IAutonomousGameScriptRunner? gameScriptRunner = null,
    IAutonomousPortTradeOpportunityProvider? portTradeOpportunityProvider = null,
    IAgentStore? agentStore = null,
    AutonomousActionWatchdog? actionWatchdog = null,
    IReactiveEventStore? reactiveEventStore = null,
    IAutonomousFedSpaceFastStartProvider? fedSpaceFastStartProvider = null,
    IAgentTeamStore? teamStore = null,
    string? teamId = null,
    string sessionName = "",
    IAutonomousLoginIdentityProvider? loginIdentityProvider = null,
    AutonomousLoginCredentialStore? loginCredentialStore = null,
    ITrajectoryRecorder? trajectoryRecorder = null,
    EpisodeSupervisor? episodeSupervisor = null,
    IEpisodeCompletionHandler? episodeCompletionHandler = null,
    string? identityModelName = null) : BackgroundService
{
    public const int UnlimitedActionsPerSession = 0;
    private const int KnownHighRiskSector = 99;
    private static readonly TimeSpan StuckScriptPauseDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HeartbeatEpisodeCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StalledQuestionDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StalledScriptTimeout = TimeSpan.FromSeconds(90);
    // A Command prompt nobody answered: run a fresh cycle. 60 s made every stalled cycle cost a minute (observed
    // 2026-11-26: the Soyuz pilot waited ~70 s after each status refresh, so its moves never ran).
    private static readonly TimeSpan IdleCommandPromptTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WorldTradePromptBacklogAge = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TradePlanPilotReviewInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset _lastHeartbeatEpisodeCheckAt = DateTimeOffset.MinValue;
    // Enough turns for a warp; matches the episode pause threshold.
    private const int MinimumExplorationTurns = EpisodeOptions.DefaultMinimumTurns;
    // Travel routine bounds: extra hops allowed beyond the plotted route, refresh cycles to wait for a fresh warp,
    // and how long an interrupted destination is skipped.
    private const int MaximumTravelDetourHops = 5;
    private const int MaximumTravelWaitingCycles = 4;
    private const int MaximumTravelRouteHops = 40;
    private static readonly TimeSpan TravelBlockDuration = TimeSpan.FromMinutes(10);
    // After a refurb routine finishes, wait before another automatic one so trade loops past the port do not re-trigger it.
    // Two hours: a maxed Enterprise holding 5M is always past the 1M World Trade stop, so a 30-minute cooldown made it stop
    // trading, tour the refurb ports, buy nothing and repeat (observed: no income for over an hour). StarDock re-arming
    // runs separately (the outfit routine), so a long refurb cooldown does not leave ships under-armed.
    private static readonly TimeSpan RefurbRoutineCooldown = TimeSpan.FromHours(2);
    private static readonly AutonomousRefurbUpgrade[] RefurbRoutineOrder =
    [
        AutonomousRefurbUpgrade.Fighters,
        AutonomousRefurbUpgrade.Shields,
        AutonomousRefurbUpgrade.CargoHolds
    ];

    private readonly AutonomousActionWatchdog _actionWatchdog =
        actionWatchdog ?? new AutonomousActionWatchdog();
    private static readonly TimeSpan MaximumCommandPromptAge = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaximumPromptRecoveryHeartbeatAge = TimeSpan.FromSeconds(15);
    // 60s: session checks take ~8s each, and a busy agent's refresh-then-move took 34-51s, so a 30s limit made every
    // move re-request status forever (observed: the corp's donor stuck in sector 18441 sending only "I" for 40 minutes).
    private static readonly TimeSpan MaximumSnapshotAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShipStatusRefreshRetryInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CimRefreshRetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MovementVerificationGracePeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DockShopperStartupGracePeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PortTradeRecoveryContextMaximumAge = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PendingMoveDecisionMaximumAge = TimeSpan.FromMinutes(2);
    private const int MaximumLoginIdentityAttempts = 3;
    private string _pilotModelName = modelName;
    private string? _identityModelName = identityModelName;
    private int? _lastKnownStarDockSector;
    private volatile bool _episodeEnded;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ExecuteCoreAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            episodeSupervisor is not null &&
            !_episodeEnded &&
            !(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            logger.LogError(exception, "The autonomous worker faulted during managed episode for agent {AgentId}.", agentId);
            await EndManagedEpisodeAsync(
                    agentId,
                    EpisodeStatus.Error,
                    $"Worker faulted: {exception.GetType().Name}: {exception.Message}",
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (maximumActionsPerSession < UnlimitedActionsPerSession)
        {
            throw new InvalidOperationException(
                "Maximum autonomous actions per session must be zero (unlimited) or positive.");
        }
        if (trajectoryRecorder is not null && episodeSupervisor is null)
        {
            await trajectoryRecorder.EndEpisodeAsync(
                    agentId,
                    EpisodeStatus.Stopped,
                    "Superseded by a new worker run",
                    stoppingToken)
                .ConfigureAwait(false);
        }

        AgentContainer? storedAgent = agentStore is null
            ? null
            : await agentStore.GetAgentAsync(agentId, stoppingToken).ConfigureAwait(false);
        if (storedAgent is not null &&
            storedAgent.Configuration.TryGetValue("Brains:Pilot:Model", out string? configuredPilotModel) &&
            !string.IsNullOrWhiteSpace(configuredPilotModel))
        {
            _pilotModelName = configuredPilotModel.Trim();
        }
        if (storedAgent is not null &&
            storedAgent.Configuration.TryGetValue("Brains:Reactive:Model", out string? configuredReactiveModel) &&
            !string.IsNullOrWhiteSpace(configuredReactiveModel))
        {
            _identityModelName = configuredReactiveModel.Trim();
        }
        if (episodeSupervisor is not null)
        {
            if (trajectoryRecorder is null)
            {
                throw new InvalidOperationException("A managed episode requires a trajectory recorder.");
            }

            TrajectoryEpisode? episode = await trajectoryRecorder.BeginEpisodeAsync(
                agentId,
                _pilotModelName,
                episodeSupervisor.Options.EpisodeId,
                episodeSupervisor.Options.Goal,
                stoppingToken).ConfigureAwait(false);
            episodeSupervisor.MarkSegmentStarted();
            logger.LogInformation(
                "Managed episode {EpisodeId} segment {Segment} started for agent {AgentId} with goal {Goal}.",
                episodeSupervisor.Options.EpisodeId,
                episode?.Segment,
                agentId,
                episodeSupervisor.Options.Goal);
        }
        statusStore?.SetModelConfiguration(
            agentId,
            actionProvider.Id,
            _pilotModelName,
            _pilotModelName.StartsWith("qwen3", StringComparison.OrdinalIgnoreCase)
                ? "Thinking enabled (think=true; response traces retained)"
                : "Provider default (think not specified)");

        var promptsHandled = 0;
        DateTimeOffset? lastCommandPromptAt = null;
        DateTimeOffset? lastFighterEncounterPromptAt = null;
        DateTimeOffset? lastObservedPromptAt = null;
        DateTimeOffset? pendingCommandPromptAt = null;
        DateTimeOffset? lastLoginPromptAt = null;
        var lastLoginPromptAnswered = false;
        string? lastLoginPromptSurface = null;
        string? lastPortTradeRecoveryPromptSurface = null;
        var connectionInitialized = false;
        var sessionState = new AutonomousTestSessionState();
        AutonomousGameLoginCredentials? loginCredentials =
            loginCredentialProvider?.GetCredentials(agentId);
        // A corp member whose character already played (its trader name is on the corp bus) must never silently start
        // over: observed, the server reported "You were not found in the player database" for a commissioned member
        // and the login created a level-0 replacement. A missing character now blocks the login for a human to decide.
        if (loginCredentials is { AllowNewCharacterCreation: true } &&
            !string.IsNullOrWhiteSpace(teamId) && teamStore is not null)
        {
            try
            {
                IReadOnlyList<AgentTeamMessage> history = await teamStore.GetMessagesAsync(teamId, 0, stoppingToken).ConfigureAwait(false);
                if (history.Any(message => message.Kind == "trader" &&
                                           string.Equals(message.FromAgentId, agentId, StringComparison.OrdinalIgnoreCase)))
                {
                    loginCredentials = loginCredentials with { AllowNewCharacterCreation = false };
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not read the team bus before login for agent {AgentId}.", agentId);
            }
        }
        if (loginCredentials is { AllowNewCharacterCreation: true })
        {
            loginCredentials = await EnsureNewCharacterIdentityAsync(
                loginCredentials,
                stoppingToken).ConfigureAwait(false);
        }
        if (loginCredentials is not null && loginInputSender is null)
        {
            throw new InvalidOperationException(
                "Autonomous game login credentials are configured without a terminal input sender.");
        }
        _homePlanetName = string.IsNullOrWhiteSpace(loginCredentials?.HomePlanetName) ? null : loginCredentials.HomePlanetName;

        AutonomousExistingAccountLoginSession? loginSession = CreateLoginSession(loginCredentials);
        var loginFailed = false;
        var loginNameCorrupted = false;
        var corruptedLoginQuitSent = false;
        var bbsNameSent = false;
        var unclassifiedLoginPromptLogged = false;
        var stalePromptRecoveryPending = false;
        DateTimeOffset? lastStallRecoveryPromptAt = null;
        await foreach (var sessionEvent in eventHub.ReadAllAsync(agentId, stoppingToken))
        {
            if (_episodeEnded)
            {
                return;
            }

            if (!string.Equals(sessionEvent.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sessionEvent.Event.Kind == "Connected")
            {
                _actionWatchdog.Reset(agentId);
                _loginInProgress = loginCredentials is not null;
                bbsNameSent = false;
                if (connectionInitialized)
                {
                    promptsHandled = 0;
                    lastCommandPromptAt = null;
                    lastObservedPromptAt = null;
                    pendingCommandPromptAt = null;
                    lastLoginPromptAt = null;
                    lastLoginPromptAnswered = false;
                    lastLoginPromptSurface = null;
                    lastPortTradeRecoveryPromptSurface = null;
                    sessionState.Reset();
                    loginSession = CreateLoginSession(loginCredentials);
                    loginFailed = false;
                    loginNameCorrupted = false;
                corruptedLoginQuitSent = false;
                    corruptedLoginQuitSent = false;
                    unclassifiedLoginPromptLogged = false;
                }

                connectionInitialized = true;
                lastPortTradeRecoveryPromptSurface = null;
                statusStore?.MarkConnected(agentId);
                actionObjectiveProvider?.RequestStrategicReview(
                    agentId,
                    "A new or reconnected gameplay session requires strategic review.");
                continue;
            }
            if (sessionEvent.Event.Kind == "Disconnected")
            {
                _actionWatchdog.Reset(agentId);
                _loginInProgress = loginCredentials is not null;
                bbsNameSent = false;
                promptsHandled = 0;
                lastCommandPromptAt = null;
                lastObservedPromptAt = null;
                pendingCommandPromptAt = null;
                lastLoginPromptAt = null;
                lastLoginPromptAnswered = false;
                lastLoginPromptSurface = null;
                lastPortTradeRecoveryPromptSurface = null;
                sessionState.Reset();
                loginSession = CreateLoginSession(loginCredentials);
                loginFailed = false;
                loginNameCorrupted = false;
                corruptedLoginQuitSent = false;
                unclassifiedLoginPromptLogged = false;
                connectionInitialized = false;
                statusStore?.MarkDisconnected(agentId);
                actionObjectiveProvider?.RequestStrategicReview(
                    agentId,
                    "The gameplay session disconnected; review synchronization after reconnection.");
                continue;
            }
            if (sessionEvent.Event.Kind == "PresenceHeartbeat")
            {
                statusStore?.MarkHeartbeat(agentId);
                // Decisions stop while a script (World Trade, Dock Shopper) runs, and the episode cap is otherwise only
                // checked when a decision is recorded; check it on the heartbeat so the episode still ends on time.
                if (episodeSupervisor is not null &&
                    !_episodeEnded &&
                    DateTimeOffset.UtcNow - _lastHeartbeatEpisodeCheckAt >= HeartbeatEpisodeCheckInterval)
                {
                    _lastHeartbeatEpisodeCheckAt = DateTimeOffset.UtcNow;
                    if (await EvaluateEpisodeOnHeartbeatAsync(agentId, stoppingToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                TimeSpan heartbeatAge = DateTimeOffset.UtcNow - sessionEvent.Event.Timestamp;
                DateTimeOffset? heartbeatPromptAt = GetHeartbeatPromptObservedAt(sessionEvent.Event);
                bool heartbeatConfirmsCurrentPrompt =
                    IsHeartbeatCurrentPromptConfirmed(sessionEvent.Event);
                TimeSpan heartbeatPromptAge = heartbeatPromptAt is { } observedPromptAt
                    ? DateTimeOffset.UtcNow - observedPromptAt
                    : TimeSpan.MaxValue;
                bool hasFreshHeartbeatPrompt =
                    !string.IsNullOrWhiteSpace(sessionEvent.Event.PromptSurface) &&
                    heartbeatAge >= TimeSpan.Zero &&
                    heartbeatAge <= MaximumPromptRecoveryHeartbeatAge &&
                    heartbeatPromptAt is { } &&
                    heartbeatPromptAt <= DateTimeOffset.UtcNow &&
                    heartbeatPromptAge >= TimeSpan.Zero &&
                    (heartbeatPromptAge <= MaximumCommandPromptAge ||
                     heartbeatConfirmsCurrentPrompt);
                if (allowGameActions &&
                    loginSession is not { IsAuthenticated: false } &&
                    heartbeatConfirmsCurrentPrompt &&
                    heartbeatPromptAt is { } stalledPromptAt &&
                    stalledPromptAt != lastStallRecoveryPromptAt &&
                    !string.IsNullOrWhiteSpace(sessionEvent.Event.PromptSurface))
                {
                    // Unclassified prompts still count: a script stuck at a question nobody recognizes is exactly
                    // the case the watchdog exists for.
                    string heartbeatSurface = TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                        sessionEvent.Event.PromptSurface,
                        out string classifiedHeartbeatSurface)
                        ? classifiedHeartbeatSurface
                        : "unclassified";
                    StalledPromptRecovery recovery;
                    try
                    {
                        recovery = await TryRecoverStalledPromptAsync(
                            agentId,
                            sessionState,
                            sessionEvent.Event.CurrentSector,
                            heartbeatSurface,
                            DateTimeOffset.UtcNow - stalledPromptAt,
                            stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        recovery = StalledPromptRecovery.Recovered;
                        statusStore?.SetActivity(agentId, $"Stalled prompt recovery failed: {exception.Message}");
                        logger.LogError(exception, "Could not recover a stalled prompt for agent {AgentId}.", agentId);
                    }
                    if (recovery != StalledPromptRecovery.None)
                    {
                        lastStallRecoveryPromptAt = stalledPromptAt;
                        if (recovery == StalledPromptRecovery.ReprocessPrompt)
                        {
                            stalePromptRecoveryPending = true;
                            lastObservedPromptAt = null;
                        }
                        continue;
                    }
                }
                bool isUnprocessedHeartbeatPrompt =
                    lastObservedPromptAt is null ||
                    heartbeatPromptAt > lastObservedPromptAt;
                bool confirmedCommandPromptNeedsStatusRefresh =
                    heartbeatConfirmsCurrentPrompt &&
                    statusStore?.GetStatus(agentId).Situation is { } lastSituation &&
                    lastSituation.Presence == GamePresenceState.Connected &&
                    lastSituation.Authentication == GameAuthenticationState.Authenticated &&
                    string.Equals(lastSituation.CurrentPrompt, "Command", StringComparison.OrdinalIgnoreCase) &&
                    NeedsShipStatusRefresh(lastSituation);
                if (pendingCommandPromptAt is null &&
                    heartbeatPromptAt is { } heartbeatPromptObservedAt &&
                    hasFreshHeartbeatPrompt &&
                    (stalePromptRecoveryPending ||
                     isUnprocessedHeartbeatPrompt ||
                     confirmedCommandPromptNeedsStatusRefresh))
                {
                    ProxySessionEvent refreshedPrompt = sessionEvent with
                    {
                        Event = sessionEvent.Event with
                        {
                            Kind = "ServerPrompt",
                            Timestamp = heartbeatConfirmsCurrentPrompt
                                ? sessionEvent.Event.Timestamp
                                : heartbeatPromptObservedAt
                        }
                    };
                    if (eventHub.TryPublish(refreshedPrompt))
                    {
                        stalePromptRecoveryPending = false;
                        lastObservedPromptAt = heartbeatPromptObservedAt;
                        statusStore?.SetActivity(agentId, "Recovered a fresh prompt from the live session heartbeat");
                        logger.LogInformation(
                            "Recovered an unprocessed fresh prompt from the live session heartbeat for agent {AgentId}.",
                            agentId);
                    }
                    else
                    {
                        statusStore?.SetActivity(agentId, "Could not re-queue the fresh prompt from the live session heartbeat");
                        logger.LogWarning(
                            "Could not re-queue the fresh prompt from the live session heartbeat for agent {AgentId}.",
                            agentId);
                    }
                }

                if (pendingCommandPromptAt is { } pendingPromptAt)
                {
                    if (DateTimeOffset.UtcNow - pendingPromptAt > MaximumCommandPromptAge)
                    {
                        pendingCommandPromptAt = null;
                    }
                    else if (HasRemainingActionBudget(promptsHandled))
                    {
                        try
                        {
                            AutonomousTestActionResult actionResult =
                                await RunTestActionAsync(
                                    agentId,
                                    sessionState,
                                    promptsHandled,
                                    stoppingToken)
                                    .ConfigureAwait(false);
                            if (!ShouldRetryOnPresenceHeartbeat(actionResult, sessionState))
                            {
                                if (actionResult == AutonomousTestActionResult.Handled)
                                {
                                    promptsHandled++;
                                }
                                pendingCommandPromptAt = null;
                            }
                            else
                            {
                                pendingCommandPromptAt = sessionEvent.Event.Timestamp;
                            }
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            promptsHandled++;
                            pendingCommandPromptAt = null;
                            statusStore?.SetActivity(agentId, FormatActionFailure(exception));
                            await ResolveCombatAfterFailedActionAsync(agentId, sessionState, exception, stoppingToken)
                                .ConfigureAwait(false);
                            logger.LogError(
                                exception,
                                "Autonomous action failed for agent {AgentId}; no action was sent for this prompt.",
                                agentId);
                        }
                    }
                }
                continue;
            }
            if (sessionEvent.Event.Kind == "SynchronizedShipStatus")
            {
                continue;
            }
            if (sessionEvent.Event.Kind != "ServerPrompt")
            {
                continue;
            }

            if (DateTimeOffset.UtcNow - sessionEvent.Event.Timestamp > MaximumCommandPromptAge)
            {
                stalePromptRecoveryPending = true;
                statusStore?.SetActivity(agentId, "Ignored a stale queued game prompt");
                logger.LogDebug(
                    "Ignored stale queued game prompt for agent {AgentId}; event age exceeded {MaximumAgeSeconds} seconds.",
                    agentId,
                    MaximumCommandPromptAge.TotalSeconds);
                continue;
            }

            lastObservedPromptAt = sessionEvent.Event.Timestamp;
            stalePromptRecoveryPending = false;
            string promptSurface = sessionEvent.Event.PromptSurface ?? string.Empty;
            bool hasClassifiedPromptSurface = TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                promptSurface,
                out string classifiedSurface);
            if (hasClassifiedPromptSurface)
            {
                promptSurface = classifiedSurface;
            }
            if (string.Equals(promptSurface, "Command", StringComparison.OrdinalIgnoreCase) && loginSession is not { IsAuthenticated: false })
            {
                _loginInProgress = false;
            }
            string observedPromptSurface = hasClassifiedPromptSurface
                ? promptSurface
                : $"unclassified (raw text omitted; length={promptSurface.Length})";

            if (loginFailed)
            {
                continue;
            }

            if (loginCredentials is not null &&
                loginSession is { IsAuthenticated: true } &&
                string.Equals(promptSurface, "GameSelection", StringComparison.OrdinalIgnoreCase))
            {
                // The game dropped the player back to the TWGS menu (it does this after five idle minutes). The
                // connection is still logged in to TWGS, so only the game has to be selected again.
                await StopScriptsAfterGameExitAsync(agentId, stoppingToken).ConfigureAwait(false);
                promptsHandled = 0;
                lastCommandPromptAt = null;
                pendingCommandPromptAt = null;
                lastLoginPromptAt = null;
                lastLoginPromptAnswered = false;
                lastLoginPromptSurface = null;
                lastPortTradeRecoveryPromptSurface = null;
                sessionState.Reset();
                loginSession = new AutonomousExistingAccountLoginSession(loginCredentials, reenteringGame: true);
                statusStore?.SetActivity(
                    agentId,
                    "The game returned the ship to the TWGS menu (idle timeout); re-entering the game");
                logger.LogWarning(
                    "Agent {AgentId} was returned to the TWGS game menu; re-entering the game.",
                    agentId);
            }

            if (loginSession is { IsAuthenticated: false } && loginNameCorrupted)
            {
                // Typed nothing more on this connection: the server's idle timeout drops it, and the reconnect logs in
                // from a clean prompt. TWGS may instead accept the mangled name as a new user and wait at its game menu
                // (observed 2026-11-26: "QQTRADER..." sat there for minutes): quit TWGS from that menu, never pick a game.
                if (string.Equals(promptSurface, "GameSelection", StringComparison.OrdinalIgnoreCase) &&
                    !corruptedLoginQuitSent &&
                    loginInputSender is not null)
                {
                    corruptedLoginQuitSent = true;
                    try
                    {
                        await loginInputSender.SendLoginInputAsync(agentId, "Q"u8.ToArray(), stoppingToken).ConfigureAwait(false);
                        statusStore?.SetActivity(agentId, "Quit the TWGS menu after a mangled login name; reconnecting cleanly");
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "Agent {AgentId}: could not quit the TWGS menu after a mangled login.", agentId);
                    }
                }
                continue;
            }
            if (loginSession is { IsAuthenticated: false } &&
                loginCredentials is not null &&
                string.Equals(promptSurface, "BBSName", StringComparison.OrdinalIgnoreCase) &&
                // Only once our name went out on this connection: the first prompt after a reconnect still carries the
                // old screen's text (observed 2026-11-26: "QQQTimed out...Telnet connection detected." halted every login).
                bbsNameSent &&
                IsCorruptedLoginNameEcho(RawPromptText(sessionEvent.Event), loginCredentials.LoginName))
            {
                // A stray key typed ahead of the BBS name makes TWGS log in a different user. Observed 2026-11-26:
                // "XSolisSolionKqacab" entered a dead stray character, christened its new ship and joined the corp.
                // Never select a game or send a password after a corrupted name.
                loginNameCorrupted = true;
                statusStore?.SetActivity(agentId,
                    "Login name echo did not match the saved login name; waiting for the server to drop this connection");
                logger.LogWarning(
                    "Agent {AgentId}: the server echoed a different login name than the saved one; login halted on this connection.",
                    agentId);
                continue;
            }

            // The server echoes the typed password on its prompt line ("Password? ********"), sometimes seconds later,
            // outside the duplicate window below; the echo is not a new prompt (observed 2026-11-26: a login stopped on
            // its own echo). A genuinely repeated prompt (no mask characters) still stops the login.
            if (loginSession is { IsAuthenticated: false } &&
                string.Equals(promptSurface, "Password", StringComparison.OrdinalIgnoreCase) &&
                IsMaskedPasswordEcho(RawPromptText(sessionEvent.Event)))
            {
                continue;
            }

            if (loginSession is { IsAuthenticated: false })
            {
                if (string.Equals(
                        lastLoginPromptSurface,
                        promptSurface,
                        StringComparison.OrdinalIgnoreCase) &&
                    lastLoginPromptAt is { } previousPromptAt &&
                    sessionEvent.Event.Timestamp >= previousPromptAt &&
                    sessionEvent.Event.Timestamp - previousPromptAt <= TimeSpan.FromSeconds(1) &&
                    // The server re-asks for a rejected alias immediately; that re-prompt is not a duplicate observation.
                    // Likewise a [Pause] after we answered the last one is the next screen: Game X shows "Who's
                    // Playing [Pause]" and "[Pause] - Delete messages?" in the same second, and dropping the second
                    // left four of five members idle for four minutes at login until the inactivity warning
                    // (observed 2026-11-26).
                    // "Answered" is tracked in processing order, not by comparing clocks.
                    !(promptSurface is "TraderAliasName" or "Pause" && lastLoginPromptAnswered))
                {
                    continue;
                }

                lastLoginPromptSurface = promptSurface;
                lastLoginPromptAt = sessionEvent.Event.Timestamp;
                lastLoginPromptAnswered = false;
                try
                {
                    AutonomousExistingAccountLoginResult loginResult = await loginSession.HandlePromptAsync(
                        promptSurface,
                        (input, token) => loginInputSender!.SendLoginInputAsync(agentId, input, token),
                        stoppingToken).ConfigureAwait(false);
                    if (loginResult == AutonomousExistingAccountLoginResult.DeclinedAccountCreation)
                    {
                        loginFailed = true;
                        statusStore?.SetActivity(
                            agentId,
                            "Login blocked: existing character not recognized; declined new-character creation");
                        logger.LogWarning(
                            "Autonomous login for agent {AgentId} stopped after safely declining new-character creation.",
                            agentId);
                        if (episodeSupervisor is not null)
                        {
                            await EndManagedEpisodeAsync(
                                    agentId,
                                    EpisodeStatus.Error,
                                    "Login blocked: existing character not recognized; declined new-character creation.",
                                    stoppingToken)
                                .ConfigureAwait(false);
                            return;
                        }
                        continue;
                    }
                    if (loginResult == AutonomousExistingAccountLoginResult.Authenticated)
                    {
                        _loginInProgress = false;
                    }
                    if (loginResult != AutonomousExistingAccountLoginResult.Authenticated)
                    {
                        if (loginResult == AutonomousExistingAccountLoginResult.InputSent)
                        {
                            lastLoginPromptAnswered = true;
                            if (string.Equals(promptSurface, "BBSName", StringComparison.OrdinalIgnoreCase))
                            {
                                bbsNameSent = true;
                            }
                        }
                        if (loginResult == AutonomousExistingAccountLoginResult.Ignored &&
                            !hasClassifiedPromptSurface &&
                            !unclassifiedLoginPromptLogged)
                        {
                            logger.LogWarning(
                                "Autonomous login for agent {AgentId} ignored an unclassified terminal surface (textLength={TextLength}); no input was sent and raw text was omitted.",
                                agentId,
                                promptSurface.Length);
                            unclassifiedLoginPromptLogged = true;
                        }

                        statusStore?.SetActivity(
                            agentId,
                            loginResult == AutonomousExistingAccountLoginResult.InputSent
                                ? $"Submitted {promptSurface} input from the saved login profile"
                                : $"Waiting for a recognized login prompt; observed surface: " +
                                  observedPromptSurface);
                        continue;
                    }

                    _loginFailureCount = 0;
                    statusStore?.SetActivity(agentId, "Login authenticated; checking live session");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    loginFailed = true;
                    promptsHandled++;
                    statusStore?.SetActivity(agentId, $"Login blocked: {exception.Message}");
                    logger.LogError(
                        exception,
                        "Autonomous login stopped for agent {AgentId}; no account-creation or unsupported input was sent.",
                        agentId);
                    // A transient login failure (the proxy still reconnecting, a menu redrawn twice during a restart)
                    // is retried; observed: two of five corp members ended their episodes over one failed login.
                    if (episodeSupervisor is not null && ++_loginFailureCount >= MaximumLoginFailures)
                    {
                        await EndManagedEpisodeAsync(
                                agentId,
                                EpisodeStatus.Error,
                                $"Login blocked: {exception.Message}",
                                stoppingToken)
                            .ConfigureAwait(false);
                        return;
                    }
                    loginFailed = false;
                    loginNameCorrupted = false;
                corruptedLoginQuitSent = false;
                    corruptedLoginQuitSent = false;
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
                    // Retry from a clean login: the half-finished sequence no longer matches the server (observed
                    // 2026-11-26: after a failed send during a reconnect, a game letter was typed into the name prompt).
                    loginSession = CreateLoginSession(loginCredentials);
                    lastLoginPromptSurface = null;
                    lastLoginPromptAt = null;
                    lastLoginPromptAnswered = false;
                    continue;
                }
            }

            if (string.Equals(promptSurface, "CombatAction", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowGameActions)
                {
                    statusStore?.SetActivity(agentId, "In combat; game actions are not approved");
                    continue;
                }
                try
                {
                    await ResolveCombatAsync(
                            agentId,
                            sessionState,
                            sessionEvent.Event.CurrentSector,
                            TimeSpan.Zero,
                            stoppingToken)
                        .ConfigureAwait(false);
                    lastStallRecoveryPromptAt = sessionEvent.Event.Timestamp;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(agentId, $"Fleeing combat failed: {exception.Message}");
                    logger.LogError(exception, "Could not flee combat for agent {AgentId}.", agentId);
                }
                continue;
            }

            if (string.Equals(promptSurface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                // A running script may answer this itself (mombot does); the heartbeat watchdog declines it if not.
                if (!allowGameActions ||
                    await IsReviewedScriptRunningAsync(agentId, stoppingToken).ConfigureAwait(false))
                {
                    statusStore?.SetActivity(agentId, "Left the warp confirmation to the running script");
                    continue;
                }

                try
                {
                    await DeclineWarpConfirmationAsync(
                        agentId,
                        sessionState,
                        "Declined a warp with no known route and stopped the active travel plan",
                        stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(agentId, $"Declining the warp failed: {exception.Message}");
                    logger.LogError(exception, "Could not decline a warp confirmation for agent {AgentId}.", agentId);
                }
                continue;
            }

            // A running reviewed script (World Trade, Dock Shopper) owns these dialogs; answering them here offered 0 for
            // every World Trade purchase and stopped its autopilot moves part-way, stalling the script.
            if (IsScriptOwnedPromptSurface(promptSurface) &&
                await IsReviewedScriptRunningAsync(agentId, stoppingToken).ConfigureAwait(false))
            {
                statusStore?.SetActivity(agentId, $"Left the {promptSurface} prompt to the running script");
                continue;
            }

            if (string.Equals(promptSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowGameActions)
                {
                    statusStore?.SetActivity(agentId, "Hostile fighters encountered; game actions are not approved");
                    continue;
                }
                if (lastFighterEncounterPromptAt == sessionEvent.Event.Timestamp)
                {
                    continue;
                }

                lastFighterEncounterPromptAt = sessionEvent.Event.Timestamp;
                if (sessionEvent.Event.CurrentSector is > 0 and { } guardedSector)
                {
                    // Toll or hostile fighters guard this sector; plan around it for a while.
                    _combatSectors[guardedSector] = DateTimeOffset.UtcNow + CombatSectorAvoidDuration;
                }
                sessionState.LastFighterEncounterAt = DateTimeOffset.UtcNow;
                try
                {
                    await commandSender.SendAsync(
                        agentId,
                        new GameCommandRequest(GameCommand.ResolveFighterEncounter),
                        stoppingToken).ConfigureAwait(false);
                    statusStore?.SetActivity(
                        agentId,
                        "Fighter encounter resolved: paid the toll if one was offered, otherwise retreated (never attacks)");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(agentId, $"Fighter encounter response failed: {exception.Message}");
                    logger.LogError(exception, "Could not answer a fighter encounter for agent {AgentId}.", agentId);
                }
                continue;
            }

            if (string.Equals(promptSurface, "PortTradeQuantity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(promptSurface, "PortTradeOffer", StringComparison.OrdinalIgnoreCase))
            {
                if (sessionState.PendingPortTrade is not null ||
                    string.Equals(
                        lastPortTradeRecoveryPromptSurface,
                        promptSurface,
                        StringComparison.OrdinalIgnoreCase) ||
                    lastCommandPromptAt is { } handledCommandAt &&
                    sessionEvent.Event.Timestamp <= handledCommandAt)
                {
                    continue;
                }

                lastPortTradeRecoveryPromptSurface = promptSurface;
                if (commandSender is not IAutonomousPortTradePromptRecovery portTradeRecovery)
                {
                    statusStore?.SetActivity(
                        agentId,
                        "Untracked port trade prompt requires safe recovery support");
                    logger.LogWarning(
                        "Agent {AgentId} is at an untracked port trade prompt, but its command sender does not support safe recovery.",
                        agentId);
                    continue;
                }

                try
                {
                    TradeProduct? followUpBuyProduct = null;
                    long? recoveryAvailableCredits = null;
                    GameSnapshot? recoveryStartingSnapshot = null;
                    int? recoveryTradeSector = null;
                    AutonomousPortTradeOpportunity? recoveryOpportunity = null;
                    GameSituationReport recoverySituation =
                        await situationProvider.CaptureSituationAsync(agentId, stoppingToken)
                            .ConfigureAwait(false);
                    if (recoverySituation.Snapshot is { } recoverySnapshot &&
                        GameSnapshotValidation.IsValid(recoverySnapshot))
                    {
                        recoveryAvailableCredits = recoverySnapshot.SynchronizedCredits;
                        recoveryStartingSnapshot = recoverySnapshot;
                        recoveryTradeSector = recoverySnapshot.CurrentSector;
                    }

                    DateTimeOffset recoveryNow = DateTimeOffset.UtcNow;
                    if (sessionState.ActivePortTradeAttempt is { } activeTradeAttempt &&
                        recoveryNow >= activeTradeAttempt.StartedAt &&
                        recoveryNow - activeTradeAttempt.StartedAt <= PortTradeRecoveryContextMaximumAge &&
                        (recoveryTradeSector is null || recoveryTradeSector == activeTradeAttempt.Sector))
                    {
                        recoveryOpportunity = activeTradeAttempt.Opportunity;
                        recoveryStartingSnapshot = activeTradeAttempt.StartingSnapshot;
                        recoveryAvailableCredits = activeTradeAttempt.StartingSnapshot.SynchronizedCredits;
                        recoveryTradeSector = activeTradeAttempt.Sector;
                        followUpBuyProduct = recoveryOpportunity.FollowUpBuyProduct ??
                            (recoveryOpportunity.SellingExistingCargo
                                ? null
                                : recoveryOpportunity.Product);
                    }
                    else if (portTradeOpportunityProvider is not null &&
                        recoveryStartingSnapshot is { CurrentSector: { } recoverySector } opportunitySnapshot)
                    {
                        recoveryOpportunity =
                            await portTradeOpportunityProvider.GetOpportunityAsync(
                                recoverySector,
                                sessionState.PreviousSector,
                                nextSector: null,
                                opportunitySnapshot,
                                stoppingToken,
                                sessionState.PortTradeAttemptedSectors).ConfigureAwait(false);
                        if (recoveryOpportunity is not null &&
                            (recoveryOpportunity.TradeSector is null ||
                             recoveryOpportunity.TradeSector == recoverySector))
                        {
                            followUpBuyProduct = recoveryOpportunity.FollowUpBuyProduct ??
                                (recoveryOpportunity.SellingExistingCargo
                                    ? null
                                    : recoveryOpportunity.Product);
                        }
                        else
                        {
                            recoveryOpportunity = null;
                        }
                    }

                    await portTradeRecovery.RecoverUntrackedPortTradeAsync(
                        agentId,
                        sessionEvent.Event.Timestamp,
                        followUpBuyProduct: followUpBuyProduct,
                        cancellationToken: stoppingToken,
                        availableCredits: recoveryAvailableCredits,
                        requestedProduct: recoveryOpportunity?.Product,
                        sellingExistingCargo: recoveryOpportunity?.SellingExistingCargo ?? false)
                        .ConfigureAwait(false);
                    if (recoveryOpportunity is not null &&
                        recoveryStartingSnapshot is not null &&
                        recoveryTradeSector is { } verifiedTradeSector)
                    {
                        sessionState.PortTradeAttemptedSectors.Add(verifiedTradeSector);
                        sessionState.PendingPortTrade = new PendingPortTrade(
                            verifiedTradeSector,
                            recoveryOpportunity,
                            recoveryStartingSnapshot,
                            DateTimeOffset.UtcNow);
                        sessionState.PendingShipStatusRefreshSentAt = null;
                        statusStore?.SetActivity(
                            agentId,
                            "Recovered an untracked trade and am awaiting a fresh snapshot to verify it",
                            recoverySituation);
                        logger.LogInformation(
                            "Recovered an untracked port-trade prompt for agent {AgentId} at sector {Sector}; a fresh ship snapshot is required to verify the transaction.",
                            agentId,
                            verifiedTradeSector);
                    }
                    else
                    {
                        statusStore?.SetActivity(
                            agentId,
                            "Handled an untracked port-trade prompt and returned to the Command prompt");
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(
                        agentId,
                        $"Untracked port trade recovery failed: {exception.Message}");
                    logger.LogError(
                        exception,
                        "Could not safely recover an untracked port trade for agent {AgentId}.",
                        agentId);
                }

                continue;
            }

            if (string.Equals(promptSurface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                GameSituationReport autopilotPromptSituation =
                    await situationProvider.CaptureSituationAsync(agentId, stoppingToken)
                        .ConfigureAwait(false);
                AutonomousTestActionResult autopilotResult =
                    await HandleAutopilotConfirmationPromptAsync(
                        agentId,
                        sessionState,
                        autopilotPromptSituation,
                        promptsHandled,
                        stoppingToken).ConfigureAwait(false);
                if (autopilotResult == AutonomousTestActionResult.Handled)
                {
                    promptsHandled++;
                }
                else if (autopilotResult == AutonomousTestActionResult.WaitingForFreshPrompt)
                {
                    pendingCommandPromptAt = sessionEvent.Event.Timestamp;
                }

                continue;
            }

            if (string.Equals(promptSurface, "NavPointSelection", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowGameActions)
                {
                    statusStore?.SetActivity(
                        agentId,
                        "NavPoint selection requires game-action approval");
                    continue;
                }

                if (!HasRemainingActionBudget(promptsHandled))
                {
                    statusStore?.SetActivity(agentId, "Autonomous action limit reached");
                    continue;
                }

                try
                {
                    await commandSender.SendAsync(
                        agentId,
                        new GameCommandRequest(GameCommand.ExitNavPointSelection),
                        stoppingToken).ConfigureAwait(false);
                    promptsHandled++;
                    statusStore?.SetActivity(
                        agentId,
                        "Exited NavPoint selection without changing course");
                    logger.LogInformation(
                        "Exited the NavPoint selection prompt without setting a course for agent {AgentId}.",
                        agentId);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(
                        agentId,
                        $"NavPoint selection exit failed: {exception.Message}");
                    logger.LogError(
                        exception,
                        "Could not safely exit the NavPoint selection prompt for agent {AgentId}.",
                        agentId);
                }

                continue;
            }

            if (string.Equals(promptSurface, "StopInSector", StringComparison.OrdinalIgnoreCase))
            {
                GameSituationReport stopPromptSituation =
                    await situationProvider.CaptureSituationAsync(agentId, stoppingToken)
                        .ConfigureAwait(false);
                if (!allowGameActions)
                {
                    statusStore?.SetActivity(
                        agentId,
                        "Stop-in-sector response requires game-action approval",
                        stopPromptSituation);
                    continue;
                }

                if (!HasRemainingActionBudget(promptsHandled))
                {
                    statusStore?.SetActivity(
                        agentId,
                        "Autonomous action limit reached",
                        stopPromptSituation);
                    continue;
                }

                if (!IsStopInSectorPromptEligible(stopPromptSituation))
                {
                    statusStore?.SetActivity(
                        agentId,
                        "Waiting for a fresh authenticated Stop-in-sector prompt",
                        stopPromptSituation);
                    continue;
                }

                DateTimeOffset stopPromptObservedAt = stopPromptSituation.CurrentPromptObservedAt!.Value;
                if (sessionState.LastHandledStopPromptAt == stopPromptObservedAt)
                {
                    continue;
                }

                try
                {
                    await commandSender.SendAsync(
                        agentId,
                        new GameCommandRequest(GameCommand.StopAtCurrentSector),
                        stoppingToken).ConfigureAwait(false);
                    sessionState.LastHandledStopPromptAt = stopPromptObservedAt;
                    promptsHandled++;
                    statusStore?.RecordDecision(
                        agentId,
                        "Stopped at current sector",
                        GameCommand.StopAtCurrentSector.ToString(),
                        "Stop after this one-hop movement and recheck local port-trade opportunities.",
                        stopPromptSituation);
                    logger.LogInformation(
                        "Stopped the TWX autopilot at the current sector for agent {AgentId}; trade opportunities will be rechecked before another move.",
                        agentId);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(
                        agentId,
                        $"Stop-in-sector response failed: {exception.Message}",
                        stopPromptSituation);
                    logger.LogError(
                        exception,
                        "Could not stop the TWX autopilot at the current sector for agent {AgentId}.",
                        agentId);
                }
                continue;
            }

            if (!string.Equals(promptSurface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(promptSurface, "Citadel", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(promptSurface, "Planet", StringComparison.OrdinalIgnoreCase))
                {
                    sessionState.FedSpaceFastStartSkipped = true;
                }
                // A running Dock Shopper can stall at a [Pause] it never answers; keep heartbeat cycles running so the
                // shopper stage can continue it.
                if (string.Equals(promptSurface, "Pause", StringComparison.OrdinalIgnoreCase) &&
                    sessionState.StarDockShopperStage != StarDockShopperStage.Inactive)
                {
                    pendingCommandPromptAt = sessionEvent.Event.Timestamp;
                }
                continue;
            }

            lastPortTradeRecoveryPromptSurface = null;
            if (sessionState.ActivePortTradeAttempt is { } expiringTradeAttempt &&
                DateTimeOffset.UtcNow >= expiringTradeAttempt.StartedAt &&
                DateTimeOffset.UtcNow - expiringTradeAttempt.StartedAt > PortTradeRecoveryContextMaximumAge)
            {
                sessionState.ActivePortTradeAttempt = null;
            }

            if (lastCommandPromptAt == sessionEvent.Event.Timestamp ||
                !HasRemainingActionBudget(promptsHandled))
            {
                continue;
            }

            if (sessionState.WorldTradeModeStarted &&
                DateTimeOffset.UtcNow - sessionEvent.Event.Timestamp > WorldTradePromptBacklogAge)
            {
                // World Trade produces a Command prompt every second or two and each full cycle takes ~0.7s, so old
                // ones pile up; skipping them keeps urgent prompts (a combat attack waited 44s) from queueing behind.
                continue;
            }

            lastCommandPromptAt = sessionEvent.Event.Timestamp;
            statusStore?.SetActivity(agentId, "Checking authenticated Command prompt");
            try
            {
                AutonomousTestActionResult actionResult =
                    await RunTestActionAsync(
                        agentId,
                        sessionState,
                        promptsHandled,
                        stoppingToken).ConfigureAwait(false);
                if (actionResult == AutonomousTestActionResult.Handled)
                {
                    promptsHandled++;
                }
                if (ShouldRetryOnPresenceHeartbeat(actionResult, sessionState))
                {
                    pendingCommandPromptAt = sessionEvent.Event.Timestamp;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                promptsHandled++;
                actionObjectiveProvider?.RequestStrategicReview(
                    agentId,
                    $"A pilot action failed and requires strategic review: {exception.Message}");
                statusStore?.SetActivity(agentId, FormatActionFailure(exception));
                await ResolveCombatAfterFailedActionAsync(agentId, sessionState, exception, stoppingToken)
                    .ConfigureAwait(false);
                logger.LogError(
                    exception,
                    "Autonomous action failed for agent {AgentId}; no action was sent for this prompt.",
                    agentId);
            }
        }
    }

    private static DateTimeOffset? GetHeartbeatPromptObservedAt(ProxyGameEvent gameEvent) =>
        gameEvent.Metadata is { } metadata &&
        metadata.TryGetValue("promptObservedAt", out string? value) &&
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out DateTimeOffset observedAt)
            ? observedAt
            : null;

    private static bool IsHeartbeatCurrentPromptConfirmed(ProxyGameEvent gameEvent) =>
        gameEvent.Metadata is { } metadata &&
        metadata.TryGetValue("promptIsCurrent", out string? value) &&
        bool.TryParse(value, out bool isCurrent) &&
        isCurrent;

    private async Task<AutonomousGameLoginCredentials> EnsureNewCharacterIdentityAsync(
        AutonomousGameLoginCredentials credentials,
        CancellationToken cancellationToken)
    {
        IAutonomousLoginIdentityProvider identityProvider = loginIdentityProvider
            ?? throw new InvalidOperationException(
                "New-character creation requires the configured local model to choose an identity.");
        AutonomousLoginCredentialStore credentialStore =
            !string.IsNullOrWhiteSpace(credentials.CredentialProfilePath)
                ? new AutonomousLoginCredentialStore(credentials.CredentialProfilePath)
                : loginCredentialStore
                    ?? throw new InvalidOperationException(
                        "New-character identity cannot be saved because the login credential store is unavailable.");
        // Naming is a trivial task, so it uses the fast reactive model rather than the Pilot model.
        var modelConfiguration = new ModelConfiguration(
            "Ollama",
            string.IsNullOrWhiteSpace(_identityModelName) ? _pilotModelName : _identityModelName,
            modelEndpoint);
        string gameProfile = string.IsNullOrWhiteSpace(credentials.GameProfileKey)
            ? credentials.GameLetter
            : credentials.GameProfileKey;
        // Only the game letter is shared: small models copy profile text such as the learner ID into names.
        string identityContextProfile = $"Game {credentials.GameLetter}";
        var context = new AutonomousLoginIdentityContext(
            "MTC",
            0,
            identityContextProfile,
            credentials.GameLetter,
            credentials.LoginName,
            credentials.TraderAlias);

        string loginName = credentials.LoginName;
        if (string.IsNullOrWhiteSpace(loginName))
        {
            loginName = MakeUniqueLoginName(
                await ChooseValidatedLoginNameAsync(
                    () => identityProvider.ChooseServerLoginNameAsync(modelConfiguration, context, cancellationToken),
                    _ => true,
                    cancellationToken).ConfigureAwait(false)
                ?? CreateFallbackCallsign(),
                agentId);
            await credentialStore.SaveLoginNameAsync(loginName, cancellationToken).ConfigureAwait(false);
            context = context with { ServerLoginName = loginName };
        }

        string traderAlias = credentials.TraderAlias;
        if (string.IsNullOrWhiteSpace(traderAlias))
        {
            traderAlias = await ChooseValidatedLoginNameAsync(
                () => identityProvider.ChooseTraderAliasAsync(modelConfiguration, context, cancellationToken),
                alias => IsAliasDistinctFromLogin(alias, loginName),
                cancellationToken).ConfigureAwait(false) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(traderAlias))
            {
                traderAlias = DeriveDistinctTraderAlias(loginName);
                logger.LogWarning(
                    "The model did not generate a valid trader alias distinct from the login name; using derived alias {TraderAlias}.",
                    traderAlias);
            }

            await credentialStore.SaveTraderAliasAsync(
                gameProfile,
                traderAlias,
                cancellationToken).ConfigureAwait(false);
            context = context with { TraderAlias = traderAlias };
            // Born with the name: a personality of its own (user, 2026-11-27).
            await EnsurePersonalityAsync(agentId, traderAlias, cancellationToken).ConfigureAwait(false);
        }

        string shipName = credentials.ShipName;
        if (string.IsNullOrWhiteSpace(shipName))
        {
            shipName = await ChooseValidatedIdentityAsync(
                    () => identityProvider.ChooseShipNameAsync(modelConfiguration, context, cancellationToken),
                    value => ValidateGeneratedCharacterName(value, "ship name"),
                    _ => true,
                    cancellationToken).ConfigureAwait(false)
                ?? DeriveCharacterName(traderAlias, "Voyager");
        }

        string homePlanetName = credentials.HomePlanetName;
        if (string.IsNullOrWhiteSpace(homePlanetName))
        {
            homePlanetName = await ChooseValidatedIdentityAsync(
                    () => identityProvider.ChooseHomePlanetNameAsync(modelConfiguration, context, cancellationToken),
                    value => ValidateGeneratedCharacterName(value, "home planet name"),
                    _ => true,
                    cancellationToken).ConfigureAwait(false)
                ?? DeriveCharacterName(traderAlias, "Haven");
        }

        if (string.IsNullOrWhiteSpace(credentials.ShipName) ||
            string.IsNullOrWhiteSpace(credentials.HomePlanetName))
        {
            await credentialStore.SaveCharacterNamesAsync(
                gameProfile,
                shipName,
                homePlanetName,
                cancellationToken).ConfigureAwait(false);
        }

        return credentials with
        {
            LoginName = loginName,
            TraderAlias = traderAlias,
            ShipName = shipName,
            HomePlanetName = homePlanetName
        };
    }

    private Task<string?> ChooseValidatedLoginNameAsync(
        Func<Task<string>> choose,
        Func<string, bool> accept,
        CancellationToken cancellationToken) =>
        ChooseValidatedIdentityAsync(
            choose,
            value => ValidateGeneratedLoginName(NormalizeGeneratedLoginName(value)),
            accept,
            cancellationToken);

    /// <summary>
    /// Keeps the leading run of ASCII letters, so replies such as "EclipticExile - extra" become "EclipticExile".
    /// </summary>
    public static string NormalizeGeneratedLoginName(string value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        int length = 0;
        while (length < trimmed.Length && char.IsAsciiLetter(trimmed[length]))
        {
            length++;
        }
        return trimmed[..Math.Min(length, 20)];
    }

    /// <summary>
    /// Appends six letters derived from the agent ID so model-chosen login names cannot collide with an existing BBS
    /// account (a collision makes the server ask for that account's password). The login name is not shown in game.
    /// </summary>
    public static string MakeUniqueLoginName(string baseName, string agentId)
    {
        string stem = NormalizeGeneratedLoginName(baseName);
        if (stem.Length < 3)
        {
            stem = CreateFallbackCallsign();
        }
        stem = stem[..Math.Min(stem.Length, 14)];
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(agentId));
        var suffix = new char[6];
        for (int index = 0; index < suffix.Length; index++)
        {
            char letter = (char)('a' + hash[index] % 26);
            suffix[index] = index == 0 ? char.ToUpperInvariant(letter) : letter;
        }
        return stem + new string(suffix);
    }

    /// <summary>A random pronounceable PascalCase callsign of 6-15 letters, used when the model cannot produce one.</summary>
    public static string CreateFallbackCallsign()
    {
        string[] starts = ["Kor", "Vel", "Tan", "Mir", "Sol", "Dra", "Zen", "Lys", "Quo", "Bren", "Cal", "Ory"];
        string[] ends = ["ax", "en", "ion", "ara", "ix", "on", "eth", "ul", "is", "ane", "or", "yn"];
        string Part() => starts[Random.Shared.Next(starts.Length)] + ends[Random.Shared.Next(ends.Length)];
        return Part() + Part();
    }

    private async Task<string?> ChooseValidatedIdentityAsync(
        Func<Task<string>> choose,
        Func<string, string> validate,
        Func<string, bool> accept,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < MaximumLoginIdentityAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string candidate;
            try
            {
                candidate = validate(await choose().ConfigureAwait(false));
            }
            catch (InvalidDataException exception)
            {
                logger.LogWarning("Generated identity attempt {Attempt} was rejected: {Reason}", attempt + 1, exception.Message);
                continue;
            }
            if (accept(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>A 3-30 character letters-and-spaces name built from the trader alias.</summary>
    public static string DeriveCharacterName(string traderAlias, string suffix)
    {
        string name = $"{traderAlias} {suffix}";
        return name.Length <= 30 ? name : name[..30].TrimEnd();
    }

    /// <summary>
    /// A letters-only alias of 3-20 characters that neither contains nor is contained in <paramref name="loginName"/>;
    /// TradeWars servers reject an alias that contains the BBS login name.
    /// </summary>
    public static string DeriveDistinctTraderAlias(string loginName)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            string alias = CreateFallbackCallsign();
            if (IsAliasDistinctFromLogin(alias, loginName))
            {
                return alias;
            }
        }

        return IsAliasDistinctFromLogin("Starfarer", loginName) ? "Starfarer" : "Wayfinder";
    }

    public static bool IsAliasDistinctFromLogin(string alias, string loginName) =>
        string.IsNullOrEmpty(loginName) ||
        !alias.Contains(loginName, StringComparison.OrdinalIgnoreCase) &&
        !loginName.Contains(alias, StringComparison.OrdinalIgnoreCase);

    private static string ValidateGeneratedLoginName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length is < 3 or > 20 ||
            value.Any(character => !char.IsAsciiLetter(character)))
        {
            throw new InvalidDataException(
                "The model generated an invalid login name; it must contain 3-20 ASCII letters.");
        }

        return value;
    }

    private static string ValidateGeneratedCharacterName(string value, string nameType)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length is < 3 or > 30 ||
            value != value.Trim() ||
            value.Any(character => !char.IsAsciiLetter(character) && character != ' '))
        {
            throw new InvalidDataException(
                $"The model generated an invalid {nameType}; it must contain 3-30 ASCII letters and spaces.");
        }

        return value;
    }

    private volatile bool _loginInProgress;

    private enum StalledPromptRecovery
    {
        None,
        Recovered,
        ReprocessPrompt
    }

    /// <summary>
    /// Watchdog for prompts nobody answers. The game drops a player who sends nothing for five minutes back to the
    /// TWGS menu, so a script waiting on a question it does not handle (World Trade at "Do you really want to warp
    /// there?") costs the whole session.
    /// </summary>
    private async Task<StalledPromptRecovery> TryRecoverStalledPromptAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        int? promptSector,
        string surface,
        TimeSpan stalledFor,
        CancellationToken cancellationToken)
    {
        if (_loginInProgress && !surface.Equals("Command", StringComparison.OrdinalIgnoreCase))
        {
            // A stale in-game prompt from before a disconnect: the screen is the login now, and backing out would type
            // into the name prompt (observed 2026-11-26: "QQQ" ahead of the CEO's login name).
            return StalledPromptRecovery.None;
        }
        if (surface.Equals("WarpConfirmation", StringComparison.OrdinalIgnoreCase) &&
            stalledFor >= StalledQuestionDelay)
        {
            await StopScriptsAfterGameExitAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            await DeclineWarpConfirmationAsync(
                currentAgentId,
                sessionState,
                $"The warp question went unanswered for {stalledFor.TotalSeconds:0} seconds; declined it and stopped any running script.",
                cancellationToken).ConfigureAwait(false);
            return StalledPromptRecovery.Recovered;
        }

        if (surface.Equals("FighterDeployQuantity", StringComparison.OrdinalIgnoreCase) &&
            stalledFor >= StalledQuestionDelay)
        {
            // Nothing the agent runs leaves this open for 10 seconds; it was reached by a stray F at Command.
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.LeaveFighterDeploymentUnchanged),
                cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, "Left an unanswered fighter-deployment prompt unchanged");
            return StalledPromptRecovery.Recovered;
        }

        if (surface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase) &&
            stalledFor >= StalledQuestionDelay)
        {
            await ResolveCombatAsync(currentAgentId, sessionState, promptSector, stalledFor, cancellationToken)
                .ConfigureAwait(false);
            return StalledPromptRecovery.Recovered;
        }

        if (surface.Equals("FighterEncounter", StringComparison.OrdinalIgnoreCase) &&
            stalledFor >= StalledQuestionDelay)
        {
            sessionState.LastFighterEncounterAt = DateTimeOffset.UtcNow;
            if (promptSector is > 0 and { } guardedSector)
            {
                _combatSectors[guardedSector] = DateTimeOffset.UtcNow + CombatSectorAvoidDuration;
            }
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.ResolveFighterEncounter),
                cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(
                currentAgentId,
                "Unanswered fighter encounter resolved: paid the toll if offered, otherwise retreated");
            return StalledPromptRecovery.Recovered;
        }

        if (surface.Equals("Command", StringComparison.OrdinalIgnoreCase) &&
            stalledFor >= IdleCommandPromptTimeout &&
            (gameScriptRunner is null ||
             !await gameScriptRunner.IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken)
                 .ConfigureAwait(false)))
        {
            // Nothing answered a Command prompt for a minute (observed: two idle minutes after a port trade that
            // had nothing to buy). Run a fresh decision cycle before the server's five-minute idle kick.
            statusStore?.SetActivity(
                currentAgentId,
                $"Command prompt idle for {stalledFor.TotalSeconds:0}s; starting a fresh decision cycle");
            return StalledPromptRecovery.ReprocessPrompt;
        }

        bool worldTradeRunning = gameScriptRunner is not null &&
                                 await gameScriptRunner.IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken)
                                     .ConfigureAwait(false);
        if (!worldTradeRunning &&
            stalledFor >= StalledMenuTimeout &&
            !surface.Equals("Command", StringComparison.OrdinalIgnoreCase))
        {
            // A routine stopped inside a submenu (observed: the Sol hardware menu after a fuel purchase attempt) and
            // nothing else answers it; back out before the server's idle kick.
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.BackOutOfStalledMenu),
                cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(
                currentAgentId,
                $"Backed out of the {surface} prompt after {stalledFor.TotalSeconds:0}s unanswered");
            return StalledPromptRecovery.ReprocessPrompt;
        }

        if (stalledFor >= StalledScriptTimeout && worldTradeRunning)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            if (!surface.Equals("Command", StringComparison.OrdinalIgnoreCase))
            {
                // The script left its question open; clear it now (this prompt is not revisited by the watchdog).
                try
                {
                    await commandSender.SendAsync(
                        currentAgentId,
                        new GameCommandRequest(GameCommand.BackOutOfStalledMenu),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Could not clear the prompt World Trade left for agent {AgentId}.", currentAgentId);
                }
            }
            statusStore?.SetActivity(
                currentAgentId,
                $"World Trade stopped: the {surface} prompt sat unanswered for {stalledFor.TotalSeconds:0} seconds");
            logger.LogWarning(
                "World Trade for agent {AgentId} stalled at {Surface} for {Seconds:0}s and was stopped.",
                currentAgentId,
                surface,
                stalledFor.TotalSeconds);
            return StalledPromptRecovery.ReprocessPrompt;
        }

        return StalledPromptRecovery.None;
    }

    private static readonly TimeSpan StalledMenuTimeout = TimeSpan.FromSeconds(60);

    // Sectors the server warned about this run; kept across reconnects because the avoid list lives on the server.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _serverAvoidedSectors = new();

    // Sectors where an alien attacked, with the time until which they are avoided.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTimeOffset> _combatSectors = new();
    // Aliens roam, and a fled-from sector is often the only exit of the pocket the ship fled into (observed: two
    // ships held 30 minutes in dead-end sectors 8205 and 1639); a short shun lets them leave once the alien moves on.
    private static readonly TimeSpan CombatSectorAvoidDuration = TimeSpan.FromMinutes(12);

    private bool IsAvoidedSector(int sector) =>
        _serverAvoidedSectors.ContainsKey(sector) ||
        _combatSectors.TryGetValue(sector, out DateTimeOffset until) && until > DateTimeOffset.UtcNow;

    private IReadOnlySet<int> GetRouteAvoidSectors(AutonomousTestSessionState sessionState)
    {
        var avoid = new HashSet<int>(sessionState.HostileSectors);
        avoid.UnionWith(_team.AvoidSectors);
        avoid.UnionWith(_serverAvoidedSectors.Keys);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        avoid.UnionWith(_combatSectors.Where(entry => entry.Value > now).Select(entry => entry.Key));
        return avoid;
    }

    /// <summary>
    /// Flees an alien combat prompt. The agent never attacks on its own; fleeing ends the encounter or the server
    /// asks again, and the watchdog answers that new prompt too. A script that warped into the fight is stopped.
    /// </summary>
    private async Task FleeCombatAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        int? combatSector,
        TimeSpan promptAge,
        CancellationToken cancellationToken)
    {
        if (combatSector is > 0 and { } attackedIn)
        {
            // Aliens roam, so the sector is avoided for a while rather than forever; this survives reconnects.
            _combatSectors[attackedIn] = DateTimeOffset.UtcNow + CombatSectorAvoidDuration;
        }
        await StopScriptsAfterGameExitAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        sessionState.WorldTradeModeStarted = false;
        sessionState.ActiveScriptObjective = null;
        sessionState.LastFighterEncounterAt = DateTimeOffset.UtcNow;
        // The attacked sector is avoided from now on, so the destination itself stays open: the next plan routes
        // around the fight (blocking it left the ship unable to reach home from the bubble gate for 10 minutes).
        sessionState.Travel = null;
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.FleeCombat),
            cancellationToken).ConfigureAwait(false);
        string activity = $"Fled an alien combat prompt (answered after {promptAge.TotalSeconds:0}s); stopped any running script";
        statusStore?.SetActivity(currentAgentId, activity);
        logger.LogWarning("Agent {AgentId}: {Activity}", currentAgentId, activity);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Combat policy: aliens only. Attack when our fighters overwhelm theirs (3x plus a reserve); kill their fighters
    // with waves sized by a learned loss-per-kill ratio, then try to capture a ship left with no fighters by wearing
    // its shields down in calibrated waves (Game D: captures never fail). Otherwise flee. Every fight is journaled.
    // ------------------------------------------------------------------------------------------------------------

    private const int CombatFighterReserve = 2_000;
    private const int CombatAttackRatio = 3;
    private const int MaximumCombatRounds = 20; // capture hunts finish in several small waves
    // Game X alien ships with no fighters left absorbed 630 (Breen Scout) and 982 (Breen Tradeship) fighters in their
    // force-shield before being destroyed; 100-fighter probes wear that shield down in about ten rounds so we can see
    // whether a shieldless ship is captured instead of destroyed.
    // Probing an empty ship with 100 fighters only made it warp out (Breen Scout Ripa Ciavon, twice); 2,500 clears the
    // 630-982 force-shield and destroys it for the salvage and alignment.
    private const int CaptureProbeFighters = 2_500;
    // Observed on Game X Birds of Prey: 6,450 lost for 6,000 killed (1.075) and 5,697 for 5,027 (1.13).
    private double _learnedLossPerKill = 1.1;
    private const long AlienOddsMinimumKilled = 2_000; // shared samples needed before calculated odds replace the guess
    private const int AlienOddsMinimumSample = 300;    // fighters killed in one fight for it to count as a sample

    /// <summary>An enemy hull's defensive odds: learned from the corp's fights, or its catalog sheet.</summary>
    private double? DefensiveOddsOf(string? enemyHull)
    {
        if (string.IsNullOrWhiteSpace(enemyHull))
        {
            return null;
        }
        if (_team.AlienOdds.TryGetValue(enemyHull, out (double OddsTimesKilled, long Killed) learned) &&
            learned.Killed >= AlienOddsMinimumKilled)
        {
            return learned.OddsTimesKilled / learned.Killed;
        }
        return CorpFleetPlanner.SpecFor(enemyHull, _team.ShipSpecs) is { Source: ShipSpec.CatalogSource } catalog
            ? catalog.DefensiveOdds
            : null;
    }

    /// <summary>
    /// Fighters we expect to lose per enemy fighter killed (user, 2026-11-27: capture math from the hulls' odds rather
    /// than a guess): their defensive odds over our offensive odds when both are known, else the learned rate.
    /// </summary>
    private (double Rate, bool Calculated) LossPerKillAgainst(string currentAgentId, string? enemyHull)
    {
        ShipSpec? ours = _team.ShipTypes.TryGetValue(currentAgentId, out string? ourHull)
            ? CorpFleetPlanner.SpecFor(ourHull, _team.ShipSpecs)
            : null;
        return CorpFleetPlanner.LossPerKill(ours, DefensiveOddsOf(enemyHull)) is { } calculated
            ? (calculated, true)
            : (_learnedLossPerKill, false);
    }

    private async Task ResolveCombatAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        int? combatSector,
        TimeSpan promptAge,
        CancellationToken cancellationToken,
        CombatEncounterState? knownEncounter = null,
        string? targetName = null)
    {
        if (gameScriptRunner is not IAutonomousCombatOperations combat)
        {
            await FleeCombatAsync(currentAgentId, sessionState, combatSector, promptAge, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        CombatEncounterState encounter = knownEncounter ?? combat.ReadCombatEncounter(currentAgentId);
        int ours = encounter.OurFighters ?? 0;
        // A villain hunt has already vetted its target against the learned loss rate (observed: 22,428 fighters vs
        // a Robber's 8,000 passed the hunt, then failed this 3x ambush margin and "fled" a fight never started).
        bool favorable =
            encounter.EnemyIsAlien &&
            encounter.TheirFighters is { } theirStart &&
            (targetName is not null || ours >= CombatAttackRatio * theirStart + CombatFighterReserve);
        if (!favorable)
        {
            await FleeCombatAsync(currentAgentId, sessionState, combatSector, promptAge, cancellationToken)
                .ConfigureAwait(false);
            await JournalCombatAsync(currentAgentId,
                $"Fled {encounter.EnemyName ?? "an attacker"} ({encounter.EnemyShipType ?? "unknown ship"}): " +
                $"{ours:N0} of our fighters vs {encounter.TheirFighters?.ToString("N0", CultureInfo.InvariantCulture) ?? "unknown"} is not a {CombatAttackRatio}x margin.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        sessionState.Travel = null;
        sessionState.LastFighterEncounterAt = DateTimeOffset.UtcNow;
        int theirs = encounter.TheirFighters!.Value;
        (double lossPerKill, bool oddsCalculated) = LossPerKillAgainst(currentAgentId, encounter.EnemyShipType);
        long sampleLost = 0, sampleKilled = 0;
        int? lastShieldPercent = null;
        int? lastCaptureShot = null;
        double? fightersPerShieldPercent = null;
        int totalSent = 0, totalLost = 0, totalKilled = 0, experience = 0, alignment = 0;
        long bounty = 0;
        string ending = "the round limit was reached";
        bool stillInCombat = true;
        for (int round = 1; round <= MaximumCombatRounds; round++)
        {
            int send;
            // Capture-sized waves are the capture pilot's job; the defender (and any other role) fights to destroy.
            bool captureWaves = targetName is not null && _myRole is null or RoleCapturer or RoleHunter;
            if (theirs > 0 && captureWaves && oddsCalculated)
            {
                // Mombot's auto-capture: (fighters + shield points) x their defensive / our offensive odds, at 95% so the
                // ship is left disabled rather than destroyed. Shield points are the hull's maximum shields times the
                // "Combat scanners show enemy shields at N%" reading, when the hull's sheet is known.
                int shieldPoints = lastShieldPercent is { } shieldsShown &&
                                   CorpFleetPlanner.SpecFor(encounter.EnemyShipType ?? string.Empty, _team.ShipSpecs) is { MaxShields: > 0 } enemySpec
                    ? enemySpec.MaxShields * shieldsShown / 100
                    : 0;
                send = Math.Max(1, (int)Math.Ceiling((theirs + shieldPoints) * lossPerKill * 0.95));
            }
            else if (theirs > 0 && captureWaves)
            {
                // Hunting to capture: one overwhelming wave "obliterated" a Robber's Interceptor ("TOO excellent! You
                // can't salvage anything from it!"). Kill about 90% of its fighters per wave, then finish in small
                // waves so the capture phase (shield wear-down) gets a disabled ship rather than debris.
                int leave = theirs > 100 ? Math.Max(1, theirs / 10) : 0;
                send = Math.Max(1, (int)Math.Ceiling((theirs - leave) * lossPerKill));
                if (theirs <= 100)
                {
                    send = Math.Max(1, (int)Math.Ceiling(theirs * lossPerKill * 0.8));
                }
            }
            else if (theirs > 0)
            {
                send = (int)Math.Ceiling(theirs * lossPerKill * 1.1);
            }
            else if (lastShieldPercent is > 0 and { } shieldPercent && fightersPerShieldPercent is { } perPercent)
            {
                // Exactly the shields left: overshooting could destroy the ship instead of disabling it.
                send = Math.Max(1, (int)Math.Ceiling(shieldPercent * perPercent));
            }
            else
            {
                send = CaptureProbeFighters;
            }

            if (ours - send < CombatFighterReserve)
            {
                ending = "the next wave would cut into the fighter reserve";
                break;
            }

            CombatRoundResult result = await combat.AttackAlienAsync(currentAgentId, send, cancellationToken, targetName)
                .ConfigureAwait(false);
            totalSent += result.FightersSent;
            totalLost += result.FightersLost ?? 0;
            // Game X ship fights print only "You lost N fighter(s)" (no "You destroyed N enemy fighters"): a ship that
            // was obliterated lost every fighter it had, and one that survived lost about lost / loss-per-kill. Observed:
            // 7,722 sent at a Bird of Prey with 6,000 cost 6,450 (1.075 per kill) and the 1,272 spare fighters
            // obliterated the ship, so capture waves must be sized from the real rate.
            int? killedThisRound = result.EnemyFightersKilled ??
                (result.EnemyDestroyed && theirs > 0 ? theirs
                    : result.FightersLost is > 0 and { } lostOnly && theirs > 0 && !result.EnemyWarpedOut
                        ? Math.Min(theirs, (int)Math.Round(lostOnly / lossPerKill))
                        : null);
            totalKilled += killedThisRound ?? 0;
            bounty += result.BountyCredits;
            experience += result.ExperienceGained;
            alignment += result.AlignmentChange;
            ours = result.FightersRemaining ?? ours - (result.FightersLost ?? result.FightersSent);
            // Learn only from exact counts: a reported kill, or an obliterated ship whose whole fleet is known.
            int? exactKilled = result.EnemyFightersKilled ?? (result.EnemyDestroyed && theirs > 0 ? theirs : null);
            if (exactKilled is > 0 and { } killed && result.FightersLost is { } lost &&
                (result.EnemyFightersKilled is not null || lost < result.FightersSent) &&
                // A displayed fleet can be long spent (a Breen fired its 8,000 away before we attacked; 982 lost
                // "killed 8,000" drove the rate to 0.50): ignore implausibly cheap kills.
                lost / (double)killed >= 0.75)
            {
                _learnedLossPerKill = Math.Clamp(_learnedLossPerKill * 0.5 + lost / (double)killed * 0.5, 0.8, 5);
                sampleLost += lost;
                sampleKilled += killed;
            }
            if (result.EnemyFightersRemaining is null && killedThisRound is { } estimated && !result.EnemyDestroyed)
            {
                theirs = Math.Max(0, theirs - estimated);
            }
            if (lastShieldPercent is { } before && result.ShieldPercentBefore is { } after &&
                lastCaptureShot is { } shot && before > after)
            {
                fightersPerShieldPercent = shot / (double)(before - after);
            }
            if (theirs == 0)
            {
                lastCaptureShot = result.FightersSent;
            }
            lastShieldPercent = result.ShieldPercentBefore ?? lastShieldPercent;
            theirs = result.EnemyFightersRemaining ?? theirs;
            stillInCombat = result.StillInCombat;
            if (result.Captured)
            {
                ending = "the ship was captured: " + string.Join(" / ", result.Lines.TakeLast(6));
                break;
            }
            if (result.EnemyDestroyed)
            {
                ending = "the enemy ship was destroyed";
                break;
            }
            if (result.EnemyWarpedOut)
            {
                ending = "the enemy warped out";
                break;
            }
        }

        if (stillInCombat)
        {
            await FleeCombatAsync(currentAgentId, sessionState, combatSector, promptAge, cancellationToken)
                .ConfigureAwait(false);
        }
        string summary =
            $"Fought {encounter.EnemyName ?? "an alien"} ({encounter.EnemyShipType ?? "unknown ship"}) in sector {combatSector?.ToString(CultureInfo.InvariantCulture) ?? "?"}: " +
            $"sent {totalSent:N0}, lost {totalLost:N0}, killed {totalKilled:N0}; bounty {bounty:N0} credits, " +
            $"{experience:+#;-#;0} experience, {alignment:+#;-#;0} alignment; {ending}. " +
            $"Learned loss per kill now {_learnedLossPerKill:0.00}; waves sized at {lossPerKill:0.00} per kill " +
            $"({(oddsCalculated ? "from the hulls' odds" : "learned rate")}).";
        // Share what this fight showed about the enemy hull: its defensive odds, for every member's capture math.
        if (sampleKilled >= AlienOddsMinimumSample &&
            encounter.EnemyShipType is { Length: > 0 } foughtHull &&
            _team.ShipTypes.TryGetValue(currentAgentId, out string? flownHull) &&
            CorpFleetPlanner.SpecFor(flownHull, _team.ShipSpecs) is { OffensiveOdds: > 0 } ourSpec)
        {
            double implied = CorpFleetPlanner.ImpliedDefensiveOdds(sampleLost, sampleKilled, ourSpec.OffensiveOdds);
            await PostTeamAsync(currentAgentId, "ship-odds",
                $"{foughtHull.Replace(";", ",")};{implied.ToString("0.###", CultureInfo.InvariantCulture)};{sampleKilled}",
                cancellationToken).ConfigureAwait(false);
            summary += $" {foughtHull} defensive odds from this fight: {implied:0.00}:1.";
        }
        statusStore?.SetActivity(currentAgentId, summary);
        logger.LogInformation("Agent {AgentId}: {Summary}", currentAgentId, summary);
        await JournalCombatAsync(currentAgentId, summary, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A move that lands in an alien attack fails at the combat prompt; decide the fight right away.</summary>
    private async Task ResolveCombatAfterFailedActionAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        Exception failure,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            !failure.Message.Contains("Choose your action, Captain", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await ResolveCombatAsync(
                    currentAgentId,
                    sessionState,
                    sessionState.PendingMovementTarget,
                    TimeSpan.Zero,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Combat after a failed move could not be resolved for agent {AgentId}.", currentAgentId);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Villain hunting (Game X): the FedPolice refuse a commission until the trader "defeats more villains". Alien
    // pilots with criminal ranks (Robber, Terrorist, Menace, ...) roam outside FedSpace; one met in our sector is
    // attacked when our fighters cover its fighters at the learned loss rate with room to spare, and the usual
    // wear-down then tries to capture its ship. Players ("Traders") and good-ranked aliens are never attacked.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly string[] VillainRanks =
    [
        "Nuisance", "Menace", "Smuggler", "Robber", "Terrorist", "Pirate", "Infamous", "Notorious", "Dread",
        "Galactic Scourge", "Enemy of", "Heinous Overlord", "Prime Evil", "Annoyance"
    ];
    private readonly Dictionary<string, DateTimeOffset> _villainAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _computerAvoidedSectors = new();
    private DateTimeOffset _nextComputerAvoidAt;
    private DateTimeOffset _nextFleeAt;
    private DateTimeOffset _nextAttackRedisplayAt;

    // Combat reflex: runs first in every decision cycle (before movement verification, CIM refreshes or trade
    // planning), because those steps can take minutes. Observed on Game X: an Enterprise with 55,000 fighters warped
    // into Ferengi Marauder Rospor (63,307 fighters) and sat through five waves (2,500 shields and 29,500 fighters lost)
    // while the cycle waited on movement verification and a 2m40s CIM refresh; the flee reflex lived after them.
    private bool _reflexFighting;
    private DateTimeOffset _bareSelfOutfitAt;
    private DateTimeOffset _nextWorldTradeNeedPeekAt;
    private DateTimeOffset _nextWorldTradeStatusAt;
    private DateTimeOffset _nextBoardUpdateAt;
    private bool _corpEarner;
    private static readonly TimeSpan MovementVerificationPause = TimeSpan.FromMinutes(3);
    private (int From, DateTimeOffset At, IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> Aliens)? _lookAhead;

    private async Task<AutonomousTestActionResult?> TryCombatReflexAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            gameScriptRunner is not IAutonomousCombatOperations combat ||
            situation.Presence != GamePresenceState.Connected ||
            situation.Authentication != GameAuthenticationState.Authenticated ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot))
        {
            return null;
        }

        SectorAlienScan scan = combat.ReadSectorAliens(currentAgentId);
        int ours = snapshot.Ship?.Fighters ?? 0;

        // Shots from an attacker the last sector display does not show (it warped in afterwards, or no display is
        // recent at all): redisplay the sector now so the next cycle can flee or fight (observed: Ferengi warships
        // stripped two ships while the scan was empty, and a Breen fired 33 waves after a long CIM refresh).
        // A display under 45 seconds old that already lists aliens is enough to act on: the attacker keeps firing after
        // each redisplay, so "shot newer than display" alone looped (observed: three redisplays while a 3,000-fighter
        // Breen Scout stripped 2,327 shields from an Enterprise with 16,622 fighters).
        bool attackerShown = scan.Aliens.Count > 0 && DateTimeOffset.UtcNow - scan.SeenAt <= TimeSpan.FromSeconds(45);
        if (scan.WeaponsWarningAt is { } shotAt &&
            DateTimeOffset.UtcNow - shotAt < TimeSpan.FromSeconds(90) &&
            shotAt > scan.SeenAt &&
            !attackerShown &&
            DateTimeOffset.UtcNow >= _nextAttackRedisplayAt)
        {
            _nextAttackRedisplayAt = DateTimeOffset.UtcNow.AddSeconds(10);
            await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.DisplayCurrentSector), cancellationToken)
                .ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, "Under fire from an unseen attacker; redisplaying the sector", situation);
            // Act on the redisplay in this same cycle: a cycle takes ~7 seconds and a Breen Scout fired 14 waves
            // (2,340 shields) and warped out before the next cycle's attack (observed 2026-11-17).
            for (int attempt = 0; attempt < 6 && !attackerShown; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                scan = combat.ReadSectorAliens(currentAgentId);
                attackerShown = scan.Aliens.Count > 0 && DateTimeOffset.UtcNow - scan.SeenAt <= TimeSpan.FromSeconds(10);
            }
            if (!attackerShown)
            {
                return AutonomousTestActionResult.StatusRefreshSent;
            }
        }

        // The latest sector display is the most current position (the snapshot can lag a move, or a game-forced flee).
        if (scan.Sector is not { } sector || sector <= 0)
        {
            return null;
        }

        // Flee reflex. Observed on Game X: a Breen Interdictor Warship (92,293 fighters) arrived, announced
        // "powering up weapons systems!", and destroyed a Constellation with 3,552 fighters one prompt later. An
        // alien stronger than us in our sector (or one powering up weapons) means warp out now, to a sector that is
        // neither avoided nor the alien's; the sector is shunned for half an hour and the corp is warned.
        if (scan.Sector == sector &&
            DateTimeOffset.UtcNow - scan.SeenAt <= TimeSpan.FromSeconds(60) &&
            !(scan.FederationSpace && FedSpaceProtects(snapshot, sector)))
        {
            SectorAlien? threat = scan.Aliens
                // Under fire, flee only what we cannot beat at the hunt's margin; a beatable attacker is fought back.
                .Where(alien => alien.Fighters > ours ||
                                scan.WeaponsWarningAt is { } warned && DateTimeOffset.UtcNow - warned < TimeSpan.FromSeconds(60) &&
                                ours < (int)Math.Ceiling(alien.Fighters * _learnedLossPerKill * 1.3) + CombatFighterReserve)
                .OrderByDescending(alien => alien.Fighters)
                .FirstOrDefault();
            if (threat is not null && DateTimeOffset.UtcNow >= _nextFleeAt &&
                await TryCallDistressAsync(currentAgentId, sessionState, situation, snapshot, sector, scan.FederationSpace, threat, cancellationToken)
                    .ConfigureAwait(false) is { } distressResult)
            {
                return distressResult;
            }
            if (threat is not null && DateTimeOffset.UtcNow >= _nextFleeAt)
            {
                _nextFleeAt = DateTimeOffset.UtcNow.AddSeconds(15);
                _combatSectors[sector] = DateTimeOffset.UtcNow + CombatSectorAvoidDuration;
                IReadOnlySet<int> avoid = GetRouteAvoidSectors(sessionState);
                // Prefer a warp avoided for nothing; failing that, anything but known alien territory (observed: every
                // warp was on a temporary threat list, the ship stayed beside a 70,000-fighter Terrorist and lost its
                // shields).
                // Look before leaping: a holo scan shows what waits in each exit (observed: a HoloShip fled a Terrorist
                // straight into a Breen Scout and was destroyed). Exits holding an alien stronger than us are skipped.
                var dangerous = new HashSet<int>();
                if (snapshot.HoloScannerInstalled is not false)
                {
                    try
                    {
                        IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> holo = await combat.HoloScanAsync(currentAgentId, cancellationToken)
                            .ConfigureAwait(false);
                        foreach ((int holoSector, IReadOnlyList<SectorAlien> holoAliens) in holo)
                        {
                            if (holoAliens.Any(alien => alien.Fighters > ours / 2))
                            {
                                dangerous.Add(holoSector);
                            }
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "Holo scan before fleeing failed for agent {AgentId}.", currentAgentId);
                    }
                }
                int? escape = scan.Warps.Where(warp => !avoid.Contains(warp) && !dangerous.Contains(warp) && warp != sector).Cast<int?>().FirstOrDefault() ??
                              scan.Warps.Where(warp => !_team.AvoidSectors.Contains(warp) && !dangerous.Contains(warp) && warp != sector).Cast<int?>().FirstOrDefault() ??
                              scan.Warps.Where(warp => !_team.AvoidSectors.Contains(warp) && warp != sector).Cast<int?>().FirstOrDefault();
                if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
                {
                    try
                    {
                        await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "Could not stop World Trade before fleeing for agent {AgentId}.", currentAgentId);
                    }
                    sessionState.WorldTradeModeStarted = false;
                    sessionState.ActiveScriptObjective = null;
                }
                sessionState.Travel = null;
                string threatText = $"{threat.Race} {threat.Rank} {threat.Name} ({threat.ShipType ?? "unknown ship"}, {threat.Fighters:N0} fighters)".Replace("  ", " ");
                if (!string.IsNullOrWhiteSpace(teamId))
                {
                    await PostTeamAsync(currentAgentId, "threat", $"{sector}|{threatText}", cancellationToken).ConfigureAwait(false);
                }
                // A much stronger alien follows us warp by warp (observed: a Breen Interdictor Warship chased an Enterprise
                // from 6434 to 8343 and took 19,900 fighters); TransWarp straight out when fuel is aboard. A good player
                // jumps to Terra's FedSpace (sectors 1-10 protect good veterans, and FedSpace needs no locator beam);
                // anyone else to the corp's home sector, whose fighter guard is the beam. StarDock is no haven for
                // veterans (2026-11-25: Maquis pirates destroyed the Soyuz Destroyer there; user, 2026-11-26). A jump
                // without a beam is declined and we flee by warp below.
                int? refuge;
                string refugeLabel;
                if (FedSpaceProtects(snapshot, TerraSectorNumber))
                {
                    refuge = TerraSectorNumber;
                    refugeLabel = "Terra's FedSpace sector";
                }
                else
                {
                    refuge = _team.HomeSector ?? _home?.HomeSector;
                    refugeLabel = "home sector";
                }
                if (threat.Fighters > ours * 3 / 2 &&
                    refuge is > 0 and { } safeSector && safeSector != sector &&
                    snapshot.FuelOre is > 0 &&
                    gameScriptRunner is IAutonomousPlanetOperations jump)
                {
                    try
                    {
                        if (await jump.TransWarpAsync(currentAgentId, safeSector, cancellationToken).ConfigureAwait(false) == TransWarpOutcome.Arrived)
                        {
                            string jumped = $"TransWarped from sector {sector} to {refugeLabel} {safeSector}: {threatText} outguns our {ours:N0} fighters.";
                            statusStore?.RecordDecision(currentAgentId, "Fled a stronger alien", "FleeAlienThreat", jumped, situation);
                            await JournalCombatAsync(currentAgentId, jumped, cancellationToken).ConfigureAwait(false);
                            return AutonomousTestActionResult.Handled;
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "TransWarp escape failed for agent {AgentId}; fleeing by warp.", currentAgentId);
                    }
                }
                if (escape is { } escapeSector)
                {
                    try
                    {
                        await commandSender.SendAsync(
                            currentAgentId,
                            new GameCommandRequest(GameCommand.MoveToSector, escapeSector),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException exception)
                    {
                        // Observed: after the holo scan the prompt was not yet the Command prompt and the move was
                        // refused, leaving the ship under fire. Redraw the prompt and retry the flee next cycle.
                        _nextFleeAt = DateTimeOffset.MinValue;
                        logger.LogWarning(exception, "Flee move from sector {Sector} refused for agent {AgentId}; retrying.", sector, currentAgentId);
                        await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.DisplayCurrentSector), cancellationToken)
                            .ConfigureAwait(false);
                        return AutonomousTestActionResult.StatusRefreshSent;
                    }
                    sessionState.PendingMovementTarget = escapeSector;
                    sessionState.PendingMovementOrigin = sector;
                    sessionState.PendingMovementSentAt = DateTimeOffset.UtcNow;
                }
                string fled = escape is { } fledTo
                    ? $"Fled sector {sector} to {fledTo}: {threatText} outguns our {ours:N0} fighters."
                    : $"No safe warp out of sector {sector} from {threatText}; staying put.";
                statusStore?.RecordDecision(currentAgentId, "Fled a stronger alien", "FleeAlienThreat", fled, situation);
                logger.LogWarning("Agent {AgentId}: {Fled}", currentAgentId, fled);
                await JournalCombatAsync(currentAgentId, fled, cancellationToken).ConfigureAwait(false);
                return AutonomousTestActionResult.Handled;
            }
        }

        // Under fire by something we outgun: fight back now rather than after the rest of the cycle.
        if (attackerShown && !_reflexFighting &&
            scan.WeaponsWarningAt is { } firedAt && DateTimeOffset.UtcNow - firedAt < TimeSpan.FromSeconds(90))
        {
            _reflexFighting = true;
            try
            {
                return await TryHuntVillainAsync(currentAgentId, sessionState, situation, sector, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _reflexFighting = false;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Clearing stale avoids (user report 2026-11-25): sectors avoided for a roaming alien or a fight stayed avoided after
    // they were empty, so routes kept detouring. An avoided adjacent sector that a recent density scan shows at normal
    // density with no NavHaz (no big fighter stacks, no mines) AND the holo look-ahead shows empty is taken off the
    // corp's list; the ship computer's avoid list is then cleared and the remaining avoids are re-added.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly Regex DensityScanLine = new(
        @"Sector\s*\(?\s*(?<sector>\d+)\s*\)?\s*==>\s*(?<density>[\d,]+)\s+Warps\s*:\s*\d+\s+NavHaz\s*:\s*(?<haz>\d+)%",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private const int SafeSectorMaximumDensity = 500;
    private DateTimeOffset _nextAvoidClearAt;
    private bool _computerAvoidRebuildPending;

    private async Task<AutonomousTestActionResult?> TryClearSafeAvoidsAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        IAutonomousCombatOperations combat,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            DateTimeOffset.UtcNow < _nextAvoidClearAt ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        var cleared = new List<int>();
        if (_lookAhead is { } holo && holo.From == sector && DateTimeOffset.UtcNow - holo.At < TimeSpan.FromMinutes(2))
        {
            IReadOnlySet<int> avoided = GetRouteAvoidSectors(sessionState);
            foreach (ObservedGameText line in situation.RecentServerText)
            {
                if (DensityScanLine.Match(line.Text) is not { Success: true } scan ||
                    !int.TryParse(scan.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int scanned) ||
                    !avoided.Contains(scanned) ||
                    cleared.Contains(scanned) ||
                    !long.TryParse(scan.Groups["density"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                        NumberStyles.None, CultureInfo.InvariantCulture, out long density) ||
                    density > SafeSectorMaximumDensity ||
                    scan.Groups["haz"].Value != "0" ||
                    !holo.Aliens.TryGetValue(scanned, out IReadOnlyList<SectorAlien>? present) ||
                    present.Count > 0)
                {
                    continue;
                }
                cleared.Add(scanned);
            }
        }
        foreach (int safe in cleared)
        {
            _team.AvoidSectors.Remove(safe);
            _serverAvoidedSectors.TryRemove(safe, out _);
            sessionState.HostileSectors.Remove(safe);
            _combatSectors.TryRemove(safe, out _);
            await PostTeamAsync(currentAgentId, "unavoid",
                string.Create(CultureInfo.InvariantCulture, $"{safe}|density and holo scans show it clear"), cancellationToken)
                .ConfigureAwait(false);
        }
        bool needRebuild = cleared.Count > 0 || _computerAvoidRebuildPending;
        if (!needRebuild)
        {
            return null;
        }
        _nextAvoidClearAt = DateTimeOffset.UtcNow.AddMinutes(10);
        _computerAvoidRebuildPending = false;
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        IReadOnlyList<string> reply = await combat.ClearAvoidedSectorsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        // Everything still dangerous goes back on the computer's list through the usual one-by-one re-add.
        _computerAvoidedSectors.Clear();
        _serverAvoidedSectors.Clear();
        string text = (cleared.Count > 0
                ? $"Cleared avoid on sector(s) {string.Join(", ", cleared)}: density and holo scans show them clear. "
                : "A corp mate cleared avoids; ")
            + $"Ship computer avoid list reset; {_team.AvoidSectors.Count} still-dangerous sector(s) will be re-added: "
            + string.Join(" | ", reply.TakeLast(3));
        return RecordPlanetStep(currentAgentId, situation, "Cleared stale avoids", "ClearAvoids", text);
    }

    private async Task<AutonomousTestActionResult?> TryHuntVillainAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            gameScriptRunner is not IAutonomousCombatOperations combat ||
            currentSector is not { } sector ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot))
        {
            return null;
        }

        // Trust the ship's own Info screen over the remembered state ("Interdictor ON : Yes|No").
        if (IsInterdictorHunter(snapshot) &&
            situation.RecentServerText
                .Where(line => line.ObservedAt > _interdictorSetAt) // a line older than our last switch is stale
                .Select(line => InterdictorInfoLine.Match(line.Text))
                .LastOrDefault(match => match.Success) is { } shown)
        {
            _interdictorOn = string.Equals(shown.Groups["state"].Value, "Yes", StringComparison.OrdinalIgnoreCase);
        }
        // The interdictor ship hunts with its generator ON the whole time (user, 2026-11-26: a Maquis slipped away
        // because it was only switched on at attack time). It goes OFF only for other work (World Trade start).
        // An unarmed Soyuz is not hunting: its generator would hold hostile aliens in the sector with it (observed
        // 2026-11-26: switched ON with 0 fighters right after the purchase, a 40,000-fighter Maquis next door).
        bool armedForHunt = snapshot.Ship?.Fighters is >= InterdictorHuntMinimumFighters;
        if (!_interdictorOn &&
            !sessionState.WorldTradeModeStarted &&
            IsInterdictorHunter(snapshot) &&
            armedForHunt &&
            IsCommandPromptEligible(situation))
        {
            await SwitchInterdictorAsync(currentAgentId, snapshot, on: true, cancellationToken).ConfigureAwait(false);
            if (_interdictorOn)
            {
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }
        else if (_interdictorOn &&
                 IsInterdictorHunter(snapshot) &&
                 !armedForHunt &&
                 IsCommandPromptEligible(situation))
        {
            await SwitchInterdictorAsync(currentAgentId, snapshot, on: false, cancellationToken).ConfigureAwait(false);
            if (!_interdictorOn)
            {
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }

        if (await TryClearSafeAvoidsAsync(currentAgentId, sessionState, situation, sector, combat, cancellationToken)
                .ConfigureAwait(false) is { } clearedResult)
        {
            return clearedResult;
        }

        // Alien territory (a race's defensive fighters, or mines that detonated on entry) is shared with the corp and
        // put on the ship computer's avoid list, so neither our routes nor the game's course plots go back in.
        // Observed: Vulcan sector 26991 (50,000 fighters, 125 mines) hit twice, Bajoran 3199 (26,572) once.
        if (!string.IsNullOrWhiteSpace(teamId))
        {
            foreach (int hostile in combat.ReadHostileTerritorySectors(currentAgentId))
            {
                if (_team.AvoidSectors.Add(hostile))
                {
                    await PostTeamAsync(currentAgentId, "avoid", $"{hostile}|alien territory (defensive fighters or mines)", cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        if (_team.AvoidSectors.FirstOrDefault(avoid => !_computerAvoidedSectors.ContainsKey(avoid)) is > 0 and int pendingAvoid &&
            DateTimeOffset.UtcNow >= _nextComputerAvoidAt)
        {
            if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            _nextComputerAvoidAt = DateTimeOffset.UtcNow.AddSeconds(20);
            try
            {
                IReadOnlyList<string> avoided = await combat.SetAvoidSectorAsync(currentAgentId, pendingAvoid, cancellationToken)
                    .ConfigureAwait(false);
                _computerAvoidedSectors[pendingAvoid] = 0;
                _serverAvoidedSectors[pendingAvoid] = 0;
                return RecordPlanetStep(currentAgentId, situation, "Avoided sector set", "SetAvoidSector",
                    $"Put alien-territory sector {pendingAvoid} on the ship computer's avoid list: " + string.Join(" | ", avoided.TakeLast(3)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _computerAvoidedSectors[pendingAvoid] = 0; // Routes still avoid it; only the game's plots may not.
                logger.LogWarning(exception, "Could not add sector {Sector} to the avoid list for agent {AgentId}.", pendingAvoid, currentAgentId);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }

        // Everything above (hostile territory, the avoid list) protects every role; the hunting below is the capture
        // pilot's and the defender's job (observed 2026-11-27: earners skipped this routine, never recorded the Klingon
        // sector their scan showed, and a HoloShip planned straight through it).
        if (!RoleAllows(CorpTask.Hunt))
        {
            return null;
        }

        SectorAlienScan scan = combat.ReadSectorAliens(currentAgentId);
        int ours = snapshot.Ship?.Fighters ?? 0;

        if (await TryCombatReflexAsync(currentAgentId, sessionState, situation, cancellationToken).ConfigureAwait(false) is { } reflexResult)
        {
            return reflexResult;
        }

        // No hunting in FedSpace (user, 2026-11-26): the interdictor appears not to work there. Six attacks at StarDock
        // with "Interdictor ON : Yes" all ended "warps out of the sector!", from both Soyuz. Hunting is tested outside
        // FedSpace; the flee reflex still runs everywhere.
        if (scan.Sector != sector || scan.FederationSpace ||
            DateTimeOffset.UtcNow - scan.SeenAt > TimeSpan.FromSeconds(45))
        {
            return null;
        }

        // An alien that is firing at us is a target whatever its rank (observed: a Ferengi Dreadnaught with 29,439
        // fighters fired 47 waves at an Enterprise with 55,000 and took 25,000 of them unanswered). Fighting back
        // with capture-sized waves is also the corp's chance to take an alien ship.
        bool underFire = scan.WeaponsWarningAt is { } firedAt && DateTimeOffset.UtcNow - firedAt < TimeSpan.FromSeconds(90);
        SectorAlien? target = scan.Aliens
            .Where(alien => underFire ||
                            _distressTarget is { } called && DateTimeOffset.UtcNow < called.Until &&
                            string.Equals(alien.Name, called.Name, StringComparison.OrdinalIgnoreCase) ||
                            VillainRanks.Any(rank => alien.Rank.StartsWith(rank, StringComparison.OrdinalIgnoreCase)))
            .Where(alien => !_villainAttempts.TryGetValue(alien.Name, out DateTimeOffset retryAt) || DateTimeOffset.UtcNow >= retryAt)
            .Where(alien => ours >= (int)Math.Ceiling(alien.Fighters * _learnedLossPerKill * 1.3) + CombatFighterReserve)
            .OrderBy(alien => alien.Fighters)
            .FirstOrDefault();
        if (target is null)
        {
            return await TryHuntReportedThreatAsync(currentAgentId, sessionState, situation, sector, snapshot, ours, cancellationToken)
                .ConfigureAwait(false);
        }

        _villainAttempts[target.Name] = DateTimeOffset.UtcNow.AddMinutes(10);
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        statusStore?.SetActivity(currentAgentId,
            $"Hunting villain {target.Rank} {target.Name} ({target.ShipType ?? target.Race}, {target.Fighters:N0} fighters) in sector {sector}",
            situation);
        try
        {
            // The hunter's interdictor is already on (it holds the target, so a hit that leaves it alive no longer lets
            // it warp out); make sure for a hunter that just finished other work.
            if (IsInterdictorHunter(snapshot))
            {
                await SwitchInterdictorAsync(currentAgentId, snapshot, on: true, cancellationToken).ConfigureAwait(false);
            }
            await ResolveCombatAsync(
                currentAgentId,
                sessionState,
                sector,
                TimeSpan.Zero,
                cancellationToken,
                new CombatEncounterState(ours, target.Fighters, $"{target.Rank} {target.Name}", target.ShipType, true),
                target.Name).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(teamId))
            {
                await PostTeamAsync(currentAgentId, "villain",
                    $"{sector}|{target.Race}|{target.Rank} {target.Name}|{target.ShipType}|{target.Fighters}", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Villain attack on {Target} failed for agent {AgentId}.", target.Name, currentAgentId);
            await JournalCombatAsync(currentAgentId, $"Villain attack on {target.Name} failed: {exception.Message}", cancellationToken)
                .ConfigureAwait(false);
        }
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>
    /// Whether FedSpace at <paramref name="sector"/> protects us (user, 2026-11-26). Sectors 1-10 protect every good
    /// player, veterans included; the rest of FedSpace (StarDock's sector) only protects good players under 1,000
    /// experience. Anyone else is attackable there, and evil aliens are no safer. Observed 2026-11-25: Maquis Pirate
    /// Hovar Smith hit a 90,000-fighter Soyuz Destroyer at StarDock twice while the reflexes skipped FedSpace, then
    /// destroyed it. Unknown alignment (or, outside 1-10, unknown experience) counts as unprotected.
    /// </summary>
    public static bool FedSpaceProtects(GameSnapshot snapshot, int sector) =>
        snapshot.Alignment is >= 0 &&
        (sector is >= 1 and <= LastSolFedSpaceSector || snapshot.Experience is < FedSpaceProtectionExperienceLimit);

    public const long FedSpaceProtectionExperienceLimit = 1_000;
    public const int LastSolFedSpaceSector = 10;

    private bool _interdictorOn;
    private DateTimeOffset _interdictorSetAt;

    /// <summary>
    /// Every ship-to-ship transport goes through here. Leaving a ship shuts its Interdictor Generator off (observed
    /// 2026-11-26: "Interdictor ON : No" after a round trip, and a Vulcan Warp Sled warped out of the next attack), so
    /// any accepted transport forgets the remembered ON state and the hunt switches it back on aboard the hunter.
    /// </summary>
    private async Task<IReadOnlyList<string>> TransportToShipAsync(
        IAutonomousPlanetOperations operations,
        string currentAgentId,
        string shipType,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = await operations.TransportToShipAsync(currentAgentId, shipType, cancellationToken)
            .ConfigureAwait(false);
        if (lines.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
        {
            _interdictorOn = false;
        }
        return lines;
    }
    private static readonly Regex InterdictorInfoLine = new(@"Interdictor ON\s*:\s*(?<state>Yes|No)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ------------------------------------------------------------------------------------------------------------
    // Soyuz planet errand (user guidance 2026-11-26): the Soyuz cannot land on planets. At home its pilot transports
    // into the parked Enterprise, lands to withdraw working funds from the citadel treasury and to take the fighters
    // the farms built, drops those fighters into the sector, transports back into the Soyuz and picks them up there,
    // leaving the home sector's guard.
    // ------------------------------------------------------------------------------------------------------------

    private string _errandStage = "None";
    private bool _errandWithdraw;
    private DateTimeOffset _nextErrandAt;
    private const long HunterLowCredits = 1_000_000;
    private const long HunterWithdrawal = 3_000_000;
    private const int SoyuzFullFighters = 128_000;
    private const int InterdictorHuntMinimumFighters = 20_000;
    private const string ParkedLandingShipType = "Enterprise";
    private static readonly string[] FallbackLandingShipTypes = ["Imperial StarShip", "HoloShip", "Constellation"];

    private async Task<AutonomousTestActionResult?> TryRunHunterPlanetErrandAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            situation.Snapshot is not { } snapshot ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        try
        {
            switch (_errandStage)
            {
                case "None":
                {
                    if (!_flyingInterdictorHunter ||
                        DateTimeOffset.UtcNow < _nextErrandAt ||
                        snapshot.SynchronizedCredits is not { } credits)
                    {
                        return null;
                    }
                    bool needFunds = credits < HunterLowCredits;
                    // An under-armed Soyuz with money buys at a Class 0 port; the farms keep only a few thousand
                    // fighters above their reserves (observed 2026-11-26: the errand took 0 from every farm).
                    bool needFighters = snapshot.Ship?.Fighters is < SoyuzFullFighters && !SoyuzArmsAtClassZero(snapshot);
                    if (!needFunds && !needFighters)
                    {
                        return null;
                    }
                    int? resolvedHome = _team.HomeSector;
                    if (resolvedHome is null &&
                        await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false) is { HomeSector: > 0 } ownHome)
                    {
                        resolvedHome = ownHome.HomeSector;
                    }
                    if (resolvedHome is not { } home)
                    {
                        return null;
                    }
                    if (sector != home)
                    {
                        return sessionState.Travel is null
                            ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home,
                                "home", "Soyuz planet errand: the parked Enterprise does the landing.", cancellationToken).ConfigureAwait(false)
                            : null;
                    }
                    _nextErrandAt = DateTimeOffset.UtcNow.AddHours(2);
                    _errandWithdraw = needFunds;
                    IReadOnlyList<string> boarded = await TransportToShipAsync(planets, currentAgentId, ParkedLandingShipType, cancellationToken)
                        .ConfigureAwait(false);
                    // Any corp ship that can land will do (observed 2026-11-26: the Enterprise was still at StarDock after
                    // the Soyuz purchase, and only the pilot's old Colonial HoloShip waited at home).
                    foreach (string lander in FallbackLandingShipTypes)
                    {
                        if (boarded.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
                        {
                            break;
                        }
                        boarded = await TransportToShipAsync(planets, currentAgentId, lander, cancellationToken).ConfigureAwait(false);
                    }
                    if (!boarded.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
                    {
                        return RecordPlanetStep(currentAgentId, situation, "Soyuz errand skipped", "TransportToShip",
                            "No parked corp ship that can land at home: " + string.Join(" | ", boarded.TakeLast(4)));
                    }
                    _errandStage = "Work";
                    return RecordPlanetStep(currentAgentId, situation, "Transported into a parked corp ship", "TransportToShip",
                        $"Soyuz errand: aboard the Enterprise to land ({(needFunds ? "treasury funds and " : string.Empty)}farm fighters).");
                }
                case "Work":
                {
                    var notes = new List<string>();
                    int taken = 0;
                    foreach (string planetName in CitadelPlanetNames)
                    {
                        bool landed = false;
                        try
                        {
                            await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
                            landed = true;
                            if (_errandWithdraw && string.Equals(planetName, TreasuryPlanetName, StringComparison.OrdinalIgnoreCase))
                            {
                                IReadOnlyList<string> withdrawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, HunterWithdrawal, cancellationToken)
                                    .ConfigureAwait(false);
                                notes.Add($"withdrew {HunterWithdrawal:N0} ({string.Join(" | ", withdrawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1))})");
                            }
                            int reserve = string.Equals(planetName, TreasuryPlanetName, StringComparison.OrdinalIgnoreCase)
                                ? TreasuryPlanetDefence
                                : PlanetFighterReserve;
                            // Never below the home-defense target: mates are building it up with their cash (observed
                            // 2026-11-26: the hunter's errand took Farm 2 back to 10,000 after two defense loads).
                            reserve = Math.Max(reserve, DefenseTargets(CorpCreditsEstimate(snapshot.SynchronizedCredits ?? 0), CitadelPlanetNames.Length).PerPlanet);
                            int got = await planets.TakePlanetFightersAsync(currentAgentId, reserve, cancellationToken).ConfigureAwait(false);
                            taken += got;
                            notes.Add($"{planetName} {got:N0} fighters");
                            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                            landed = false;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            notes.Add($"{planetName} failed: {exception.Message}");
                            if (landed)
                            {
                                try
                                {
                                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                                }
                                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                                {
                                    logger.LogWarning(leaveException, "Could not leave {Planet} during the Soyuz errand for agent {AgentId}.", planetName, currentAgentId);
                                }
                            }
                        }
                    }
                    _errandStage = "Drop";
                    return RecordPlanetStep(currentAgentId, situation, "Planet work done in the parked ship", "PlanetFighters",
                        $"Took {taken:N0} farm fighters; " + string.Join("; ", notes));
                }
                case "Drop":
                {
                    int inSector = await planets.SetSectorFightersAsync(currentAgentId, 1, depositAll: true, cancellationToken).ConfigureAwait(false);
                    _errandStage = "Back";
                    return RecordPlanetStep(currentAgentId, situation, "Parked ship fighters dropped at home", "DropFighters",
                        $"{inSector:N0} fighters now in the home sector for the Soyuz to collect.");
                }
                case "Back":
                {
                    IReadOnlyList<string> back = await TransportToShipAsync(planets, currentAgentId, SoyuzShipType, cancellationToken)
                        .ConfigureAwait(false);
                    if (!back.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Stay in this stage and retry next cycle: the pilot must get back into the Soyuz.
                        return RecordPlanetStep(currentAgentId, situation, "Soyuz transport retry", "TransportToShip",
                            "Transport back into the Soyuz did not confirm: " + string.Join(" | ", back.TakeLast(4)));
                    }
                    _errandStage = "Pickup"; // The transport reset the interdictor state; the hunt turns it back on.
                    return RecordPlanetStep(currentAgentId, situation, "Back aboard the Soyuz", "TransportToShip",
                        "Back aboard the Soyuz to collect the fighters.");
                }
                case "Pickup":
                {
                    int left = await planets.SetSectorFightersAsync(currentAgentId, HomeSectorFighterGuard, depositAll: false, cancellationToken)
                        .ConfigureAwait(false);
                    _errandStage = "None";
                    return RecordPlanetStep(currentAgentId, situation, "Soyuz collected the fighters", "TakeFighters",
                        $"Soyuz took the fighters from the home sector; {left:N0} stay on guard.");
                }
                default:
                    _errandStage = "None";
                    return null;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Soyuz planet errand stage {Stage} failed for agent {AgentId}.", _errandStage, currentAgentId);
            // Never leave the pilot stranded in the Enterprise: drop what it carries and head back to the Soyuz.
            _errandStage = _errandStage switch
            {
                "Work" => "Drop",
                "Drop" => "Back",
                "Pickup" => "None",
                _ => _errandStage
            };
            statusStore?.SetActivity(currentAgentId, $"Soyuz errand step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Spare corp ships (user, 2026-11-25: "a corp mate can transport into a spare ship after losing theirs"). A member
    // flying a stopgap hull flies home, beams into the corp ship parked there, and draws working credits from the
    // citadel treasury so it can re-arm. Observed 2026-11-26: after the Soyuz was destroyed its pilot traded the pod
    // for a Colonial HoloShip with 110 credits while its old Enterprise sat parked at home.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly string[] CorpCapitalShipTypes = ["Enterprise", "Imperial StarShip", SoyuzShipType];
    private const long SpareShipWithdrawal = 10_000_000;
    private string _spareStage = "None";
    private DateTimeOffset _nextSpareBoardAt;
    private DateTimeOffset _nextSoyuzFundsAt;

    public static bool IsStopgapHull(GameSnapshot snapshot) =>
        GameplayRewardCalculator.IsEscapePod(snapshot) ||
        snapshot.Ship?.ShipType is { Length: > 0 } type &&
        !CorpCapitalShipTypes.Any(capital => type.Contains(capital, StringComparison.OrdinalIgnoreCase));

    private async Task<AutonomousTestActionResult?> TryBoardSpareCorpShipAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            situation.Snapshot is not { } snapshot ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        try
        {
            switch (_spareStage)
            {
                case "None":
                {
                    // The capture pilot back in an Enterprise draws the Soyuz money from the citadel treasury when it
                    // is home, rather than trading for it while colonist runs and port upgrades spend it (observed
                    // 2026-11-26: 1.06M after an hour, 101M idle in the treasury).
                    if (IsSavingForSoyuz(snapshot) &&
                        snapshot.SynchronizedCredits is < SoyuzPilotMinimumCredits &&
                        (_team.HomeSector ?? _home?.HomeSector) == sector &&
                        DateTimeOffset.UtcNow >= _nextSoyuzFundsAt)
                    {
                        _nextSoyuzFundsAt = DateTimeOffset.UtcNow.AddHours(2);
                        _spareStage = "Funds";
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                    // Only members who can fly the parked Enterprise ("You need at least 4096 experience").
                    if (!IsStopgapHull(snapshot) ||
                        // A hull the CEO ordered (a HoloShip earner) is not a stopgap to leave for the parked Enterprise.
                        FliesOrderedShip(snapshot) ||
                        snapshot.Experience is not >= EnterpriseMinimumExperience ||
                        DateTimeOffset.UtcNow < _nextSpareBoardAt ||
                        (_team.HomeSector ?? _home?.HomeSector) is not { } home)
                    {
                        return null;
                    }
                    if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
                    {
                        await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        sessionState.WorldTradeModeStarted = false;
                        sessionState.ActiveScriptObjective = null;
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                    if (sector != home)
                    {
                        if (sessionState.Travel is { } trip && trip.Destination.Sector == home)
                        {
                            return null; // Already heading home; the travel step carries on.
                        }
                        // Any other trip (observed 2026-11-26: a colonist run to Terra) waits until we have a real ship.
                        sessionState.Travel = null;
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                            $"Flying a stopgap {snapshot.Ship?.ShipType ?? "hull"}: board the spare corp ship parked at home.",
                            cancellationToken).ConfigureAwait(false);
                    }
                    string stopgap = snapshot.Ship?.ShipType ?? "escape pod";
                    IReadOnlyList<string> boarded = await TransportToShipAsync(planets, currentAgentId, ParkedLandingShipType, cancellationToken)
                        .ConfigureAwait(false);
                    if (!boarded.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
                    {
                        _nextSpareBoardAt = DateTimeOffset.UtcNow.AddHours(1);
                        return RecordPlanetStep(currentAgentId, situation, "No spare corp ship at home", "TransportToShip",
                            $"No parked {ParkedLandingShipType} to board in home sector {home}: " + string.Join(" | ", boarded.TakeLast(4)));
                    }
                    // A ship of our own again: the hand-off ladder starts over from it. The snapshot still shows the
                    // old hull for a cycle or two; do not try to board again on it (observed: a second, failed
                    // transport 30 seconds later set the one-hour back-off).
                    _shipUpgrade.Stage = "None";
                    _nextSpareBoardAt = DateTimeOffset.UtcNow.AddMinutes(10);
                    _spareStage = (snapshot.SynchronizedCredits ?? 0) < HunterLowCredits ? "Funds" : "None";
                    string summary = $"Left the {stopgap} and boarded the spare corp {ParkedLandingShipType} parked in home sector {home}.";
                    await PostTeamAsync(currentAgentId, "boarded", $"{home}|{ParkedLandingShipType}", cancellationToken).ConfigureAwait(false);
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "ShipShare", summary), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Boarded a spare corp ship", "TransportToShip", summary);
                }
                case "Funds":
                {
                    _spareStage = "None";
                    string note;
                    bool landed = false;
                    try
                    {
                        await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
                        landed = true;
                        IReadOnlyList<string> withdrawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, SpareShipWithdrawal, cancellationToken)
                            .ConfigureAwait(false);
                        note = $"Withdrew {SpareShipWithdrawal:N0} from the {TreasuryPlanetName} treasury for the spare ship (re-arm or Soyuz): " +
                               string.Join(" | ", withdrawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
                    }
                    finally
                    {
                        if (landed)
                        {
                            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "Treasury", note), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Treasury funds for the spare ship", "WithdrawTreasury", note);
                }
                default:
                    _spareStage = "None";
                    return null;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Spare corp ship step {Stage} failed for agent {AgentId}.", _spareStage, currentAgentId);
            _spareStage = "None";
            _nextSpareBoardAt = DateTimeOffset.UtcNow.AddMinutes(30);
            statusStore?.SetActivity(currentAgentId, $"Spare corp ship step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Home defense (user, 2026-11-26): "convert cash reserves into fighters ... the amount of funds should scale in
    // proportion to the amount of credits held ... fighters on planets ... and in sector, and in surrounding sectors".
    // An Enterprise that is fully armed and holds spare cash flies home and unloads fighters onto the farm planets,
    // the home sector and the bubble's gate, keeping a working load aboard; the re-arm routine then turns its cash
    // into new fighters (Class 0 ports sell ~40k a visit), and the cycle repeats until the defense matches the wealth.
    // ------------------------------------------------------------------------------------------------------------

    private const long DefenseCashFloor = 3_000_000;
    private const int DefenseShipKeepsFighters = 25_000;
    private const int DefenseUnloadFighters = 50_000; // an Enterprise carries 55,000
    private const double DefenseShareOfWealth = 0.5;   // half the corp's credits, held as fighters
    private const int FighterPriceEstimate = 200;      // credits per fighter at StarDock / Class 0 ports
    private const long DefenseTreasuryDraw = 5_000_000;
    private static readonly Regex TreasuryBalanceLine =
        new(@"Treasury (?:has|contains)\s+(?<n>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private long? _lastTreasuryBalance;
    private DateTimeOffset _nextDefenseRunAt;
    private DateTimeOffset _nextDefenseTreasuryDrawAt;
    private string _defenseStage = "None";
    private int? _knownHomeSectorFighters;
    private int? _knownGateFighters;

    /// <summary>
    /// Fighters the home defense should hold for a corp worth <paramref name="corpCredits"/>: half of it at about 200
    /// credits each, split 60% on the farm planets, 25% in the home sector, 15% at the gate.
    /// </summary>
    public static (int PerPlanet, int HomeSector, int Gate) DefenseTargets(long corpCredits, int planetCount)
    {
        long fighters = (long)(Math.Max(0, corpCredits) * DefenseShareOfWealth / FighterPriceEstimate);
        int perPlanet = (int)Math.Min(int.MaxValue, fighters * 6 / 10 / Math.Max(1, planetCount));
        int homeSector = (int)Math.Min(int.MaxValue, Math.Max(HomeSectorFighterGuard, fighters * 25 / 100));
        int gate = (int)Math.Min(int.MaxValue, fighters * 15 / 100);
        return (Math.Max(TreasuryPlanetDefence, perPlanet), homeSector, gate);
    }

    private async Task<AutonomousTestActionResult?> TryRunHomeDefenseAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (situation.RecentServerText.Select(line => TreasuryBalanceLine.Match(line.Text)).LastOrDefault(match => match.Success)
                is { } treasuryMatch &&
            long.TryParse(treasuryMatch.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture,
                out long treasury))
        {
            _lastTreasuryBalance = treasury;
        }
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            !_team.CaughtUp ||
            currentSector is not { } sector ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) != true ||
            _flyingInterdictorHunter ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        int shipFighters = snapshot.Ship?.Fighters ?? 0;
        try
        {
            switch (_defenseStage)
            {
                case "None":
                {
                    // An assigned ops/earner member short of cash at home draws on a rich treasury for the next load.
                    if (_myRole is RoleOps or RoleEarner &&
                        sector == home &&
                        credits < DefenseCashFloor &&
                        shipFighters < DefenseUnloadFighters &&
                        DateTimeOffset.UtcNow >= _nextDefenseTreasuryDrawAt &&
                        _lastTreasuryBalance is > DefenseTreasuryDraw * 4)
                    {
                        _defenseStage = "Funds";
                        return null;
                    }
                    if (DateTimeOffset.UtcNow < _nextDefenseRunAt ||
                        shipFighters < DefenseUnloadFighters ||
                        credits < DefenseCashFloor)
                    {
                        return null;
                    }
                    _defenseStage = "Unload";
                    _nextDefenseRunAt = DateTimeOffset.UtcNow.AddMinutes(30);
                    if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
                    {
                        await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        sessionState.WorldTradeModeStarted = false;
                        sessionState.ActiveScriptObjective = null;
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                    return null;
                }
                case "Unload":
                {
                    if (sector != home)
                    {
                        if (sessionState.Travel is { } trip && trip.Destination.Sector == home)
                        {
                            return null;
                        }
                        sessionState.Travel = null;
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                            $"Home defense: unload fighters (corp cash {CorpCreditsEstimate(credits):N0}).", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    var (perPlanet, homeTarget, _) = DefenseTargets(CorpCreditsEstimate(credits), CitadelPlanetNames.Length);
                    var notes = new List<string>();
                    int spare = Math.Max(0, shipFighters - DefenseShipKeepsFighters);
                    foreach (string planetName in CitadelPlanetNames)
                    {
                        if (spare <= 0)
                        {
                            break;
                        }
                        bool landed = false;
                        try
                        {
                            await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
                            landed = true;
                            // Returns the fighters it left, or -1 when the planet still falls short of the target (it
                            // then took up to all the spare fighters, or nothing if the count was unreadable).
                            int moved = await planets.LeavePlanetFightersAsync(currentAgentId, perPlanet, spare, cancellationToken)
                                .ConfigureAwait(false);
                            if (moved < 0)
                            {
                                notes.Add($"{planetName} still below {perPlanet:N0}: up to {spare:N0} left there");
                                spare = 0; // the next run measures again from the ship's own count
                            }
                            else
                            {
                                spare -= moved;
                                notes.Add($"{planetName} +{moved:N0} (target {perPlanet:N0})");
                            }
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            notes.Add($"{planetName} failed: {exception.Message}");
                        }
                        finally
                        {
                            if (landed)
                            {
                                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    if (spare > 0)
                    {
                        // The rest defends the home sector itself, up to its share.
                        // The game leaves exactly this many in the sector and boards the rest, so ask for what is
                        // known to be there plus the addition: never fewer, or the defense would shrink.
                        // The larger of what the display shows and what mates posted: a holo scan's sector headers carry
                        // no fighter lines and read as 0 (observed 2026-11-26: the gate kept being set back to 12,500).
                        int known = Math.Max(SectorCorpFighters(situation) ?? 0, _knownHomeSectorFighters ?? HomeSectorFighterGuard);
                        int keep = Math.Max(known, Math.Min(homeTarget, known + spare));
                        int inSector = await planets.SetSectorFightersAsync(currentAgentId, keep, depositAll: false, cancellationToken)
                            .ConfigureAwait(false);
                        _knownHomeSectorFighters = inSector;
                        notes.Add($"home sector now {inSector:N0} (target {homeTarget:N0})");
                    }
                    _defenseStage = _home?.GateSector is > 0 ? "Gate" : "Funds";
                    string summary = "Home defense: " + string.Join("; ", notes);
                    await PostTeamAsync(currentAgentId, "defense", summary.Length <= 300 ? summary : summary[..300], cancellationToken)
                        .ConfigureAwait(false);
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "Defense", summary), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Home defense reinforced", "LeavePlanetFighters", summary);
                }
                case "Gate":
                {
                    if (_home?.GateSector is not { } gate || gate <= 0 || shipFighters <= DefenseShipKeepsFighters / 2)
                    {
                        _defenseStage = "Funds";
                        return null;
                    }
                    if (sector != gate)
                    {
                        if (sessionState.Travel is { } trip && trip.Destination.Sector == gate)
                        {
                            return null;
                        }
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, gate, "gate",
                            "Home defense: guard the bubble's gate.", cancellationToken).ConfigureAwait(false);
                    }
                    var (_, _, gateTarget) = DefenseTargets(CorpCreditsEstimate(credits), CitadelPlanetNames.Length);
                    int give = Math.Max(0, shipFighters - DefenseShipKeepsFighters / 2);
                    // What is there now, from the sector display: mates guard the same gate (observed 2026-11-26: a
                    // second member asked for 12,500 at a gate that already held 12,500, so it added nothing).
                    int knownAtGate = Math.Max(SectorCorpFighters(situation) ?? 0, _knownGateFighters ?? 0);
                    int atGate = await planets.SetSectorFightersAsync(currentAgentId,
                            Math.Max(knownAtGate, Math.Min(gateTarget, knownAtGate + give)), depositAll: false, cancellationToken)
                        .ConfigureAwait(false);
                    _knownGateFighters = atGate;
                    _defenseStage = "Funds";
                    string gateNote = $"Home defense: gate sector {gate} now holds {atGate:N0} fighters (target {gateTarget:N0}).";
                    await PostTeamAsync(currentAgentId, "defense", gateNote, cancellationToken).ConfigureAwait(false);
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "Defense", gateNote), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Gate guarded", "DeployFighters", gateNote);
                }
                case "Funds":
                {
                    _defenseStage = "None";
                    // Low on cash for the next load and the treasury holds plenty: draw on it (cash should be fighters).
                    if (credits >= DefenseCashFloor ||
                        DateTimeOffset.UtcNow < _nextDefenseTreasuryDrawAt ||
                        _lastTreasuryBalance is not > DefenseTreasuryDraw * 4 ||
                        sector != home)
                    {
                        return null;
                    }
                    _nextDefenseTreasuryDrawAt = DateTimeOffset.UtcNow.AddHours(1);
                    bool landed = false;
                    string note;
                    try
                    {
                        await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
                        landed = true;
                        IReadOnlyList<string> withdrawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, DefenseTreasuryDraw, cancellationToken)
                            .ConfigureAwait(false);
                        note = $"Home defense: drew {DefenseTreasuryDraw:N0} from the treasury to buy fighters: " +
                               string.Join(" | ", withdrawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
                    }
                    finally
                    {
                        if (landed)
                        {
                            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "Treasury", note), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Treasury funds for defense", "WithdrawTreasury", note);
                }
                default:
                    _defenseStage = "None";
                    return null;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Home defense step {Stage} failed for agent {AgentId}.", _defenseStage, currentAgentId);
            _defenseStage = "None";
            statusStore?.SetActivity(currentAgentId, $"Home defense step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private static readonly Regex SectorCorpFightersLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\(belong to your Corp\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Corp fighters deployed in the current sector per its latest display ("Fighters: 10,000 (belong to your Corp)
    /// [Defensive]"), or null when the latest display does not show any.
    /// </summary>
    public static int? SectorCorpFighters(GameSituationReport situation)
    {
        int header = -1;
        for (int index = situation.RecentServerText.Count - 1; index >= 0; index--)
        {
            if (situation.RecentServerText[index].Text.TrimStart().StartsWith("Sector  :", StringComparison.OrdinalIgnoreCase) ||
                situation.RecentServerText[index].Text.TrimStart().StartsWith("Sector :", StringComparison.OrdinalIgnoreCase))
            {
                header = index;
                break;
            }
        }
        if (header < 0)
        {
            return null;
        }
        for (int index = header + 1; index < situation.RecentServerText.Count; index++)
        {
            string text = situation.RecentServerText[index].Text;
            if (text.TrimStart().StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (SectorCorpFightersLine.Match(text) is { Success: true } match &&
                int.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            {
                return count;
            }
        }
        return 0; // a display with no corp fighters line: none deployed here
    }

    // ------------------------------------------------------------------------------------------------------------
    // CEO maintenance (user, 2026-11-26): the corp's CEO is its brain and operations center. It keeps the home
    // planets' citadel settings right: Military Reaction 25% offensive (the rest defend) on every planet with a
    // Combat Control System. Further maintenance (colonist levels, mass upgrades, requests from members) builds on this.
    // ------------------------------------------------------------------------------------------------------------

    private const int CeoMilitaryReactionPercent = 25;
    private static readonly TimeSpan CeoMilitaryReactionRecheck = TimeSpan.FromHours(24);
    private static readonly TimeSpan CeoMilitaryReactionRetry = TimeSpan.FromHours(6);
    private DateTimeOffset _nextCeoMaintenanceAt;
    private Dictionary<string, string>? _ceoSettings;

    private bool IsCorpCeo(string currentAgentId) =>
        !string.IsNullOrWhiteSpace(teamId) &&
        string.Equals(_team.Leader, currentAgentId, StringComparison.OrdinalIgnoreCase);

    private async Task<string?> GetAgentSettingAsync(string currentAgentId, string key, CancellationToken cancellationToken)
    {
        if (_ceoSettings is null && agentStore is not null &&
            await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false) is { } agent)
        {
            _ceoSettings = new Dictionary<string, string>(agent.Configuration, StringComparer.Ordinal);
        }
        return _ceoSettings?.GetValueOrDefault(key);
    }

    private async Task SetAgentSettingAsync(string currentAgentId, string key, string value, CancellationToken cancellationToken)
    {
        (_ceoSettings ??= new Dictionary<string, string>(StringComparer.Ordinal))[key] = value;
        if (agentStore is not null &&
            await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false) is { } agent)
        {
            agent.Configuration[key] = value;
            await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AutonomousTestActionResult?> TryRunCeoMaintenanceAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            !IsCorpCeo(currentAgentId) ||
            !_team.CaughtUp ||
            DateTimeOffset.UtcNow < _nextCeoMaintenanceAt ||
            currentSector is not { } sector ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home ||
            sector != home ||
            situation.Snapshot is null ||
            GameplayRewardCalculator.IsEscapePod(situation.Snapshot) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        _nextCeoMaintenanceAt = DateTimeOffset.UtcNow.AddMinutes(5);

        foreach (string planetName in CitadelPlanetNames)
        {
            string key = $"Ceo:MilitaryReaction:{planetName}";
            string? saved = await GetAgentSettingAsync(currentAgentId, key, cancellationToken).ConfigureAwait(false);
            // "set|<when>" (done) or "failed|<when>" (no Combat Control there yet, or an unknown prompt).
            if (saved?.Split('|') is [var state, var whenText] &&
                DateTimeOffset.TryParse(whenText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset when) &&
                DateTimeOffset.UtcNow - when < (state == "set" ? CeoMilitaryReactionRecheck : CeoMilitaryReactionRetry))
            {
                continue;
            }
            if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            bool landed = false;
            string note;
            string outcome;
            try
            {
                await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
                landed = true;
                IReadOnlyList<string> lines = await planets.SetMilitaryReactionAsync(currentAgentId, CeoMilitaryReactionPercent, cancellationToken)
                    .ConfigureAwait(false);
                outcome = "set";
                note = $"CEO: {planetName} military reaction set to {CeoMilitaryReactionPercent}% offensive: " + string.Join(" | ", lines.TakeLast(6));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                outcome = "failed";
                note = $"CEO: could not set {planetName} military reaction ({exception.Message}).";
            }
            finally
            {
                if (landed)
                {
                    try
                    {
                        await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                    {
                        logger.LogWarning(leaveException, "Could not leave {Planet} after the citadel setting for agent {AgentId}.", planetName, currentAgentId);
                    }
                }
            }
            await SetAgentSettingAsync(currentAgentId, key, $"{outcome}|{DateTimeOffset.UtcNow:O}", cancellationToken).ConfigureAwait(false);
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo", note.Length <= 900 ? note : note[..900]), cancellationToken).ConfigureAwait(false);
            }
            return RecordPlanetStep(currentAgentId, situation, "CEO citadel settings", "SetMilitaryReaction", note);
        }
        return await TryBalanceFuelColonistsAsync(currentAgentId, situation, planets, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Colonist levels (user, 2026-11-26: the CEO "can adjust colonist levels using move resources"). Every farm's
    // colonists sat in Organics or Equipment, so home made no Fuel Ore: no TransWarp for Mass Colonise or the members,
    // no Quasar Cannon shots, no citadel fuel. The CEO surveys the farms and moves colonists into Fuel Ore on the
    // planet that makes it cheapest (the Mountainous farm: 1 thousand colonists per unit) until home makes enough.
    // ------------------------------------------------------------------------------------------------------------

    public const int HomeFuelPerDayTarget = 2_000;
    private static readonly TimeSpan FuelColonistRecheck = TimeSpan.FromHours(12);
    private readonly Dictionary<string, (PlanetReport Report, DateTimeOffset At)> _planetSurvey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Thousands of colonists to move into Fuel Ore on this planet, and from which group, so home makes
    /// <see cref="HomeFuelPerDayTarget"/> a day; null when home already does, or the planet makes fuel poorly.
    /// At most 40% of the source group moves in one go.
    /// </summary>
    public static (PlanetProduct From, int Thousands)? PlanFuelColonists(PlanetReport report, long homeFuelPerDay, int targetPerDay = HomeFuelPerDayTarget)
    {
        if (report.Row(PlanetProduct.FuelOre) is not { ColonistsPerUnit: { } rate and > 0 and <= 3 } ||
            homeFuelPerDay >= targetPerDay)
        {
            return null;
        }
        PlanetProductionRow? source = report.Production
            .Where(row => row.Product != PlanetProduct.FuelOre && row.ColonistsThousands > 0)
            .MaxBy(row => row.ColonistsThousands);
        if (source is null)
        {
            return null;
        }
        long wanted = (targetPerDay - homeFuelPerDay) * rate;
        int thousands = (int)Math.Min(wanted, source.ColonistsThousands * 4 / 10);
        return thousands < 100 ? null : (source.Product, thousands);
    }

    private async Task<AutonomousTestActionResult?> TryBalanceFuelColonistsAsync(
        string currentAgentId,
        GameSituationReport situation,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        const string key = "Ceo:FuelColonists";
        string? saved = await GetAgentSettingAsync(currentAgentId, key, cancellationToken).ConfigureAwait(false);
        if (saved?.Split('|') is [_, var whenText] &&
            DateTimeOffset.TryParse(whenText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset when) &&
            DateTimeOffset.UtcNow - when < FuelColonistRecheck)
        {
            return null;
        }
        _nextCeoMaintenanceAt = DateTimeOffset.UtcNow.AddSeconds(20); // one planet per step, but keep going
        // Survey: one landing per step until every farm has a fresh report.
        if (CitadelPlanetNames.FirstOrDefault(name =>
                !_planetSurvey.TryGetValue(name, out var seen) || DateTimeOffset.UtcNow - seen.At > TimeSpan.FromHours(1)) is { } unseen)
        {
            try
            {
                PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, unseen, cancellationToken).ConfigureAwait(false);
                _planetSurvey[unseen] = (report, DateTimeOffset.UtcNow);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _planetSurvey[unseen] = (new PlanetReport(0, 0, unseen, '?', "unknown", []), DateTimeOffset.UtcNow);
                logger.LogWarning(exception, "CEO survey of {Planet} failed for agent {AgentId}.", unseen, currentAgentId);
            }
            finally
            {
                try
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                {
                    logger.LogWarning(leaveException, "Could not leave {Planet} after the survey for agent {AgentId}.", unseen, currentAgentId);
                }
            }
            return RecordPlanetStep(currentAgentId, situation, "CEO farm survey", "LandOnPlanet", $"Surveyed {unseen}.");
        }

        long homeFuel = _planetSurvey.Values.Sum(seen => seen.Report.Row(PlanetProduct.FuelOre)?.DailyProduct ?? 0);
        (string Name, PlanetReport Report)? best = _planetSurvey
            .Where(pair => pair.Value.Report.Row(PlanetProduct.FuelOre)?.ColonistsPerUnit is > 0)
            .OrderBy(pair => pair.Value.Report.Row(PlanetProduct.FuelOre)!.ColonistsPerUnit)
            .Select(pair => ((string, PlanetReport)?)(pair.Key, pair.Value.Report))
            .FirstOrDefault();
        string note;
        string outcome;
        if (best is not { } target || PlanFuelColonists(target.Report, homeFuel) is not { } plan)
        {
            outcome = "ok";
            note = $"CEO: home makes {homeFuel:N0} Fuel Ore a day (target {HomeFuelPerDayTarget:N0}); no colonist move needed.";
        }
        else
        {
            bool landed = false;
            try
            {
                await planets.LandOnPlanetAsync(currentAgentId, target.Name, cancellationToken).ConfigureAwait(false);
                landed = true;
                IReadOnlyList<string> lines = await planets.ChangePopulationAsync(currentAgentId, plan.From, PlanetProduct.FuelOre, plan.Thousands, cancellationToken)
                    .ConfigureAwait(false);
                outcome = "moved";
                note = $"CEO: moved {plan.Thousands:N0}k colonists on {target.Name} from {plan.From} to Fuel Ore (home made {homeFuel:N0}/day): " +
                       string.Join(" | ", lines.TakeLast(6));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                outcome = "failed";
                note = $"CEO: could not move colonists on {target.Name} into Fuel Ore ({exception.Message}).";
            }
            finally
            {
                if (landed)
                {
                    try
                    {
                        await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                    {
                        logger.LogWarning(leaveException, "Could not leave {Planet} after the population change for agent {AgentId}.", target.Name, currentAgentId);
                    }
                }
            }
            _planetSurvey.Remove(target.Name);
        }
        await SetAgentSettingAsync(currentAgentId, key, $"{outcome}|{DateTimeOffset.UtcNow:O}", cancellationToken).ConfigureAwait(false);
        _nextCeoMaintenanceAt = DateTimeOffset.UtcNow.AddMinutes(5);
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo", note.Length <= 900 ? note : note[..900]), cancellationToken).ConfigureAwait(false);
        }
        return RecordPlanetStep(currentAgentId, situation, "CEO colonist levels", "ChangePopulation", note);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Corp roles (user, 2026-11-26): "with a five member corp the CEO should become the corp brain and delegate tasks
    // to the members". The CEO assigns each member a role on the corp bus; a member runs only its role's routines, so
    // members stop competing over the same work (observed: hunter errands took back the fighters the defense runs had
    // just left on the planets). Until the CEO has assigned a role, every routine runs as before.
    // ------------------------------------------------------------------------------------------------------------

    public enum CorpTask { Defense, Hunt, Citadel, CollectFighters, PortUpgrade, Colonize, WorldTrade }

    public const string RoleOps = CorpFleetPlanner.RoleOps;
    /// <summary>Old name of the capture pilot's role; still honoured from earlier role posts.</summary>
    public const string RoleHunter = "hunter";
    public const string RoleCapturer = CorpFleetPlanner.RoleCapturer;
    public const string RoleDefender = CorpFleetPlanner.RoleDefender;
    public const string RoleColonizer = CorpFleetPlanner.RoleColonizer;
    public const string RoleEarner = CorpFleetPlanner.RoleEarner;

    private string? _myRole;
    private DateTimeOffset _nextShipReportAt;
    private DateTimeOffset _nextCeoCoordinationAt;
    private DateTimeOffset _colonizeFullUntil;

    /// <summary>The routines each role runs (null role: everything, as before the CEO assigns roles).</summary>
    public static bool RoleAllowsTask(string? role, CorpTask task) => role switch
    {
        null => true,
        RoleOps => task is not CorpTask.WorldTrade, // the CEO stays home as the operations center
        RoleHunter or RoleCapturer => task is CorpTask.Hunt,
        // The defender guards home and destroys threats (user, 2026-11-27: "a defender/destroy role").
        RoleDefender => task is CorpTask.Hunt or CorpTask.Defense or CorpTask.CollectFighters or CorpTask.Citadel,
        RoleColonizer => task is CorpTask.Colonize or CorpTask.Citadel or CorpTask.PortUpgrade,
        RoleEarner => task is CorpTask.WorldTrade or CorpTask.Defense,
        _ => true
    };

    private bool RoleAllows(CorpTask task) => RoleAllowsTask(_myRole, task);

    /// <summary>The CEO's hull order for this member (from the CEO only), or null for "keep the current ship".</summary>
    private string? MyShipOrder =>
        _team.FleetOrders.TryGetValue(agentId, out string? ordered) && ordered.Length > 0 &&
        _team.Leader is { } leader &&
        string.Equals(_team.FleetFrom.GetValueOrDefault(agentId), leader, StringComparison.OrdinalIgnoreCase)
            ? ordered
            : null;

    private bool FliesOrderedShip(GameSnapshot snapshot) =>
        MyShipOrder is { } ordered && snapshot.Ship?.ShipType?.Contains(ordered, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The CEO ordered a different hull than the one flown (the Soyuz has its own purchase flow).</summary>
    private bool ShipOrderPending(GameSnapshot snapshot) =>
        MyShipOrder is { } ordered &&
        !ordered.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) &&
        snapshot.Ship?.ShipType is { Length: > 0 } flown &&
        !flown.Contains(ordered, StringComparison.OrdinalIgnoreCase) &&
        !GameplayRewardCalculator.IsEscapePod(snapshot);

    private readonly List<AgentTeamMessage> _pendingRoles = [];

    /// <summary>Applies the CEO's role posts, in order, once the leader is known.</summary>
    private void ApplyPendingRoles()
    {
        foreach (AgentTeamMessage message in _pendingRoles)
        {
            if (message.Body.Split('|') is [var roleMember, var roleName] &&
                string.Equals(message.FromAgentId, _team.Leader, StringComparison.OrdinalIgnoreCase))
            {
                _team.Roles[roleMember] = roleName;
                _team.RolePostedAt[roleMember] = message.SentAt;
                if (string.Equals(roleMember, agentId, StringComparison.OrdinalIgnoreCase))
                {
                    _myRole = roleName;
                }
            }
        }
        _pendingRoles.Clear();
    }

    /// <summary>
    /// The CEO's assignment: itself the operations center, Soyuz pilots hunters, one Enterprise the colonizer while
    /// the planets still take colonists, and the rest earners (World Trade, then their cash into home defense).
    /// </summary>
    public static IReadOnlyDictionary<string, string> AssignCorpRoles(
        string ceo,
        IReadOnlyDictionary<string, string> shipTypes,
        bool colonizingNeeded,
        string? currentColonizer = null)
    {
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ceo] = RoleOps };
        foreach ((string member, string shipType) in shipTypes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (roles.ContainsKey(member))
            {
                continue;
            }
            roles[member] = shipType.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) ? RoleHunter : RoleEarner;
        }
        bool CanColonize(string member) =>
            roles.GetValueOrDefault(member) == RoleEarner &&
            shipTypes.TryGetValue(member, out string? type) &&
            (type.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
             type.Contains("Imperial StarShip", StringComparison.OrdinalIgnoreCase));
        // The serving colonizer keeps the job while its ship still can (observed 2026-11-27 02:08: a mate's new
        // Enterprise sorted first and took the role from the member one fuel load short of its next run).
        if (colonizingNeeded &&
            (currentColonizer is not null && CanColonize(currentColonizer)
                ? currentColonizer
                : roles.Keys.Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault(CanColonize)) is { } colonizer)
        {
            roles[colonizer] = RoleColonizer;
        }
        return roles;
    }

    private async Task PostShipReportAsync(string currentAgentId, GameSituationReport situation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            DateTimeOffset.UtcNow < _nextShipReportAt ||
            situation.Snapshot?.Ship?.ShipType is not { Length: > 0 } shipType)
        {
            return;
        }
        _nextShipReportAt = DateTimeOffset.UtcNow.AddMinutes(10);
        _team.ShipTypes[currentAgentId] = shipType;
        // Experience too: it decides which hulls the CEO can order this member into.
        long? experience = situation.Snapshot.Experience;
        if (experience is { } ownExperience)
        {
            _team.Experience[currentAgentId] = ownExperience;
        }
        await PostTeamAsync(currentAgentId, "ship",
            $"{shipType}|{situation.Snapshot.Ship.Fighters}" + (experience is { } posted ? $"|{posted}" : string.Empty),
            cancellationToken).ConfigureAwait(false);
        // A hull the catalog does not list is a captured alien ship (user, 2026-11-27): enter what flying it shows -
        // holds, fighters, shields - with the defensive odds the corp's fights against that hull imply.
        if (_team.ShipSpecs.Count(spec => spec.Buyable) >= CorpFleetPlanner.FirstPageHulls &&
            CorpFleetPlanner.SpecFor(shipType, _team.ShipSpecs) is null &&
            !GameplayRewardCalculator.IsEscapePod(situation.Snapshot) &&
            situation.Snapshot.HoldsTotal is > 0 and { } capturedHolds)
        {
            ShipSpec? known = _team.ShipSpecs.FirstOrDefault(spec => string.Equals(spec.Name, shipType, StringComparison.OrdinalIgnoreCase));
            var observed = new ShipSpec(
                shipType,
                0,
                Math.Max(capturedHolds, known?.MaxHolds ?? 0),
                Math.Max(situation.Snapshot.Ship.Fighters, known?.MaxFighters ?? 0),
                Math.Max(situation.Snapshot.Shields ?? 0, known?.MaxShields ?? 0),
                0,
                false,
                known?.OffensiveOdds ?? 1.0,
                0,
                DefensiveOddsOf(shipType) ?? known?.DefensiveOdds ?? 1.0,
                ShipSpec.CapturedSource);
            if (observed != known)
            {
                await PostTeamAsync(currentAgentId, "fleet-specs", CorpFleetPlanner.FormatSpecs([observed]), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunCeoCoordinationAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (!IsCorpCeo(currentAgentId) || !_team.CaughtUp || DateTimeOffset.UtcNow < _nextCeoCoordinationAt)
        {
            return;
        }
        _nextCeoCoordinationAt = DateTimeOffset.UtcNow.AddMinutes(5);
        bool colonizingNeeded = DateTimeOffset.UtcNow >= _colonizeFullUntil;
        IReadOnlyDictionary<string, string> roles;
        var changes = new List<string>();
        // Every member's experience decides its hulls: wait for each one's "ship" post (with experience) rather than
        // order a member whose experience is unknown into a trade hull and re-order it minutes later.
        if (_team.ShipSpecs.Count >= CorpFleetPlanner.FirstPageHulls &&
            _team.ShipTypes.Keys.All(member => _team.Experience.ContainsKey(member)))
        {
            // With the ship research in hand the CEO plans roles and hulls together (user, 2026-11-27): earners in
            // the biggest-hold trade hulls, the capture pilot in the Soyuz, one defender in a far stronger warship.
            FleetMember[] fleet = _team.ShipTypes
                .Select(pair => new FleetMember(pair.Key, pair.Value, _team.Experience.GetValueOrDefault(pair.Key)))
                .ToArray();
            long corpFunds = _lastTreasuryBalance ?? 0; // the Farm 2 treasury, read on each citadel visit
            IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet(
                currentAgentId, fleet, _team.ShipSpecs, colonizingNeeded, _team.SoyuzPilot, corpFunds);
            roles = plan.ToDictionary(pair => pair.Key, pair => pair.Value.Role, StringComparer.OrdinalIgnoreCase);
            foreach ((string member, FleetAssignment assignment) in plan)
            {
                string ship = assignment.Ship ?? string.Empty;
                bool fleetStale = !_team.FleetPostedAt.TryGetValue(member, out DateTimeOffset fleetAt) ||
                                  DateTimeOffset.UtcNow - fleetAt > TimeSpan.FromMinutes(30);
                if (_team.FleetOrders.GetValueOrDefault(member) == ship && !fleetStale)
                {
                    continue;
                }
                _team.FleetOrders[member] = ship;
                _team.FleetPostedAt[member] = DateTimeOffset.UtcNow;
                _team.FleetFrom[member] = currentAgentId;
                await PostTeamAsync(currentAgentId, "fleet", $"{member}|{ship}|{assignment.Reason}", cancellationToken).ConfigureAwait(false);
                changes.Add($"{member} {(ship.Length > 0 ? "flies " + ship : "keeps its ship")} ({assignment.Reason})");
            }
        }
        else
        {
            roles = AssignCorpRoles(
                currentAgentId, _team.ShipTypes, colonizingNeeded,
                currentColonizer: _team.Roles.FirstOrDefault(pair => pair.Value == RoleColonizer).Key);
        }
        foreach ((string member, string role) in roles)
        {
            bool stale = !_team.RolePostedAt.TryGetValue(member, out DateTimeOffset postedAt) ||
                         DateTimeOffset.UtcNow - postedAt > TimeSpan.FromMinutes(30);
            if (_team.Roles.GetValueOrDefault(member) == role && !stale)
            {
                continue;
            }
            _team.Roles[member] = role;
            _team.RolePostedAt[member] = DateTimeOffset.UtcNow;
            await PostTeamAsync(currentAgentId, "role", $"{member}|{role}", cancellationToken).ConfigureAwait(false);
            changes.Add($"{member} {role}");
        }
        if (changes.Count > 0 && agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo", "CEO roles: " + string.Join(", ", changes)), cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Mass Colonise (user, 2026-11-26): "starships with transwarp using movement to colonize instead of transwarp".
    // The Pack2 script TransWarps between FedSpace and home, fuelled from planet or port Fuel Ore, and leaves each
    // planet when its production stops keeping pace with its colonists ("overfull": colonists / rate > production + 1).
    // One member colonizes at a time (claimed on the corp bus); a run that ends almost at once means every planet is
    // already at its productive limit.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly TimeSpan MassColoniseMaximumRun = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan MassColoniseClaimLife = TimeSpan.FromMinutes(30);
    private DateTimeOffset _massColoniseBlockedUntil;
    private bool _massColoniseHoldsFerry;
    private DateTimeOffset _nextMassColoniseSkipNoteAt;

    /// <summary>
    /// The Pack2 script's own "overfull" test (planetInfo.ts + massColonise.ts findPlanet): the planet's cheapest
    /// colonist group (lowest "Colonists 2 Build 1") is full once colonists / rate exceed daily product + 1, i.e.
    /// production has stopped keeping pace with colonists. A planet with no readable rows is not called full.
    /// </summary>
    public static bool IsAtProductiveLimit(PlanetReport report)
    {
        PlanetProductionRow? best = report.Production
            .Where(row => row.Product is PlanetProduct.FuelOre or PlanetProduct.Organics or PlanetProduct.Equipment &&
                          row.ColonistsPerUnit is > 0)
            .OrderBy(row => row.ColonistsPerUnit)
            .FirstOrDefault();
        if (best is null || !Overfull(best))
        {
            return false;
        }
        // The script then fills Organics as the colonist reservoir for new farms (user, 2026-11-27).
        return report.Row(PlanetProduct.Organics) is not { ColonistsPerUnit: > 0 } organics || Overfull(organics);

        static bool Overfull(PlanetProductionRow row) => row.ColonistsThousands / row.ColonistsPerUnit!.Value > row.DailyProduct + 1;
    }

    /// <summary>Lands on each home farm: the most Fuel Ore any one holds (the script fuels from one planet) and whether all are full.</summary>
    private async Task<(long MaxFuel, string Richest, bool AllFull)> SurveyHomeFarmsAsync(
        string currentAgentId, IAutonomousPlanetOperations planets, CancellationToken cancellationToken)
    {
        long maxFuel = 0;
        string richest = FuelDepotPlanetName;
        bool allFull = true;
        foreach (string planetName in CitadelPlanetNames)
        {
            PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            long fuel = report.Row(PlanetProduct.FuelOre)?.PlanetAmount ?? 0;
            if (fuel > maxFuel)
            {
                maxFuel = fuel;
                richest = planetName;
            }
            allFull &= IsAtProductiveLimit(report);
        }
        return (maxFuel, richest, allFull);
    }

    public static bool CanMassColonise(GameSnapshot snapshot) =>
        snapshot.Ship?.ShipType is { } type &&
        (type.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
         type.Contains("Imperial StarShip", StringComparison.OrdinalIgnoreCase)) &&
        snapshot.Alignment is >= 1_000 && // the script only TransWarps to FedSpace above 1,000 alignment
        snapshot.HoldsTotal is >= 100;

    /// <summary>A researched TransWarp hull with room for a colonist run (the defender's warship, say) also colonizes.</summary>
    private bool CanMassColoniseBySpec(GameSnapshot snapshot) =>
        snapshot.Ship?.ShipType is { } type &&
        !type.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) && // cannot land on planets
        CorpFleetPlanner.SpecFor(type, _team.ShipSpecs) is { TransWarp: true } &&
        snapshot.Alignment is >= 1_000 &&
        snapshot.HoldsTotal is >= 100;

    private async Task<AutonomousTestActionResult?> TryRunMassColoniseAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int home,
        CancellationToken cancellationToken)
    {
        // A mate's live Mass Colonise run keeps the hop-by-hop ferry off whatever stops our own run (observed
        // 2026-11-27 04:33: the assigned colonizer ferried hop by hop beside the CEO's run).
        (string Agent, DateTimeOffset At)? mateClaim = null;
        if (_team.ColonizeClaim is { } liveClaim &&
            !string.Equals(liveClaim.Agent, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow - liveClaim.At < MassColoniseClaimLife &&
            // A claim from a member the CEO has since given other work no longer holds (observed 2026-11-26: a claim
            // left by a member made earner kept the new colonizer on the hop-by-hop ferry for half an hour). The
            // assigned colonizer does not wait on the CEO's supplementary run: the CEO yields to it instead.
            _team.Roles.GetValueOrDefault(liveClaim.Agent) switch
            {
                null or RoleColonizer => true,
                RoleOps => _myRole != RoleColonizer,
                _ => false
            })
        {
            mateClaim = liveClaim;
        }
        string? assignedColonizer = _team.Roles
            .FirstOrDefault(pair => pair.Value == RoleColonizer &&
                                    !string.Equals(pair.Key, currentAgentId, StringComparison.OrdinalIgnoreCase)).Key;
        _massColoniseHoldsFerry = mateClaim is not null;
        string? skip =
            !allowGameActions ? "game actions off" :
            string.IsNullOrWhiteSpace(teamId) ? "no team" :
            !_team.CaughtUp ? "corp bus not read yet" :
            gameScriptRunner is null ? "no script runner" :
            !RoleAllows(CorpTask.Colonize) ? $"role {_myRole}" :
            // The CEO only supplements colonizing: with a colonizer assigned it keeps to its other duties.
            _myRole == RoleOps && assignedColonizer is not null ? $"{assignedColonizer} is the colonizer" :
            situation.Snapshot is not { } skipSnapshot ? "no snapshot" :
            !CanMassColonise(skipSnapshot) && !CanMassColoniseBySpec(skipSnapshot)
                ? $"ship cannot (type {skipSnapshot.Ship?.ShipType}, alignment {skipSnapshot.Alignment?.ToString() ?? "unknown"}, holds {skipSnapshot.HoldsTotal?.ToString() ?? "unknown"})" :
            DateTimeOffset.UtcNow < _colonizeFullUntil ? $"home planets at their productive limit until {_colonizeFullUntil:HH:mm}" :
            DateTimeOffset.UtcNow < _massColoniseBlockedUntil ? $"backing off until {_massColoniseBlockedUntil:HH:mm}" :
            !IsCommandPromptEligible(situation) ? "not at a Command prompt" :
            null;
        if (skip is not null || situation.Snapshot is not { } snapshot)
        {
            // Say why once in a while: a silent skip left the hop-by-hop ferry running for an hour (2026-11-26).
            if (skip is not null && allowGameActions && DateTimeOffset.UtcNow >= _nextMassColoniseSkipNoteAt && agentStore is not null)
            {
                _nextMassColoniseSkipNoteAt = DateTimeOffset.UtcNow.AddMinutes(15);
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", $"Mass Colonise skipped: {skip}."), cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        if (mateClaim is { } claim)
        {
            // a mate is colonizing; the old hop-by-hop ferry must not run beside it either (flag set above)
            if (DateTimeOffset.UtcNow >= _nextMassColoniseSkipNoteAt && agentStore is not null)
            {
                _nextMassColoniseSkipNoteAt = DateTimeOffset.UtcNow.AddMinutes(15);
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", $"Mass Colonise left to {claim.Agent} (claimed {claim.At:HH:mm})."),
                    cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        if (sessionState.WorldTradeModeStarted)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (_team.ColonizeClaim is not { } ownClaim ||
            !string.Equals(ownClaim.Agent, currentAgentId, StringComparison.OrdinalIgnoreCase) ||
            DateTimeOffset.UtcNow - ownClaim.At >= MassColoniseClaimLife / 2)
        {
            _team.ColonizeClaim = (currentAgentId, DateTimeOffset.UtcNow);
            await PostTeamAsync(currentAgentId, "colonize", currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        if (await TryStockColonisingFuelAsync(currentAgentId, sessionState, situation, snapshot, sector, home, cancellationToken)
                .ConfigureAwait(false) is { } fuelResult)
        {
            return fuelResult;
        }
        // From here on this member is the colonizer: a trip in progress (fuel run or the way home) must keep the turn,
        // not hand it to the hop-by-hop ferry (observed 2026-11-27 01:31: the ferry replaced the trip to the fuel port
        // with one to Terra).
        _massColoniseHoldsFerry = true;
        if (_fuelDepotStage != "None")
        {
            return null; // a fuel trip is under way
        }
        if (sector != home)
        {
            if (sessionState.Travel is { } trip && trip.Destination.Sector == home)
            {
                return null;
            }
            sessionState.Travel = null;
            return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                "Mass Colonise runs from the home sector.", cancellationToken).ConfigureAwait(false);
        }
        // The script only TransWarps with a hold load of Fuel Ore on one planet (or the port): check the depot first.
        if (gameScriptRunner is IAutonomousPlanetOperations depotPlanets &&
            DateTimeOffset.UtcNow - _depotFuelSeenAt > TimeSpan.FromMinutes(2))
        {
            // The script takes fuel from any planet holding a hold load: the best-stocked farm counts (observed
            // 2026-11-26: Farm 3 makes 9,774 Fuel Ore a day and held 11,772 while Farm 2 held 75).
            (long maxFuel, string richest, bool farmsFull) = await SurveyHomeFarmsAsync(currentAgentId, depotPlanets, cancellationToken).ConfigureAwait(false);
            _depotFuel = maxFuel;
            _depotFuelSeenAt = DateTimeOffset.UtcNow;
            if (farmsFull)
            {
                return await RecordColonizeFullAsync(currentAgentId, situation, "every home farm is already at its productive limit", cancellationToken).ConfigureAwait(false);
            }
            if (_depotFuel < (snapshot.HoldsTotal ?? 160) * 2)
            {
                _fuelDepotStage = "Buy";
                string stockNote = $"Mass Colonise needs Fuel Ore: the best-stocked farm ({richest}) holds {_depotFuel:N0}; stocking {FuelDepotPlanetName} from the nearest port that sells fuel.";
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId,
                        new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", stockNote), cancellationToken).ConfigureAwait(false);
                }
                return RecordPlanetStep(currentAgentId, situation, "Fuel depot check", "LandOnPlanet", stockNote);
            }
        }

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string note;
        try
        {
            await gameScriptRunner.StartMassColoniseAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, "Mass Colonise running (TransWarp colonist runs)", situation);
            // The script drives the ship until every planet is overfull; nothing else may type meanwhile.
            while (DateTimeOffset.UtcNow - startedAt < MassColoniseMaximumRun)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                if (!await gameScriptRunner.IsMassColoniseRunningAsync(currentAgentId, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            TimeSpan ran = DateTimeOffset.UtcNow - startedAt;
            if (ran >= MassColoniseMaximumRun)
            {
                await gameScriptRunner.StopScriptByNameAsync(currentAgentId, MassColoniseScriptFileName, cancellationToken).ConfigureAwait(false);
            }
            // Why it stopped is read from the farms themselves, not from how long it ran: a 30 s run burned 444 Fuel
            // Ore at 72 a trip and was posted as "every planet full" (2026-11-26 21:59, Farm 3 left with 15).
            string why;
            if (ran >= MassColoniseMaximumRun || gameScriptRunner is not IAutonomousPlanetOperations afterPlanets)
            {
                why = ran >= MassColoniseMaximumRun ? " (stopped at the time limit)" : string.Empty;
                _depotFuelSeenAt = DateTimeOffset.MinValue;
                _massColoniseBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            }
            else
            {
                (long fuelLeft, _, bool farmsFull) = await SurveyHomeFarmsAsync(currentAgentId, afterPlanets, cancellationToken).ConfigureAwait(false);
                _depotFuel = fuelLeft;
                _depotFuelSeenAt = DateTimeOffset.UtcNow;
                if (farmsFull)
                {
                    return await RecordColonizeFullAsync(currentAgentId, situation, $"Mass Colonise ran {ran.TotalMinutes:0.0} min and every home farm is now at its productive limit", cancellationToken).ConfigureAwait(false);
                }
                if (fuelLeft < (snapshot.HoldsTotal ?? 160))
                {
                    // Out of fuel, not out of room: stock the depot straight away (the depot check below the gate buys).
                    why = $"; it ran out of Fuel Ore (best farm holds {fuelLeft:N0}), so the next step buys more";
                    // A fuel run that just failed is backing off: wait it out rather than rerun the script dry.
                    _massColoniseBlockedUntil = _fuelDepotBlockedUntil > DateTimeOffset.UtcNow ? _fuelDepotBlockedUntil : DateTimeOffset.MinValue;
                    _fuelDepotStage = "Buy";
                }
                else
                {
                    why = "; the farms still take colonists";
                    _massColoniseBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                }
            }
            note = $"Mass Colonise ran {ran.TotalMinutes:0.0} min of TransWarp colonist runs{why}.";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _massColoniseBlockedUntil = DateTimeOffset.UtcNow.AddHours(1);
            note = $"Mass Colonise could not run: {exception.Message}";
        }
        _team.ColonizeClaim = null;
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", note), cancellationToken).ConfigureAwait(false);
        }
        return RecordPlanetStep(currentAgentId, situation, "Mass Colonise", "MassColonise", note);
    }

    private const string MassColoniseScriptFileName = "2-masscolonise--twx30-scripts-pack2.ts";

    /// <summary>
    /// Body marker of a colonize-full post backed by the farms' own displays, Organics reservoir included (older
    /// "|verified" and "|farms-at-limit" posts counted only each farm's cheapest group).
    /// </summary>
    private const string ColonizeFullMarker = "|farms-and-reservoir-full";

    private async Task<AutonomousTestActionResult> RecordColonizeFullAsync(
        string currentAgentId, GameSituationReport situation, string reason, CancellationToken cancellationToken)
    {
        _colonizeFullUntil = DateTimeOffset.UtcNow.AddHours(6);
        _massColoniseBlockedUntil = _colonizeFullUntil;
        _team.ColonizeClaim = null;
        await PostTeamAsync(currentAgentId, "colonize-full", $"{currentAgentId}{ColonizeFullMarker}", cancellationToken).ConfigureAwait(false);
        string note = $"{reason}; next look in 6 hours.";
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", note), cancellationToken).ConfigureAwait(false);
        }
        return RecordPlanetStep(currentAgentId, situation, "Mass Colonise", "MassColonise", note);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Fuel for colonizing (user, 2026-11-26): "SBB ports are the best to build home sectors so you can upgrade them and
    // sell orgs/equipment and buy fuel ore for colonization, you can also use close ports to buy dump fuel ore". Mass
    // Colonise TransWarps on Fuel Ore from a home planet; the home port (BBS) sells none and the farms made none, so
    // the colonizer buys hold loads at the nearest port that sells Fuel Ore and leaves them on the depot planet. Once
    // colonizing runs, the script fills each planet's cheapest group (Fuel Ore on the Mountainous farm), so home then
    // makes its own fuel.
    // ------------------------------------------------------------------------------------------------------------

    private const string FuelDepotPlanetName = TreasuryPlanetName;
    private const int FuelDepotLoads = 6; // hold loads per stocking run
    private static readonly Regex PortClassLine =
        new(@"^\s*Ports\s*:\s*(?<name>[^,]+),\s*Class\s+(?<class>\d)\s*\((?<pattern>[BS]{3})\)", RegexOptions.Compiled);
    private readonly Dictionary<int, string> _fuelPorts = [];
    private string _fuelDepotStage = "None";
    private int _fuelDepotLoadsLeft;
    private int _fuelAboard;
    private long _depotFuel;
    private DateTimeOffset _depotFuelSeenAt = DateTimeOffset.MinValue;
    private DateTimeOffset _fuelDepotBlockedUntil;
    private readonly Dictionary<int, DateTimeOffset> _fuelPortSkippedUntil = [];
    private DateTimeOffset _fuelFundsDrawnAt = DateTimeOffset.MinValue;
    private const long FuelBuyCashFloor = 25_000;   // a 160-hold load of Fuel Ore costs well under this
    private const long FuelBuyWithdrawal = 250_000; // covers the six-load stocking run with room to spare

    /// <summary>Ports seen selling Fuel Ore (pattern S??) in this cycle's sector displays and holo scans.</summary>
    private void RecordFuelPorts(GameSituationReport situation)
    {
        int? displayedSector = null;
        foreach (ObservedGameText line in situation.RecentServerText)
        {
            if (SectorHeaderLine.Match(line.Text) is { Success: true } header &&
                int.TryParse(header.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int headerSector))
            {
                displayedSector = headerSector;
                continue;
            }
            if (displayedSector is { } portSector &&
                PortClassLine.Match(line.Text) is { Success: true } port &&
                port.Groups["pattern"].Value[0] == 'S')
            {
                _fuelPorts[portSector] = port.Groups["name"].Value.Trim();
            }
        }
    }

    private async Task<AutonomousTestActionResult?> TryStockColonisingFuelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        int home,
        CancellationToken cancellationToken)
    {
        RecordFuelPorts(situation);
        if (_fuelDepotStage == "None" ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null)
        {
            return null;
        }
        if (DateTimeOffset.UtcNow < _fuelDepotBlockedUntil)
        {
            _fuelDepotStage = "None";
            return null;
        }
        if (_fuelDepotLoadsLeft <= 0 && _fuelDepotStage == "Buy")
        {
            _fuelDepotLoadsLeft = FuelDepotLoads;
        }
        try
        {
            switch (_fuelDepotStage)
            {
                case "Buy":
                {
                    // The nearest known Fuel Ore seller by route from home (Spanner III, SSB, one hop from home).
                    // Observed 2026-11-27 05:48: the CEO flew to Spanner III with 20 credits (37.9M in the treasury), bought
                    // 0 Fuel Ore, dropped the port, re-learned it from the next sector display and docked again for minutes.
                    long credits = snapshot.SynchronizedCredits ?? 0;
                    if (credits < FuelBuyCashFloor)
                    {
                        if (DateTimeOffset.UtcNow - _fuelFundsDrawnAt < TimeSpan.FromMinutes(10) ||
                            _lastTreasuryBalance is { } balance && balance < FuelBuyWithdrawal)
                        {
                            // Already drew funds and still cannot pay, or the treasury cannot cover it: stop, don't loop.
                            _fuelDepotStage = "None";
                            _fuelDepotBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                            _massColoniseBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                            return null;
                        }
                        if (sector != home)
                        {
                            if (sessionState.Travel is { } homeTrip && homeTrip.Destination.Sector == home)
                            {
                                return null;
                            }
                            sessionState.Travel = null;
                            return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                                "Draw working funds from the treasury to buy Fuel Ore.", cancellationToken).ConfigureAwait(false);
                        }
                        _fuelFundsDrawnAt = DateTimeOffset.UtcNow;
                        bool landedForFunds = false;
                        string fundsNote;
                        try
                        {
                            await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
                            landedForFunds = true;
                            IReadOnlyList<string> withdrawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, FuelBuyWithdrawal, cancellationToken)
                                .ConfigureAwait(false);
                            fundsNote = $"Drew {FuelBuyWithdrawal:N0} from the {TreasuryPlanetName} treasury to buy Fuel Ore ({credits:N0} aboard): " +
                                        string.Join(" | ", withdrawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
                        }
                        finally
                        {
                            if (landedForFunds)
                            {
                                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        if (agentStore is not null)
                        {
                            await agentStore.AppendJournalEntryAsync(currentAgentId,
                                new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", fundsNote), cancellationToken).ConfigureAwait(false);
                        }
                        RecordPlanetStep(currentAgentId, situation, "Treasury funds for Fuel Ore", "WithdrawTreasury", fundsNote);
                        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
                    }

                    int? best = null;
                    int bestHops = int.MaxValue;
                    foreach (int candidate in _fuelPorts.Keys)
                    {
                        if (_fuelPortSkippedUntil.TryGetValue(candidate, out DateTimeOffset skipped) && DateTimeOffset.UtcNow < skipped)
                        {
                            continue;
                        }
                        IReadOnlyList<int> route = await gameWorldProvider.GetRouteAsync(home, candidate, cancellationToken).ConfigureAwait(false);
                        if (route.Count >= 1 && route.Count - 1 < bestHops && route.Count - 1 <= 6)
                        {
                            best = candidate;
                            bestHops = route.Count - 1;
                        }
                    }
                    if (best is null && _home?.GateSector is > 0 and var gateSector)
                    {
                        // Nothing seen yet: the map's recorded port classes along the way out of the bubble.
                        IReadOnlyList<int> outward = await gameWorldProvider.GetRouteAsync(home, gateSector, cancellationToken).ConfigureAwait(false);
                        foreach (int candidate in outward)
                        {
                            if (await gameWorldProvider.GetPortClassAsync(candidate, cancellationToken).ConfigureAwait(false) is 3 or 4 or 5 or 7)
                            {
                                _fuelPorts[candidate] = $"port {candidate}";
                                best = candidate;
                                break;
                            }
                        }
                    }
                    if (best is not { } fuelPort)
                    {
                        _fuelDepotStage = "None";
                        _fuelDepotBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                        _massColoniseBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                        return null; // no Fuel Ore seller seen near home yet; holo scans will find one
                    }
                    if (sector != fuelPort)
                    {
                        if (sessionState.Travel is { } trip && trip.Destination.Sector == fuelPort)
                        {
                            return null;
                        }
                        sessionState.Travel = null;
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, fuelPort,
                            _fuelPorts[fuelPort], "Buy Fuel Ore for the TransWarp colonist runs.", cancellationToken).ConfigureAwait(false);
                    }
                    if (snapshot.HoldsEmpty is { } empty && snapshot.HoldsTotal is { } total && empty < total)
                    {
                        await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken).ConfigureAwait(false);
                    }
                    _fuelAboard = await planets.BuyFuelOreAsync(currentAgentId, snapshot.HoldsTotal ?? 160, cancellationToken).ConfigureAwait(false);
                    if (_fuelAboard <= 0)
                    {
                        // Sold out (or not a seller after all): skip it for a while - the next sector display re-adds it
                        // to _fuelPorts, so removing it alone sent the ship straight back to dock again.
                        _fuelPortSkippedUntil[fuelPort] = DateTimeOffset.UtcNow.AddHours(1);
                        if (agentStore is not null)
                        {
                            await agentStore.AppendJournalEntryAsync(currentAgentId,
                                new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize",
                                    $"Bought no Fuel Ore at {_fuelPorts[fuelPort]} (sector {fuelPort}) with {credits:N0} aboard; skipping it for an hour."),
                                cancellationToken).ConfigureAwait(false);
                        }
                        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
                    }
                    _fuelDepotStage = "Deliver";
                    return RecordPlanetStep(currentAgentId, situation, "Bought Fuel Ore for colonizing", "BuyFuelOre",
                        $"Bought {_fuelAboard:N0} Fuel Ore at {_fuelPorts[fuelPort]} (sector {fuelPort}) for the home depot.");
                }
                case "Deliver":
                {
                    if (sector != home)
                    {
                        if (sessionState.Travel is { } trip && trip.Destination.Sector == home)
                        {
                            return null;
                        }
                        sessionState.Travel = null;
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                            "Bring the Fuel Ore to the home depot planet.", cancellationToken).ConfigureAwait(false);
                    }
                    bool landed = false;
                    string note;
                    try
                    {
                        PlanetReport depot = await planets.LandOnPlanetAsync(currentAgentId, FuelDepotPlanetName, cancellationToken).ConfigureAwait(false);
                        landed = true;
                        int left = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, _fuelAboard,
                            cancellationToken).ConfigureAwait(false);
                        _depotFuel = (depot.Row(PlanetProduct.FuelOre)?.PlanetAmount ?? 0) + Math.Max(0, left);
                        _depotFuelSeenAt = DateTimeOffset.UtcNow;
                        _fuelDepotLoadsLeft--;
                        note = $"Left {left:N0} Fuel Ore on {FuelDepotPlanetName}: the depot now holds {_depotFuel:N0} ({_fuelDepotLoadsLeft} loads to go).";
                    }
                    finally
                    {
                        if (landed)
                        {
                            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    _fuelAboard = 0;
                    _fuelDepotStage = _fuelDepotLoadsLeft > 0 ? "Buy" : "None";
                    if (agentStore is not null)
                    {
                        await agentStore.AppendJournalEntryAsync(currentAgentId,
                            new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", note), cancellationToken).ConfigureAwait(false);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Stocked the fuel depot", "LeavePlanetProduct", note);
                }
                default:
                    _fuelDepotStage = "None";
                    return null;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Fuel depot step {Stage} failed for agent {AgentId}.", _fuelDepotStage, currentAgentId);
            _fuelDepotStage = "None";
            _fuelDepotBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", $"Fuel depot step failed: {exception.Message}"), cancellationToken)
                    .ConfigureAwait(false);
            }
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    /// <summary>The corp's credits as this member knows them: the treasury's last seen balance plus its own cash.</summary>
    private long CorpCreditsEstimate(long ownCredits) => (_lastTreasuryBalance ?? 0) + ownCredits;

    /// <summary>The designated capture pilot is back in an Enterprise and has yet to buy its Soyuz.</summary>
    private bool IsSavingForSoyuz(GameSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(_team.SoyuzPilot) &&
        string.Equals(_team.SoyuzPilot, agentId, StringComparison.OrdinalIgnoreCase) &&
        // A stale pilot record does not count (observed 2026-11-27 08:21: the lost Soyuz's pilot drew 10M "for the
        // spare ship" while a mate flew the corp's Soyuz and the CEO had ordered it into a Nebula).
        (MyShipOrder is null || MyShipOrder.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase)) &&
        !_team.ShipTypes.Any(pair => !string.Equals(pair.Key, agentId, StringComparison.OrdinalIgnoreCase) &&
                                     pair.Value.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase)) &&
        snapshot.Ship?.ShipType?.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) != true &&
        snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// An under-armed Soyuz buys its fighters at a Class 0 port (Sol sold 43,171 in one visit, StarDock ~4,500) rather
    /// than at StarDock, which pirates camp (observed 2026-11-26: Hovar Smith, 70,000 fighters, sat at StarDock while
    /// the new 300-fighter Soyuz flew there to arm).
    /// </summary>
    private bool SoyuzArmsAtClassZero(GameSnapshot snapshot) =>
        snapshot.Ship?.ShipType?.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) == true &&
        snapshot.Ship?.Fighters is < InterdictorHuntMinimumFighters &&
        snapshot.SynchronizedCredits is >= ClassZeroMinimumCredits &&
        _team.ClassZeroPorts.Count > 0;

    // The corp's interdictor ship (the Soyuz Destroyer) is its hunter.
    private bool IsInterdictorHunter(GameSnapshot snapshot) =>
        snapshot.Ship?.ShipType is { } type &&
        type.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) &&
        !_shipTypesWithoutInterdictor.Contains(type) &&
        !GameplayRewardCalculator.IsEscapePod(snapshot);
    private readonly HashSet<string> _shipTypesWithoutInterdictor = new(StringComparer.OrdinalIgnoreCase);

    private async Task SwitchInterdictorAsync(string currentAgentId, GameSnapshot snapshot, bool on, CancellationToken cancellationToken)
    {
        if (gameScriptRunner is not IAutonomousCombatOperations combat ||
            snapshot.Ship?.ShipType is not { } shipType ||
            _shipTypesWithoutInterdictor.Contains(shipType) ||
            on == _interdictorOn)
        {
            return;
        }
        bool? state = await combat.SetInterdictorAsync(currentAgentId, on, cancellationToken).ConfigureAwait(false);
        _interdictorSetAt = DateTimeOffset.UtcNow;
        if (state is null)
        {
            _shipTypesWithoutInterdictor.Add(shipType);
            _interdictorOn = false;
            return;
        }
        _interdictorOn = state.Value;
        await JournalCombatAsync(currentAgentId, $"Interdictor Generator {(state.Value ? "ON: hunting" : "OFF: other work")} ({shipType}).",
            cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Alignment farm (Game X): the FedPolice refuse a commission until alignment is high (about 1,000). Creating a
    // planet is +10 alignment and +25 experience (observed), destroying one is -1. Members with credits to spare buy
    // Genesis torpedoes at StarDock and launch corporate planets in quiet sectors, keeping every one of them. The
    // home planet farm is left to its own routine.
    // ------------------------------------------------------------------------------------------------------------

    private const int AlignmentFarmTarget = CommissionMinimumAlignment;
    private const long AlignmentFarmMinimumCredits = 250_000;
    private const long AlignmentFarmReserveCredits = 170_000;
    private const long GenesisTorpedoCost = 40_000;
    private const int AlignmentFarmPlanetsPerSector = 3;
    private DateTimeOffset _alignmentFarmBlockedUntil;
    private DateTimeOffset _alignmentWorldTradeStopAt;
    private int _alignmentGenesisAboard;
    private DateTimeOffset _alignmentGenesisCountedAt;
    private int _alignmentPlanetSequence;
    private DateTimeOffset _alignmentTripAt;

    private async Task<AutonomousTestActionResult?> TryFarmAlignmentAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            currentSector is not { } sector ||
            starDockSector is not { } dock ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            snapshot.Alignment is not { } alignment ||
            // Past the commission line the farm continues for experience: each planet is +25, and the Enterprise needs
            // 4,096 (trading alone earned a commissioned member about 25 an hour).
            alignment >= AlignmentFarmTarget && snapshot.Experience is not < EnterpriseMinimumExperience ||
            DateTimeOffset.UtcNow < _alignmentFarmBlockedUntil)
        {
            return null;
        }

        // Rescues come first: a corp mate in a pod needs the credits this would spend on torpedoes.
        if (_team.Needs.Any(need => DateTimeOffset.UtcNow - need.Value.At < TimeSpan.FromMinutes(40) &&
                                    !_team.NeedAmounts.ContainsKey(need.Key) && // pods ask with no amount
                                    !string.Equals(need.Key, currentAgentId, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        PlanetCargoCounts cargo = planets.GetPlanetCargo(currentAgentId);
        if (cargo.ObservedAt is { } seenAt && seenAt > _alignmentGenesisCountedAt && cargo.GenesisTorpedoes is { } aboard)
        {
            _alignmentGenesisAboard = aboard;
            _alignmentGenesisCountedAt = seenAt;
        }

        bool atDock = sector == dock;
        bool wantsToBuy = atDock && _alignmentGenesisAboard == 0 && credits >= AlignmentFarmMinimumCredits;
        int planetsHere = _alignmentGenesisAboard > 0 && !atDock ? planets.GetPlanetsInCurrentSector(currentAgentId, sector).Count : 0;
        bool canLaunchHere =
            _alignmentGenesisAboard > 0 &&
            !atDock &&
            sector > 10 &&
            sector != _home?.HomeSector &&
            sector != _home?.GateSector &&
            !GetRouteAvoidSectors(sessionState).Contains(sector) &&
            planetsHere < AlignmentFarmPlanetsPerSector;
        // Go and buy torpedoes: with top-ups skipped below the commission line, nothing else brings an armed member
        // to StarDock any more (observed: 300k+ members farmed no planets for half an hour).
        if (!wantsToBuy && !canLaunchHere &&
            !atDock &&
            _alignmentGenesisAboard == 0 &&
            // Same line as growth funding (250k), so no member falls in a gap where neither applies (observed: 289k
            // idled an hour without torpedoes or funds).
            credits >= AlignmentFarmMinimumCredits &&
            sessionState.Travel is null &&
            DateTimeOffset.UtcNow >= _alignmentTripAt)
        {
            if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            _alignmentTripAt = DateTimeOffset.UtcNow.AddMinutes(20);
            return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                "StarDock", "Buy Genesis torpedoes to raise alignment by creating planets.", cancellationToken).ConfigureAwait(false);
        }
        if (!wantsToBuy && !canLaunchHere)
        {
            return null;
        }

        // Buying and launching need the Command prompt; World Trade is stopped for it, at most every 5 minutes.
        if (sessionState.WorldTradeModeStarted)
        {
            if (DateTimeOffset.UtcNow < _alignmentWorldTradeStopAt || gameScriptRunner is null)
            {
                return null;
            }
            _alignmentWorldTradeStopAt = DateTimeOffset.UtcNow.AddMinutes(5);
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        try
        {
            if (wantsToBuy)
            {
                int affordable = (int)Math.Clamp((credits - AlignmentFarmReserveCredits) / GenesisTorpedoCost, 1, 10);
                int bought = await planets.BuyStarDockHardwareAsync(currentAgentId, StarDockHardware.GenesisTorpedo, affordable, cancellationToken)
                    .ConfigureAwait(false);
                _alignmentGenesisAboard += bought;
                _alignmentGenesisCountedAt = DateTimeOffset.UtcNow;
                if (bought == 0)
                {
                    _alignmentFarmBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                }
                return RecordPlanetStep(currentAgentId, situation, "Genesis bought for alignment", "BuyStarDockHardware",
                    $"Bought {bought} Genesis torpedo(es) to raise alignment (now {alignment}) by creating planets.");
            }

            _alignmentPlanetSequence++;
            string name = $"Meridian {currentAgentId[^2..]}-{DateTimeOffset.UtcNow:HHmm}-{_alignmentPlanetSequence}";
            char? planetClass = await planets.LaunchGenesisTorpedoAsync(currentAgentId, name, corporate: true, cancellationToken)
                .ConfigureAwait(false);
            _alignmentGenesisAboard = Math.Max(0, _alignmentGenesisAboard - 1);
            _alignmentGenesisCountedAt = DateTimeOffset.UtcNow;
            string launched = $"Created corporate planet '{name}' (Class {planetClass?.ToString() ?? "?"}) in sector {sector} for alignment (was {alignment}).";
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "AlignmentFarm", launched), cancellationToken).ConfigureAwait(false);
            }
            return RecordPlanetStep(currentAgentId, situation, "Planet created for alignment", "LaunchGenesisTorpedo", launched);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _alignmentFarmBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            logger.LogWarning(exception, "Alignment farm step failed for agent {AgentId}.", currentAgentId);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Home port upgrades (the user's preferred alignment source): upgrading a port where the corp has planets earns
    // experience and alignment and grows the market for planet output. The home port's products are upgraded in
    // the order that serves the farm: what it buys of Organics and Equipment (planet output to sell), then Fuel Ore
    // (bought out for the planets), then the rest. Each pass spends a bounded budget and journals the reply, so the
    // per-unit reward is learned from the game text.
    // ------------------------------------------------------------------------------------------------------------

    private const long PortUpgradeMinimumCredits = 600_000;
    private const long PortUpgradeReserveCredits = 400_000;
    private const long PortUpgradeMaximumBudget = 300_000;
    private static readonly int[] PortUnitCost = [0, 300, 500, 1_000];
    private DateTimeOffset _portUpgradeBlockedUntil;
    private bool _bankProbed;
    private DateTimeOffset _enterpriseTripAt;

    // ------------------------------------------------------------------------------------------------------------
    // Personal savings (user guidance): every agent has its own Galactic Bank account at StarDock that only it can
    // use, so each keeps its account as full as it can; it is how a pod or a broke agent recovers on its own. Shared
    // corp money belongs on a defended citadel planet instead. Bank menu (observed): D deposit, E examine balance,
    // T transfer, W withdraw. The balance and any maximum are read from the game's replies and journaled.
    // ------------------------------------------------------------------------------------------------------------

    private const long BankWorkingCash = 350_000;
    private const long BankMinimumDeposit = 50_000;
    private const long SavingsWithdrawal = 150_000;
    private static readonly Regex BankNumber = new(@"(?<n>\d{1,3}(?:,\d{3})+|\d+)", RegexOptions.Compiled);
    private long? _bankBalance;
    private long? _bankMaximum = 500_000; // Game X: "you may not have more than 500,000 credits in your account".
    private DateTimeOffset _bankBlockedUntil;

    private static long? LastBankNumber(IEnumerable<string> lines, params string[] keywords) =>
        lines.Where(line => keywords.Any(keyword => line.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            .Select(line => BankNumber.Matches(line).Select(match => long.Parse(match.Groups["n"].Value.Replace(",", ""), CultureInfo.InvariantCulture)).ToArray())
            .Where(numbers => numbers.Length > 0)
            .Select(numbers => (long?)numbers.Max())
            .LastOrDefault();

    private async Task<long?> ReadBankBalanceAsync(string currentAgentId, IAutonomousPlanetOperations bank, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> examined = await bank.UseGalacticBankAsync(currentAgentId, "E", null, cancellationToken).ConfigureAwait(false);
        string[] after = examined.SkipWhile(line => !line.Contains("? E", StringComparison.OrdinalIgnoreCase)).Skip(1)
            .TakeWhile(line => !line.Contains("<Galactic Bank>", StringComparison.OrdinalIgnoreCase)).ToArray();
        _bankBalance = LastBankNumber(after, "balance", "account", "credits") ?? _bankBalance;
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "GalacticBank", "Balance: " + string.Join(" | ", after)), cancellationToken).ConfigureAwait(false);
        }
        return _bankBalance;
    }

    private async Task<AutonomousTestActionResult?> TryBankSavingsAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            starDockSector is not { } dock ||
            currentSector != dock ||
            sessionState.WorldTradeModeStarted ||
            gameScriptRunner is not IAutonomousPlanetOperations bank ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            credits < BankWorkingCash + BankMinimumDeposit ||
            DateTimeOffset.UtcNow < _bankBlockedUntil ||
            // Commissioned, experienced enough, but still in a Constellation: the money is for the Enterprise.
            snapshot.Alignment is >= CommissionMinimumAlignment &&
            snapshot.Experience is >= EnterpriseMinimumExperience &&
            snapshot.Ship?.ShipType?.Contains("Constellation", StringComparison.OrdinalIgnoreCase) == true)
        {
            return null;
        }

        _bankBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(20);
        try
        {
            long deposit = credits - BankWorkingCash;
            if (_bankMaximum is { } maximum && _bankBalance is { } balance)
            {
                deposit = Math.Min(deposit, Math.Max(0, maximum - balance));
            }
            if (deposit < BankMinimumDeposit)
            {
                return null;
            }
            IReadOnlyList<string> deposited = await bank.UseGalacticBankAsync(currentAgentId, "D", deposit, cancellationToken)
                .ConfigureAwait(false);
            string[] reply = deposited.SkipWhile(line => !line.Contains("? D", StringComparison.OrdinalIgnoreCase)).ToArray();
            // A deposit question that names a limit ("max", "up to") teaches the account maximum.
            if (LastBankNumber(reply, "max", "up to", "limit") is { } limit && limit > 0)
            {
                _bankMaximum = limit + (_bankBalance ?? 0);
            }
            long? balanceNow = await ReadBankBalanceAsync(currentAgentId, bank, cancellationToken).ConfigureAwait(false);
            // Report what the bank took ("0 credits have been deposited in your account." when it is full), not what
            // was asked for (observed: "Deposited 9,650,000" journaled for a full account that took nothing).
            long accepted = LastBankNumber(reply, "have been deposited") ?? deposit;
            string summary = (accepted == 0
                    ? $"Bank account full: deposited nothing of {credits:N0} credits"
                    : $"Deposited {accepted:N0} of {credits:N0} credits (keeping {BankWorkingCash:N0})") +
                $"; balance now {balanceNow?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}: " +
                string.Join(" | ", reply.TakeLast(6));
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "GalacticBank", summary), cancellationToken).ConfigureAwait(false);
            }
            RecordPlanetStep(currentAgentId, situation, "Savings deposited", "BankDeposit", summary);
            return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _bankBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(60);
            logger.LogWarning(exception, "Bank deposit failed for agent {AgentId}.", currentAgentId);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    /// <summary>
    /// After a bank deposit or withdrawal the snapshot's credits are stale; the next routine must not plan with them
    /// (observed: 278k banked, then a top-up budgeted from the old 628k spent the ship down to 49 credits and the
    /// agent withdrew its savings straight back).
    /// </summary>
    private async Task<AutonomousTestActionResult> RefreshAfterBankAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        CancellationToken cancellationToken)
    {
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.RequestShipInformation),
            cancellationToken).ConfigureAwait(false);
        sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
        return AutonomousTestActionResult.StatusRefreshSent;
    }

    private async Task<AutonomousTestActionResult?> TryWithdrawSavingsAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        long credits,
        CancellationToken cancellationToken,
        long wanted = SavingsWithdrawal,
        string purpose = "to recover")
    {
        if (!allowGameActions ||
            gameScriptRunner is not IAutonomousPlanetOperations bank ||
            DateTimeOffset.UtcNow < _bankWithdrawBlockedUntil)
        {
            return null;
        }

        _bankWithdrawBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
        try
        {
            long? balance = await ReadBankBalanceAsync(currentAgentId, bank, cancellationToken).ConfigureAwait(false);
            if (balance is not > 0)
            {
                return null; // Nothing saved: the corp rescue takes over.
            }
            long amount = Math.Min(balance.Value, wanted);
            IReadOnlyList<string> withdrawn = await bank.UseGalacticBankAsync(currentAgentId, "W", amount, cancellationToken)
                .ConfigureAwait(false);
            _bankBalance = balance - amount;
            string summary = $"Withdrew {amount:N0} of {balance:N0} saved credits {purpose} (had {credits:N0}): " +
                string.Join(" | ", withdrawn.SkipWhile(line => !line.Contains("? W", StringComparison.OrdinalIgnoreCase)).TakeLast(5));
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "GalacticBank", summary), cancellationToken).ConfigureAwait(false);
            }
            RecordPlanetStep(currentAgentId, situation, "Savings withdrawn", "BankWithdraw", summary);
            return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Bank withdrawal failed for agent {AgentId}.", currentAgentId);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private DateTimeOffset _bankWithdrawBlockedUntil;
    private readonly HashSet<(int Sector, int Product)> _portProductsMaxed = [];

    // ------------------------------------------------------------------------------------------------------------
    // Home citadel (user guidance, 2026-11-25): citadels on the home planets and their upgrades unlock planetary
    // trade and planetary TransWarp (and, in TW2002, an Interdictor at the top level). The corp leader goes home
    // every 90 minutes, lands on the Class M farm and builds or upgrades its citadel; the game's replies are
    // journaled verbatim so its costs and prompts are learned.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly string[] CitadelPlanetNames = ["Farm 2", "Farm 3", "Farm 5"];
    private DateTimeOffset _nextCitadelWorkAt;

    private async Task<AutonomousTestActionResult?> TryWorkHomeCitadelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        // The Soyuz cannot land on planets (user, 2026-11-26); planet work is done by ships that can.
        if (_flyingInterdictorHunter)
        {
            return null;
        }
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            !string.Equals(_team.Leader, currentAgentId, StringComparison.OrdinalIgnoreCase) ||
            currentSector is not { } sector ||
            DateTimeOffset.UtcNow < _nextCitadelWorkAt ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            snapshot.Ship?.Fighters is < 10_000 ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        // The team's home comes from an old bus message that a restart may not replay; the saved home is the same.
        int? resolvedHome = _team.HomeSector;
        if (resolvedHome is null &&
            await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false) is { HomeSector: > 0 } ownHome)
        {
            resolvedHome = ownHome.HomeSector;
        }
        if (resolvedHome is not { } home)
        {
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sector != home)
        {
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home,
                    "home", "Build or upgrade the home planet's citadel.", cancellationToken).ConfigureAwait(false)
                : null;
        }

        _nextCitadelWorkAt = DateTimeOffset.UtcNow.AddMinutes(90);
        var log = new List<string>();
        foreach (string planetName in CitadelPlanetNames)
        {
            try
            {
                PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
                IReadOnlyList<string> reply = await planets.BuildOrUpgradeCitadelAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                string text = $"Planet #{report.PlanetNumber} '{report.Name}' (Class {report.ClassLetter}): " + string.Join(" | ", reply.TakeLast(25));
                log.Add(text);
                // The game lists what is missing ("You need 300 units of Fuel Ore to build a citadel."): ferry it from
                // the home farm that makes it (Farm 3 Fuel Ore, Farm 5 Organics) to this planet.
                foreach (string line in reply)
                {
                    Match missing = CitadelMissingProductLine.Match(line);
                    if (!missing.Success ||
                        !int.TryParse(missing.Groups["n"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int needed))
                    {
                        continue;
                    }
                    PlanetProduct product = missing.Groups["product"].Value.StartsWith("Fuel", StringComparison.OrdinalIgnoreCase)
                        ? PlanetProduct.FuelOre
                        : missing.Groups["product"].Value.StartsWith("Org", StringComparison.OrdinalIgnoreCase)
                            ? PlanetProduct.Organics
                            : PlanetProduct.Equipment;
                    string? source = product switch
                    {
                        PlanetProduct.FuelOre => "Farm 3",
                        PlanetProduct.Organics => "Farm 5",
                        _ => null
                    };
                    if (source is null || string.Equals(source, planetName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    log.Add(await FerryPlanetProductAsync(planets, currentAgentId, product, needed, source, planetName,
                        cancellationToken).ConfigureAwait(false));
                }
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId,
                        new AgentJournalEntry(DateTimeOffset.UtcNow, "Citadel", text.Length <= 3000 ? text : text[..3000]),
                        cancellationToken).ConfigureAwait(false);
                }
                // One planet per visit while the costs are being learned; the Class M farm comes first.
                break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Citadel work on {Planet} failed for agent {AgentId}.", planetName, currentAgentId);
                log.Add($"{planetName}: {exception.Message}");
                try
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                {
                    logger.LogWarning(leaveException, "Could not leave the planet after citadel work for agent {AgentId}.", currentAgentId);
                }
            }
        }
        string summary = string.Join(" || ", log);
        await PostTeamAsync(currentAgentId, "citadel", summary.Length <= 400 ? summary : summary[..400], cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Worked the home citadel", "Citadel",
            summary.Length <= 300 ? summary : summary[..300]);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Home fighters (user guidance: farm planets are for building fighters). StarDock sells only a few thousand
    // fighters per visit (observed 2026-11-25: three re-arms left a member at 250 fighters with 348k credits), so an
    // under-armed Enterprise flies home and takes what the farms have built, leaving a defence on each planet.
    // ------------------------------------------------------------------------------------------------------------

    private const int HomeFighterCollectBelow = 45_000;
    private const int PlanetFighterReserve = 2_000;
    private const int BareHullFighters = 2_000;
    private const int BarePlanetFighterReserve = 200;
    private DateTimeOffset _nextFighterCollectAt;

    // ------------------------------------------------------------------------------------------------------------
    // Citadel treasury (user guidance: spare cash earns interest in a citadel's treasury, which must be well
    // defended). A member holding far more than it needs flies home, brings the citadel planet's defence up to
    // 10,000 fighters from its own (keeping 45,000 aboard), and deposits everything above a 10M working reserve
    // (enough for ten 1M arms gifts to corp mates).
    // ------------------------------------------------------------------------------------------------------------

    private const long TreasuryDepositAbove = 20_000_000;
    private const long TreasuryWorkingReserve = 10_000_000;
    private const int TreasuryPlanetDefence = 10_000;
    private const int TreasuryShipKeepsFighters = 45_000;
    private const string TreasuryPlanetName = "Farm 2";
    private DateTimeOffset _nextTreasuryDepositAt;

    private async Task<AutonomousTestActionResult?> TryBankInCitadelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        // The Soyuz cannot land on planets (user, 2026-11-26); planet work is done by ships that can.
        if (_flyingInterdictorHunter)
        {
            return null;
        }
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            DateTimeOffset.UtcNow < _nextTreasuryDepositAt ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            credits < TreasuryDepositAbove ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        int? resolvedHome = _team.HomeSector;
        if (resolvedHome is null &&
            await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false) is { HomeSector: > 0 } ownHome)
        {
            resolvedHome = ownHome.HomeSector;
        }
        if (resolvedHome is not { } home)
        {
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sector != home)
        {
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home,
                    "home", "Deposit spare credits in the home citadel's treasury.", cancellationToken).ConfigureAwait(false)
                : null;
        }

        _nextTreasuryDepositAt = DateTimeOffset.UtcNow.AddHours(2);
        long deposit = credits - TreasuryWorkingReserve;
        int shipFighters = snapshot.Ship?.Fighters ?? 0;
        string detail;
        bool landed = false;
        try
        {
            await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
            landed = true;
            int left = await planets.LeavePlanetFightersAsync(currentAgentId, TreasuryPlanetDefence,
                Math.Max(0, shipFighters - TreasuryShipKeepsFighters), cancellationToken).ConfigureAwait(false);
            if (left < 0)
            {
                // User rule: the treasury must be well defended; no deposit into an undefended citadel.
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                landed = false;
                _nextTreasuryDepositAt = DateTimeOffset.UtcNow.AddMinutes(45);
                detail = $"Did not deposit: {TreasuryPlanetName} could not be brought to {TreasuryPlanetDefence:N0} fighters.";
            }
            else
            {
                IReadOnlyList<string> reply = await planets.DepositCitadelTreasuryAsync(currentAgentId, deposit, cancellationToken)
                    .ConfigureAwait(false);
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                landed = false;
                detail = $"Left {left:N0} fighters on {TreasuryPlanetName} and deposited {deposit:N0} credits: " +
                    string.Join(" | ", reply.TakeLast(6));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Citadel treasury deposit failed for agent {AgentId}.", currentAgentId);
            detail = $"Treasury deposit failed: {exception.Message}";
            if (landed)
            {
                try
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                {
                    logger.LogWarning(leaveException, "Could not leave the planet after the treasury visit for agent {AgentId}.", currentAgentId);
                }
            }
        }
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Treasury", detail.Length <= 3000 ? detail : detail[..3000]),
                cancellationToken).ConfigureAwait(false);
        }
        await PostTeamAsync(currentAgentId, "treasury", detail.Length <= 400 ? detail : detail[..400], cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Banked spare credits in the citadel", "Treasury",
            detail.Length <= 300 ? detail : detail[..300]);
    }

    private async Task<AutonomousTestActionResult?> TryCollectHomeFightersAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        // The Soyuz cannot land on planets (user, 2026-11-26); planet work is done by ships that can.
        if (_flyingInterdictorHunter)
        {
            return null;
        }
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            DateTimeOffset.UtcNow < _nextFighterCollectAt ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            // A ship with no scanner cannot cross unexplored sectors (observed: a scanner-less shuttle retried a blocked
            // move home twice a second); it upgrades its ship first.
            !(snapshot.HoloScannerInstalled == true || snapshot.DensityScannerInstalled == true) ||
            snapshot.Ship?.Fighters is not { } fighters ||
            // An under-armed Enterprise, or any nearly bare hull (observed: a 250-fighter ship fled every alien for an
            // hour because StarDock had no fighters left to sell).
            !(fighters < BareHullFighters ||
              snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
              fighters < HomeFighterCollectBelow) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        // Only the leader reliably has the team's home after a restart (it comes from an old bus message); every member
        // has the same home saved in its own configuration (observed: 03 waited at StarDock instead of collecting).
        int? resolvedHome = _team.HomeSector;
        if (resolvedHome is null &&
            await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false) is { HomeSector: > 0 } ownHome)
        {
            resolvedHome = ownHome.HomeSector;
        }
        if (resolvedHome is not { } home)
        {
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sector != home)
        {
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home,
                    "home", "Collect the fighters the home farms have built.", cancellationToken).ConfigureAwait(false)
                : null;
        }

        _nextFighterCollectAt = DateTimeOffset.UtcNow.AddMinutes(60);
        int total = 0;
        var notes = new List<string>();
        foreach (string planetName in CitadelPlanetNames)
        {
            bool landed = false;
            try
            {
                await planets.LandOnPlanetAsync(currentAgentId, planetName, cancellationToken).ConfigureAwait(false);
                landed = true;
                // The treasury planet keeps its full guard: collecting must never strip the citadel's defence.
                int reserve = string.Equals(planetName, TreasuryPlanetName, StringComparison.OrdinalIgnoreCase)
                    ? TreasuryPlanetDefence
                    : fighters < BareHullFighters ? BarePlanetFighterReserve : PlanetFighterReserve;
                // An armed ship leaves the home-defense build-up alone; only a bare hull may dip into it.
                if (fighters >= BareHullFighters)
                {
                    reserve = Math.Max(reserve,
                        DefenseTargets(CorpCreditsEstimate(situation.Snapshot?.SynchronizedCredits ?? 0), CitadelPlanetNames.Length).PerPlanet);
                }
                int taken = await planets.TakePlanetFightersAsync(currentAgentId, reserve, cancellationToken)
                    .ConfigureAwait(false);
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                landed = false;
                total += taken;
                notes.Add($"{planetName} {taken:N0}");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Taking fighters from {Planet} failed for agent {AgentId}.", planetName, currentAgentId);
                notes.Add($"{planetName} failed: {exception.Message}");
                if (landed)
                {
                    try
                    {
                        await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                    {
                        logger.LogWarning(leaveException, "Could not leave the planet after taking fighters for agent {AgentId}.", currentAgentId);
                    }
                }
            }
        }
        return RecordPlanetStep(currentAgentId, situation, "Collected fighters from the home farms", "PlanetFighters",
            $"Took {total:N0} fighters (had {fighters:N0}): " + string.Join("; ", notes));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Class 0 ports (user guidance 2026-11-25): Sol, Rylos and Alpha Centauri sell fighters, shields and holds too, so
    // an under-armed ship is not limited to StarDock's few thousand fighters per visit. Members share every Class 0
    // port they see; one that is short on fighters while StarDock is on cooldown re-arms at one it has not used lately.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly Regex ClassZeroPortLine = new(@"^\s*Ports\s*:\s*(?<name>[^,]+),\s*Class 0\b", RegexOptions.Compiled);
    private readonly Dictionary<int, DateTimeOffset> _classZeroVisitedAt = [];
    private static readonly TimeSpan ClassZeroRevisitAfter = TimeSpan.FromMinutes(45);
    private const long ClassZeroMinimumCredits = 400_000;

    private async Task ShareClassZeroPortsAsync(string currentAgentId, GameSituationReport situation, CancellationToken cancellationToken)
    {
        // Ports this member's map already knows (user: the member that found Rylos and Alpha should share them).
        if (gameWorldProvider is not null)
        {
            foreach ((int knownSector, string knownName) in await gameWorldProvider.GetClassZeroPortsAsync(cancellationToken)
                         .ConfigureAwait(false))
            {
                if (_team.ClassZeroPorts.TryAdd(knownSector, knownName))
                {
                    await PostTeamAsync(currentAgentId, "class0",
                        string.Create(CultureInfo.InvariantCulture, $"{knownSector}|{knownName}"), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        int? displayedSector = null;
        foreach (ObservedGameText line in situation.RecentServerText)
        {
            if (SectorHeaderLine.Match(line.Text) is { Success: true } header &&
                int.TryParse(header.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int headerSector))
            {
                displayedSector = headerSector;
                continue;
            }
            if (displayedSector is { } portSector &&
                ClassZeroPortLine.Match(line.Text) is { Success: true } port &&
                !_team.ClassZeroPorts.ContainsKey(portSector))
            {
                string name = port.Groups["name"].Value.Trim();
                _team.ClassZeroPorts[portSector] = name;
                await PostTeamAsync(currentAgentId, "class0",
                    string.Create(CultureInfo.InvariantCulture, $"{portSector}|{name}"), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<AutonomousTestActionResult?> TryRearmAtClassZeroPortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            // Only while StarDock is on its re-arm cooldown, i.e. right after StarDock sold what it had; an under-armed
            // Soyuz comes here first (see SoyuzArmsAtClassZero).
            DateTimeOffset.UtcNow >= _outfitBlockedUntil &&
            !(situation.Snapshot is { } soyuzSnapshot && (SoyuzArmsAtClassZero(soyuzSnapshot) || DefenseArmsAtClassZero(soyuzSnapshot))) ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            credits < ClassZeroMinimumCredits ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            snapshot.Ship?.ShipType is not { } shipType ||
            snapshot.Ship?.Fighters is not { } fighters ||
            gameScriptRunner is not IAutonomousPlanetOperations shipyard ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        int maximumFighters = shipType.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) ? 130_000
            : shipType.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ? 55_000
            : 0;
        if (maximumFighters == 0 || fighters >= maximumFighters - 2_000)
        {
            return null;
        }
        int? portSector = _team.ClassZeroPorts.Keys
            .Where(candidate => !_classZeroVisitedAt.TryGetValue(candidate, out DateTimeOffset visited) ||
                                DateTimeOffset.UtcNow - visited >= ClassZeroRevisitAfter)
            .OrderBy(candidate => candidate == sector ? 0 : 1)
            // Sol (sector 1) protects a good player even as a veteran: arm there first.
            .ThenBy(candidate => FedSpaceProtects(snapshot, candidate) ? 0 : 1)
            .Select(candidate => (int?)candidate)
            .FirstOrDefault();
        if (portSector is not { } target)
        {
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sector != target)
        {
            bool soyuzArming = SoyuzArmsAtClassZero(snapshot);
            if (soyuzArming && sessionState.Travel is { } otherTrip && otherTrip.Destination.Sector != target)
            {
                sessionState.Travel = null; // An unarmed Soyuz's other trips wait until it has fighters.
            }
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, target,
                    _team.ClassZeroPorts[target],
                    soyuzArming ? "Arm the new Soyuz at a Class 0 port before any StarDock visit." : "Re-arm at a Class 0 port: StarDock is out of fighters.",
                    cancellationToken).ConfigureAwait(false)
                : null;
        }

        _classZeroVisitedAt[target] = DateTimeOffset.UtcNow;
        long budget = Math.Max(1, credits - OutfitRichReserve);
        IReadOnlyList<string> armed = await shipyard
            .BuyStarDockDefensesAsync(currentAgentId, budget, cancellationToken, includeHolds: false, classZeroPort: true)
            .ConfigureAwait(false);
        string text = $"Re-armed at Class 0 port {_team.ClassZeroPorts[target]} (sector {target}, budget {budget:N0}, had {fighters:N0} fighters): " +
                      string.Join(" | ", armed.Where(line => line.Contains("fighters", StringComparison.OrdinalIgnoreCase) ||
                                                             line.Contains("You have", StringComparison.OrdinalIgnoreCase)).TakeLast(4));
        await SaveShipUpgradeAsync(currentAgentId, cancellationToken, text).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Re-armed at a Class 0 port", "BuyDefenses", text);
    }

    /// <summary>
    /// The home-defense loop of an assigned ops or earner member (user, 2026-11-26: the CEO "can transwarp to fedspace
    /// so it can also convert cash reserves into fighters and shields"): an Enterprise below the unload threshold with
    /// cash to spend buys at a Class 0 port (Sol first: it protects a good veteran) instead of the pirate-camped StarDock.
    /// </summary>
    private bool DefenseArmsAtClassZero(GameSnapshot snapshot) =>
        _myRole is RoleOps or RoleEarner &&
        snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
        snapshot.Ship?.Fighters is < DefenseUnloadFighters &&
        snapshot.SynchronizedCredits is >= DefenseCashFloor &&
        _defenseStage == "None";

    private static readonly Regex CitadelMissingProductLine = new(
        @"You need (?<n>[\d,]+) units of (?<product>Fuel Ore|Organics|Equipment)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // From the Command prompt in the home sector: take product from the farm that makes it and leave it on the target
    // planet, one hold load per trip (a few trips at most); ends at the Command prompt.
    private async Task<string> FerryPlanetProductAsync(
        IAutonomousPlanetOperations planets,
        string agentId,
        PlanetProduct product,
        int needed,
        string sourcePlanet,
        string targetPlanet,
        CancellationToken cancellationToken)
    {
        int delivered = 0;
        string note = string.Empty;
        for (int trip = 0; trip < 4 && delivered < needed; trip++)
        {
            bool landed = false;
            try
            {
                await planets.LandOnPlanetAsync(agentId, sourcePlanet, cancellationToken).ConfigureAwait(false);
                landed = true;
                int taken = await planets.MovePlanetProductAsync(agentId, product, take: true, needed - delivered,
                    cancellationToken).ConfigureAwait(false);
                await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
                landed = false;
                if (taken <= 0)
                {
                    note = $" ({sourcePlanet} offered none: empty planet or full holds)";
                    break;
                }
                await planets.LandOnPlanetAsync(agentId, targetPlanet, cancellationToken).ConfigureAwait(false);
                landed = true;
                int left = await planets.MovePlanetProductAsync(agentId, product, take: false, taken,
                    cancellationToken).ConfigureAwait(false);
                await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
                landed = false;
                delivered += left;
                if (left <= 0)
                {
                    note = $" ({targetPlanet} accepted none)";
                    break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Ferrying {Product} to {Planet} failed for agent {AgentId}.", product, targetPlanet, agentId);
                note = $" (failed: {exception.Message})";
                if (landed)
                {
                    try
                    {
                        await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                    {
                        logger.LogWarning(leaveException, "Could not leave the planet after ferrying for agent {AgentId}.", agentId);
                    }
                }
                break;
            }
        }
        string summary = $"Ferried {delivered:N0}/{needed:N0} {product} from {sourcePlanet} to {targetPlanet}{note}";
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(agentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Citadel", summary), cancellationToken).ConfigureAwait(false);
        }
        return summary;
    }

    private async Task<AutonomousTestActionResult?> TryUpgradeHomePortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            _home is not { HomeSector: > 0 } home ||
            currentSector is not { } portSector ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            credits < PortUpgradeMinimumCredits ||
            DateTimeOffset.UtcNow < _portUpgradeBlockedUntil ||
            // Not before the corp bus has been read: it lists the products mates already found maxed (observed
            // 2026-11-26: two members re-probed a maxed port within a minute of a restart).
            !_team.CaughtUp ||
            // The capture pilot without its Soyuz saves for the hull first (observed 2026-11-26: 300k of its 1.06M
            // went into a port upgrade while it needed 3M for the Soyuz).
            IsSavingForSoyuz(snapshot) && credits < PortUpgradeMinimumCredits + SoyuzPilotMinimumCredits)
        {
            return null;
        }

        int? portClass = await gameWorldProvider.GetPortClassAsync(portSector, cancellationToken).ConfigureAwait(false);
        if (portSector != home.HomeSector)
        {
            // Inside the home bubble (within 3 hops of home, not through the gate), SBB, SxB (SSB) and BBB ports are
            // worth building up too (user guidance: SBB first).
            if (portClass is not (3 or 4 or 8) || portSector == home.GateSector)
            {
                return null;
            }
            IReadOnlyList<int> toHome = await gameWorldProvider.GetRouteAvoidingAsync(
                portSector, home.HomeSector, new HashSet<int>(), cancellationToken).ConfigureAwait(false);
            if (toHome.Count is < 2 or > 4 || toHome.Contains(home.GateSector))
            {
                return null;
            }
        }
        string pattern = portClass switch
        {
            1 => "BBS", 2 => "BSB", 3 => "SBB", 4 => "SSB", 5 => "SBS", 6 => "BSS", 7 => "SSS", 8 => "BBB", _ => "???"
        };
        // 1 Fuel Ore, 2 Organics, 3 Equipment: bought Organics/Equipment first, then sold Fuel Ore, then the rest.
        int[] order = new[] { 2, 3, 1 }.Where(product => pattern[product - 1] == 'B')
            .Concat(pattern[0] == 'S' ? [1] : [])
            .Concat([1, 2, 3])
            .Distinct()
            .Where(product => !_portProductsMaxed.Contains((portSector, product)))
            .ToArray();
        if (order.Length == 0)
        {
            return null;
        }

        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        int product = order[0];
        long budget = Math.Min(PortUpgradeMaximumBudget, credits - PortUpgradeReserveCredits);
        int units = (int)Math.Max(1, budget / PortUnitCost[product]);
        _portUpgradeBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(20);
        try
        {
            PortUpgradeResult upgrade = await planets.UpgradePortAsync(currentAgentId, product, units, cancellationToken)
                .ConfigureAwait(false);
            if (upgrade.NoPort)
            {
                _portUpgradeBlockedUntil = DateTimeOffset.UtcNow.AddHours(6);
            }
            else if (upgrade.MaximumUnits is 0 || upgrade.UnitsInvested >= upgrade.MaximumUnits)
            {
                _portProductsMaxed.Add((portSector, product));
            }
            string productName = product switch { 1 => "Fuel Ore", 2 => "Organics", _ => "Equipment" };
            string summary =
                $"Port in sector {portSector} ({pattern}) {productName}: invested {upgrade.UnitsInvested} of max {upgrade.MaximumUnits?.ToString(CultureInfo.InvariantCulture) ?? "?"} units " +
                $"(about {upgrade.UnitsInvested * (long)PortUnitCost[product]:N0} credits) at alignment {snapshot.Alignment}: " +
                string.Join(" | ", upgrade.Lines.Where(line =>
                    line.Contains("receive", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("alignment", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("upgraded", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("construction", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("credits", StringComparison.OrdinalIgnoreCase)).TakeLast(5));
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "PortUpgrade", summary), cancellationToken).ConfigureAwait(false);
            }
            bool productMaxed = _portProductsMaxed.Contains((portSector, product));
            await PostTeamAsync(currentAgentId, "port",
                    $"{portSector}|{pattern}|{productName}|{upgrade.UnitsInvested}" + (productMaxed ? "|maxed" : string.Empty), cancellationToken)
                .ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Home port upgraded", "UpgradePort", summary);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _portUpgradeBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            logger.LogWarning(exception, "Home port upgrade failed for agent {AgentId}.", currentAgentId);
            await JournalCombatAsync(currentAgentId, $"Home port upgrade failed: {exception.Message}", cancellationToken)
                .ConfigureAwait(false);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Proactive hunting (goal: capture alien ships). A strong ship (20,000+ fighters, 1,000+ shields) flies to an
    // alien a corp mate reported in the last 10 minutes ("threat" posts carry the sector and fighter count) when it
    // can beat it at the hunt margin; on arrival the normal hunt/fight-back engages with capture-sized waves.
    // ------------------------------------------------------------------------------------------------------------

    private readonly Dictionary<int, DateTimeOffset> _huntedSectors = [];

    private async Task<AutonomousTestActionResult?> TryHuntReportedThreatAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        GameSnapshot snapshot,
        int ours,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            ours < 20_000 ||
            snapshot.Shields is < 1_000 ||
            sessionState.Travel is not null)
        {
            return null;
        }

        var quarry = _team.Threats
            .Where(threat => DateTimeOffset.UtcNow - threat.Value.At < TimeSpan.FromMinutes(10) &&
                             threat.Key != sector &&
                             threat.Key > 10 &&
                             threat.Key != _lastKnownStarDockSector && // FedSpace: no hunting there (user, 2026-11-26)
                             !_team.AvoidSectors.Contains(threat.Key) &&
                             !(_huntedSectors.TryGetValue(threat.Key, out DateTimeOffset huntedAt) &&
                               DateTimeOffset.UtcNow - huntedAt < TimeSpan.FromMinutes(15)) &&
                             ours >= (int)Math.Ceiling(threat.Value.Fighters * _learnedLossPerKill * 1.3) + CombatFighterReserve)
            .OrderByDescending(threat => threat.Value.At)
            .Select(threat => (Sector: threat.Key, threat.Value.Fighters, threat.Value.Text))
            .FirstOrDefault();
        if (quarry.Sector == 0)
        {
            return null;
        }

        _huntedSectors[quarry.Sector] = DateTimeOffset.UtcNow;
        _combatSectors.TryRemove(quarry.Sector, out _); // the report shunned it for everyone; the hunter goes in
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        statusStore?.SetActivity(currentAgentId,
            $"Hunting a reported alien in sector {quarry.Sector} ({quarry.Fighters:N0} fighters): {quarry.Text}", situation);
        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, quarry.Sector,
            "hunt", $"Hunt the alien a corp mate reported: {quarry.Text}", cancellationToken).ConfigureAwait(false);
    }

    private async Task JournalCombatAsync(string currentAgentId, string message, CancellationToken cancellationToken)
    {
        if (agentStore is null)
        {
            return;
        }

        try
        {
            await agentStore.AppendJournalEntryAsync(
                currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Combat", message),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not journal a combat outcome for agent {AgentId}.", currentAgentId);
        }
    }

    private async Task DeclineWarpConfirmationAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        string reason,
        CancellationToken cancellationToken)
    {
        if (sessionState.PendingMovementTarget is { } declinedTarget)
        {
            // The server only asks this for sectors on the player's avoid list (or with no known route); remember it
            // so routes and move candidates go around it. An active travel plan replans on the next prompt.
            _serverAvoidedSectors[declinedTarget] = 0;
            reason += $" Sector {declinedTarget} is now avoided.";
        }
        else if (sessionState.Travel is { } travel)
        {
            sessionState.Travel = null;
            sessionState.TravelBlockedUntil[travel.Destination.Sector] = DateTimeOffset.UtcNow + TravelBlockDuration;
        }
        sessionState.PendingMovementTarget = null;
        sessionState.PendingMovementOrigin = null;
        sessionState.PendingMovementSentAt = null;
        sessionState.PendingMoveDecision = null;
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.DeclineWarpConfirmation),
            cancellationToken).ConfigureAwait(false);
        statusStore?.SetActivity(currentAgentId, reason);
        logger.LogInformation("Agent {AgentId}: {Reason}", currentAgentId, reason);
    }

    /// <summary>
    /// True while the last refurb found nothing worth buying with the budget (its cooldown is active). Credits above
    /// the refurb threshold are then free for World Trade instead of being held for a refurb that cannot use them.
    /// </summary>
    // Game X Enterprise maxima are 55,000 fighters and 2,500 shields; a few lost to debris (2,480 shields) sent a 5M
    // Enterprise touring refurb ports for 20 shields after every restart. Near the top, keep trading; the StarDock
    // outfit routine still tops it up when it docks.
    private static bool IsNearlyMaxedForRefurb(GameSnapshot? snapshot) =>
        // Shields may be absent from World Trade's partial snapshots (only an observed low value counts against it).
        snapshot?.Ship?.Fighters is >= 50_000 && snapshot.Shields is not < 2_000;

    private bool IsRefurbBudgetIdle(AutonomousTestSessionState sessionState) =>
        sessionState.RefurbRoutineCompletedAt is { } completedAt &&
        DateTimeOffset.UtcNow - completedAt < RefurbRoutineCooldown &&
        !IsPlanetWorkPending();

    // ------------------------------------------------------------------------------------------------------------
    // Planet routine: farm Genesis planets until one of each target class fills the Fuel Ore, Organics, and
    // Equipment roles, then ferry Terra colonists to them in batches. Every step is a fixed, verified game dialog;
    // no Pilot call is spent. Roles and targets live in the agent configuration so restarts resume the same farm.
    // ------------------------------------------------------------------------------------------------------------

    private const int TerraSectorNumber = 1;
    private const int PlanetFerriesPerBatch = 4;
    private const int MinimumColonistHolds = 20;
    private const int MaximumTransWarpFuelHolds = 30;
    // User guidance (2026-11-25): the farms were left at ~500 thousand colonists, far below what they can hold, so
    // product and fighter output stayed small. Fill each to 3 million (production and fighters scale with colonists).
    // Now only a safety cap: each farm is filled until its daily output stops rising (overpopulation lowers it), which
    // RoleSaturated records; planet fighter production has to outpace StarDock's few thousand per visit (user, 2026-11-25).
    private const long PlanetColonistTargetThousands = 20_000;
    private const long PlanetWorkMinimumCredits = AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits;
    private static readonly TimeSpan PlanetColonizeBreak = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan PlanetFailureBackoff = TimeSpan.FromMinutes(15);
    private static readonly PlanetProduct[] PlanetRoles = [PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment];
    private static readonly System.Text.RegularExpressions.Regex QuickStatsGenesis = new(@"GTorp\s+(?<n>\d+)");
    private static readonly System.Text.RegularExpressions.Regex QuickStatsDetonators = new(@"AtmDt\s+(?<n>\d+)");
    private static readonly System.Text.RegularExpressions.Regex QuickStatsColonists = new(@"Col\s+(?<n>[\d,]+)");

    private sealed class PlanetFarmState
    {
        public bool Loaded { get; set; }
        public int? GenesisAboard { get; set; }
        public int? DetonatorsAboard { get; set; }
        public int ColonistsAboard { get; set; }
        public string? PendingInspection { get; set; }
        public int NameSequence { get; set; }
        public Dictionary<PlanetProduct, string> Roles { get; } = [];
        public Dictionary<PlanetProduct, long> RoleColonists { get; } = [];
        // User guidance (2026-11-25): colonise only to the most productive level; past it overpopulation lowers output.
        // The last landing's (colonists, daily product) per farm, and the farms whose output stopped rising.
        public Dictionary<PlanetProduct, (long Colonists, long Daily)> RoleLastOutput { get; } = [];
        public HashSet<PlanetProduct> RoleSaturated { get; } = [];
        public Dictionary<PlanetProduct, char> Targets { get; } = new()
        {
            [PlanetProduct.FuelOre] = 'L',
            [PlanetProduct.Organics] = 'O',
            [PlanetProduct.Equipment] = 'M'
        };
        public int FerriesInBatch { get; set; }
        public DateTimeOffset ColonizeBreakUntil { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }
        public int Failures { get; set; }
        public bool WantsEmptyHolds { get; set; }
        public HashSet<string> Spares { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset LocalCountsUpdatedAt { get; set; } = DateTimeOffset.MinValue;
        public bool DepartureNavHazardCleared { get; set; }
        public int? HoldClearTriedSector { get; set; }

        // Best (lowest) colonists-per-unit seen for each product: Volcanic H 1 Fuel Ore, Oceanic O 2 Organics,
        // Earth M 13 Equipment as observed on this server. Updated from every inspection and saved.
        public Dictionary<PlanetProduct, int> BestPerUnit { get; } = new()
        {
            [PlanetProduct.FuelOre] = 1,
            [PlanetProduct.Organics] = 2,
            [PlanetProduct.Equipment] = 13
        };

        public bool CreationPending => PlanetRoles.Any(role => !Roles.ContainsKey(role));

        public bool ColonizePending =>
            Roles.Keys.Any(role => !RoleSaturated.Contains(role) &&
                                   RoleColonists.GetValueOrDefault(role) < PlanetColonistTargetThousands) &&
            DateTimeOffset.UtcNow >= ColonizeBreakUntil;
    }

    private readonly PlanetFarmState _planetFarm = new();
    private DateTimeOffset _planetWorldTradeStopAt;
    private bool _policeHqProbed;
    private int _loginFailureCount;
    private const int MaximumLoginFailures = 5;
    private DateTimeOffset _nextCommissionApplyAt;
    private const int CommissionMinimumAlignment = 501;
    private const int EnterpriseMinimumExperience = 4_096; // "Ensign Class StarShip: 4,096 Exp. Required".

    private bool ColonizeWanted() =>
        DateTimeOffset.UtcNow >= _colonizeFullUntil &&
        (_planetFarm.ColonizePending || _myRole == RoleColonizer) &&
        !_corpEarner;

    private bool IsPlanetWorkPending() =>
        !_flyingInterdictorHunter &&
        _home is not null &&
        gameScriptRunner is IAutonomousPlanetOperations &&
        DateTimeOffset.UtcNow >= _planetFarm.BlockedUntil &&
        (_planetFarm.CreationPending || ColonizeWanted() ||
         _planetFarm.PendingInspection is not null || _planetFarm.ColonistsAboard > 0);

    private async Task LoadPlanetFarmAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (_planetFarm.Loaded || agentStore is null)
        {
            _planetFarm.Loaded = true;
            return;
        }

        _planetFarm.Loaded = true;
        AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }

        foreach (PlanetProduct role in PlanetRoles)
        {
            if (agent.Configuration.TryGetValue($"Planets:Role:{role}", out string? name) && !string.IsNullOrWhiteSpace(name))
            {
                _planetFarm.Roles[role] = name;
            }
            if (agent.Configuration.TryGetValue($"Planets:Target:{role}", out string? target) &&
                target.Trim() is { Length: 1 } letter && char.IsAsciiLetter(letter[0]))
            {
                _planetFarm.Targets[role] = char.ToUpperInvariant(letter[0]);
            }
            if (agent.Configuration.TryGetValue($"Planets:BestPerUnit:{role}", out string? bestText) &&
                int.TryParse(bestText, NumberStyles.None, CultureInfo.InvariantCulture, out int bestValue) && bestValue > 0)
            {
                _planetFarm.BestPerUnit[role] = Math.Min(bestValue, _planetFarm.BestPerUnit.GetValueOrDefault(role, int.MaxValue));
            }
            if (agent.Configuration.TryGetValue($"Planets:Colonists:{role}", out string? colonists) &&
                long.TryParse(colonists, NumberStyles.None, CultureInfo.InvariantCulture, out long count))
            {
                _planetFarm.RoleColonists[role] = count;
            }
            if (agent.Configuration.TryGetValue($"Planets:Saturated:{role}", out string? saturated) &&
                bool.TryParse(saturated, out bool isSaturated) && isSaturated)
            {
                _planetFarm.RoleSaturated.Add(role);
            }
            if (agent.Configuration.TryGetValue($"Planets:LastOutput:{role}", out string? lastOutput) &&
                lastOutput.Split('|') is [var lastColonists, var lastDaily] &&
                long.TryParse(lastColonists, NumberStyles.None, CultureInfo.InvariantCulture, out long outputColonists) &&
                long.TryParse(lastDaily, NumberStyles.None, CultureInfo.InvariantCulture, out long outputDaily))
            {
                _planetFarm.RoleLastOutput[role] = (outputColonists, outputDaily);
            }
        }
        _homeBeaconDeployed |= agent.Configuration.TryGetValue("Home:Beacon", out string? beacon) &&
                               bool.TryParse(beacon, out bool beaconSet) && beaconSet;
        if (agent.Configuration.TryGetValue("Planets:NameSequence", out string? sequence) &&
            int.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
        {
            _planetFarm.NameSequence = value;
        }
        if (agent.Configuration.TryGetValue("Planets:PendingInspection", out string? pending) &&
            !string.IsNullOrWhiteSpace(pending))
        {
            _planetFarm.PendingInspection = pending;
        }
    }

    private async Task SavePlanetFarmAsync(string currentAgentId, string journalKind, string journalMessage, CancellationToken cancellationToken)
    {
        if (agentStore is null)
        {
            return;
        }

        try
        {
            AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (agent is null)
            {
                return;
            }

            foreach (PlanetProduct role in PlanetRoles)
            {
                if (_planetFarm.Roles.TryGetValue(role, out string? name))
                {
                    agent.Configuration[$"Planets:Role:{role}"] = name;
                }
                agent.Configuration[$"Planets:Target:{role}"] = _planetFarm.Targets[role].ToString();
                if (_planetFarm.BestPerUnit.TryGetValue(role, out int best))
                {
                    agent.Configuration[$"Planets:BestPerUnit:{role}"] = best.ToString(CultureInfo.InvariantCulture);
                }
                agent.Configuration[$"Planets:Colonists:{role}"] =
                    _planetFarm.RoleColonists.GetValueOrDefault(role).ToString(CultureInfo.InvariantCulture);
                agent.Configuration[$"Planets:Saturated:{role}"] = _planetFarm.RoleSaturated.Contains(role) ? "true" : "false";
                if (_planetFarm.RoleLastOutput.TryGetValue(role, out var lastOut))
                {
                    agent.Configuration[$"Planets:LastOutput:{role}"] =
                        string.Create(CultureInfo.InvariantCulture, $"{lastOut.Colonists}|{lastOut.Daily}");
                }
            }
            agent.Configuration["Planets:NameSequence"] = _planetFarm.NameSequence.ToString(CultureInfo.InvariantCulture);
            agent.Configuration["Home:Beacon"] = _homeBeaconDeployed ? "true" : "false";
            agent.Configuration["Planets:PendingInspection"] = _planetFarm.PendingInspection ?? string.Empty;
            await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
            await agentStore.AppendJournalEntryAsync(
                currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, journalKind, journalMessage),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not save the planet farm for agent {AgentId}.", currentAgentId);
        }
    }

    private void UpdatePlanetHardwareFromQuickStats(GameSituationReport situation)
    {
        foreach (ObservedGameText line in situation.RecentServerText.Reverse())
        {
            if (DateTimeOffset.UtcNow - line.ObservedAt > TimeSpan.FromMinutes(2))
            {
                break;
            }

            if (QuickStatsGenesis.Match(line.Text) is { Success: true } genesis)
            {
                _planetFarm.GenesisAboard = int.Parse(genesis.Groups["n"].Value, CultureInfo.InvariantCulture);
            }
            if (QuickStatsDetonators.Match(line.Text) is { Success: true } detonators)
            {
                _planetFarm.DetonatorsAboard = int.Parse(detonators.Groups["n"].Value, CultureInfo.InvariantCulture);
            }
            if (QuickStatsColonists.Match(line.Text) is { Success: true } colonists &&
                line.Text.Contains("Equ", StringComparison.Ordinal))
            {
                _planetFarm.ColonistsAboard = int.Parse(
                    colonists.Groups["n"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture);
            }
        }
    }

    private async Task<AutonomousTestActionResult?> TryRunPlanetRoutineAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        bool movementEnabled,
        CancellationToken cancellationToken)
    {
        // The Soyuz cannot land on planets (user, 2026-11-26); planet work is done by ships that can.
        if (_flyingInterdictorHunter)
        {
            return null;
        }
        _planetFarm.WantsEmptyHolds = false;
        // An escape pod (one hold) or any hull too small for a colonist run buys a ship first. Observed 2026-11-26: the
        // Soyuz pilot's pod sat at StarDock with 150,000 credits "clearing holds for colonists" on every cycle, so the
        // ship ladder's pod trade-in never ran.
        if (situation.Snapshot is { } hullSnapshot &&
            (GameplayRewardCalculator.IsEscapePod(hullSnapshot) || hullSnapshot.HoldsTotal is < MinimumColonistHolds))
        {
            return null;
        }
        if (sessionState.Travel is { } arrivingTravel && currentSector == arrivingTravel.Destination.Sector)
        {
            // Arrived: the travel step would only clear the plan later in this cycle, after the trade plan had
            // already moved the ship away again (observed: an endless home-and-back loop).
            sessionState.Travel = null;
        }
        // World Trade never yields on its own: planet work with something to do stops it (at most every 10 minutes,
        // so a routine that cannot progress does not starve trading). Observed on Game X: two Genesis torpedoes
        // bought, the ship flown home, then World Trade traded straight past the launch for half an hour.
        if (allowGameActions &&
            sessionState.WorldTradeModeStarted &&
            gameScriptRunner is not null &&
            DateTimeOffset.UtcNow >= _planetWorldTradeStopAt &&
            IsPlanetWorkPending() &&
            situation.Snapshot is { SynchronizedCredits: { } wtCredits } &&
            (_planetFarm.PendingInspection is not null ||
             _planetFarm.ColonistsAboard > 0 || wtCredits >= PlanetWorkMinimumCredits))
        {
            _planetWorldTradeStopAt = DateTimeOffset.UtcNow.AddMinutes(10);
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            statusStore?.SetActivity(currentAgentId, "Stopped World Trade for pending planet work", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (!allowGameActions ||
            !movementEnabled ||
            _home is not { HomeSector: > 0 } home ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            sessionState.Travel is not null ||
            sessionState.WorldTradeModeStarted ||
            currentSector is not { } sector ||
            DateTimeOffset.UtcNow < _planetFarm.BlockedUntil ||
            situation.Snapshot is not { SynchronizedCredits: { } credits, Turns: >= MinimumExplorationTurns } snapshot)
        {
            return null;
        }

        await LoadPlanetFarmAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        PlanetCargoCounts cargo = planets.GetPlanetCargo(currentAgentId);
        // Stats printed before the routine's own last purchase or launch are stale; keep the local count then.
        if (cargo.ObservedAt is { } cargoSeenAt && cargoSeenAt > _planetFarm.LocalCountsUpdatedAt)
        {
            _planetFarm.GenesisAboard = cargo.GenesisTorpedoes ?? _planetFarm.GenesisAboard;
            _planetFarm.DetonatorsAboard = cargo.AtomicDetonators ?? _planetFarm.DetonatorsAboard;
            _planetFarm.ColonistsAboard = cargo.Colonists ?? _planetFarm.ColonistsAboard;
        }
        bool inspecting = _planetFarm.PendingInspection is not null;
        bool carryingColonists = _planetFarm.ColonistsAboard > 0;
        bool creating = _planetFarm.CreationPending;
        // The CEO's colonizer keeps colonizing (Organics reservoir included) even when the ferry targets are met.
        // ...but not while the farms are verified full (observed 2026-11-27 06:45: 02 ferried 160 more groups into Farm 3's
        // full Fuel Ore group two minutes after posting "full").
        bool colonizing = !creating && ColonizeWanted();
        if (!inspecting && !carryingColonists && !creating && !colonizing)
        {
            return null;
        }
        // Only planet creation spends; ferrying colonists is free, so it never waits for the budget.
        if (creating && !inspecting && !carryingColonists && credits < PlanetWorkMinimumCredits)
        {
            return null;
        }

        string? landedOn = null;
        try
        {
            if (inspecting)
            {
                if (sector != home.HomeSector)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home.HomeSector,
                        "home", "Return home to inspect the new Genesis planet.", cancellationToken).ConfigureAwait(false);
                }

                string name = _planetFarm.PendingInspection!;
                landedOn = name;
                PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, name, cancellationToken)
                    .ConfigureAwait(false);
                string stats = string.Join(", ", report.Production.Select(row =>
                    $"{row.Product} {row.ColonistsPerUnit?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}/unit max {row.PlanetMaximum:N0}"));
                // Keep a planet for an open role when its colonists-per-unit for that product is as good as the
                // best ever seen (lower is better). Bests are learned from every inspection, so the farm keeps the
                // strongest producer by its numbers rather than by class letter (a Volcanic H showed Fuel Ore at 1/unit
                // with a 1,000,000 cap, better than the Mountainous L it had been waiting for).
                foreach (PlanetProductionRow row in report.Production)
                {
                    if (row.ColonistsPerUnit is { } perUnit &&
                        (!_planetFarm.BestPerUnit.TryGetValue(row.Product, out int best) || perUnit < best))
                    {
                        _planetFarm.BestPerUnit[row.Product] = perUnit;
                    }
                }
                PlanetProduct? role = PlanetRoles
                    .Where(candidate => !_planetFarm.Roles.ContainsKey(candidate) &&
                                        report.Row(candidate)?.ColonistsPerUnit is { } perUnit &&
                                        perUnit <= _planetFarm.BestPerUnit.GetValueOrDefault(candidate, int.MaxValue))
                    .OrderBy(candidate => report.Row(candidate)!.ColonistsPerUnit)
                    .Select(candidate => (PlanetProduct?)candidate)
                    .FirstOrDefault();
                string outcome;
                if (role is { } keptRole)
                {
                    _planetFarm.Roles[keptRole] = name;
                    _planetFarm.RoleColonists[keptRole] = report.Row(keptRole)?.ColonistsThousands ?? 0;
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    outcome = $"Kept planet #{report.PlanetNumber} '{name}' (Class {report.ClassLetter}, {report.ClassName}) as the {keptRole} planet. Stats: {stats}.";
                }
                else if (_planetFarm.DetonatorsAboard is > 0)
                {
                    await planets.DestroyLandedPlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    _planetFarm.DetonatorsAboard--;
                    _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                    outcome = $"Destroyed planet #{report.PlanetNumber} (Class {report.ClassLetter}, {report.ClassName}); no open role wants that class. Stats: {stats}.";
                }
                else
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    _planetFarm.Spares.Add(name);
                    outcome = $"Left planet #{report.PlanetNumber} (Class {report.ClassLetter}) standing as a spare: no Atomic Detonator aboard. Stats: {stats}.";
                }

                landedOn = null;
                _planetFarm.PendingInspection = null;
                _planetFarm.Failures = 0;
                await SavePlanetFarmAsync(currentAgentId, "PlanetFarm", outcome, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Planet inspected", "InspectGenesisPlanet", outcome);
            }

            if (carryingColonists)
            {
                if (sector != home.HomeSector)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home.HomeSector,
                        "home", "Carry the colonists home to the farm planets.", cancellationToken).ConfigureAwait(false);
                }

                // Farms still gaining output first; if every farm has peaked, the least crowded takes the load.
                PlanetProduct target = _planetFarm.Roles.Keys
                    .OrderBy(role => _planetFarm.RoleSaturated.Contains(role) ? 1 : 0)
                    .ThenBy(role => _planetFarm.RoleColonists.GetValueOrDefault(role))
                    .First();
                string name = _planetFarm.Roles[target];
                landedOn = name;
                PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, name, cancellationToken)
                    .ConfigureAwait(false);
                if (report.Row(target) is { } nowRow)
                {
                    bool peaked = _planetFarm.RoleLastOutput.TryGetValue(target, out var last) &&
                                  nowRow.ColonistsThousands > last.Colonists &&
                                  nowRow.DailyProduct <= last.Daily;
                    _planetFarm.RoleLastOutput[target] = (nowRow.ColonistsThousands, nowRow.DailyProduct);
                    if (peaked && !_planetFarm.RoleSaturated.Contains(target))
                    {
                        // More colonists, no more output: this farm is at its most productive size. Keep the colonists
                        // aboard for a farm that still grows.
                        _planetFarm.RoleSaturated.Add(target);
                        await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        landedOn = null;
                        string peakText =
                            $"'{name}' ({target}) peaked: {nowRow.ColonistsThousands:N0} thousand colonists make {nowRow.DailyProduct:N0}/day " +
                            $"(was {last.Daily:N0}/day at {last.Colonists:N0} thousand); no more colonists go there.";
                        await SavePlanetFarmAsync(currentAgentId, "PlanetColonists", peakText, cancellationToken).ConfigureAwait(false);
                        return RecordPlanetStep(currentAgentId, situation, "Farm at its most productive size", "PlanetPeak", peakText);
                    }
                }
                await planets.LeaveColonistsAsync(currentAgentId, target, cancellationToken).ConfigureAwait(false);
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                landedOn = null;
                long before = report.Row(target)?.ColonistsThousands ?? _planetFarm.RoleColonists.GetValueOrDefault(target);
                int delivered = _planetFarm.ColonistsAboard;
                _planetFarm.RoleColonists[target] = before + delivered;
                _planetFarm.ColonistsAboard = 0;
                _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                _planetFarm.FerriesInBatch++;
                if (_planetFarm.FerriesInBatch >= PlanetFerriesPerBatch)
                {
                    _planetFarm.FerriesInBatch = 0;
                    _planetFarm.ColonizeBreakUntil = DateTimeOffset.UtcNow + PlanetColonizeBreak;
                }
                string outcome =
                    $"Delivered {delivered} colonist groups to '{name}' ({target}); it now has about {_planetFarm.RoleColonists[target]:N0} thousand.";
                await SavePlanetFarmAsync(currentAgentId, "PlanetColonists", outcome, cancellationToken).ConfigureAwait(false);
                episodeSupervisor?.ReportMilestone(EpisodeMilestone.PlanetColonized, outcome);
                return RecordPlanetStep(currentAgentId, situation, "Colonists delivered", "LeaveColonists", outcome);
            }

            if (creating)
            {
                bool needGenesis = _planetFarm.GenesisAboard is not > 0;
                bool needDetonator = _planetFarm.DetonatorsAboard is not > 0;
                if (needGenesis || needDetonator)
                {
                    if (starDockSector is not { } dock)
                    {
                        return null;
                    }
                    if (sector == home.HomeSector)
                    {
                        // Leaving home to restock: a last Genesis launch clears the sector's Nav Hazard (its planet
                        // stays, whatever the class, until detonators are back), then a fighter is left as the
                        // TransWarp locator beam for the jump home.
                        if (!_planetFarm.DepartureNavHazardCleared && _planetFarm.GenesisAboard is > 0)
                        {
                            _planetFarm.DepartureNavHazardCleared = true;
                            _planetFarm.NameSequence++;
                            string clearingName = $"Farm {_planetFarm.NameSequence}";
                            char? clearingClass = await planets
                                .LaunchGenesisTorpedoAsync(currentAgentId, clearingName, corporate: true, cancellationToken)
                                .ConfigureAwait(false);
                            _planetFarm.GenesisAboard = Math.Max(0, (_planetFarm.GenesisAboard ?? 1) - 1);
                            _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                            _planetFarm.PendingInspection = clearingName;
                            string cleared = $"Launched '{clearingName}' (Class {clearingClass?.ToString() ?? "?"}) to clear the home Nav Hazard before leaving to restock.";
                            await SavePlanetFarmAsync(currentAgentId, "PlanetFarm", cleared, cancellationToken).ConfigureAwait(false);
                            return RecordPlanetStep(currentAgentId, situation, "Nav Hazard cleared", "LaunchGenesisTorpedo", cleared);
                        }
                        if (!_homeBeaconDeployed)
                        {
                            IReadOnlyList<string> deployed = await planets.DeployFightersAsync(currentAgentId, 1, cancellationToken)
                                .ConfigureAwait(false);
                            _homeBeaconDeployed = true;
                            await SavePlanetFarmAsync(currentAgentId, "PlanetFarm", "Home TransWarp beacon fighter deployed.", cancellationToken)
                                .ConfigureAwait(false);
                            return RecordPlanetStep(currentAgentId, situation, "Home beacon deployed", "DeployFighters",
                                "Left a fighter at home as the TransWarp locator beam: " + string.Join(" | ", deployed.TakeLast(4)));
                        }
                    }
                    if (sector != dock)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                            "StarDock", "Buy Genesis torpedoes and Atomic Detonators for the planet farm.", cancellationToken).ConfigureAwait(false);
                    }
                    _planetFarm.DepartureNavHazardCleared = false;

                    int genesis = needGenesis
                        ? await planets.BuyStarDockHardwareAsync(currentAgentId, StarDockHardware.GenesisTorpedo, 10, cancellationToken).ConfigureAwait(false)
                        : 0;
                    int detonators = needDetonator
                        ? await planets.BuyStarDockHardwareAsync(currentAgentId, StarDockHardware.AtomicDetonator, 10, cancellationToken).ConfigureAwait(false)
                        : 0;
                    // Buying none of something we asked for means the ship's capacity for it is already full.
                    _planetFarm.GenesisAboard = needGenesis && genesis == 0
                        ? Math.Max(1, _planetFarm.GenesisAboard ?? 0)
                        : (_planetFarm.GenesisAboard ?? 0) + genesis;
                    _planetFarm.DetonatorsAboard = needDetonator && detonators == 0
                        ? Math.Max(1, _planetFarm.DetonatorsAboard ?? 0)
                        : (_planetFarm.DetonatorsAboard ?? 0) + detonators;
                    _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                    if (genesis == 0 && needGenesis && cargo.GenesisTorpedoes is null)
                    {
                        // "Max 0" with credits to spare means the holds for it are already full; trust that.
                        _planetFarm.GenesisAboard = 1;
                    }
                    if (_planetFarm.GenesisAboard == 0)
                    {
                        throw new InvalidOperationException("StarDock sold no Genesis torpedoes (none affordable or ship full).");
                    }
                    string bought = $"Bought {genesis} Genesis torpedo(es) and {detonators} Atomic Detonator(s) at StarDock.";
                    return RecordPlanetStep(currentAgentId, situation, "Planet farm restocked", "BuyStarDockHardware", bought);
                }

                if (sector != home.HomeSector)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home.HomeSector,
                        "home", "Travel home to launch a Genesis torpedo.", cancellationToken).ConfigureAwait(false);
                }

                // Adopt planets already standing at home that no role owns yet (one created by an interrupted
                // launch, or a kept spare) before spending another torpedo.
                string? orphan = planets.GetPlanetsInCurrentSector(currentAgentId, sector)
                    .FirstOrDefault(name => !_planetFarm.Roles.Values.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                                            (!_planetFarm.Spares.Contains(name) || _planetFarm.DetonatorsAboard is > 0));
                if (orphan is not null)
                {
                    _planetFarm.PendingInspection = orphan;
                    return RecordPlanetStep(currentAgentId, situation, "Adopting a planet at home", "AdoptPlanet",
                        $"Planet '{orphan}' stands at home without a role; inspecting it before launching another torpedo.");
                }

                _planetFarm.NameSequence++;
                string planetName = $"Farm {_planetFarm.NameSequence}";
                char? createdClass = await planets
                    .LaunchGenesisTorpedoAsync(currentAgentId, planetName, corporate: true, cancellationToken)
                    .ConfigureAwait(false);
                _planetFarm.GenesisAboard = Math.Max(0, (_planetFarm.GenesisAboard ?? 1) - 1);
                _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                _planetFarm.PendingInspection = planetName;
                string launched = $"Launched a Genesis torpedo at home sector {home.HomeSector}: corporate planet '{planetName}' (Class {createdClass?.ToString() ?? "?"}).";
                await SavePlanetFarmAsync(currentAgentId, "PlanetFarm", launched, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Genesis torpedo launched", "LaunchGenesisTorpedo", launched);
            }

            // A ship that can land and TransWarp colonizes with the Pack2 Mass Colonise script, which fuels its jumps
            // from planet or port Fuel Ore and stops at each planet's productive limit (user, 2026-11-26).
            if (await TryRunMassColoniseAsync(currentAgentId, sessionState, situation, sector, home.HomeSector, cancellationToken)
                    .ConfigureAwait(false) is { } massColoniseResult)
            {
                return massColoniseResult;
            }
            if (_massColoniseHoldsFerry)
            {
                return null; // a Mass Colonise run (a mate's, or our own fuel trip) covers the farms; no ferry beside it
            }

            // Colonizing needs room for colonists (TransWarp fuel may share the holds); trading sells other cargo
            // without buying more until there is room.
            // Full holds at Terra are most likely colonists already aboard (a take whose confirmation was missed):
            // never sell or jettison there, carry them home and let the drop-off sort it out.
            if (sector == TerraSectorNumber && snapshot.HoldsEmpty is { } terraEmpty && terraEmpty < MinimumColonistHolds)
            {
                _planetFarm.ColonistsAboard = Math.Max(1, _planetFarm.ColonistsAboard);
                _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
                return RecordPlanetStep(currentAgentId, situation, "Colonists assumed aboard", "TakeColonists",
                    $"Holds are full at Terra ({terraEmpty} empty); treating them as colonists and heading home.");
            }
            if (snapshot.HoldsEmpty is { } empty && empty < MinimumColonistHolds)
            {
                // Sell what this port buys; if that frees nothing (the port wants none of it), jettison the rest.
                bool jettison = _planetFarm.HoldClearTriedSector == sector;
                _planetFarm.HoldClearTriedSector = sector;
                IReadOnlyList<string> cleared = await planets
                    .ClearCargoHoldsAsync(currentAgentId, jettison, cancellationToken)
                    .ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Cleared holds for colonists", "ClearCargoHolds",
                    (jettison ? "Sold what the port buys and jettisoned the rest: " : "Sold cargo to make room for colonists: ") +
                    string.Join(" | ", cleared.Where(text => text.Contains("credits", StringComparison.OrdinalIgnoreCase) ||
                                                              text.Contains("jettison", StringComparison.OrdinalIgnoreCase)).TakeLast(3)));
            }
            if (sector != TerraSectorNumber)
            {
                return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, TerraSectorNumber,
                    "Terra", "Fetch colonists from Terra for the farm planets.", cancellationToken).ConfigureAwait(false);
            }

            int groups = await planets.TakeColonistsAtTerraAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            _planetFarm.ColonistsAboard = groups;
            _planetFarm.LocalCountsUpdatedAt = DateTimeOffset.UtcNow;
            return RecordPlanetStep(currentAgentId, situation, "Colonists boarded at Terra", "TakeColonists",
                $"Took {groups} groups of colonists at Terra for the farm planets.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (landedOn is not null)
            {
                try
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                {
                    logger.LogWarning(leaveException, "Could not lift off after a planet step failed.");
                }
            }

            _planetFarm.Failures++;
            if (_planetFarm.Failures >= 2)
            {
                _planetFarm.Failures = 0;
                _planetFarm.BlockedUntil = DateTimeOffset.UtcNow + PlanetFailureBackoff;
            }
            string failure = $"Planet routine step failed: {exception.Message}";
            statusStore?.SetActivity(currentAgentId, failure, situation);
            logger.LogWarning(exception, "Agent {AgentId}: {Failure}", currentAgentId, failure);
            await SavePlanetFarmAsync(currentAgentId, "PlanetFarmError", failure, cancellationToken).ConfigureAwait(false);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private bool _homeBeaconDeployed;
    private readonly HashSet<int> _fuelPurchaseTried = [];
    private DateTimeOffset _transWarpFuelShortUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _transWarpFuelBoughtAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Long legs (StarDock, FedSpace, home with our beacon) go by TransWarp when the drive has fuel: one jump instead
    /// of a dozen hops. With no Fuel Ore aboard, buy a hold-load at this sector's port first (once per sector). Any
    /// jump that cannot be made falls back to the ordinary hop-by-hop travel routine.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TravelPreferTransWarpAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int origin,
        int target,
        string label,
        string reason,
        CancellationToken cancellationToken)
    {
        if (await TryRequestEscortAsync(currentAgentId, sessionState, situation, origin, target, label, cancellationToken)
                .ConfigureAwait(false) is { } escortResult)
        {
            return escortResult;
        }
        bool beaconTarget =
            target <= 10 ||
            target == situation.Snapshot?.CurrentSector ||
            gameWorldProvider is not null && label == "StarDock" ||
            // Any trip to StarDock (a donor flying to fund a mate is labelled "pod") can TransWarp to its beacon
            // (observed: the 7M donor crawled back from sector 18441 for half an hour by normal warps).
            target == _lastKnownStarDockSector ||
            _home is { HomeSector: var homeSector } && target == homeSector && _homeBeaconDeployed;
        string? shipClass = EpisodeGoalEvaluator.ShipClassOf(situation.Snapshot?.Ship?.ShipType);
        if (gameScriptRunner is IAutonomousPlanetOperations warp &&
            beaconTarget &&
            !(shipClass is not null && string.Equals(shipClass, _noTransWarpDriveShipClass, StringComparison.OrdinalIgnoreCase)) &&
            DateTimeOffset.UtcNow >= _transWarpFuelShortUntil &&
            situation.Snapshot is { } snapshot)
        {
            try
            {
                // The snapshot lags our own purchase by a refresh; trust a fresh purchase for a couple of minutes.
                bool fuelAboard = snapshot.FuelOre is > 0 ||
                                  DateTimeOffset.UtcNow - _transWarpFuelBoughtAt < TimeSpan.FromMinutes(2);
                if (!fuelAboard)
                {
                    if (snapshot.HoldsEmpty is > 0 and { } emptyHolds && _fuelPurchaseTried.Add(origin))
                    {
                        int fuel = await warp.BuyFuelOreAsync(currentAgentId, Math.Min(emptyHolds, MaximumTransWarpFuelHolds), cancellationToken)
                            .ConfigureAwait(false);
                        if (fuel > 0)
                        {
                            _transWarpFuelBoughtAt = DateTimeOffset.UtcNow;
                            return RecordPlanetStep(currentAgentId, situation, "TransWarp fuel bought", "BuyFuelOre",
                                $"Bought {fuel} Fuel Ore at sector {origin} to TransWarp to {label} {target}.");
                        }
                    }
                }
                else
                {
                    TransWarpOutcome outcome = await warp.TransWarpAsync(currentAgentId, target, cancellationToken)
                        .ConfigureAwait(false);
                    switch (outcome)
                    {
                        case TransWarpOutcome.Arrived:
                            sessionState.PendingTradePartnerSector = null;
                            sessionState.PlannedTradeSellerSector = null;
                            return RecordPlanetStep(currentAgentId, situation, $"TransWarped to {label}", "TransWarp",
                                $"TransWarped from {origin} to {label} sector {target}: {reason}");
                        case TransWarpOutcome.NotEnoughFuel:
                            _transWarpFuelShortUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                            break;
                        case TransWarpOutcome.NoDrive:
                            // Ask again only after a ship change (a new player's ship has no TransWarp drive).
                            _noTransWarpDriveShipClass = shipClass;
                            break;
                        case TransWarpOutcome.NoLocatorBeam:
                            if (_home is { HomeSector: var beaconHome } && target == beaconHome)
                            {
                                _homeBeaconDeployed = false;
                            }
                            break;
                    }
                    statusStore?.SetActivity(currentAgentId, $"TransWarp to {target} not made ({outcome}); traveling normally", situation);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "TransWarp to {Target} failed for agent {AgentId}; traveling normally.", target, currentAgentId);
            }
        }

        return await StartPlanetTravelAsync(currentAgentId, sessionState, situation, origin, target, label, reason, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AutonomousTestActionResult?> StartPlanetTravelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int origin,
        int target,
        string label,
        string reason,
        CancellationToken cancellationToken)
    {
        AutonomousTravelDestination? destination = await TryCreateTravelDestinationAsync(
                origin, target, label, sessionState, cancellationToken)
            .ConfigureAwait(false);
        if (destination is null)
        {
            // The plot is throttled per origin/target pair; a travel block must not suppress it (observed: ships
            // that fled a threat into unmapped space sat 20+ minutes with "no safe route" and never re-plotted).
            if (allowGameActions &&
                ShouldPlotCourse(sessionState, origin, target))
            {
                // The map knows no connected path (observed: a learner stuck 50 minutes with 180k for its new ship);
                // the ship computer's course plot (no turns) records the warps so the next pass can route.
                sessionState.CoursePlotAttempts[(origin, target)] = DateTimeOffset.UtcNow;
                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.PlotCourseToSector, target),
                    cancellationToken).ConfigureAwait(false);
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Course plotted",
                    GameCommand.PlotCourseToSector.ToString(),
                    $"No charted route reaches {label} sector {target}; plotted it with the ship computer. {reason}",
                    situation);
                return AutonomousTestActionResult.StatusRefreshSent;
            }
            statusStore?.SetActivity(currentAgentId, $"Planet routine: no safe route from {origin} to {label} {target}", situation);
            return null;
        }

        sessionState.PendingTradePartnerSector = null;
        sessionState.PlannedTradeSellerSector = null;
        StartTravel(currentAgentId, sessionState, destination, reason, situation);
        // Travel proceeds through the normal decision chain in this same cycle.
        return null;
    }

    private AutonomousTestActionResult RecordPlanetStep(
        string currentAgentId,
        GameSituationReport situation,
        string activity,
        string action,
        string rationale)
    {
        statusStore?.RecordDecision(currentAgentId, activity, action, rationale, situation);
        logger.LogInformation("Agent {AgentId}: {Rationale}", currentAgentId, rationale);
        return AutonomousTestActionResult.Handled;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Ship upgrade: with a Federal Commission, buy an Imperial StarShip at StarDock WITHOUT trading in the current
    // ship (it keeps its fighters), tow the old ship, and take it home to the planet bubble. Runs after planet
    // creation so the Genesis torpedoes aboard the old ship are spent first. Progress is saved in the agent config.
    // ------------------------------------------------------------------------------------------------------------

    // ------------------------------------------------------------------------------------------------------------
    // Team corporation: agents on one team introduce themselves on the private team channel (the local agent
    // database, invisible to other players), agree on a leader (lowest agent id among those present), the leader
    // founds a corporation and shares its number, password and a private sub-space channel, and the rest join.
    // ------------------------------------------------------------------------------------------------------------

    private const int TeamSize = 5;
    private static readonly TimeSpan TeamElectionWait = TimeSpan.FromMinutes(5);

    private sealed class TeamState
    {
        public string? SoyuzPilot { get; set; }
        // Class 0 ports sell fighters, shields and holds like StarDock (user, 2026-11-25). Sol (sector 1) is in every
        // game; members share any other they see (Rylos, Alpha Centauri) on the team channel.
        public Dictionary<int, string> ClassZeroPorts { get; } = new() { [1] = "Sol" };
        public bool Loaded { get; set; }
        public long LastMessageId { get; set; }
        /// <summary>True once the whole bus history has been read at least once.</summary>
        public bool CaughtUp { get; set; }
        public bool HelloSent { get; set; }
        public Dictionary<string, string> Members { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset? FirstHelloAt { get; set; }
        public string? Leader { get; set; }
        public bool VoteSent { get; set; }
        public int? CorpNumber { get; set; }
        public string? CorpPassword { get; set; }
        public int? Channel { get; set; }
        public bool Joined { get; set; }
        public bool ChannelSet { get; set; }
        public bool GreetingSent { get; set; }
        public HashSet<string> JoinedMembers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset NextCheckAt { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }
        public int CorpAttempts { get; set; }
        public string? ShipCatalog { get; set; }
        public bool CorpVerified { get; set; }
        public int ChannelAttempts { get; set; }
        public int? HomeSector { get; set; }
        public Dictionary<string, (string Alias, DateTimeOffset At)> Needs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset NextNeedPostAt { get; set; }
        public Dictionary<string, string> TraderNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> NeedSectors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> NeedAmounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset? UpkeepWaitStartedAt { get; set; }
        public DateTimeOffset? HomeWaitStartedAt { get; set; }
        public HashSet<int> AvoidSectors { get; } = [];
        public bool BankHelpPosted { get; set; }
        public Dictionary<int, (int Fighters, DateTimeOffset At, string Text)> Threats { get; } = [];
        public DateTimeOffset? DonorWaitStartedAt { get; set; }
        public DateTimeOffset? PodNoRouteSince { get; set; }
        public bool PodStuck { get; set; }
        public DateTimeOffset UpkeepPausedUntil { get; set; }
        public Dictionary<string, (string Donor, DateTimeOffset At)> Claims { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Latest ship type per member ("ship" posts), for the CEO's role assignment.</summary>
        public Dictionary<string, string> ShipTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Roles the CEO assigned ("role" posts) and when each was last posted.</summary>
        public Dictionary<string, string> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> RolePostedAt { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The member running Mass Colonise (one at a time), from its "colonize" post.</summary>
        public (string Agent, DateTimeOffset At)? ColonizeClaim { get; set; }
        public string? OwnTraderName { get; set; }
        public int? HomeGate { get; set; }
        public int LeaveAttempts { get; set; }
        public bool SurveyTried { get; set; }
        /// <summary>The CEO's ship research ("fleet-specs" posts): every catalog hull's spec sheet.</summary>
        public List<ShipSpec> ShipSpecs { get; } = [];
        /// <summary>Latest experience per member, from the "ship" posts.</summary>
        public Dictionary<string, long> Experience { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The CEO's hull orders ("fleet" posts): member to ship class, empty for "keep the current ship".</summary>
        public Dictionary<string, string> FleetOrders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> FleetPostedAt { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> FleetFrom { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Alien hulls' defensive odds learned from the corp's fights ("ship-odds" posts): the sum of odds times
        /// fighters killed, and the fighters killed, per hull type (a weighted average).
        /// </summary>
        public Dictionary<string, (double OddsTimesKilled, long Killed)> AlienOdds { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Members that tuned the private sub-space channel and said hello on it ("greeting" posts).</summary>
        public HashSet<string> ChannelMembers { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Open escort requests by requester ("escort-need" posts), with the escort that took each one.</summary>
        public Dictionary<string, EscortNeed> EscortNeeds { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Latest fighters aboard per member, from the "ship" posts.</summary>
        public Dictionary<string, int> ShipFighters { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Open distress calls by caller ("distress" posts): an alien in a mate's sector for the capture pilot.</summary>
        public Dictionary<string, DistressCall> Distress { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A mate's beacon beside an alien it cannot fight: the capture pilot's chance to TransWarp in.</summary>
    private sealed record DistressCall(
        string Caller, int Sector, string AlienName, string AlienShip, int AlienFighters, DateTimeOffset At, string? AnsweredBy = null);

    /// <summary>A slow ship waiting at its beacon for a TransWarp escort to tow it to StarDock or home.</summary>
    private sealed record EscortNeed(
        string Requester, int Sector, int Target, string Label, string Trader, string Ship, DateTimeOffset At, string? AckedBy = null);

    private readonly TeamState _team = new();

    // Corp chatter on the private sub-space channel (user, 2026-11-27): what a member posts on the bus that a corp
    // mate would talk about, it also says on the radio, so the clients' comms windows show the corp at work.
    private readonly List<(string Line, DateTimeOffset At)> _corpChatQueue = [];
    private readonly Dictionary<string, DateTimeOffset> _corpChatSaid = new(StringComparer.Ordinal);
    private DateTimeOffset _nextCorpChatAt;
    private static readonly TimeSpan CorpChatInterval = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan CorpChatRepeatWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CorpChatMaximumAge = TimeSpan.FromMinutes(20);

    private AgentPersonality? _personality;

    /// <summary>
    /// The agent's personality, drawn once per character: a new trader alias is a new birth and draws afresh; agents
    /// born before personalities existed draw theirs the first time they speak.
    /// </summary>
    private async Task<AgentPersonality> EnsurePersonalityAsync(string currentAgentId, string? alias, CancellationToken cancellationToken)
    {
        if (_personality is not null && alias is null)
        {
            return _personality;
        }
        AgentContainer? agent = agentStore is null ? null : await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        string? savedAlias = agent?.Configuration.GetValueOrDefault("Persona:Alias");
        if (AgentPersonality.Parse(agent?.Configuration.GetValueOrDefault("Persona:Traits")) is { } saved &&
            (alias is null || string.IsNullOrEmpty(savedAlias) || string.Equals(savedAlias, alias, StringComparison.OrdinalIgnoreCase)))
        {
            if (alias is not null && string.IsNullOrEmpty(savedAlias) && agent is not null && agentStore is not null)
            {
                // Drawn before the trader name was known: the same personality, now tied to its name.
                agent.Configuration["Persona:Alias"] = alias;
                await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
            }
            return _personality = saved;
        }
        _personality = AgentPersonality.Draw();
        if (agent is not null && agentStore is not null)
        {
            agent.Configuration["Persona:Traits"] = _personality.Serialize();
            agent.Configuration["Persona:Alias"] = alias ?? savedAlias ?? string.Empty;
            await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
            await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Personality",
                $"{alias ?? currentAgentId} is {_personality.Describe()}."), cancellationToken).ConfigureAwait(false);
        }
        return _personality;
    }

    private string CorpMateName(string member) =>
        _team.TraderNames.TryGetValue(member, out string? trader) && trader.Length > 0 ? trader : member;

    private void QueueCorpChat(string kind, string body)
    {
        if (CorpChat.Line(kind, body, CorpMateName) is not { } line ||
            _corpChatQueue.Any(queued => queued.Line == line) ||
            _corpChatSaid.TryGetValue(line, out DateTimeOffset said) && DateTimeOffset.UtcNow - said < CorpChatRepeatWindow)
        {
            return;
        }
        _corpChatQueue.Add((line, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Says the queued lines on the corp channel, one transmission at a time, only once every member has tuned the
    /// private channel (so nothing goes out on a channel strangers might hear) and only at an idle Command prompt.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TrySayCorpChatAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        _corpChatQueue.RemoveAll(queued => DateTimeOffset.UtcNow - queued.At > CorpChatMaximumAge);
        if (_corpChatQueue.Count == 0 ||
            DateTimeOffset.UtcNow < _nextCorpChatAt ||
            !allowGameActions ||
            !_team.Joined ||
            !_team.ChannelSet ||
            _team.Channel is null ||
            sessionState.WorldTradeModeStarted ||
            _team.ShipTypes.Count == 0 ||
            !_team.ShipTypes.Keys.All(member => _team.ChannelMembers.Contains(member)) ||
            gameScriptRunner is not IAutonomousPlanetOperations radio ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        _nextCorpChatAt = DateTimeOffset.UtcNow + CorpChatInterval;
        AgentPersonality personality = await EnsurePersonalityAsync(currentAgentId, _team.OwnTraderName, cancellationToken).ConfigureAwait(false);
        (string message, int used) = CorpChat.Combine(_corpChatQueue.Select(queued => personality.Flavor(queued.Line)).ToArray());
        foreach ((string line, _) in _corpChatQueue.Take(used))
        {
            _corpChatSaid[line] = DateTimeOffset.UtcNow;
        }
        _corpChatQueue.RemoveRange(0, used);
        try
        {
            await radio.SendSubspaceMessageAsync(currentAgentId, message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogInformation("Corp chat not sent for agent {AgentId}: {Message}", currentAgentId, exception.Message);
            return null;
        }
        statusStore?.SetActivity(currentAgentId, "Corp channel: " + message, situation);
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    private async Task PostTeamAsync(string currentAgentId, string kind, string body, CancellationToken cancellationToken)
    {
        if (teamStore is null || string.IsNullOrWhiteSpace(teamId))
        {
            return;
        }
        await teamStore.PostMessageAsync(teamId, currentAgentId, null, kind, body, cancellationToken).ConfigureAwait(false);
        QueueCorpChat(kind, body);
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(
                currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "TeamChannel", $"[{kind}] {body}"),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SaveTeamAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (agentStore is null)
        {
            return;
        }
        AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }
        agent.Configuration["Team:Leader"] = _team.Leader ?? string.Empty;
        agent.Configuration["Team:CorpNumber"] = _team.CorpNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        agent.Configuration["Team:CorpPassword"] = _team.CorpPassword ?? string.Empty;
        agent.Configuration["Team:Channel"] = _team.Channel?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        agent.Configuration["Team:Joined"] = _team.Joined ? "true" : "false";
        agent.Configuration["Team:CorpVerified"] = _team.CorpVerified ? "true" : "false";
        agent.Configuration["Team:ChannelSet"] = _team.ChannelSet ? "true" : "false";
        await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadTeamAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (_team.Loaded)
        {
            return;
        }
        _team.Loaded = true;
        if (agentStore is null)
        {
            return;
        }
        AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }
        string Get(string key) => agent.Configuration.TryGetValue(key, out string? value) ? value : string.Empty;
        _team.Joined = Get("Team:Joined") == "true";
        _team.CorpVerified = Get("Team:CorpVerified") == "true";
        if (Get("Team:CorpPassword") is { Length: > 0 } savedPassword)
        {
            _team.CorpPassword = savedPassword;
        }
        _team.ChannelSet = Get("Team:ChannelSet") == "true";
        if (int.TryParse(Get("Team:Channel"), NumberStyles.None, CultureInfo.InvariantCulture, out int channel))
        {
            _team.Channel = channel;
        }
    }

    /// <summary>
    /// Ship and planet names differ per game (no "Imperial StarShip" here): one member reads the ship computer's
    /// ship and planet-type catalogs (no StarDock trip needed) and posts them on the team channel.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryRunTeamShipSurveyAsync(
        string currentAgentId,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        CancellationToken cancellationToken)
    {
        _ = currentSector;
        _ = starDockSector;
        bool surveyor = _team.Leader is null
            ? _team.Members.Count > 0 && string.Equals(_team.Members.Keys.Min(StringComparer.OrdinalIgnoreCase), currentAgentId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(_team.Leader, currentAgentId, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(teamId) ||
            teamStore is null ||
            !allowGameActions ||
            !surveyor ||
            // Research is done once the specs cover more than the first catalog page (the big hulls are on page 2;
            // observed 2026-11-27: the old reader never got past page 1).
            _team.ShipSpecs.Count > CorpFleetPlanner.FirstPageHulls ||
            _team.SurveyTried ||
            gameScriptRunner is not IAutonomousPlanetOperations computer ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        _team.SurveyTried = true;
        bool planetsKnown = _team.ShipCatalog is not null;
        foreach ((bool planetTypes, string kind) in new[] { (false, "ships"), (true, "planets") })
        {
            if (planetTypes && planetsKnown)
            {
                continue; // the planet-type catalog was read before; only the ship research was unfinished
            }
            IReadOnlyList<string> lines = await computer.ReadComputerCatalogAsync(currentAgentId, planetTypes, cancellationToken)
                .ConfigureAwait(false);
            if (!planetTypes)
            {
                IReadOnlyList<ShipSpec> specs = CorpFleetPlanner.ParseShipSpecs(lines);
                foreach (ShipSpec spec in specs)
                {
                    _team.ShipSpecs.RemoveAll(known => string.Equals(known.Name, spec.Name, StringComparison.OrdinalIgnoreCase));
                    _team.ShipSpecs.Add(spec);
                }
                // Compact parts for the corp bus, each under the 3,800-character post size.
                var part = new List<ShipSpec>();
                foreach (ShipSpec spec in specs)
                {
                    part.Add(spec);
                    if (CorpFleetPlanner.FormatSpecs(part).Length > 3_400)
                    {
                        await PostTeamAsync(currentAgentId, "fleet-specs", CorpFleetPlanner.FormatSpecs(part), cancellationToken).ConfigureAwait(false);
                        part.Clear();
                    }
                }
                if (part.Count > 0)
                {
                    await PostTeamAsync(currentAgentId, "fleet-specs", CorpFleetPlanner.FormatSpecs(part), cancellationToken).ConfigureAwait(false);
                }
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo",
                        $"Ship research: read {specs.Count} hull spec sheets: " + string.Join(", ", specs.Select(spec =>
                            $"{spec.Name} {spec.Cost:N0} cr, {spec.MaxHolds} holds, {spec.MaxFighters:N0} fighters" +
                            (spec.TransWarp ? ", TW" : string.Empty) + (spec.ExperienceRequired > 0 ? $", {spec.ExperienceRequired:N0} exp" : string.Empty)))),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            // Keep the list and the spec sheets, squeezed: "name: value" pairs and "<X> Name" entries.
            string[] useful = lines
                .Select(text => System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s{2,}", " "))
                .Where(text => text.Length > 2 && !text.Contains("Computer command", StringComparison.OrdinalIgnoreCase) &&
                               !text.Contains("interested in", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            string all = string.Join(" | ", useful);
            if (kind == "ships")
            {
                _team.ShipCatalog = all;
            }
            for (int offset = 0, part = 1; offset < all.Length; offset += 3800, part++)
            {
                string chunk = all.Substring(offset, Math.Min(3800, all.Length - offset));
                await PostTeamAsync(currentAgentId, kind, $"[{part}] {chunk}", cancellationToken).ConfigureAwait(false);
            }
        }
        return RecordPlanetStep(currentAgentId, situation, "Ship and planet catalogs read", "ReadCatalogs",
            "Read the computer's ship and planet-type catalogs and shared them on the team channel.");
    }

    private const long RescueDonorMinimumCredits = 220_000;
    // Enough for the pod's ladder rung (HoloShip budget 90k + 60k arming margin = 150k): 130k left a rescued pod
    // sitting at StarDock with 140k, unable to buy a ship.
    private const long RescueAmount = 160_000;
    private const long UpkeepAmount = 200_000;
    private const long UpkeepNeedCredits = 60_000;
    // 450k leaves a donor 250k after a 200k gift; 600k kept a rebuilt corp mate unfunded while the earner hovered at
    // 550k between re-arms.
    private const long UpkeepDonorMinimumCredits = 450_000;
    private bool CanFundNeed(string needyAgentId, long donorCredits)
    {
        long amount = _team.NeedAmounts.GetValueOrDefault(needyAgentId, RescueAmount);
        return amount >= ArmsAmount ? donorCredits >= ArmsDonorMinimumCredits
            : amount >= GrowthAmount ? donorCredits >= GrowthDonorMinimumCredits
            : amount > RescueAmount ? donorCredits >= UpkeepDonorMinimumCredits
            : donorCredits >= RescueDonorMinimumCredits;
    }

    private const long GrowthAmount = 250_000;
    private const long ArmsAmount = 1_000_000;
    private const long ArmsDonorMinimumCredits = 3_000_000;
    private const long GrowthNeedCredits = 250_000;
    private const long GrowthDonorMinimumCredits = 900_000;

    /// <summary>
    /// A member in an escape pod asks for funds and waits at StarDock; the richest armed member flies there and
    /// transfers credits (corp mates must share a sector), so the pod can buy a ship and re-arm.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryRunTeamRescueAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            teamStore is null ||
            !allowGameActions ||
            !_team.Joined ||
            currentSector is not { } sector ||
            starDockSector is not { } dock ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            gameScriptRunner is not IAutonomousPlanetOperations corp ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }

        string alias = snapshot.Ship?.Owner is { Length: > 0 } owner ? owner : currentAgentId;
        // Savings are for recovery (a pod, a bare hull), not for refilling the wallet after ordinary spending.
        if (sector == dock && credits < 90_000 &&
            (GameplayRewardCalculator.IsEscapePod(snapshot) || snapshot.Ship?.Fighters is < 500 || snapshot.Shields is < 100) &&
            await TryWithdrawSavingsAsync(currentAgentId, sessionState, situation, credits, cancellationToken).ConfigureAwait(false) is { } withdrew)
        {
            return withdrew;
        }
        if (GameplayRewardCalculator.IsEscapePod(snapshot) && credits < 90_000)
        {
            // User guidance: a pod has a density scanner, so it heads safely to StarDock (its routes skip avoided
            // and threatened sectors; the ship computer plots one when the map has none) and waits there, where a
            // corp mate can meet it (or TransWarp in once commissioned). Under 1,000 experience it may simply wait
            // in the StarDock sector. Only a pod with no route at all asks for help where it is.
            if (sector != dock && !_team.PodStuck)
            {
                if (sessionState.Travel is not null)
                {
                    return null;
                }
                AutonomousTestActionResult? podTravel = await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation,
                    sector, dock, "StarDock", "Escape pod: reach StarDock safely to meet a corp mate.", cancellationToken)
                    .ConfigureAwait(false);
                // Only real travel counts as progress: a course plot also returns a result, and resetting the timer on
                // it kept a pod "looking for a route" for 40 minutes without ever asking for help in place.
                if (sessionState.Travel is not null)
                {
                    _team.PodNoRouteSince = null;
                    return podTravel ?? AutonomousTestActionResult.Handled;
                }
                _team.PodNoRouteSince ??= DateTimeOffset.UtcNow;
                bool stillSearching = DateTimeOffset.UtcNow - _team.PodNoRouteSince.Value < TimeSpan.FromMinutes(15);
                if (podTravel is not null && stillSearching)
                {
                    return podTravel; // a course plot in progress
                }
                if (stillSearching)
                {
                    statusStore?.SetActivity(currentAgentId, "Escape pod looking for a safe route to StarDock", situation);
                    return AutonomousTestActionResult.Handled;
                }
                _team.PodStuck = true; // No route after 15 minutes of plotting: ask for help where it is.
            }
            if (DateTimeOffset.UtcNow >= _team.NextNeedPostAt)
            {
                _team.NextNeedPostAt = DateTimeOffset.UtcNow.AddMinutes(10);
                await PostTeamAsync(currentAgentId, "need", $"{currentAgentId}|{sector}", cancellationToken).ConfigureAwait(false);
            }
            // Stay put: a pod's map can be empty (a recreated profile), while the donor has TransWarp and a full map.
            statusStore?.SetActivity(currentAgentId, $"Escape pod waiting in sector {sector} for a corp mate's credits", situation);
            return AutonomousTestActionResult.Handled;
        }

        // Upkeep: a poor member with few holds earns too little to ever outfit; a rich corp mate (600k+) funds holds and
        // arms at StarDock, where both can meet. Waits there at most 20 minutes, then trades on for half an hour.
        // Few holds, or a bare hull (observed: a rescued member in a fresh HoloShip with 77 holds, 260 fighters, no
        // shields and 528 credits could not earn enough to arm itself).
        // Under-armed counts too (observed: a new Enterprise left StarDock with 668 fighters and 247 shields and 24k credits
        // while the corp's donor sat there with 742k); only a truly bare hull (below 500/100) is held at StarDock.
        // An armed Enterprise goes straight to the arms ask below (observed: one with 16k fighters and 496 shields took a
        // 200k upkeep gift first, then waited another 18 minutes for the 1M it actually needed).
        bool armedEnterprise = snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
            snapshot.Ship?.Fighters is >= 500;
        bool upkeepNeed = credits < UpkeepNeedCredits && !armedEnterprise &&
            (snapshot.HoldsTotal is < 60 || snapshot.Ship?.Fighters is < 2_000 || snapshot.Shields is < 500);
        // Growth: alignment is per player, and members below the commission line spend everything on torpedoes and
        // arms; a very rich mate (the commissioned Enterprise earns ~1M an hour with a full bank) funds them.
        bool savingForEnterpriseNow = snapshot.Alignment is >= CommissionMinimumAlignment &&
            snapshot.Experience is >= EnterpriseMinimumExperience &&
            snapshot.Ship?.ShipType?.Contains("Constellation", StringComparison.OrdinalIgnoreCase) == true;
        bool growthNeed = !upkeepNeed &&
            (credits < GrowthNeedCredits &&
             (snapshot.Alignment is < CommissionMinimumAlignment || snapshot.Experience is < EnterpriseMinimumExperience) ||
             savingForEnterpriseNow && credits < 380_000 + LadderArmingMargin);
        // Arms: the goal is every member fully upgraded. World Trade earns the corp's Enterprise ~10M an hour while
        // the others trade ~150k, so an Enterprise short of a full fighter load asks a very rich mate for 1M at a time.
        bool armsNeed = !upkeepNeed && !growthNeed &&
            snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
            (snapshot.Ship?.Fighters is < 50_000 ||
             // Stripped shields count too (observed: a Breen Scout left an Enterprise at 136 shields for an hour).
             snapshot.Shields is < 1_000) &&
            credits < 600_000;
        if (armsNeed)
        {
            // Only while some mate can actually pay; otherwise fall through to normal trading.
            IReadOnlyList<AgentTeamStatus> armsDonors = await teamStore.GetRecentTeamMembersAsync(
                teamId, currentAgentId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            armsNeed = armsDonors.Any(mate => mate.Credits >= ArmsDonorMinimumCredits);
        }
        growthNeed |= armsNeed; // same 10-minute wait and 30-minute pause as growth funds
        if (!GameplayRewardCalculator.IsEscapePod(snapshot) &&
            (upkeepNeed || growthNeed) &&
            DateTimeOffset.UtcNow >= _team.UpkeepPausedUntil)
        {
            IReadOnlyList<AgentTeamStatus> mates = await teamStore.GetRecentTeamMembersAsync(
                teamId, currentAgentId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            // A bare hull returns to StarDock and waits whether or not a rich mate is reporting right now (observed: the
            // only donor went quiet, the hold lapsed, and a fresh Enterprise with 298 fighters and 1 shield went trading).
            bool bareNow = upkeepNeed && (snapshot.Ship?.Fighters is < 500 || snapshot.Shields is < 100);
            if (bareNow || mates.Any(mate => mate.Credits >= (armsNeed ? ArmsDonorMinimumCredits : growthNeed ? GrowthDonorMinimumCredits : UpkeepDonorMinimumCredits)))
            {
                _team.UpkeepWaitStartedAt ??= DateTimeOffset.UtcNow;
                // A bare hull never gives up waiting while a mate can fund it (observed: a rescued member left
                // StarDock in an unarmed HoloShip, a Breen warped in, and the character was destroyed for good).
                bool bareHull = snapshot.Ship?.Fighters is < 500 || snapshot.Shields is < 100;
                // Growth money is optional: an armed member waits 10 minutes, then trades for itself (observed: three
                // members idled at StarDock while the only donor was boxed in a dead-end pocket by a roaming alien).
                // Arms gifts come from the World Trade earner, often far from StarDock: a 10-minute wait ended just before
                // it arrived (observed: asked 23:37, left 23:47, donor docked moments later and gave up at 23:55).
                if (!bareHull && DateTimeOffset.UtcNow - _team.UpkeepWaitStartedAt > TimeSpan.FromMinutes(armsNeed ? 25 : growthNeed ? 10 : 20))
                {
                    _team.UpkeepWaitStartedAt = null;
                    _team.UpkeepPausedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                    return null;
                }
                if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
                {
                    await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    sessionState.WorldTradeModeStarted = false;
                    sessionState.ActiveScriptObjective = null;
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
                if (sector != dock)
                {
                    return sessionState.Travel is null
                        ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                            "StarDock", "Meet a corp mate at StarDock for upkeep funds.", cancellationToken).ConfigureAwait(false)
                        : null;
                }
                // At the dock, a bare hull first arms with its own money (observed: a new HoloShip with 0 fighters,
                // 0 shields and 57k credits waited half an hour because no mate had 600k to give).
                // Once per 20 minutes only: a 31k HoloShip with 397 fighters kept "arming itself" with ~6k budgets and
                // never asked the corp for help.
                if (bareHull && credits >= 30_000 && DateTimeOffset.UtcNow - _bareSelfOutfitAt > TimeSpan.FromMinutes(20))
                {
                    _bareSelfOutfitAt = DateTimeOffset.UtcNow;
                    return null;
                }
                if (DateTimeOffset.UtcNow >= _team.NextNeedPostAt)
                {
                    _team.NextNeedPostAt = DateTimeOffset.UtcNow.AddMinutes(10);
                    await PostTeamAsync(currentAgentId, "need", $"{currentAgentId}|{dock}|{(armsNeed ? ArmsAmount : growthNeed ? GrowthAmount : UpkeepAmount)}", cancellationToken)
                        .ConfigureAwait(false);
                }
                statusStore?.SetActivity(currentAgentId, "Waiting at StarDock for a corp mate's upkeep funds", situation);
                return AutonomousTestActionResult.Handled;
            }
        }
        else
        {
            _team.UpkeepWaitStartedAt = null;
        }

        // Donor: the richest armed member among those reporting (status board), when anyone needs funds.
        var open = _team.Needs.Where(need => DateTimeOffset.UtcNow - need.Value.At < TimeSpan.FromMinutes(40) &&
                                             !string.Equals(need.Key, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                                             // Claimed by another donor in the last 30 minutes: not ours (pods were
                                             // funded twice once, and spent it all on an unarmed hull).
                                             !(_team.Claims.TryGetValue(need.Key, out var claim) &&
                                               !string.Equals(claim.Donor, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                                               DateTimeOffset.UtcNow - claim.At < TimeSpan.FromMinutes(30)) &&
                                             // Only needs this member can actually pay: a claim it cannot honour
                                             // locks the real donor out for 30 minutes (observed with growth asks).
                                             CanFundNeed(need.Key, credits))
            .ToArray();
        if (open.Length == 0 || credits < RescueDonorMinimumCredits || GameplayRewardCalculator.IsEscapePod(snapshot))
        {
            return null;
        }
        IReadOnlyList<AgentTeamStatus> board = await teamStore.GetRecentTeamMembersAsync(
            teamId, currentAgentId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        if (board.Any(member => member.Credits > credits && member.Credits >= RescueDonorMinimumCredits &&
                                !open.Any(need => string.Equals(need.Key, member.AgentId, StringComparison.OrdinalIgnoreCase))))
        {
            return null; // A richer member will fund it.
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        // Fly to the first pod's sector (it waits there); corp transfers need both in one sector.
        var target = open.FirstOrDefault(need => _team.NeedSectors.ContainsKey(need.Key));
        if (target.Key is null || !_team.NeedSectors.TryGetValue(target.Key, out int podAt))
        {
            return null;
        }
        if (!(_team.Claims.TryGetValue(target.Key, out var ownClaim) &&
              string.Equals(ownClaim.Donor, currentAgentId, StringComparison.OrdinalIgnoreCase)))
        {
            _team.Claims[target.Key] = (currentAgentId, DateTimeOffset.UtcNow);
            await PostTeamAsync(currentAgentId, "claim", target.Key, cancellationToken).ConfigureAwait(false);
        }
        if (sector != podAt)
        {
            // Funding a waiting mate outranks any other trip (observed: two 1M asks went unanswered while the 17M donor
            // kept "resuming the decided move" to an unrelated sector, and this routine yielded to that travel).
            if (sessionState.Travel is { } otherTrip && otherTrip.Destination.Sector != podAt)
            {
                sessionState.Travel = null;
            }
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, podAt,
                    "pod", $"Fly to sector {podAt} to fund a corp mate's new ship.", cancellationToken).ConfigureAwait(false)
                : null;
        }
        var needy = target;
        if (DateTimeOffset.UtcNow < _team.BlockedUntil)
        {
            return AutonomousTestActionResult.Handled;
        }
        string recipient = _team.TraderNames.GetValueOrDefault(needy.Key) ?? needy.Value.Alias;
        long amount = _team.NeedAmounts.GetValueOrDefault(needy.Key, RescueAmount);
        if (amount >= GrowthAmount && credits < GrowthDonorMinimumCredits)
        {
            return null; // Growth funds come only from a very rich member.
        }
        if (amount > RescueAmount && credits < UpkeepDonorMinimumCredits)
        {
            return null; // Upkeep comes from members with plenty to spare.
        }
        IReadOnlyList<string> given = await corp.GiveCreditsToCorpMateAsync(currentAgentId, recipient, amount, cancellationToken)
            .ConfigureAwait(false);
        if (!given.Any(line => line.Contains("How much to transfer", StringComparison.OrdinalIgnoreCase)))
        {
            // The recipient was not offered (not in this sector yet): try again shortly, but give up after 10 minutes
            // (observed: the corp's main earner waited 15+ minutes for a mate that had re-armed on its own and left).
            _team.DonorWaitStartedAt ??= DateTimeOffset.UtcNow;
            if (DateTimeOffset.UtcNow - _team.DonorWaitStartedAt > TimeSpan.FromMinutes(10))
            {
                _team.DonorWaitStartedAt = null;
                _team.Needs.Remove(needy.Key);
                _team.NeedAmounts.Remove(needy.Key);
                statusStore?.SetActivity(currentAgentId, $"{recipient} never arrived; dropped the funding request", situation);
                return null;
            }
            _team.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            statusStore?.SetActivity(currentAgentId, $"{recipient} is not here yet; waiting to transfer credits", situation);
            return AutonomousTestActionResult.Handled;
        }
        _team.DonorWaitStartedAt = null;
        _team.NeedAmounts.Remove(needy.Key);
        _team.Needs.Remove(needy.Key);
        sessionState.LastWorldTradeAttemptSector = null; // free to resume World Trade at StarDock after giving
        await PostTeamAsync(currentAgentId, "funded", needy.Key, cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Funded a corp mate's new ship", "GiveCredits",
            $"Gave {amount:N0} credits to {recipient}: " + string.Join(" | ", given.TakeLast(4)));
    }

    private const int TeamMessageBatchSize = 500; // SqliteAgentTeamStore.GetMessagesAsync's LIMIT

    private async Task<AutonomousTestActionResult?> TryRunTeamCorporationAsync(
        string currentAgentId,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            teamStore is null ||
            !allowGameActions ||
            gameScriptRunner is not IAutonomousPlanetOperations corp ||
            DateTimeOffset.UtcNow < _team.NextCheckAt ||
            DateTimeOffset.UtcNow < _team.BlockedUntil ||
            situation.Snapshot is not { } snapshot ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        _team.NextCheckAt = DateTimeOffset.UtcNow.AddSeconds(15);
        await LoadTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);

        // Read the channel: everything since the last message seen (the whole history on the first pass). The store
        // returns at most 500 per call, so keep reading until caught up (observed 2026-11-26: with 1,700 messages a
        // restarted member needed a minute of passes, and claimed the Soyuz before reading that a mate flew it).
        IReadOnlyList<AgentTeamMessage> batch;
        var unread = new List<AgentTeamMessage>();
        do
        {
            batch = await teamStore.GetMessagesAsync(teamId, unread.Count > 0 ? unread[^1].Id : _team.LastMessageId, cancellationToken)
                .ConfigureAwait(false);
            unread.AddRange(batch);
        }
        while (batch.Count >= TeamMessageBatchSize);
        _team.CaughtUp = true;
        foreach (AgentTeamMessage message in unread)
        {
            _team.LastMessageId = message.Id;
            switch (message.Kind)
            {
                case "hello":
                    _team.Members[message.FromAgentId] = message.Body;
                    _team.FirstHelloAt ??= message.SentAt;
                    break;
                case "corp":
                    // "number|password|channel" from the leader.
                    string[] parts = message.Body.Split('|');
                    if (parts.Length == 3 &&
                        int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                        int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int channel))
                    {
                        _team.CorpNumber = number;
                        _team.CorpPassword = parts[1];
                        _team.Channel = channel;
                        // The leader posts its corp only after the creation set the password: its own message is proof
                        // (a lost profile must not make the founder leave, and so dissolve, the corporation).
                        if (string.Equals(message.FromAgentId, currentAgentId, StringComparison.OrdinalIgnoreCase))
                        {
                            _team.CorpVerified = true;
                        }
                    }
                    break;
                case "class0":
                    if (message.Body.Split('|') is [var portSectorText, var portName] &&
                        int.TryParse(portSectorText, NumberStyles.None, CultureInfo.InvariantCulture, out int portSector) &&
                        portSector > 0)
                    {
                        _team.ClassZeroPorts[portSector] = portName;
                    }
                    break;
                case "soyuz":
                    // The first member to claim the corp's capture ship (Soyuz Destroyer) keeps it; others stay put.
                    _team.SoyuzPilot ??= message.FromAgentId;
                    break;
                case "joined":
                    _team.JoinedMembers.Add(message.FromAgentId);
                    break;
                case "ships":
                    _team.ShipCatalog = message.Body;
                    break;
                case "need":
                    // "agentId|alias" from a member in an escape pod.
                    // "agentId|sector": the pod waits there.
                    string[] needParts = message.Body.Split('|');
                    if (needParts.Length == 3 &&
                        long.TryParse(needParts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long askedAmount))
                    {
                        _team.NeedAmounts[needParts[0]] = askedAmount;
                    }
                    else if (needParts.Length == 2)
                    {
                        _team.NeedAmounts.Remove(needParts[0]); // A pod's request: the rescue amount, not an old ask.
                    }
                    if (needParts.Length >= 2)
                    {
                        _team.Needs[needParts[0]] = (needParts[1], message.SentAt);
                        if (int.TryParse(needParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int podSector))
                        {
                            _team.NeedSectors[needParts[0]] = podSector;
                        }
                    }
                    break;
                case "colonize":
                    _team.ColonizeClaim = (message.Body.Trim(), message.SentAt);
                    break;
                case "colonize-full":
                    // Every home planet is at its productive limit: the CEO stops assigning a colonizer for a while.
                    // Only a post backed by the farm displays counts; "|verified" posts mistook running out of fuel.
                    if (message.Body.EndsWith(ColonizeFullMarker, StringComparison.Ordinal) &&
                        DateTimeOffset.UtcNow - message.SentAt < TimeSpan.FromHours(6))
                    {
                        _colonizeFullUntil = message.SentAt.AddHours(6);
                    }
                    break;
                case "ship":
                    if (message.Body.Split('|') is [var reportedType, ..] && reportedType.Length > 0)
                    {
                        _team.ShipTypes[message.FromAgentId] = reportedType;
                    }
                    if (message.Body.Split('|') is [_, var postedFighters, ..] &&
                        int.TryParse(postedFighters, NumberStyles.None, CultureInfo.InvariantCulture, out int mateFighters))
                    {
                        _team.ShipFighters[message.FromAgentId] = mateFighters;
                    }
                    if (message.Body.Split('|') is [_, _, var reportedExperience] &&
                        long.TryParse(reportedExperience, NumberStyles.None, CultureInfo.InvariantCulture, out long mateExperience))
                    {
                        _team.Experience[message.FromAgentId] = mateExperience;
                    }
                    break;
                case "fleet-specs":
                    // The CEO's ship research, in parts; later parts add to (and replace) what is known.
                    foreach (ShipSpec spec in CorpFleetPlanner.ParseSpecPost(message.Body))
                    {
                        _team.ShipSpecs.RemoveAll(known => string.Equals(known.Name, spec.Name, StringComparison.OrdinalIgnoreCase));
                        _team.ShipSpecs.Add(spec);
                    }
                    break;
                case "ship-odds":
                    // A fight's sample: "hull;defensive odds;fighters killed". Counted only here (members read their own
                    // posts back), so a restart's replay rebuilds the same averages.
                    if (message.Body.Split(';') is [var oddsHull, var oddsText, var killedText] &&
                        double.TryParse(oddsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double sampleOdds) &&
                        long.TryParse(killedText, NumberStyles.None, CultureInfo.InvariantCulture, out long sampleKilled) &&
                        sampleOdds > 0 && sampleKilled > 0)
                    {
                        (double sum, long killed) = _team.AlienOdds.GetValueOrDefault(oddsHull);
                        _team.AlienOdds[oddsHull] = (sum + sampleOdds * sampleKilled, killed + sampleKilled);
                    }
                    break;
                case "fleet":
                    // The CEO's hull order: "member|ship|reason" (ship empty: keep the current one).
                    if (message.Body.Split('|') is [var orderedMember, var orderedShip, ..])
                    {
                        _team.FleetOrders[orderedMember] = orderedShip;
                        _team.FleetPostedAt[orderedMember] = message.SentAt;
                        _team.FleetFrom[orderedMember] = message.FromAgentId;
                    }
                    break;
                case "role":
                    // The leader is elected only after this replay (observed 2026-11-26: a restarted member dropped
                    // every role message, ran with no role and so did everything); hold them until it is known.
                    _pendingRoles.Add(message);
                    break;
                case "defense":
                    // Mates' deployments: "home sector now N", "gate sector X now holds N".
                    if (Regex.Match(message.Body, @"home sector now (?<n>[\d,]+)") is { Success: true } homeCount &&
                        int.TryParse(homeCount.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out int homeFighters))
                    {
                        _knownHomeSectorFighters = Math.Max(_knownHomeSectorFighters ?? 0, homeFighters);
                    }
                    if (Regex.Match(message.Body, @"gate sector \d+ now holds (?<n>[\d,]+)") is { Success: true } gateCount &&
                        int.TryParse(gateCount.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out int gateFighters))
                    {
                        _knownGateFighters = Math.Max(_knownGateFighters ?? 0, gateFighters);
                    }
                    break;
                case "citadel":
                case "treasury":
                    // "... Citadel treasury contains N credits ..." / "... the Treasury has N": every member learns the
                    // corp's reserve, which sizes the home defense (observed 2026-11-26: a member that had never seen
                    // the treasury itself sized it from its own 9M and stopped at the 10,000 minimums).
                    // Bus posts are cut at 400 characters: a number running to the very end may be truncated.
                    if (TreasuryBalanceLine.Matches(message.Body).LastOrDefault(match => match.Index + match.Length < message.Body.TrimEnd().Length)
                            is { } balanceMatch &&
                        long.TryParse(balanceMatch.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None,
                            CultureInfo.InvariantCulture, out long sharedTreasury))
                    {
                        _lastTreasuryBalance = sharedTreasury;
                    }
                    break;
                case "port":
                    // "sector|pattern|product|units": a mate found nothing left to invest in that product. Skip it too
                    // (observed 2026-11-26: three members probed port 22199's maxed Equipment within the hour, and
                    // every restart forgot the in-memory list; the bus is replayed at login, so this persists).
                    string[] portParts = message.Body.Split('|');
                    // A fifth "maxed" field: the poster filled the product to its maximum (e.g. "57" of max 57).
                    if (portParts.Length >= 4 &&
                        (portParts[3].Trim() == "0" || portParts.Length >= 5 && portParts[4].Trim() == "maxed") &&
                        int.TryParse(portParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int maxedSector) &&
                        portParts[2].Trim() switch { "Fuel Ore" => 1, "Organics" => 2, "Equipment" => 3, _ => 0 } is > 0 and var maxedProduct)
                    {
                        _portProductsMaxed.Add((maxedSector, maxedProduct));
                    }
                    break;
                case "funded":
                    _team.Needs.Remove(message.Body.Trim());
                    break;
                case "claim":
                    // "agentId": a donor is on the way; others leave that need alone for a while.
                    // First claim wins while it is fresh: two donors once claimed the same pod in the same second,
                    // the later message overwrote the earlier, and the pod waited an hour.
                    string claimed = message.Body.Trim();
                    if (!_team.Claims.TryGetValue(claimed, out var existingClaim) ||
                        message.SentAt - existingClaim.At >= TimeSpan.FromMinutes(30) ||
                        string.Equals(existingClaim.Donor, message.FromAgentId, StringComparison.OrdinalIgnoreCase))
                    {
                        _team.Claims[claimed] = (message.FromAgentId, message.SentAt);
                    }
                    break;
                case "trader":
                    _team.TraderNames[message.FromAgentId] = message.Body.Trim();
                    break;
                case "greeting":
                    _team.ChannelMembers.Add(message.FromAgentId);
                    break;
                case "distress":
                    // "caller|sector|alien name|alien ship|alien fighters"
                    if (message.Body.Split('|') is [var caller, var distressSectorText, var alienName, var alienShip, var alienFightersText] &&
                        int.TryParse(distressSectorText, NumberStyles.None, CultureInfo.InvariantCulture, out int distressSector) &&
                        int.TryParse(alienFightersText, NumberStyles.None, CultureInfo.InvariantCulture, out int alienFighters))
                    {
                        _team.Distress[caller] = new DistressCall(caller, distressSector, alienName, alienShip, alienFighters, message.SentAt);
                    }
                    break;
                case "distress-arrived":
                case "distress-failed":
                    if (message.Body.Split('|') is [var answeredCaller, ..] && _team.Distress.TryGetValue(answeredCaller, out DistressCall? answered))
                    {
                        if (message.Kind == "distress-failed")
                        {
                            _team.Distress.Remove(answeredCaller);
                        }
                        else
                        {
                            _team.Distress[answeredCaller] = answered with { AnsweredBy = message.FromAgentId };
                        }
                    }
                    break;
                case "escort-need":
                    // "requester|sector|target|label|trader|ship"
                    if (message.Body.Split('|') is [var needer, var needSectorText, var needTargetText, var needLabel, var needTrader, var needShip] &&
                        int.TryParse(needSectorText, NumberStyles.None, CultureInfo.InvariantCulture, out int needSector) &&
                        int.TryParse(needTargetText, NumberStyles.None, CultureInfo.InvariantCulture, out int needTarget))
                    {
                        _team.EscortNeeds[needer] = new EscortNeed(needer, needSector, needTarget, needLabel, needTrader, needShip, message.SentAt);
                    }
                    break;
                case "escort-ack":
                    if (_team.EscortNeeds.TryGetValue(message.Body.Trim(), out EscortNeed? acked) && acked.AckedBy is null)
                    {
                        _team.EscortNeeds[acked.Requester] = acked with { AckedBy = message.FromAgentId };
                    }
                    break;
                case "escort-done":
                case "escort-cancel":
                    if (message.Body.Split('|') is [var closedFor, ..])
                    {
                        _team.EscortNeeds.Remove(closedFor);
                        if (string.Equals(closedFor, agentId, StringComparison.OrdinalIgnoreCase) && _escortRequest is not null)
                        {
                            // Our escort ended: delivered (carry on from here) or called off (travel on our own).
                            _escortRequest = null;
                            if (message.Kind == "escort-cancel")
                            {
                                _escortBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                            }
                        }
                    }
                    break;
                case "home":
                    string[] homeParts = message.Body.Split('|');
                    if (homeParts.Length == 2 &&
                        int.TryParse(homeParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int homeSector) &&
                        int.TryParse(homeParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int homeGate))
                    {
                        // First home posted wins, so members never split between two bubbles.
                        _team.HomeSector ??= homeSector;
                        _team.HomeGate ??= homeGate;
                    }
                    break;
                case "threat":
                    // A strong alien was seen there: aliens roam, so the sector is shunned for half an hour.
                    if (int.TryParse(message.Body.Split('|')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int threatSector) &&
                        DateTimeOffset.UtcNow - message.SentAt < CombatSectorAvoidDuration)
                    {
                        _combatSectors[threatSector] = message.SentAt + CombatSectorAvoidDuration;
                        if (Regex.Match(message.Body, @"(?<n>[\d,]+) fighters") is { Success: true } threatFighters &&
                            int.TryParse(threatFighters.Groups["n"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                                NumberStyles.None, CultureInfo.InvariantCulture, out int reportedFighters))
                        {
                            _team.Threats[threatSector] = (reportedFighters, message.SentAt, message.Body);
                        }
                    }
                    break;
                case "bank":
                    _team.BankHelpPosted = true;
                    break;
                case "avoid":
                    // A corp mate retreated from (or was mined in) this sector: everyone routes around it.
                    if (int.TryParse(message.Body.Split('|')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int avoidSector))
                    {
                        _team.AvoidSectors.Add(avoidSector);
                    }
                    break;
                case "unavoid":
                    // A corp mate's scans showed a once-avoided sector clear: drop it, and rebuild this ship's list.
                    if (int.TryParse(message.Body.Split('|')[0], NumberStyles.None, CultureInfo.InvariantCulture, out int clearSector) &&
                        _team.AvoidSectors.Remove(clearSector) | _serverAvoidedSectors.TryRemove(clearSector, out _) &&
                        !string.Equals(message.FromAgentId, currentAgentId, StringComparison.OrdinalIgnoreCase))
                    {
                        _computerAvoidRebuildPending = true;
                    }
                    break;
            }
            if (string.Equals(message.FromAgentId, currentAgentId, StringComparison.OrdinalIgnoreCase))
            {
                if (message.Kind == "hello") { _team.HelloSent = true; }
                if (message.Kind == "vote") { _team.VoteSent = true; }
                if (message.Kind == "greeting") { _team.GreetingSent = true; }
            }
        }

        string alias = snapshot.Ship?.Owner is { Length: > 0 } owner ? owner : _homePlanetName ?? currentAgentId;
        // "Trader Name    : Chief Warrant Officer VORTEXCLIMB": corp transfers ask by this name, not the ship's.
        if (situation.RecentServerText
                .Select(line => System.Text.RegularExpressions.Regex.Match(line.Text, @"^\s*Trader Name\s*:\s*(?<name>.+?)\s*$"))
                .LastOrDefault(match => match.Success) is { } traderLine)
        {
            string traderName = traderLine.Groups["name"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
            if (!string.Equals(_team.OwnTraderName, traderName, StringComparison.Ordinal))
            {
                _team.OwnTraderName = traderName;
                await PostTeamAsync(currentAgentId, "trader", traderName, cancellationToken).ConfigureAwait(false);
            }
        }
        if (!_team.HelloSent)
        {
            _team.HelloSent = true;
            await PostTeamAsync(currentAgentId, "hello",
                $"{alias}: signed on in sector {snapshot.CurrentSector}, {snapshot.SynchronizedCredits:N0} credits, flying a {EpisodeGoalEvaluator.ShipClassOf(snapshot.Ship?.ShipType) ?? "ship"}.",
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        // Leader: the first to sign on (lowest agent id) once everyone is here, or after a wait with at least two.
        if (_team.Leader is null && _team.Members.Count > 0 &&
            (_team.Members.Count >= TeamSize ||
             _team.Members.Count >= 2 && DateTimeOffset.UtcNow - _team.FirstHelloAt >= TeamElectionWait))
        {
            _team.Leader = _team.Members.Keys.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).First();
            await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        if (_team.Leader is null)
        {
            statusStore?.SetActivity(currentAgentId, $"Team: {_team.Members.Count}/{TeamSize} members signed on; waiting to elect a leader", situation);
            return null;
        }
        ApplyPendingRoles();
        if (!_team.VoteSent)
        {
            _team.VoteSent = true;
            await PostTeamAsync(currentAgentId, "vote",
                $"{alias}: I vote {_team.Leader} as corporation leader ({_team.Members.Count} of us signed on).", cancellationToken)
                .ConfigureAwait(false);
        }

        bool isLeader = string.Equals(_team.Leader, currentAgentId, StringComparison.OrdinalIgnoreCase);
        int? inCorp = snapshot.CorporationId is > 0 ? snapshot.CorporationId : null;

        // A corporation that is not the team's (a member created one by mistake, or the leader's creation never
        // set the shared password) is left first; joining with a wrong password costs alignment.
        bool wrongCorp = inCorp is { } currentCorp &&
                         (isLeader ? !_team.CorpVerified : _team.CorpNumber is { } teamCorp && currentCorp != teamCorp);
        if (wrongCorp && _team.LeaveAttempts < 3)
        {
            _team.LeaveAttempts++;
            IReadOnlyList<string> left = await corp.LeaveCorporationAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            _team.BlockedUntil = DateTimeOffset.UtcNow.AddSeconds(15);
            statusStore?.RecordDecision(currentAgentId, "Left a stray corporation", "LeaveCorporation",
                $"Left corporation #{inCorp} (not the team's): " + string.Join(" | ", left.TakeLast(4)), situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (isLeader && _team.CorpNumber is null)
        {
            if (inCorp is { } existing && _team.CorpVerified && _team.CorpPassword is { } knownPassword && _team.Channel is { } knownChannel)
            {
                _team.CorpNumber = existing;
                await PostTeamAsync(currentAgentId, "corp", $"{existing}|{knownPassword}|{knownChannel}", cancellationToken).ConfigureAwait(false);
                return null;
            }
            if (inCorp is null && _team.CorpAttempts < 3)
            {
                _team.CorpAttempts++;
                _team.CorpPassword ??= Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
                _team.Channel ??= System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000, 60000);
                IReadOnlyList<string> created = await corp.CreateCorporationAsync(currentAgentId, "Meridian Collective", _team.CorpPassword, cancellationToken)
                    .ConfigureAwait(false);
                // Only a creation that reached the password question set the password the team is told.
                _team.CorpVerified = created.Any(line => line.Contains("Password", StringComparison.OrdinalIgnoreCase)) &&
                                     !created.Any(line => line.Contains("only be on one Corp", StringComparison.OrdinalIgnoreCase));
                _team.BlockedUntil = DateTimeOffset.UtcNow.AddSeconds(20);
                await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                statusStore?.RecordDecision(currentAgentId, "Corporation founded", "CreateCorporation",
                    "Leader founding the team corporation: " + string.Join(" | ", created.TakeLast(6)), situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            if (inCorp is { } founded && _team.CorpVerified && _team.CorpPassword is { } password && _team.Channel is { } channel)
            {
                _team.CorpNumber = founded;
                _team.Joined = true;
                await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                await PostTeamAsync(currentAgentId, "corp", $"{founded}|{password}|{channel}", cancellationToken).ConfigureAwait(false);
                await PostTeamAsync(currentAgentId, "joined", $"{alias}: founded corporation #{founded}; join with the shared password.", cancellationToken)
                    .ConfigureAwait(false);
                return null;
            }
            return null;
        }

        if (!isLeader && _team.CorpNumber is { } corpNumber && _team.CorpPassword is { } corpPassword &&
            inCorp != corpNumber && _team.CorpAttempts < 4)
        {
            _team.CorpAttempts++;
            IReadOnlyList<string> joined = await corp.JoinCorporationAsync(currentAgentId, corpNumber, corpPassword, cancellationToken)
                .ConfigureAwait(false);
            _team.BlockedUntil = DateTimeOffset.UtcNow.AddSeconds(20);
            statusStore?.RecordDecision(currentAgentId, "Joined the corporation", "JoinCorporation",
                $"Joining corporation #{corpNumber}: " + string.Join(" | ", joined.TakeLast(6)), situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (isLeader && _team.CorpVerified && inCorp is { } ledCorp && _team.CorpNumber == ledCorp && !_team.Joined)
        {
            // The founder is a member too: it tunes the private channel and greets like everyone else.
            _team.Joined = true;
            await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        if (!isLeader && _team.CorpNumber is { } memberCorp && inCorp == memberCorp && !_team.Joined)
        {
            _team.Joined = true;
            await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            await PostTeamAsync(currentAgentId, "joined", $"{alias}: joined corporation #{memberCorp}.", cancellationToken).ConfigureAwait(false);
        }

        if (_team.Joined && _team.Channel is { } privateChannel && !_team.ChannelSet && _team.ChannelAttempts < 3)
        {
            _team.ChannelAttempts++;
            IReadOnlyList<string> tuned = await corp.SetSubspaceChannelAsync(currentAgentId, privateChannel, cancellationToken).ConfigureAwait(false);
            // Only a settings display that shows the new channel counts (a backed-out menu once left it unset).
            _team.ChannelSet = tuned.Any(line => line.Contains(privateChannel.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            await SaveTeamAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (_team.Joined && _team.ChannelSet && !_team.GreetingSent)
        {
            _team.GreetingSent = true;
            await corp.SendSubspaceMessageAsync(currentAgentId, $"{alias} reporting in on the corp channel.", cancellationToken)
                .ConfigureAwait(false);
            await PostTeamAsync(currentAgentId, "greeting", $"{alias}: said hello on the private sub-space channel.", cancellationToken)
                .ConfigureAwait(false);
            return null;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // New-player goals chosen by the harness episode: colonize a Genesis planet, or go evil with Sell-Steal-Move.
    // ------------------------------------------------------------------------------------------------------------

    private const long NewPlayerGenesisBudget = 25_000;
    private const int NewPlayerEvilShields = 50;
    private const long NewPlayerEvilShieldBudget = 20_000;
    private const int NewPlayerEvilShieldPoints = 150;
    // Mombot: safe steal holds = experience / (30 x Steal Factor%) - 1; Game E's Steal Factor is 70%.
    private const int NewPlayerStealFactor = 21;
    private static readonly System.Text.RegularExpressions.Regex SectorPortClassLine =
        new(@"^\s*Ports?\s*:\s*.+?,\s*Class\s+(?<class>\d+)\s*\((?<trade>[BS]{3})\)", RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex SectorHeaderLine = new(@"^\s*Sector\s*:\s*(?<sector>\d+)", RegexOptions.Compiled);

    private sealed class NewPlayerGoalState
    {
        public bool Loaded { get; set; }
        public string Stage { get; set; } = "None";
        public int? PlanetSector { get; set; }
        public string? PlanetName { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }
        public Dictionary<int, DateTimeOffset> StealBlockedUntil { get; } = [];
        public int Steals { get; set; }
        public int? SeedSaleSector { get; set; }
        public int? LastAttackSector { get; set; }
        public int ShieldAttempts { get; set; }
        public int Busts { get; set; }
    }

    private readonly NewPlayerGoalState _newPlayer = new();

    /// <summary>World Trade wanders and trades on its own; it would keep the ship from the colonize/SSM steps.</summary>
    private bool NewPlayerGoalBlocksWorldTrade() =>
        // The interdictor hunter stays on patrol with its generator on (World Trade would need it off, and a 40-hold
        // Soyuz earns little there); it trades at ports normally instead.
        _flyingInterdictorHunter ||
        _errandStage != "None" ||
        episodeSupervisor?.Options.Goal switch
        {
            EpisodeGoal.NewPlayerColonize => _newPlayer.Stage != "Colonized",
            EpisodeGoal.NewPlayerSsm => true,
            _ => false
        };

    private bool _flyingInterdictorHunter;

    /// <summary>The B/S trade string ("SBB") of the port in <paramref name="sector"/> from its latest display.</summary>
    private static string? GetDisplayedPortTrade(GameSituationReport situation, int sector)
    {
        int? displayed = null;
        string? trade = null;
        foreach (var line in situation.RecentServerText)
        {
            if (SectorHeaderLine.Match(line.Text) is { Success: true } header)
            {
                displayed = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
                if (displayed == sector)
                {
                    trade = null;
                }
            }
            else if (displayed == sector && SectorPortClassLine.Match(line.Text) is { Success: true } port)
            {
                trade = port.Groups["trade"].Value;
            }
        }
        return trade;
    }

    private static readonly System.Text.RegularExpressions.Regex HomePlanetLine =
        new(@"^\s*Planet #\d+ in sector (?<sector>\d+): (?<name>.+?)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private string? _homePlanetName;

    private static readonly System.Text.RegularExpressions.Regex SectorPlanetsLine =
        new(@"^\s*Planets\s*:\s*(?<list>.+)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The character's starting home planet: the planet shown after "your very own home planet" at creation, or the
    /// login profile's home-planet name in a sector display ("Planets : (M) EchelonEra").
    /// </summary>
    private (int Sector, string Name)? FindHomePlanet(GameSituationReport situation)
    {
        bool homeOffered = false;
        int? displayedSector = null;
        foreach (var line in situation.RecentServerText)
        {
            if (SectorHeaderLine.Match(line.Text) is { Success: true } header)
            {
                displayedSector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
            }
            else if (_homePlanetName is { } homeName &&
                     displayedSector is { } shownSector &&
                     SectorPlanetsLine.Match(line.Text) is { Success: true } planetsLine &&
                     planetsLine.Groups["list"].Value.Contains(homeName, StringComparison.OrdinalIgnoreCase))
            {
                return (shownSector, homeName);
            }
            if (line.Text.Contains("your very own home planet", StringComparison.OrdinalIgnoreCase) ||
                line.Text.Contains("name your home planet", StringComparison.OrdinalIgnoreCase))
            {
                homeOffered = true;
            }
            else if (homeOffered && HomePlanetLine.Match(line.Text) is { Success: true } planet)
            {
                return (int.Parse(planet.Groups["sector"].Value, CultureInfo.InvariantCulture), planet.Groups["name"].Value);
            }
        }
        return null;
    }

    private async Task LoadNewPlayerGoalAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (_newPlayer.Loaded || agentStore is null)
        {
            return;
        }
        _newPlayer.Loaded = true;
        AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }
        if (agent.Configuration.TryGetValue("NewPlayer:Stage", out string? stage) && !string.IsNullOrWhiteSpace(stage))
        {
            _newPlayer.Stage = stage;
        }
        if (agent.Configuration.TryGetValue("NewPlayer:PlanetSector", out string? planetSector) &&
            int.TryParse(planetSector, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedSector))
        {
            _newPlayer.PlanetSector = parsedSector;
        }
        if (agent.Configuration.TryGetValue("NewPlayer:PlanetName", out string? planetName) && !string.IsNullOrWhiteSpace(planetName))
        {
            _newPlayer.PlanetName = planetName;
        }
    }

    private async Task SaveNewPlayerGoalAsync(string currentAgentId, string journalKind, string journal, CancellationToken cancellationToken)
    {
        if (agentStore is null)
        {
            return;
        }
        try
        {
            AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (agent is not null)
            {
                agent.Configuration["NewPlayer:Stage"] = _newPlayer.Stage;
                agent.Configuration["NewPlayer:PlanetSector"] = _newPlayer.PlanetSector?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                agent.Configuration["NewPlayer:PlanetName"] = _newPlayer.PlanetName ?? string.Empty;
                await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
            }
            await agentStore.AppendJournalEntryAsync(
                currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, journalKind, journal),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not save new-player goal state for agent {AgentId}.", currentAgentId);
        }
    }

    private async Task<AutonomousTestActionResult?> TryRunNewPlayerGoalAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        bool? currentSectorIsFederationSpace,
        bool movementEnabled,
        CancellationToken cancellationToken)
    {
        EpisodeGoal? goal = episodeSupervisor?.Options.Goal;
        if (goal == EpisodeGoal.NewPlayerColonize &&
            allowGameActions &&
            _newPlayer.Stage == "Carrying" &&
            situation.CurrentPrompt is { } landedPrompt &&
            landedPrompt.Equals("Planet", StringComparison.OrdinalIgnoreCase) &&
            currentSector == _newPlayer.PlanetSector &&
            gameScriptRunner is IAutonomousPlanetOperations landedPlanets)
        {
            // Landed on the colony but the landing dialog lost track (a stale prompt): drop the colonists from here.
            try
            {
                await landedPlanets.LeaveColonistsAsync(currentAgentId, PlanetProduct.FuelOre, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await landedPlanets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            _newPlayer.Stage = "Colonized";
            string dropped = $"Landed the colonists on '{_newPlayer.PlanetName}' in sector {_newPlayer.PlanetSector} (Fuel Ore production).";
            await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", dropped, cancellationToken).ConfigureAwait(false);
            episodeSupervisor?.ReportMilestone(EpisodeMilestone.PlanetColonized, dropped);
            return RecordPlanetStep(currentAgentId, situation, "Planet colonized", "LeaveColonists", dropped);
        }
        // A ship without a scanner may not enter unexplored sectors, so long trips (Terra) stall until the
        // Density Scanner is bought (the early routine does that within minutes).
        bool scannerReady = situation.Snapshot?.DensityScannerInstalled is true || situation.Snapshot?.HoloScannerInstalled is true;
        if (goal is not (EpisodeGoal.NewPlayerColonize or EpisodeGoal.NewPlayerSsm) ||
            !scannerReady ||
            !allowGameActions ||
            !movementEnabled ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            currentSector is not { } sector ||
            DateTimeOffset.UtcNow < _newPlayer.BlockedUntil ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        if (sessionState.WorldTradeModeStarted)
        {
            // Started before this goal took over (or by an older build): stop it so the goal routine can act.
            if (NewPlayerGoalBlocksWorldTrade() && gameScriptRunner is not null)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                statusStore?.SetActivity(currentAgentId, $"World Trade stopped for the {goal} goal", situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            return null;
        }
        if (sessionState.Travel is { } arriving && arriving.Destination.Sector == sector)
        {
            sessionState.Travel = null;
        }
        if (sessionState.Travel is not null)
        {
            return null;
        }

        await LoadNewPlayerGoalAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        try
        {
            return goal == EpisodeGoal.NewPlayerColonize
                ? await TryRunNewPlayerColonizeAsync(currentAgentId, sessionState, situation, planets, sector, starDockSector,
                    currentSectorIsFederationSpace, snapshot, credits, cancellationToken).ConfigureAwait(false)
                : await TryRunNewPlayerSsmAsync(currentAgentId, sessionState, situation, planets, sector, starDockSector,
                    currentSectorIsFederationSpace, snapshot, credits, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _newPlayer.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerGoalError",
                $"{goal} step failed at sector {sector} (stage {_newPlayer.Stage}): {exception.Message}", cancellationToken)
                .ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, $"New-player {goal} step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private async Task<AutonomousTestActionResult?> TryRunNewPlayerColonizeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        IAutonomousPlanetOperations planets,
        int sector,
        int? starDockSector,
        bool? currentSectorIsFederationSpace,
        GameSnapshot snapshot,
        long credits,
        CancellationToken cancellationToken)
    {
        switch (_newPlayer.Stage)
        {
            case "None":
                // New characters here start with their own Class M home planet ("Planet #61 in sector 3975:
                // EchelonEra", shown at creation): colonize that instead of paying for a Genesis torpedo.
                if (FindHomePlanet(situation) is { } home)
                {
                    _newPlayer.Stage = "Planet";
                    _newPlayer.PlanetSector = home.Sector;
                    _newPlayer.PlanetName = home.Name;
                    string adopted = $"Colonizing the starting home planet '{home.Name}' in sector {home.Sector}; no Genesis torpedo needed.";
                    await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", adopted, cancellationToken).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Home planet adopted for colonizing", "AdoptHomePlanet", adopted);
                }
                if (credits < NewPlayerGenesisBudget || starDockSector is not { } dock)
                {
                    return null;
                }
                if (sector != dock)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                        "StarDock", "Buy a Genesis torpedo to start a colony.", cancellationToken).ConfigureAwait(false);
                }
                int bought = await planets.BuyStarDockHardwareAsync(currentAgentId, StarDockHardware.GenesisTorpedo, 1, cancellationToken)
                    .ConfigureAwait(false);
                if (bought < 1)
                {
                    _newPlayer.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                    return RecordPlanetStep(currentAgentId, situation, "Genesis torpedo not bought", "BuyGenesisTorpedo",
                        "StarDock sold no Genesis torpedo; trying again later.");
                }
                _newPlayer.Stage = "Genesis";
                await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", "Bought a Genesis torpedo at StarDock.", cancellationToken)
                    .ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Genesis torpedo bought", "BuyGenesisTorpedo",
                    "Bought a Genesis torpedo for the first colony.");

            case "Genesis":
                // Launch in the first sector outside FedSpace (no planets there yet); trading carries the ship on.
                if (sector <= 10 || sector == starDockSector || currentSectorIsFederationSpace is not false ||
                    planets.GetPlanetsInCurrentSector(currentAgentId, sector).Count > 0)
                {
                    return null;
                }
                string planetName = $"Colony {sector}";
                char? planetClass = await planets.LaunchGenesisTorpedoAsync(currentAgentId, planetName, corporate: false, cancellationToken)
                    .ConfigureAwait(false);
                _newPlayer.Stage = "Planet";
                _newPlayer.PlanetSector = sector;
                _newPlayer.PlanetName = planetName;
                string launched = $"Launched a Genesis torpedo in sector {sector}: planet '{planetName}' (Class {planetClass?.ToString() ?? "?"}).";
                await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", launched, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Genesis planet created", "LaunchGenesisTorpedo", launched);

            case "Planet":
                if (_newPlayer.PlanetSector is not { } planetSector || _newPlayer.PlanetName is not { } colonyName)
                {
                    _newPlayer.Stage = "Genesis";
                    return null;
                }
                int colonySector = planetSector;
                if (sector != TerraSectorNumber && snapshot.HoldsEmpty is { } empty && snapshot.HoldsTotal is { } total && empty < total)
                {
                    // Colonists need empty holds: sell what this port buys and jettison what is left.
                    IReadOnlyList<string> cleared = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken)
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Cleared holds for colonists", "ClearCargoHolds",
                        "Emptied the holds for Terra colonists: " + string.Join(" | ", cleared.TakeLast(3)));
                }
                if (sector != TerraSectorNumber)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, TerraSectorNumber,
                        "Terra", "Fetch colonists for the new planet.", cancellationToken).ConfigureAwait(false);
                }
                int groups = await planets.TakeColonistsAtTerraAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                _newPlayer.Stage = "Carrying";
                await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", $"Took {groups} colonist groups at Terra.", cancellationToken)
                    .ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Colonists boarded at Terra", "TakeColonists",
                    $"Took {groups} groups of colonists at Terra for '{colonyName}'.");

            case "Carrying":
                if (_newPlayer.PlanetSector is not { } carrySector || _newPlayer.PlanetName is not { } carryName)
                {
                    _newPlayer.Stage = "Genesis";
                    return null;
                }
                colonySector = carrySector;
                colonyName = carryName;
                if (sector != colonySector)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, colonySector,
                        colonyName, "Carry the colonists to the new planet.", cancellationToken).ConfigureAwait(false);
                }
                PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, colonyName, cancellationToken).ConfigureAwait(false);
                // Put them where each colonist produces the most (lowest colonists-per-unit).
                PlanetProduct product = report.Production
                    .Where(row => row.ColonistsPerUnit is > 0)
                    .OrderBy(row => row.ColonistsPerUnit)
                    .Select(row => (PlanetProduct?)row.Product)
                    .FirstOrDefault() ?? PlanetProduct.FuelOre;
                try
                {
                    await planets.LeaveColonistsAsync(currentAgentId, product, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                _newPlayer.Stage = "Colonized";
                string colonized = $"Landed the colonists on '{colonyName}' (Class {report.ClassLetter}) in sector {colonySector}, producing {product}.";
                await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerColonize", colonized, cancellationToken).ConfigureAwait(false);
                episodeSupervisor?.ReportMilestone(EpisodeMilestone.PlanetColonized, colonized);
                return RecordPlanetStep(currentAgentId, situation, "Planet colonized", "LeaveColonists", colonized);

            default:
                return null;
        }
    }

    private async Task<AutonomousTestActionResult?> TryRunNewPlayerSsmAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        IAutonomousPlanetOperations planets,
        int sector,
        int? starDockSector,
        bool? currentSectorIsFederationSpace,
        GameSnapshot snapshot,
        long credits,
        CancellationToken cancellationToken)
    {
        // Rob/Steal only open up with negative alignment. Turn evil the cheap way: charge some shields, then attack
        // a port outside FedSpace with one fighter at a time (-5 alignment each) until the alignment is negative.
        if (snapshot.Alignment is >= 0)
        {
            if (snapshot.Shields is not >= NewPlayerEvilShields)
            {
                if (credits < NewPlayerEvilShieldBudget || starDockSector is not { } dock)
                {
                    return null;
                }
                if (sector != dock)
                {
                    return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                        "StarDock", "Charge shields before attacking a port to turn evil.", cancellationToken).ConfigureAwait(false);
                }
                // The refurb routine keeps a 500k reserve meant for the established agent; buy directly instead.
                IReadOnlyList<string> shieldLines = await planets.BuyShieldPointsAsync(currentAgentId, NewPlayerEvilShieldPoints, cancellationToken)
                    .ConfigureAwait(false);
                // The snapshot lags the purchase; give it time, and stop retrying a menu that sold nothing.
                _newPlayer.ShieldAttempts++;
                _newPlayer.BlockedUntil = DateTimeOffset.UtcNow.AddSeconds(_newPlayer.ShieldAttempts >= 2 ? 600 : 60);
                await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerSsm",
                    $"Bought up to {NewPlayerEvilShieldPoints} shield points at StarDock before attacking a port: {string.Join(" | ", shieldLines.TakeLast(3))}", cancellationToken)
                    .ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Shields charged to turn evil", "BuyShields",
                    "Bought shields before a one-fighter port attack.");
            }

            bool attackablePort = sector > 10 && sector != starDockSector && currentSectorIsFederationSpace is false &&
                                  snapshot.Ship?.Fighters is >= 2 &&
                                  (gameWorldProvider is null ? null : await gameWorldProvider.GetPortClassAsync(sector, cancellationToken).ConfigureAwait(false)) is >= 1 and <= 8 &&
                                  _newPlayer.LastAttackSector != sector;
            if (!attackablePort)
            {
                return null; // Trading carries the ship to a port outside FedSpace.
            }
            _newPlayer.LastAttackSector = sector;
            IReadOnlyList<string> attack = await planets.AttackPortAsync(currentAgentId, 1, cancellationToken).ConfigureAwait(false);
            string attacked = $"Attacked the port in sector {sector} with 1 fighter to turn evil (alignment {snapshot.Alignment}): " +
                              string.Join(" | ", attack.TakeLast(6));
            await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerSsm", attacked, cancellationToken).ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Port attacked to turn evil", "AttackPort", attacked);
        }

        string? recordedTrade = gameWorldProvider is null
            ? null
            : await gameWorldProvider.GetPortClassAsync(sector, cancellationToken).ConfigureAwait(false) switch
            {
                1 => "BBS", 2 => "BSB", 3 => "SBB", 4 => "SSB", 5 => "SBS", 6 => "BSS", 7 => "SSS", 8 => "BBB",
                _ => null
            };
        if ((recordedTrade ?? GetDisplayedPortTrade(situation, sector)) is not { } trade ||
            snapshot.Experience is not { } experience ||
            snapshot.HoldsTotal is not { } holdsTotal)
        {
            return null;
        }
        int stealable = (int)Math.Min(holdsTotal, experience / NewPlayerStealFactor - 1);
        if (stealable < 1)
        {
            return null; // Too little experience to steal safely yet; trading earns it.
        }

        bool portBuysEquipment = trade[2] == 'B';
        bool portSellsEquipment = trade[2] == 'S';
        int equipmentAboard = snapshot.Equipment ?? 0;
        bool stealAllowedHere = !_newPlayer.StealBlockedUntil.TryGetValue(sector, out DateTimeOffset blockedUntil) ||
                                blockedUntil <= DateTimeOffset.UtcNow;

        // Pink-scripts SSM: at an Equipment buyer, sell what is aboard, then steal Equipment from the port's stock
        // (a buying port still holds some); the next buyer gets it sold and stolen again.
        if (portBuysEquipment && stealAllowedHere)
        {
            // Sell: everything this port buys goes, including the Equipment to steal back.
            IReadOnlyList<string> sold = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: false, cancellationToken)
                .ConfigureAwait(false);
            StealResult steal = await planets.StealProductAsync(currentAgentId, PlanetProduct.Equipment, stealable, cancellationToken)
                .ConfigureAwait(false);
            string summary = $"SSM at sector {sector} ({trade}): sold [{string.Join(" | ", sold.Where(text => text.Contains("credits", StringComparison.OrdinalIgnoreCase)).TakeLast(2))}], " +
                             $"steal {steal.Holds} Equipment -> {steal.Outcome}: {string.Join(" | ", steal.Lines.TakeLast(6))}";
            switch (steal.Outcome)
            {
                case StealOutcome.Success:
                    _newPlayer.Steals++;
                    // Move on before stealing here again (the port is watching).
                    _newPlayer.StealBlockedUntil[sector] = DateTimeOffset.UtcNow.AddMinutes(30);
                    await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerSsm", summary, cancellationToken).ConfigureAwait(false);
                    episodeSupervisor?.ReportMilestone(EpisodeMilestone.SsmStarted, summary);
                    return RecordPlanetStep(currentAgentId, situation, "Sold and stole Equipment (SSM)", "StealProduct", summary);
                case StealOutcome.Busted:
                    _newPlayer.Busts++;
                    _newPlayer.StealBlockedUntil[sector] = DateTimeOffset.MaxValue;
                    await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerSsm", summary, cancellationToken).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Busted stealing Equipment", "StealProduct", summary);
                default:
                    _newPlayer.StealBlockedUntil[sector] = DateTimeOffset.UtcNow.AddMinutes(30);
                    await SaveNewPlayerGoalAsync(currentAgentId, "NewPlayerSsm", summary, cancellationToken).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Steal not made", "StealProduct", summary);
            }
        }

        if (portSellsEquipment && equipmentAboard == 0 && _newPlayer.Steals == 0 &&
            snapshot.HoldsEmpty is { } holdsFree && snapshot.HoldsTotal is { } holdsAll && holdsFree < holdsAll &&
            _newPlayer.SeedSaleSector != sector)
        {
            // Trading filled the holds with other cargo: sell what this port buys to make room for Equipment.
            _newPlayer.SeedSaleSector = sector;
            IReadOnlyList<string> freed = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: false, cancellationToken)
                .ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Sold cargo to make room for SSM Equipment", "ClearCargoHolds",
                "Sold cargo at an Equipment seller before buying Equipment for SSM: " + string.Join(" | ", freed.TakeLast(3)));
        }
        if (portSellsEquipment && equipmentAboard == 0 && _newPlayer.Steals == 0 &&
            snapshot.HoldsEmpty is { } empty && empty >= 1)
        {
            // Seed the loop: Equipment to sell at the next port that buys it (and steal back there).
            int bought = await planets.BuyPortProductAsync(currentAgentId, PlanetProduct.Equipment, empty, cancellationToken)
                .ConfigureAwait(false);
            if (bought > 0)
            {
                return RecordPlanetStep(currentAgentId, situation, "Bought Equipment for SSM", "BuyEquipment",
                    $"Bought {bought} Equipment at sector {sector} ({trade}) to sell and steal back at an Equipment buyer.");
            }
        }

        return null;
    }

    // Latest "Selling" amounts from commerce reports, per sector and product (the map's copy can lag).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Sector, TradeProduct Product), (int Amount, DateTimeOffset At)> _reportedPortStock = new();
    private static readonly System.Text.RegularExpressions.Regex CommandPromptSectorLine =
        new(@"Command \[TL=[^\]]*\]:\[(?<sector>\d+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex CommerceSellingLine =
        new(@"^\s*(?<product>Fuel Ore|Organics|Equipment)\s+Selling\s+(?<amount>[\d,]+)\s", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void RecordCommerceReportStock(GameSituationReport situation)
    {
        int? promptSector = null;
        int? reportSector = null;
        foreach (var line in situation.RecentServerText)
        {
            if (CommandPromptSectorLine.Match(line.Text) is { Success: true } prompt)
            {
                promptSector = int.Parse(prompt.Groups["sector"].Value, CultureInfo.InvariantCulture);
                reportSector = null;
            }
            else if (SectorHeaderLine.Match(line.Text) is { Success: true } header)
            {
                promptSector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
                reportSector = null;
            }
            else if (line.Text.Contains("Commerce report for", StringComparison.OrdinalIgnoreCase))
            {
                reportSector = promptSector;
            }
            else if (reportSector is { } sector && CommerceSellingLine.Match(line.Text) is { Success: true } selling)
            {
                TradeProduct product = selling.Groups["product"].Value switch
                {
                    "Fuel Ore" => TradeProduct.FuelOre,
                    "Organics" => TradeProduct.Organics,
                    _ => TradeProduct.Equipment
                };
                int amount = int.Parse(selling.Groups["amount"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture);
                _reportedPortStock[(sector, product)] = (amount, line.ObservedAt);
            }
        }
    }

    private bool IsRecentlyLowStock(int sector, TradeProduct product, int? holdsTotal) =>
        _reportedPortStock.TryGetValue((sector, product), out var stock) &&
        DateTimeOffset.UtcNow - stock.At < TimeSpan.FromMinutes(30) &&
        stock.Amount < Math.Max(10, (holdsTotal ?? 0) / 3);

    private const string ImperialShipType = "Imperial StarShip";
    private const string StarterShipType = "Merchant Cruiser";
    private const int OutfitMinimumFighters = 200;
    private const int OutfitMinimumShields = 100;
    private const long OutfitMinimumCredits = 40_000;
    private const long OutfitCreditReserve = 25_000;
    private const long OutfitMaximumSpend = 150_000;
    private DateTimeOffset _outfitBlockedUntil;
    private DateTimeOffset _outfitFullUntil;
    private DateTimeOffset _holoBlockedUntil;
    private DateTimeOffset _transWarpBlockedUntil;
    private bool _transWarpOwned;
    private const long OutfitRichCredits = 300_000;
    private const long LadderArmingMargin = 60_000;
    private const long OutfitRichReserve = 150_000;
    private const long OutfitRichMaximumSpend = 400_000;

    /// <summary>Trade-in upgrades by ship class: Game E's Cruiser; Game X's Courier, then its Imperial-class Enterprise.</summary>
    private static readonly (string From, string To, long Budget, bool NeedsCommission)[] ShipLadder =
    [
        ("Merchant Cruiser", "Colonial Transport", 68_600, false),
        ("Peregrine Courier", "Colonial HoloShip", 90_000, false),
        // A destroyed member's way back (corp mates fund the pod at StarDock).
        ("Escape Pod", "Colonial HoloShip", 90_000, false),
        // Game X gives a destroyed character a Sydney Shuttle at the next login (30 holds, 250 fighters max, no
        // scanner); observed 2026-11-25: one sat in it for hours with 334k credits, "re-arming" to 250 fighters.
        ("Sydney Shuttle", "Colonial HoloShip", 90_000, false),
        // Game X: the Enterprise needs a Federal Commission; the Constellation (30,000 fighters, TransWarp) does not,
        // and hunting aliens in it raises the alignment a commission needs.
        ("Colonial HoloShip", "Constellation StarShip", 180_000, false),
        ("Constellation StarShip", "Enterprise StarShip", 380_000, true)
    ];
    private string? _noTransWarpDriveShipClass;
    private const string StarterUpgradeShipType = "Colonial Transport";
    // 63,600 for the ship; the Cruiser's trade-in (about 3-8k) plus this margin leaves credits to trade with.
    private const long StarterUpgradeBudget = 68_600;
    private const long ImperialShipBudget = 329_000;

    private sealed class ShipUpgradeState
    {
        public bool Loaded { get; set; }
        public bool Commissioned { get; set; }
        /// <summary>The starter ship was traded in; never again (the snapshot lags the purchase by a refresh).</summary>
        public bool StarterUpgraded { get; set; }
        public string? LadderBought { get; set; }
        public string Stage { get; set; } = "None";
        public string? OldShipName { get; set; }
        public DateTimeOffset BlockedUntil { get; set; }
        public HashSet<AutonomousRefurbUpgrade> Outfitted { get; } = [];
        public HashSet<char> ScannersBought { get; } = [];
        public int? RecoverySector { get; set; }
        /// <summary>The ship this flow buys without a trade-in, and the owned ship it keeps and tows home.</summary>
        public string TargetShipType { get; set; } = ImperialShipType;
        public string OldShipType { get; set; } = "FlagShip";
    }

    // The corp's capture ship (user guidance 2026-11-25): the Soyuz Destroyer is the only known interdictor ship
    // (130,000 fighters, 8,000 shields, 15,000 per attack, 774,000 at StarDock). It is bought WITHOUT a trade-in so the
    // Enterprise and its fighters stay with the corp (trade-ins throw the fighters away), and the Enterprise is towed
    // home and parked under the home sector's fighters.
    private const string SoyuzShipType = "Soyuz Destroyer";
    private const long SoyuzPilotMinimumCredits = 3_000_000;
    private const int HomeSectorFighterGuard = 10_000;

    private readonly ShipUpgradeState _shipUpgrade = new();

    private async Task LoadShipUpgradeAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (_shipUpgrade.Loaded || agentStore is null)
        {
            _shipUpgrade.Loaded = true;
            return;
        }

        _shipUpgrade.Loaded = true;
        AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }

        _shipUpgrade.Commissioned |= agent.Configuration.TryGetValue("Ship:Commissioned", out string? commissioned) &&
                                     bool.TryParse(commissioned, out bool value) && value;
        if (agent.Configuration.TryGetValue("Ship:UpgradeStage", out string? stage) && !string.IsNullOrWhiteSpace(stage))
        {
            _shipUpgrade.Stage = stage;
        }
        if (agent.Configuration.TryGetValue("Ship:LadderBought", out string? ladderBought) && !string.IsNullOrWhiteSpace(ladderBought))
        {
            _shipUpgrade.LadderBought = ladderBought;
        }
        _shipUpgrade.StarterUpgraded |= agent.Configuration.TryGetValue("Ship:StarterUpgraded", out string? starter) &&
                                        bool.TryParse(starter, out bool starterDone) && starterDone;
        if (agent.Configuration.TryGetValue("Ship:OldShipName", out string? oldName) && !string.IsNullOrWhiteSpace(oldName))
        {
            _shipUpgrade.OldShipName = oldName;
        }
        if (agent.Configuration.TryGetValue("Ship:RecoverySector", out string? recovery) &&
            int.TryParse(recovery, NumberStyles.None, CultureInfo.InvariantCulture, out int recoverySector))
        {
            _shipUpgrade.RecoverySector = recoverySector;
        }
        if (agent.Configuration.TryGetValue("Ship:TargetShipType", out string? targetType) && !string.IsNullOrWhiteSpace(targetType))
        {
            _shipUpgrade.TargetShipType = targetType;
        }
        if (agent.Configuration.TryGetValue("Ship:OldShipType", out string? oldType) && !string.IsNullOrWhiteSpace(oldType))
        {
            _shipUpgrade.OldShipType = oldType;
        }
    }

    private async Task SaveShipUpgradeAsync(string currentAgentId, CancellationToken cancellationToken, string? journal = null)
    {
        if (agentStore is null)
        {
            return;
        }

        try
        {
            AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (agent is null)
            {
                return;
            }

            agent.Configuration["Ship:Commissioned"] = _shipUpgrade.Commissioned ? "true" : "false";
            agent.Configuration["Ship:UpgradeStage"] = _shipUpgrade.Stage;
            agent.Configuration["Ship:StarterUpgraded"] = _shipUpgrade.StarterUpgraded ? "true" : "false";
            agent.Configuration["Ship:LadderBought"] = _shipUpgrade.LadderBought ?? string.Empty;
            agent.Configuration["Ship:OldShipName"] = _shipUpgrade.OldShipName ?? string.Empty;
            agent.Configuration["Ship:RecoverySector"] = _shipUpgrade.RecoverySector?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            agent.Configuration["Ship:TargetShipType"] = _shipUpgrade.TargetShipType;
            agent.Configuration["Ship:OldShipType"] = _shipUpgrade.OldShipType;
            await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
            if (journal is not null)
            {
                await agentStore.AppendJournalEntryAsync(
                    currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "ShipUpgrade", journal),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not save the ship upgrade for agent {AgentId}.", currentAgentId);
        }
    }

    private static readonly Regex ShipExperienceRefusal =
        new(@"need at least (?<exp>[\d,]+) experience to fly the (?<hull>.+?)!", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// "You need at least 32768 experience to fly the Nova StarShip!": some catalog sheets carry no readable
    /// requirement (observed 2026-11-27 08:24: the CEO was ordered into a Nova it could not fly). Correct the shared
    /// catalog so the CEO's next plan orders a hull the member can fly.
    /// </summary>
    private async Task LearnShipRequirementAsync(string currentAgentId, IReadOnlyList<string> purchase, CancellationToken cancellationToken)
    {
        foreach (string line in purchase)
        {
            if (ShipExperienceRefusal.Match(line) is not { Success: true } refusal ||
                !long.TryParse(refusal.Groups["exp"].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out long required))
            {
                continue;
            }
            string hull = refusal.Groups["hull"].Value.Trim();
            if (_team.ShipSpecs.FirstOrDefault(spec => string.Equals(spec.Name, hull, StringComparison.OrdinalIgnoreCase)) is { } known &&
                known.ExperienceRequired != required)
            {
                ShipSpec corrected = known with { ExperienceRequired = required };
                _team.ShipSpecs.Remove(known);
                _team.ShipSpecs.Add(corrected);
                await PostTeamAsync(currentAgentId, "fleet-specs", CorpFleetPlanner.FormatSpecs([corrected]), cancellationToken).ConfigureAwait(false);
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo",
                        $"Ship research corrected: the {hull} needs {required:N0} experience (the shipyard refused it)."), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            return;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Escort service (user, 2026-11-27): a ship without TransWarp (the earners' HoloShips) does not crawl hop by hop to
    // StarDock or home through alien space. It drops a fighter or two as a beacon and asks; the defender (or the CEO
    // when there is none) TransWarps out, tows it with its Type 2 TransWarp drive to StarDock for supplies or home,
    // and releases it there. The escort carries its own Fuel Ore, bought on the way or taken from the home depot.
    // ------------------------------------------------------------------------------------------------------------

    // ------------------------------------------------------------------------------------------------------------
    // Distress call (user, 2026-11-27): a mate that cannot fight an alien in its sector drops a fighter as a beacon,
    // shelters in the port and summons the capture pilot, who TransWarps in with its interdictor on and attacks the
    // alien with capture-sized waves - often before the alien moves again.
    // ------------------------------------------------------------------------------------------------------------

    private static readonly TimeSpan DistressShelter = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan DistressAnswerWindow = TimeSpan.FromMinutes(3);
    private const int CaptureFuelReserve = 30;
    private DateTimeOffset _nextDistressAt;
    private (string Name, DateTimeOffset Until)? _distressTarget;

    /// <summary>The corp's capture pilot flying its Soyuz, if any (not this member).</summary>
    private string? CorpCapturePilot(string currentAgentId) =>
        _team.Roles
            .Where(pair => pair.Value is RoleCapturer or RoleHunter &&
                           !string.Equals(pair.Key, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                           _team.ShipTypes.GetValueOrDefault(pair.Key)?.Contains(SoyuzShipType, StringComparison.OrdinalIgnoreCase) == true)
            .Select(pair => pair.Key)
            .FirstOrDefault();

    private async Task<AutonomousTestActionResult?> TryCallDistressAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        bool federationSpace,
        SectorAlien threat,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            federationSpace || // hunting is outside FedSpace only
            DateTimeOffset.UtcNow < _nextDistressAt ||
            _myRole is RoleCapturer or RoleHunter ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null ||
            CorpCapturePilot(currentAgentId) is not { } pilot ||
            // Only an alien the capture pilot can take at the hunt margin is worth the call.
            _team.ShipFighters.GetValueOrDefault(pilot) < (int)Math.Ceiling(threat.Fighters * _learnedLossPerKill * 1.3) + CombatFighterReserve ||
            await gameWorldProvider.GetPortClassAsync(sector, cancellationToken).ConfigureAwait(false) is not (>= 1 and <= 8))
        {
            return null;
        }
        _nextDistressAt = DateTimeOffset.UtcNow.AddMinutes(10);
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        sessionState.Travel = null;
        try
        {
            if (snapshot.Ship?.Fighters is >= 1)
            {
                await planets.DeployFightersAsync(currentAgentId, 1, cancellationToken).ConfigureAwait(false);
            }
            string alienName = threat.Name.Replace("|", "/");
            await PostTeamAsync(currentAgentId, "distress",
                $"{currentAgentId}|{sector}|{alienName}|{(threat.ShipType ?? "unknown ship").Replace("|", "/")}|{threat.Fighters}",
                cancellationToken).ConfigureAwait(false);
            // Leave the port as soon as the capture pilot shows up or the alien is gone.
            string pilotName = _team.TraderNames.GetValueOrDefault(pilot) ?? string.Empty;
            IReadOnlyList<string> shelter = await planets.ShelterInPortAsync(currentAgentId, DistressShelter,
                [pilotName, "warps out of the sector", "destroyed", "captured"], cancellationToken).ConfigureAwait(false);
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Combat",
                    $"Distress: {threat.Name} ({threat.ShipType}, {threat.Fighters:N0} fighters) in sector {sector}; beacon dropped, " +
                    $"sheltered in port and called {pilotName}."), cancellationToken).ConfigureAwait(false);
            }
            RecordPlanetStep(currentAgentId, situation, "Distress call", "Distress", string.Join(" | ", shelter.TakeLast(3)));
            return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Distress call failed for agent {AgentId}; fleeing instead.", currentAgentId);
            return null; // the flee reflex takes over
        }
    }

    /// <summary>The capture pilot's side: answer a mate's distress call by TransWarping onto its beacon.</summary>
    private async Task<AutonomousTestActionResult?> TryAnswerDistressAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            _myRole is not (RoleCapturer or RoleHunter) ||
            currentSector is not { } sector ||
            situation.Snapshot is not { } snapshot ||
            !IsInterdictorHunter(snapshot) ||
            snapshot.Ship?.Fighters is not { } ours ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        DistressCall? call = _team.Distress.Values
            .Where(open => DateTimeOffset.UtcNow - open.At < DistressAnswerWindow &&
                           (open.AnsweredBy is null || string.Equals(open.AnsweredBy, currentAgentId, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(open => open.At)
            .FirstOrDefault();
        if (call is null)
        {
            // Between calls, keep TransWarp fuel aboard so the next answer is immediate.
            if (snapshot.FuelOre is < CaptureFuelReserve && snapshot.HoldsEmpty is >= CaptureFuelReserve && _fuelPorts.ContainsKey(sector) &&
                DateTimeOffset.UtcNow >= _nextCaptureFuelAt)
            {
                _nextCaptureFuelAt = DateTimeOffset.UtcNow.AddMinutes(10);
                int bought = await planets.BuyFuelOreAsync(currentAgentId, 2 * CaptureFuelReserve, cancellationToken).ConfigureAwait(false);
                if (bought > 0)
                {
                    return RecordPlanetStep(currentAgentId, situation, "Capture fuel bought", "BuyFuelOre",
                        $"Bought {bought} Fuel Ore to answer distress calls by TransWarp.");
                }
            }
            return null;
        }
        (double lossPerKill, _) = LossPerKillAgainst(currentAgentId, call.AlienShip);
        if (ours < (int)Math.Ceiling(call.AlienFighters * lossPerKill * 1.3) + CombatFighterReserve)
        {
            _team.Distress.Remove(call.Caller);
            await PostTeamAsync(currentAgentId, "distress-failed", $"{call.Caller}|too strong for the capture ship", cancellationToken).ConfigureAwait(false);
            return null;
        }
        _distressTarget = (call.AlienName, DateTimeOffset.UtcNow.AddMinutes(5));
        if (sector == call.Sector)
        {
            return null; // on scene: the hunt attacks the called alien with capture-sized waves
        }
        TransWarpOutcome outcome = await planets.TransWarpAsync(currentAgentId, call.Sector, cancellationToken).ConfigureAwait(false);
        if (outcome == TransWarpOutcome.Arrived)
        {
            _team.Distress[call.Caller] = call with { AnsweredBy = currentAgentId };
            await PostTeamAsync(currentAgentId, "distress-arrived", $"{call.Caller}|{call.Sector}", cancellationToken).ConfigureAwait(false);
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Combat",
                    $"Answered {CorpMateName(call.Caller)}'s distress call: TransWarped to sector {call.Sector} for {call.AlienName} " +
                    $"({call.AlienShip}, {call.AlienFighters:N0} fighters)."), cancellationToken).ConfigureAwait(false);
            }
            return RecordPlanetStep(currentAgentId, situation, "Answered a distress call", "TransWarp",
                $"TransWarped to sector {call.Sector} for {call.AlienName}.");
        }
        _team.Distress.Remove(call.Caller);
        await PostTeamAsync(currentAgentId, "distress-failed", $"{call.Caller}|TransWarp {outcome}", cancellationToken).ConfigureAwait(false);
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    private DateTimeOffset _nextCaptureFuelAt;

    private const int EscortMinimumHops = 4;
    private const int EscortMinimumFuel = 100;
    private const int EscortBeaconFighters = 2;
    private static readonly TimeSpan EscortAckWait = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan EscortMaximumWait = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan EscortJobLimit = TimeSpan.FromMinutes(20);
    private (int Sector, int Target, string Label, DateTimeOffset At)? _escortRequest;
    private DateTimeOffset _escortBlockedUntil;
    private EscortNeed? _escortJob;
    private string _escortStage = "None";
    private DateTimeOffset _escortJobStartedAt;

    private bool HullCanTransWarp(string? shipType) =>
        shipType is not null && CorpFleetPlanner.SpecFor(shipType, _team.ShipSpecs) is { TransWarp: true };

    /// <summary>The corp's escort: the defender, or the CEO when there is no defender.</summary>
    private string? CorpEscort() =>
        _team.Roles.FirstOrDefault(pair => pair.Value == RoleDefender).Key ??
        _team.Roles.FirstOrDefault(pair => pair.Value == RoleOps).Key;

    private async Task<AutonomousTestActionResult?> TryRequestEscortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int origin,
        int target,
        string label,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId) ||
            !allowGameActions ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            HullCanTransWarp(snapshot.Ship?.ShipType) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null ||
            DateTimeOffset.UtcNow < _escortBlockedUntil ||
            !(label is "StarDock" or "home" || target == _lastKnownStarDockSector || target == (_team.HomeSector ?? _home?.HomeSector)) ||
            CorpEscort() is not { } escort ||
            string.Equals(escort, currentAgentId, StringComparison.OrdinalIgnoreCase) ||
            !HullCanTransWarp(_team.ShipTypes.GetValueOrDefault(escort)))
        {
            return null;
        }
        if (_escortRequest is { } request)
        {
            if (request.Target != target)
            {
                await PostTeamAsync(currentAgentId, "escort-cancel", $"{currentAgentId}|heading elsewhere now", cancellationToken).ConfigureAwait(false);
                _escortRequest = null;
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            bool underTow = origin != request.Sector;
            bool acknowledged = _team.EscortNeeds.TryGetValue(currentAgentId, out EscortNeed? open) && open.AckedBy is not null;
            TimeSpan waited = DateTimeOffset.UtcNow - request.At;
            if (!underTow && (!acknowledged && waited > EscortAckWait || waited > EscortMaximumWait))
            {
                await PostTeamAsync(currentAgentId, "escort-cancel",
                    $"{currentAgentId}|{(acknowledged ? "the escort never came" : "nobody answered")}; traveling on my own", cancellationToken).ConfigureAwait(false);
                _escortRequest = null;
                _escortBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                return null; // travel normally from here
            }
            statusStore?.SetActivity(currentAgentId,
                underTow ? $"Under tow to {label} {target}" : $"Waiting at the beacon in {origin} for {(acknowledged ? open!.AckedBy : "an escort")}",
                situation);
            return AutonomousTestActionResult.Handled;
        }
        IReadOnlyList<int> route = await gameWorldProvider.GetRouteAsync(origin, target, cancellationToken).ConfigureAwait(false);
        if (route.Count > 0 && route.Count - 1 < EscortMinimumHops)
        {
            return null; // a short hop is quicker on our own
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
        }
        // The beacon the escort's TransWarp locks onto (user, 2026-11-27: "drop a fighter or 2 into the sector first").
        IReadOnlyList<string> beacon = await planets.DeployFightersAsync(currentAgentId, EscortBeaconFighters, cancellationToken).ConfigureAwait(false);
        _escortRequest = (origin, target, label, DateTimeOffset.UtcNow);
        sessionState.Travel = null;
        string trader = _team.OwnTraderName ?? currentAgentId;
        string ship = snapshot.Ship?.Name ?? string.Empty;
        await PostTeamAsync(currentAgentId, "escort-need",
            $"{currentAgentId}|{origin}|{target}|{label}|{trader.Replace("|", "/")}|{ship.Replace("|", "/")}", cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(currentAgentId, situation, "Escort requested", "RequestEscort",
            $"Dropped a {EscortBeaconFighters}-fighter beacon in {origin} and asked for a TransWarp escort to {label} {target}: " +
            string.Join(" | ", beacon.TakeLast(2)));
    }

    /// <summary>The escort's side: fuel up, TransWarp to the beacon, tow the requester, TransWarp it there, release.</summary>
    private async Task<AutonomousTestActionResult?> TryRunEscortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (_escortRequest is { } own && currentSector == own.Target)
        {
            _escortRequest = null; // delivered (the escort's "done" may still be on its way)
        }
        if (!allowGameActions ||
            string.IsNullOrWhiteSpace(teamId) ||
            currentSector is not { } sector ||
            situation.Snapshot is not { } snapshot ||
            !string.Equals(CorpEscort(), currentAgentId, StringComparison.OrdinalIgnoreCase) ||
            !HullCanTransWarp(snapshot.Ship?.ShipType) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation) ||
            sessionState.WorldTradeModeStarted)
        {
            return null;
        }
        if (_escortJob is null)
        {
            _escortJob = _team.EscortNeeds.Values
                .Where(need => !string.Equals(need.Requester, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                               DateTimeOffset.UtcNow - need.At < EscortMaximumWait &&
                               (need.AckedBy is null || string.Equals(need.AckedBy, currentAgentId, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(need => need.At)
                .FirstOrDefault();
            if (_escortJob is null)
            {
                return null;
            }
            _escortStage = "Fuel";
            _escortJobStartedAt = DateTimeOffset.UtcNow;
            // Answer at once, so the requester holds while we fuel (observed 2026-11-27 09:10: the escort went home for
            // fuel first and the requester gave up after three minutes with no answer).
            if (_escortJob.AckedBy is null)
            {
                _team.EscortNeeds[_escortJob.Requester] = _escortJob with { AckedBy = currentAgentId };
                await PostTeamAsync(currentAgentId, "escort-ack", _escortJob.Requester, cancellationToken).ConfigureAwait(false);
            }
        }
        EscortNeed job = _escortJob;
        async Task<AutonomousTestActionResult> Abandon(string why)
        {
            if (_escortStage is "Deliver")
            {
                await planets.ReleaseTowAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            await PostTeamAsync(currentAgentId, "escort-cancel", $"{job.Requester}|{why}", cancellationToken).ConfigureAwait(false);
            _escortJob = null;
            _escortStage = "None";
            return RecordPlanetStep(currentAgentId, situation, "Escort called off", "EscortCancel", $"Escort for {job.Trader} called off: {why}.");
        }
        if (!_team.EscortNeeds.ContainsKey(job.Requester) && _escortStage is not "Deliver")
        {
            _escortJob = null; // the requester went on its own
            _escortStage = "None";
            return null;
        }
        if (DateTimeOffset.UtcNow - _escortJobStartedAt > EscortJobLimit)
        {
            return await Abandon("the escort ran out of time").ConfigureAwait(false);
        }
        int? home = _team.HomeSector ?? _home?.HomeSector;
        switch (_escortStage)
        {
            case "Fuel":
            {
                int fuel = snapshot.FuelOre ?? 0;
                if (fuel >= EscortMinimumFuel)
                {
                    _escortStage = "Out";
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
                int room = snapshot.HoldsEmpty ?? 0;
                if (room < EscortMinimumFuel - fuel)
                {
                    await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken).ConfigureAwait(false);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
                int load = Math.Min(room, 2 * EscortMinimumFuel - fuel);
                if (_fuelPorts.ContainsKey(sector))
                {
                    int bought = await planets.BuyFuelOreAsync(currentAgentId, load, cancellationToken).ConfigureAwait(false);
                    if (bought > 0)
                    {
                        return RecordPlanetStep(currentAgentId, situation, "Escort fuel bought", "BuyFuelOre",
                            $"Bought {bought} Fuel Ore at sector {sector} to escort {job.Trader}.");
                    }
                }
                if (home is { } homeSector && sector == homeSector)
                {
                    bool landed = false;
                    try
                    {
                        await planets.LandOnPlanetAsync(currentAgentId, FuelDepotPlanetName, cancellationToken).ConfigureAwait(false);
                        landed = true;
                        int taken = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: true, load, cancellationToken)
                            .ConfigureAwait(false);
                        return RecordPlanetStep(currentAgentId, situation, "Escort fuel loaded", "TakePlanetProduct",
                            $"Took {taken} Fuel Ore from {FuelDepotPlanetName} to escort {job.Trader}.");
                    }
                    finally
                    {
                        if (landed)
                        {
                            await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                if (home is { } fuelHome && sector != fuelHome)
                {
                    return sessionState.Travel is null
                        ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, fuelHome, "home",
                            $"Fuel up at the home depot to escort {job.Trader}.", cancellationToken).ConfigureAwait(false)
                        : null;
                }
                return await Abandon("no Fuel Ore for the TransWarp jumps").ConfigureAwait(false);
            }
            case "Out":
            {
                if (sector == job.Sector)
                {
                    _escortStage = "Tow";
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
                TransWarpOutcome outcome = await planets.TransWarpAsync(currentAgentId, job.Sector, cancellationToken).ConfigureAwait(false);
                switch (outcome)
                {
                    case TransWarpOutcome.Arrived:
                        _escortStage = "Tow";
                        return RecordPlanetStep(currentAgentId, situation, "TransWarped to the escort beacon", "TransWarp",
                            $"TransWarped to {job.Trader}'s beacon in sector {job.Sector}.");
                    case TransWarpOutcome.NotEnoughFuel:
                        _escortStage = "Fuel";
                        return AutonomousTestActionResult.StatusRefreshPending;
                    default:
                        return await Abandon($"TransWarp to sector {job.Sector} failed ({outcome})").ConfigureAwait(false);
                }
            }
            case "Tow":
            {
                IReadOnlyList<string> towed = await planets.TowOwnedShipAsync(currentAgentId, job.Trader, cancellationToken, manned: true)
                    .ConfigureAwait(false);
                if (!towed.Any(line => line.Contains("Tractor Beam", StringComparison.OrdinalIgnoreCase) && line.Contains("lock", StringComparison.OrdinalIgnoreCase)) &&
                    job.Ship.Length > 0)
                {
                    towed = await planets.TowOwnedShipAsync(currentAgentId, job.Ship, cancellationToken, manned: true).ConfigureAwait(false);
                }
                if (!towed.Any(line => line.Contains("Tractor Beam", StringComparison.OrdinalIgnoreCase) && line.Contains("lock", StringComparison.OrdinalIgnoreCase)))
                {
                    return await Abandon("could not lock a tractor beam on its ship: " + string.Join(" | ", towed.TakeLast(3))).ConfigureAwait(false);
                }
                _escortStage = "Deliver";
                return RecordPlanetStep(currentAgentId, situation, "Escort tow locked", "TowShip",
                    $"Took {job.Trader} in tow for {job.Label} {job.Target}.");
            }
            case "Deliver":
            {
                TransWarpOutcome outcome = await planets.TransWarpAsync(currentAgentId, job.Target, cancellationToken).ConfigureAwait(false);
                if (outcome != TransWarpOutcome.Arrived)
                {
                    return await Abandon($"TransWarp with the tow to {job.Label} failed ({outcome})").ConfigureAwait(false);
                }
                await planets.ReleaseTowAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                await PostTeamAsync(currentAgentId, "escort-done", $"{job.Requester}|{job.Target}", cancellationToken).ConfigureAwait(false);
                _escortJob = null;
                _escortStage = "None";
                return RecordPlanetStep(currentAgentId, situation, "Escort delivered", "EscortDone",
                    $"TransWarped {job.Trader} to {job.Label} sector {job.Target} and released the tow.");
            }
            default:
                _escortJob = null;
                _escortStage = "None";
                return null;
        }
    }

    private const long FleetOrderOutfitReserve = 400_000; // fighters, shields and holds for the new hull
    private DateTimeOffset _nextFleetFundsAt;
    private DateTimeOffset _nextFleetOrderTradeStopAt;

    /// <summary>"Meridian Colonial" for a Colonial HoloShip: a corp ship name within the game's 30 characters.</summary>
    public static string FleetShipName(string? hull)
    {
        string first = (hull ?? "Ship").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Ship";
        string name = "Meridian " + new string(first.Where(character => character is >= ' ' and <= '~').ToArray());
        return name.Length <= 30 ? name : name[..30];
    }

    /// <summary>Draws the ordered hull's price from the Farm 2 treasury when the member's own credits fall short.</summary>
    private async Task<AutonomousTestActionResult?> TryFundFleetOrderAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        IAutonomousPlanetOperations planets,
        int sector,
        long credits,
        long need,
        string hull,
        CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < _nextFleetFundsAt || (_team.HomeSector ?? _home?.HomeSector) is not { } home)
        {
            return null;
        }
        long draw = need - credits + 200_000;
        if (_lastTreasuryBalance is { } balance && balance < draw * 2)
        {
            // The treasury cannot spare it yet: keep earning and look again in an hour.
            _nextFleetFundsAt = DateTimeOffset.UtcNow.AddHours(1);
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Treasury",
                    $"The CEO ordered a {hull}: {need:N0} needed, {credits:N0} aboard and the treasury ({balance:N0}) cannot spare {draw:N0} yet."),
                    cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        if (sector != home)
        {
            return sessionState.Travel is null
                ? await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                    $"Draw treasury funds for the {hull} the CEO ordered.", cancellationToken).ConfigureAwait(false)
                : null;
        }
        _nextFleetFundsAt = DateTimeOffset.UtcNow.AddHours(1);
        bool landed = false;
        string note;
        try
        {
            await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
            landed = true;
            IReadOnlyList<string> withdrawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, draw, cancellationToken)
                .ConfigureAwait(false);
            note = $"Withdrew {draw:N0} from the {TreasuryPlanetName} treasury for the {hull} the CEO ordered: " +
                   string.Join(" | ", withdrawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
        }
        finally
        {
            if (landed)
            {
                await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
        }
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Treasury", note),
                cancellationToken).ConfigureAwait(false);
        }
        RecordPlanetStep(currentAgentId, situation, "Treasury funds for the ordered ship", "WithdrawTreasury", note);
        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutonomousTestActionResult?> TryRunShipUpgradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        bool movementEnabled,
        CancellationToken cancellationToken)
    {
        if (sessionState.Travel is { } arrivingTravel && currentSector == arrivingTravel.Destination.Sector)
        {
            sessionState.Travel = null;
        }
        if (_shipUpgrade.Stage == "Towing" && sessionState.Travel is not null)
        {
            // Towing home hop by hop is slow (10 turns a warp with a ship in tow); re-plan every hop so a port that
            // sells Fuel Ore on the way fuels a Type 2 TransWarp jump the rest of the way.
            sessionState.Travel = null;
        }
        if (sessionState.WorldTradeModeStarted &&
            allowGameActions &&
            gameScriptRunner is not null &&
            situation.Snapshot is { SynchronizedCredits: >= OutfitMinimumCredits } bareSnapshot &&
            (bareSnapshot.Ship?.Fighters is < OutfitMinimumFighters || bareSnapshot.Shields is < OutfitMinimumShields) &&
            !GameplayRewardCalculator.IsEscapePod(bareSnapshot) &&
            IsCommandPromptEligible(situation))
        {
            // World Trade would keep a defenceless ship trading: stop it so the re-arm below runs.
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            statusStore?.SetActivity(currentAgentId, "World Trade stopped to re-arm a ship without fighters or shields", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sessionState.WorldTradeModeStarted &&
            allowGameActions &&
            gameScriptRunner is not null &&
            situation.Snapshot is { SynchronizedCredits: >= 90_000 } podSnapshot &&
            GameplayRewardCalculator.IsEscapePod(podSnapshot) &&
            IsCommandPromptEligible(situation))
        {
            // A funded pod buys its ship first (observed: a pod with 140k kept World Trading in its one hold, which
            // skips the ship ladder entirely).
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            statusStore?.SetActivity(currentAgentId, "World Trade stopped: the escape pod can afford a ship", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (sessionState.WorldTradeModeStarted &&
            allowGameActions &&
            gameScriptRunner is not null &&
            !string.IsNullOrWhiteSpace(teamId) &&
            _corpEarner &&
            (_team.SoyuzPilot is null || string.Equals(_team.SoyuzPilot, currentAgentId, StringComparison.OrdinalIgnoreCase)) &&
            situation.Snapshot is { SynchronizedCredits: >= SoyuzPilotMinimumCredits } soyuzSnapshot &&
            soyuzSnapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
            soyuzSnapshot.Ship?.Fighters is >= 50_000 &&
            IsCommandPromptEligible(situation))
        {
            await LoadShipUpgradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (_shipUpgrade.Stage == "None" && _shipUpgrade.Commissioned)
            {
                // The corp's capture ship comes first: World Trade otherwise never leaves room for the purchase.
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                statusStore?.SetActivity(currentAgentId, "World Trade stopped to buy the corp's Soyuz Destroyer", situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }
        if (sessionState.WorldTradeModeStarted &&
            allowGameActions &&
            gameScriptRunner is not null &&
            DateTimeOffset.UtcNow >= _nextFleetOrderTradeStopAt &&
            DateTimeOffset.UtcNow >= _shipUpgrade.BlockedUntil &&
            situation.Snapshot is { } orderSnapshot &&
            ShipOrderPending(orderSnapshot) &&
            IsCommandPromptEligible(situation))
        {
            // World Trade never yields on its own: the CEO's hull order comes first (at most every 20 minutes, so an
            // order that cannot be funded yet does not stop trading over and over).
            _nextFleetOrderTradeStopAt = DateTimeOffset.UtcNow.AddMinutes(20);
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            statusStore?.SetActivity(currentAgentId, $"World Trade stopped: the CEO ordered a {MyShipOrder}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (!allowGameActions ||
            !movementEnabled ||
            gameScriptRunner is not IAutonomousPlanetOperations shipyard ||
            sessionState.Travel is not null ||
            sessionState.WorldTradeModeStarted ||
            currentSector is not { } sector ||
            starDockSector is not { } dock ||
            DateTimeOffset.UtcNow < _shipUpgrade.BlockedUntil ||
            situation.Snapshot is not { SynchronizedCredits: { } credits } snapshot)
        {
            return null;
        }

        await LoadShipUpgradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        await LoadPlanetFarmAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        // A finished hand-off ("Done") belongs to a ship this pod no longer has: start over so the ladder (and later a
        // replacement Soyuz) can run. Observed 2026-11-26: the Soyuz pilot's pod kept "Done" from the Soyuz purchase,
        // so the ladder (which runs only at "None") never traded the pod in and it World Traded in one hold instead.
        // "Done" stays sticky in a real ship, where it stops the pilot re-buying from its parked Enterprise.
        if (_shipUpgrade.Stage == "Done" && ShipOrderPending(snapshot))
        {
            // A finished hand-off belongs to the last ship; the CEO has ordered another hull.
            _shipUpgrade.Stage = "None";
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                $"The CEO ordered a {MyShipOrder}: starting a new ship hand-off.").ConfigureAwait(false);
        }
        if (_shipUpgrade.Stage == "Done" && GameplayRewardCalculator.IsEscapePod(snapshot))
        {
            _shipUpgrade.Stage = "None";
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                "Ship lost: cleared the finished ship hand-off so the escape pod can buy its way back up the ladder.")
                .ConfigureAwait(false);
        }
        if (_shipUpgrade.Stage is "Towing" or "TowingDone" &&
            _shipUpgrade.RecoverySector != sector &&
            situation.RecentServerText.Any(line => line.Text.Contains("Tractor Beam", StringComparison.OrdinalIgnoreCase) &&
                                                   line.Text.Contains("ON,", StringComparison.Ordinal)))
        {
            // A reconnect drops the tractor beam and leaves the towed ship wherever it was; remember that place.
            _shipUpgrade.RecoverySector = sector;
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        // Game X calls its commissioned flagship the Enterprise StarShip; the "Imperial StarShip" purchase does not
        // exist there and was retried on every StarDock visit.
        bool flyingImperial = snapshot.Ship?.ShipType is { } flownType &&
            (flownType.Contains("Imperial", StringComparison.OrdinalIgnoreCase) ||
             flownType.Contains("Enterprise", StringComparison.OrdinalIgnoreCase));

        // The Enterprise is TransWarp-capable but ships without a drive ("TWarp No"); the Emporium sells "<W> T2
        // TransWarp Drives 130,000". The drive jumps a ship out of dead-end pockets that roaming aliens box in (observed:
        // the corp's only donor stuck for half an hour), and is the basis for TransWarp pod rescues later.
        if (!string.IsNullOrWhiteSpace(teamId) &&
            sector == dock &&
            snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
            credits >= 300_000 &&
            !_transWarpOwned &&
            DateTimeOffset.UtcNow >= _transWarpBlockedUntil)
        {
            _transWarpBlockedUntil = DateTimeOffset.UtcNow.AddHours(6);
            IReadOnlyList<string> drive = await shipyard.BuyEmporiumEquipmentAsync(currentAgentId, 'W', cancellationToken)
                .ConfigureAwait(false);
            // Game X's Enterprise already carries a Type 2 drive ("You don't need two!") even though the quick stats
            // read "TWarp No"; remember it so StarDock visits stop asking.
            _transWarpOwned = drive.Any(line => line.Contains("don't need", StringComparison.OrdinalIgnoreCase));
            string driveText = "TransWarp drive purchase: " + string.Join(" | ", drive.TakeLast(5));
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "ShipUpgrade", driveText), cancellationToken).ConfigureAwait(false);
            }
            return RecordPlanetStep(currentAgentId, situation, "TransWarp drive bought", "BuyTransWarpDrive", driveText);
        }

        // Team members buy the Holo scanner directly at the Hardware Emporium (the Dock Shopper script fails on Game X).
        if (!string.IsNullOrWhiteSpace(teamId) &&
            sector == dock &&
            snapshot.HoloScannerInstalled is not true &&
            !GameplayRewardCalculator.IsEscapePod(snapshot) &&
            credits >= 60_000 &&
            DateTimeOffset.UtcNow >= _holoBlockedUntil)
        {
            _holoBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            IReadOnlyList<string> holo = await shipyard.BuyEmporiumEquipmentAsync(currentAgentId, 'R', cancellationToken)
                .ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Holo scanner bought", "BuyHoloScanner",
                "Bought the Holographic scanner at the Hardware Emporium: " + string.Join(" | ", holo.TakeLast(3)));
        }

        // Ship ladder (trade-ins): each game's starter ship to a big-hold trader, then to the game's Imperial-class
        // StarShip. A rung is bought once (the snapshot lags the purchase); the next rung starts from the new ship.
        if (_shipUpgrade.Stage == "None" &&
            // The CEO's hull order replaces the ladder (a HoloShip earner must not "upgrade" to a Constellation).
            MyShipOrder is null &&
            episodeSupervisor?.Options.Goal is not (EpisodeGoal.NewPlayerColonize or EpisodeGoal.NewPlayerSsm) &&
            snapshot.Ship?.ShipType is { } starterType &&
            ShipLadder.FirstOrDefault(rung => starterType.Contains(rung.From, StringComparison.OrdinalIgnoreCase)) is { To: { } ladderTarget } ladderRung &&
            // No "already bought this target" guard: the current ship type is the rung's From, and a purchase now
            // refreshes the snapshot at once. The guard blocked legitimate re-buys after a loss (observed: a pod could
            // not rebuy the HoloShip it had bought and lost earlier, and a refused Enterprise was remembered as bought).
            !(ladderRung.From == StarterShipType && _shipUpgrade.StarterUpgraded &&
              !GameplayRewardCalculator.IsEscapePod(snapshot)) &&
            (!ladderRung.NeedsCommission ||
             _shipUpgrade.Commissioned && snapshot.Experience is >= EnterpriseMinimumExperience) &&
            // A trade-in delivers an empty hull: keep enough to arm it.
            // A pod's trade-in needs no arming margin (observed: a rescued pod with 140k could never meet 150k).
            credits >= ladderRung.Budget + (GameplayRewardCalculator.IsEscapePod(snapshot) ? 0 : LadderArmingMargin))
        {
            string StarterUpgradeShipType = ladderTarget;
            string StarterShipType = ladderRung.From;
            if (sector != dock)
            {
                return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                    "StarDock", $"Trade the {StarterShipType} in for a {StarterUpgradeShipType}.", cancellationToken)
                    .ConfigureAwait(false);
            }

            string newName = snapshot.Ship?.Name is { Length: > 0 and <= 30 } currentName &&
                             currentName.All(character => character is >= ' ' and <= '~')
                ? currentName
                : "Trader";
            IReadOnlyList<string> starterPurchase = await shipyard
                .BuyShipWithTradeInAsync(currentAgentId, StarterUpgradeShipType, newName, cancellationToken)
                .ConfigureAwait(false);
            string starterText = string.Join(" | ", starterPurchase.TakeLast(14));
            // "Want to buy it?" alone is not a sale: the game can still refuse ("not commissioned", too expensive).
            if (!starterPurchase.Any(line => line.Contains("Want to buy it", StringComparison.OrdinalIgnoreCase)) ||
                starterPurchase.Any(line => line.Contains("not commissioned", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("can't afford", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("cannot afford", StringComparison.OrdinalIgnoreCase) ||
                                            line.Contains("don't have enough", StringComparison.OrdinalIgnoreCase) ||
                                            // Game X: "You need at least 4096 experience to fly the Enterprise StarShip!"
                                            line.Contains("experience to fly", StringComparison.OrdinalIgnoreCase)))
            {
                bool commissionNeeded = starterPurchase.Any(line => line.Contains("not commissioned", StringComparison.OrdinalIgnoreCase));
                bool experienceNeeded = starterPurchase.Any(line => line.Contains("experience to fly", StringComparison.OrdinalIgnoreCase));
                if (commissionNeeded)
                {
                    _shipUpgrade.Commissioned = false;
                }
                _shipUpgrade.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(experienceNeeded ? 60 : commissionNeeded ? 30 : 5);
                await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                    $"{StarterUpgradeShipType} trade-in did not go through: " + starterText).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Starter ship trade-in refused", "BuyStarterUpgradeShip",
                    starterText);
            }

            _shipUpgrade.StarterUpgraded = true;
            _shipUpgrade.LadderBought = StarterUpgradeShipType;
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                $"Traded the {starterType} in for a {StarterUpgradeShipType} '{newName}': {starterText}").ConfigureAwait(false);
            if (teamStore is not null && !string.IsNullOrWhiteSpace(teamId))
            {
                await PostTeamAsync(currentAgentId, "upgrade",
                    $"Traded the {EpisodeGoalEvaluator.ShipClassOf(starterType)} in for a {StarterUpgradeShipType}.", cancellationToken)
                    .ConfigureAwait(false);
            }
            // Reported directly: a restarted MTC would otherwise take the new ship as the episode's starting ship.
            episodeSupervisor?.ReportMilestone(EpisodeMilestone.ShipPurchased,
                $"Traded the {EpisodeGoalEvaluator.ShipClassOf(starterType)} in for a {StarterUpgradeShipType}.");
            RecordPlanetStep(currentAgentId, situation, $"{StarterUpgradeShipType} bought", "BuyStarterUpgradeShip",
                starterText);
            // The snapshot still describes the traded-in ship; refresh before the re-arm plans (observed: a fresh,
            // unarmed Enterprise was "re-armed" as if it were the old armed Constellation and spent it all on holds).
            return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        }

        // A ship without fighters or shields is easy prey (a trade-in delivers an empty hull, and the refurb routine
        // keeps a reserve these new players do not have): re-arm at StarDock once the credits allow.
        bool unarmed = snapshot.Ship?.Fighters is < OutfitMinimumFighters || snapshot.Shields is < OutfitMinimumShields;
        // Few holds starve trading (a new Constellation has 20 of 100).
        // ...and an earner in the trade hull the CEO ordered fills it to the hull's maximum (a HoloShip starts with 50
        // of its 250 holds; the holds are what make it earn faster than an Enterprise).
        bool fewHolds = credits >= 60_000 &&
            (snapshot.HoldsTotal is < 60 ||
             FliesOrderedShip(snapshot) &&
             CorpFleetPlanner.SpecFor(snapshot.Ship!.ShipType!, _team.ShipSpecs) is { MaxHolds: var orderedMaxHolds } &&
             snapshot.HoldsTotal < orderedMaxHolds);
        // Qualified for the Enterprise but still in a Constellation: save the money for the trade-in (observed: a
        // qualified member spent 163k on holds for the hull it was about to trade, and never reached 440k).
        bool savingForEnterprise = snapshot.Alignment is >= CommissionMinimumAlignment &&
            snapshot.Experience is >= EnterpriseMinimumExperience &&
            snapshot.Ship?.ShipType?.Contains("Constellation", StringComparison.OrdinalIgnoreCase) == true;
        bool bare = unarmed || fewHolds && !savingForEnterprise;
        // A rich member keeps topping up toward the ship's maximum (a Constellation holds 30,000 fighters).
        // A corp mate waiting for rescue comes before an optional top-up (observed: an armed donor at StarDock spent
        // 153k topping up beside the waiting pod and dropped below the donor minimum).
        bool rescuePending = _team.Needs.Any(need => DateTimeOffset.UtcNow - need.Value.At < TimeSpan.FromMinutes(40) &&
                                                     !_team.NeedAmounts.ContainsKey(need.Key) && // pods ask with no amount
                                                     !string.Equals(need.Key, currentAgentId, StringComparison.OrdinalIgnoreCase));
        // Below the commission line, an armed ship's spare money goes to alignment (torpedoes, port upgrades), not
        // top-ups (observed: growth funds topped up an armed Constellation, then its savings were withdrawn).
        bool alignmentFirst = !string.IsNullOrWhiteSpace(teamId) &&
            (snapshot.Alignment is < CommissionMinimumAlignment || snapshot.Experience is < EnterpriseMinimumExperience) &&
            // Shields can be momentarily unknown in the snapshot; unknown is not "unarmed" (observed: a 258k top-up).
            snapshot.Ship?.Fighters is >= 1_000 && snapshot.Shields is not < 500;
        bool topUp = credits >= OutfitRichCredits && DateTimeOffset.UtcNow >= _outfitFullUntil && !rescuePending && !alignmentFirst &&
            !savingForEnterprise &&
            // The CEO's hull order is bought first (observed 2026-11-27 08:24: a 642k top-up of the old ship spent the
            // money drawn for the ordered Nova).
            !ShipOrderPending(snapshot);
        // A bare hull re-arms whatever the upgrade stage (observed: a freshly bought Enterprise, 0 fighters and 0
        // shields, left StarDock to trade because the upgrade flow was still mid-stage).
        // The capture pilot without its Soyuz re-arms only with what is left above the Soyuz money (see the budget).
        bool soyuzMoneyHeld = IsSavingForSoyuz(snapshot);
        if ((bare || _shipUpgrade.Stage == "None" && topUp) &&
            !SoyuzArmsAtClassZero(snapshot) &&
            DateTimeOffset.UtcNow >= _outfitBlockedUntil &&
            !GameplayRewardCalculator.IsEscapePod(snapshot) &&
            credits >= OutfitMinimumCredits + (soyuzMoneyHeld ? SoyuzPilotMinimumCredits : 0))
        {
            if (sector != dock)
            {
                return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                    "StarDock", "Re-arm: the ship has almost no fighters or shields.", cancellationToken).ConfigureAwait(false);
            }
            _outfitBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(bare ? 10 : 30);
            // A bare hull with money (a fresh Enterprise after trade-in: 0 fighters, 0 shields, 947k) arms with half
            // its credits, not the 150k pocket-money budget meant for poor ships.
            long outfitBudget = bare
                ? Math.Min(credits - OutfitCreditReserve, Math.Max(OutfitMaximumSpend, credits / 2))
                // A World Trade run can bank millions (observed 1.0M -> 5.7M in an hour); spend up to a third of a
                // large balance so a mauled Enterprise refills in one or two trips instead of a dozen.
                : (snapshot.Ship?.Fighters is < 50_000 || snapshot.Shields is < 1_000) &&
                  snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true
                    // An under-armed Enterprise spends everything above the reserve: the corp's 1M arms gifts were
                    // only 40% spent per StarDock visit (780k aboard, 400k budget).
                    ? credits - OutfitRichReserve
                    : Math.Min(credits - OutfitRichReserve, Math.Max(OutfitRichMaximumSpend, credits / 3));
            // The designated capture pilot without its Soyuz keeps the hull's price back (observed 2026-11-26: a re-arm
            // spent 9.69M of 9.84M and the Soyuz purchase right after failed with 102k aboard).
            if (soyuzMoneyHeld)
            {
                outfitBudget = Math.Min(outfitBudget, credits - SoyuzPilotMinimumCredits);
            }
            // A bare hull buys fighters and shields only; holds come once it can defend itself (observed: a fresh
            // Enterprise spent most of 473k on cargo holds and left with 1,256 fighters and 109 shields).
            // Holds only once the ship can defend itself (observed: an Enterprise at 264 shields budgeted 40% for holds it
            // did not buy, leaving 31 shield points' worth of a 150k budget).
            // A ship short only of holds must buy holds (observed: a Constellation with 20 holds counted as "bare" every
            // visit, bought only fighters, and re-armed three times in half an hour without ever fixing the holds).
            bool armedEnoughForHolds = !unarmed &&
                (fewHolds || snapshot.Ship?.Fighters is >= 2_000 && snapshot.Shields is >= 500);
            IReadOnlyList<string> armed = await shipyard.BuyStarDockDefensesAsync(currentAgentId, outfitBudget, cancellationToken, includeHolds: armedEnoughForHolds)
                .ConfigureAwait(false);
            string armedText = $"Re-armed at StarDock (budget {outfitBudget:N0}, had {snapshot.Ship?.Fighters} fighters / {snapshot.Shields} shields): " +
                               string.Join(" | ", armed.Where(line => line.Contains("You have", StringComparison.OrdinalIgnoreCase)).TakeLast(3));
            if (!armed.Any(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"(?:fighters|shield armor points) do you want to buy \(Max [1-9]")))
            {
                // Nothing left to buy: the ship is full; look again in a couple of hours.
                _outfitFullUntil = DateTimeOffset.UtcNow.AddHours(2);
            }
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken, armedText).ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Fighters and shields bought", "BuyDefenses", armedText);
        }

        try
        {
            switch (_shipUpgrade.Stage)
            {
                case "None":
                    if (ShipOrderPending(snapshot) && MyShipOrder is { } orderedHull)
                    {
                        // The CEO's hull order (user, 2026-11-27): bought without a trade-in, so the old ship and its
                        // fighters are towed home and kept as a corp ship, then this member flies the ordered hull.
                        long orderCost = _team.ShipSpecs.FirstOrDefault(spec =>
                            string.Equals(spec.Name, orderedHull, StringComparison.OrdinalIgnoreCase))?.Cost ?? 0;
                        if (credits < orderCost + FleetOrderOutfitReserve)
                        {
                            return await TryFundFleetOrderAsync(currentAgentId, sessionState, situation, shipyard, sector,
                                credits, orderCost + FleetOrderOutfitReserve, orderedHull, cancellationToken).ConfigureAwait(false);
                        }
                        _shipUpgrade.TargetShipType = orderedHull;
                        _shipUpgrade.OldShipType = CorpFleetPlanner.SpecFor(snapshot.Ship!.ShipType!, _team.ShipSpecs)?.Name ??
                                                   snapshot.Ship.ShipType!;
                    }
                    else
                    {
                    // One corp member, the fully armed earner, buys the capture ship and keeps its Enterprise. The
                    // designated pilot replaces a lost Soyuz without being the richest or fully armed: the Soyuz is
                    // armed afterwards from the farms and class 0 ports (observed 2026-11-26: the pilot, back in its
                    // spare Enterprise with 10M from the treasury, was never the richest member, so no Soyuz).
                    bool designatedPilot = string.Equals(_team.SoyuzPilot, currentAgentId, StringComparison.OrdinalIgnoreCase);
                    bool soyuzPilot = _shipUpgrade.Commissioned &&
                        !string.IsNullOrWhiteSpace(teamId) &&
                        // Only after the corp bus is read: it names the pilot (observed 2026-11-26: a member claimed
                        // the Soyuz seconds after a restart, before learning a mate had flown it since midnight).
                        _team.CaughtUp &&
                        snapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
                        (designatedPilot || snapshot.Ship?.Fighters is >= 50_000 && _corpEarner) &&
                        credits >= SoyuzPilotMinimumCredits &&
                        (_team.SoyuzPilot is null ||
                         string.Equals(_team.SoyuzPilot, currentAgentId, StringComparison.OrdinalIgnoreCase));
                    if (soyuzPilot)
                    {
                        if (_team.SoyuzPilot is null)
                        {
                            _team.SoyuzPilot = currentAgentId;
                            await PostTeamAsync(currentAgentId, "soyuz", currentAgentId, cancellationToken).ConfigureAwait(false);
                        }
                        _shipUpgrade.TargetShipType = SoyuzShipType;
                        _shipUpgrade.OldShipType = "Enterprise";
                    }
                    else if (!_shipUpgrade.Commissioned ||
                        flyingImperial ||
                        _planetFarm.CreationPending ||
                        credits < ImperialShipBudget + AutonomousTradePolicy.RefurbCreditReserve)
                    {
                        return null;
                    }
                    else
                    {
                        _shipUpgrade.TargetShipType = ImperialShipType;
                        _shipUpgrade.OldShipType = "FlagShip";
                    }
                    }
                    if (sector != dock)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                            "StarDock", $"Buy a {_shipUpgrade.TargetShipType}, keeping the current ship.", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
                    {
                        await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        sessionState.WorldTradeModeStarted = false;
                        sessionState.ActiveScriptObjective = null;
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }

                    _shipUpgrade.OldShipName = snapshot.Ship?.Name;
                    IReadOnlyList<string> purchase = await shipyard
                        .BuyShipWithoutTradeInAsync(currentAgentId, _shipUpgrade.TargetShipType,
                            _shipUpgrade.TargetShipType == SoyuzShipType ? "Meridian Interdictor" : FleetShipName(_shipUpgrade.TargetShipType), cancellationToken)
                        .ConfigureAwait(false);
                    string purchaseText = string.Join(" | ", purchase.TakeLast(14));
                    if (!purchase.Any(line => line.Contains("Want to buy it", StringComparison.OrdinalIgnoreCase)) ||
                        // Game X refuses after the pick: "You need at least N experience to fly the ..." or the price.
                        purchase.Any(line => line.Contains("experience to fly", StringComparison.OrdinalIgnoreCase) ||
                                             line.Contains("can't afford", StringComparison.OrdinalIgnoreCase) ||
                                             line.Contains("cannot afford", StringComparison.OrdinalIgnoreCase) ||
                                             line.Contains("don't have enough", StringComparison.OrdinalIgnoreCase)))
                    {
                        _shipUpgrade.BlockedUntil = DateTimeOffset.UtcNow.AddHours(1);
                        await LearnShipRequirementAsync(currentAgentId, purchase, cancellationToken).ConfigureAwait(false);
                        await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                            $"{_shipUpgrade.TargetShipType ?? "Ship"} purchase did not go through: " + purchaseText).ConfigureAwait(false);
                        return RecordPlanetStep(currentAgentId, situation, "Imperial purchase refused", "BuyImperialStarShip", purchaseText);
                    }

                    _shipUpgrade.Stage = "Purchased";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        $"Bought a {_shipUpgrade.TargetShipType} without trading in '{_shipUpgrade.OldShipName}': {purchaseText}").ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Imperial StarShip bought", "BuyImperialStarShip", purchaseText);

                case "Purchased":
                    if (sector != dock)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                            "StarDock", "Board and outfit the Imperial StarShip waiting at StarDock.", cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // An Enterprise pilot buying the Soyuz counts as "flying Imperial" while still in the old ship:
                    // check for the purchased type itself.
                    if (snapshot.Ship?.ShipType?.Contains(_shipUpgrade.TargetShipType, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        _shipUpgrade.Stage = "Boarded";
                        await SaveShipUpgradeAsync(currentAgentId, cancellationToken, "Already aboard the Imperial; outfitting next.")
                            .ConfigureAwait(false);
                        return null;
                    }

                    // Buying without a trade-in leaves the pilot in the old ship and parks the Imperial here: move
                    // aboard the Imperial, outfit it at StarDock, then tow the old FlagShip home with it.
                    IReadOnlyList<string> boarding = await TransportToShipAsync(shipyard, currentAgentId, _shipUpgrade.TargetShipType, cancellationToken)
                        .ConfigureAwait(false);
                    string boardingText = string.Join(" | ", boarding.TakeLast(10));
                    _shipUpgrade.Stage = "Boarded";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken, "Moved aboard the Imperial: " + boardingText)
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Now flying the Imperial StarShip", "TransportToImperial", boardingText);

                case "Boarded":
                    if (gameScriptRunner is not { } refurbRunner)
                    {
                        return null;
                    }
                    // A new Soyuz arms at a Class 0 port before the StarDock outfit and tow (observed 2026-11-26: the
                    // 300-fighter Soyuz headed for a StarDock where a 70,000-fighter Maquis pirate was camped).
                    if (SoyuzArmsAtClassZero(snapshot))
                    {
                        return null;
                    }
                    if (sector != dock)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dock,
                            "StarDock", "Finish outfitting the Imperial StarShip at StarDock.", cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Scanners first: the Imperial comes bare, and the Holo scanner is what the movement and trade
                    // routines read adjacent sectors with.
                    char? nextScanner = new[] { 'R', 'W', 'F', 'Y' }
                        .Where(key => !_shipUpgrade.ScannersBought.Contains(key))
                        .Select(key => (char?)key)
                        .FirstOrDefault();
                    if (nextScanner is { } scannerKey)
                    {
                        _shipUpgrade.ScannersBought.Add(scannerKey);
                        string scannerName = scannerKey switch
                        {
                            'R' => "Holographic scanner",
                            'W' => "Type 2 TransWarp drive",
                            'F' => "Planet Scanner",
                            _ => "Psychic Probe"
                        };
                        IReadOnlyList<string> bought = await shipyard
                            .BuyEmporiumEquipmentAsync(currentAgentId, scannerKey, cancellationToken)
                            .ConfigureAwait(false);
                        return RecordPlanetStep(currentAgentId, situation, $"Outfitting the Imperial: {scannerName}",
                            "OutfitImperial", $"{scannerName}: " + string.Join(" | ", bought.TakeLast(4)));
                    }

                    AutonomousRefurbUpgrade? nextOutfit = new[]
                        {
                            AutonomousRefurbUpgrade.Fighters,
                            AutonomousRefurbUpgrade.Shields,
                            AutonomousRefurbUpgrade.CargoHolds
                        }
                        // The Soyuz takes the Enterprise's fighters at home and tops up at StarDock later; the Refurb
                        // menu belongs to another game.
                        .Where(upgrade => !_shipUpgrade.Outfitted.Contains(upgrade) && _shipUpgrade.TargetShipType != SoyuzShipType)
                        .Select(upgrade => (AutonomousRefurbUpgrade?)upgrade)
                        .FirstOrDefault();
                    if (nextOutfit is { } outfit)
                    {
                        _shipUpgrade.Outfitted.Add(outfit);
                        try
                        {
                            AutonomousRefurbQuote quote = await refurbRunner
                                .OpenRefurbMenuAsync(currentAgentId, dock, 9, cancellationToken)
                                .ConfigureAwait(false);
                            await refurbRunner
                                .ExecuteRefurbUpgradeAsync(currentAgentId, outfit, quote, credits, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            try
                            {
                                await refurbRunner.CloseRefurbMenuAsync(currentAgentId, 9, cancellationToken).ConfigureAwait(false);
                            }
                            catch (Exception closeException) when (closeException is not OperationCanceledException)
                            {
                                logger.LogWarning(closeException, "Could not close the Refurb menu after outfitting.");
                            }
                            logger.LogInformation("Outfitting {Upgrade} skipped: {Message}", outfit, exception.Message);
                        }
                        return RecordPlanetStep(currentAgentId, situation, $"Outfitting the Imperial: {outfit}", "OutfitImperial",
                            $"Bought {outfit} for the Imperial at StarDock (down to the credit reserve).");
                    }

                    IReadOnlyList<string> tow = await shipyard
                        .TowOwnedShipAsync(currentAgentId, _shipUpgrade.OldShipType, cancellationToken)
                        .ConfigureAwait(false);
                    string towText = string.Join(" | ", tow.TakeLast(10));
                    _shipUpgrade.Stage = "Towing";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken, "Outfitted; old FlagShip under tow: " + towText)
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Old ship under tow", "TowOldShip", towText);

                case "Towing":
                    if (_home is not { HomeSector: > 0 } home)
                    {
                        return null;
                    }
                    if (sector != home.HomeSector)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home.HomeSector,
                            "home", "Tow the old ship home to the planet bubble.", cancellationToken).ConfigureAwait(false);
                    }

                    // Home with the FlagShip in tow: move its fighters to the Imperial through the sector. Board the
                    // FlagShip and drop every fighter, then board the Imperial and take them all back except the
                    // beacon (and any the Imperial cannot hold).
                    IReadOnlyList<string> toFlagShip = await TransportToShipAsync(shipyard, currentAgentId, _shipUpgrade.OldShipType, cancellationToken)
                        .ConfigureAwait(false);
                    if (!toFlagShip.Any(line => line.Contains("Security code accepted", StringComparison.OrdinalIgnoreCase)))
                    {
                        // The FlagShip is not here (the tow dropped); go find and tow it again.
                        _shipUpgrade.Stage = "Retow";
                        await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                            "The FlagShip is not at home (tow lost); retowing it.").ConfigureAwait(false);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                    _shipUpgrade.Stage = "DropFighters";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        "Home: boarded the FlagShip to drop its fighters: " + string.Join(" | ", toFlagShip.TakeLast(4)))
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Boarded the FlagShip at home", "TransportToShip",
                        "Boarded the FlagShip to move its fighters to the Imperial.");

                case "DropFighters":
                    int dropped = await shipyard.SetSectorFightersAsync(currentAgentId, 1, depositAll: true, cancellationToken)
                        .ConfigureAwait(false);
                    _shipUpgrade.Stage = "BoardImperial";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        $"Dropped the FlagShip's fighters at home: {dropped:N0} now defend the sector.").ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "FlagShip fighters dropped", "DropFighters",
                        $"{dropped:N0} fighters now in the home sector.");

                case "BoardImperial":
                    IReadOnlyList<string> toImperial = await TransportToShipAsync(shipyard, currentAgentId, _shipUpgrade.TargetShipType, cancellationToken)
                        .ConfigureAwait(false);
                    _shipUpgrade.Stage = "TakeFighters";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        "Back aboard the Imperial: " + string.Join(" | ", toImperial.TakeLast(4))).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Back aboard the Imperial", "TransportToImperial",
                        "Back aboard the Imperial to collect the fighters.");

                case "TakeFighters":
                    // User guidance: keep many fighters in the home sector to protect the ships stored there.
                    // A big new warship must not empty the home sector's defense into its own hold: leave at least the
                    // home-sector defense target there (the old one-fighter beacon suited a 500-fighter hull only).
                    int homeGuard = _shipUpgrade.TargetShipType == SoyuzShipType
                        ? HomeSectorFighterGuard
                        : Math.Max(HomeSectorFighterGuard,
                            DefenseTargets(CorpCreditsEstimate(credits), CitadelPlanetNames.Length).HomeSector);
                    int left = await shipyard.SetSectorFightersAsync(currentAgentId, homeGuard, depositAll: false, cancellationToken)
                        .ConfigureAwait(false);
                    _shipUpgrade.Stage = "Done";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        $"Imperial collected the fighters; {left:N0} stay in the home sector as beacon/defense. The FlagShip stays parked at home.")
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Fighters moved to the Imperial", "TakeFighters",
                        $"{left:N0} fighters left defending home; the rest are aboard the Imperial.");

                case "Recollect":
                    // One-time recovery: the FlagShip's fighters were dropped at the gate it was left in.
                    int dropSector = _shipUpgrade.RecoverySector ?? 0;
                    if (dropSector <= 0)
                    {
                        _shipUpgrade.Stage = "Retow";
                        return null;
                    }
                    if (sector != dropSector)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, dropSector,
                            "the dropped fighters", "Collect the FlagShip's fighters with the Imperial.", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    int remaining = await shipyard.SetSectorFightersAsync(currentAgentId, 1, depositAll: false, cancellationToken)
                        .ConfigureAwait(false);
                    _shipUpgrade.Stage = "Retow";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        $"Collected the FlagShip's fighters at sector {dropSector}; {remaining:N0} stay there.").ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Fighters collected", "TakeFighters",
                        $"Imperial took the fighters at sector {dropSector}; {remaining:N0} left defending it.");

                case "Retow":
                    // Tow the FlagShip from wherever it is (it must share the sector to be towed).
                    if (DateTimeOffset.UtcNow < _retowBlockedUntil)
                    {
                        return null;
                    }
                    int flagShipSector = _shipUpgrade.RecoverySector ?? 0;
                    if (flagShipSector <= 0 && gameScriptRunner is IAutonomousPlanetOperations finder)
                    {
                        // Unknown (observed 2026-11-26: a tow dropped on a restart left no recovery sector, and the
                        // retow ran at home forever). The transporter's ship scan lists every corp ship's sector.
                        IReadOnlyList<string> scan = await TransportToShipAsync(finder, currentAgentId, "(no ship by this name)", cancellationToken)
                            .ConfigureAwait(false);
                        flagShipSector = FindOwnedShipSector(scan, _shipUpgrade.OldShipName, _shipUpgrade.OldShipType) ?? 0;
                        if (flagShipSector > 0)
                        {
                            _shipUpgrade.RecoverySector = flagShipSector;
                            await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                                $"Found the FlagShip '{_shipUpgrade.OldShipName}' in sector {flagShipSector}.").ConfigureAwait(false);
                        }
                    }
                    if (flagShipSector > 0 && sector != flagShipSector)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, flagShipSector,
                            "the FlagShip", "Retow the FlagShip home.", cancellationToken).ConfigureAwait(false);
                    }
                    IReadOnlyList<string> retow = await shipyard
                        .TowOwnedShipAsync(currentAgentId, _shipUpgrade.OldShipType, cancellationToken)
                        .ConfigureAwait(false);
                    if (!retow.Any(line => line.Contains("Tractor Beam", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Not here (or not towable): look again later rather than flip to "towed" and loop at home.
                        _retowBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                        _shipUpgrade.RecoverySector = null;
                        return RecordPlanetStep(currentAgentId, situation, "FlagShip not found to tow", "TowOldShip",
                            "No towable FlagShip in this sector: " + string.Join(" | ", retow.TakeLast(4)));
                    }
                    _shipUpgrade.Stage = "TowingDone";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken, "FlagShip under tow again: " + string.Join(" | ", retow.TakeLast(6)))
                        .ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "FlagShip under tow", "TowOldShip", "Retowing the FlagShip home.");

                case "TowingDone":
                    if (_home is not { HomeSector: > 0 } towHome)
                    {
                        return null;
                    }
                    if (sector != towHome.HomeSector)
                    {
                        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, towHome.HomeSector,
                            "home", "Tow the FlagShip into the home sector.", cancellationToken).ConfigureAwait(false);
                    }
                    if (_shipUpgrade.OldShipName is { Length: > 0 } towedName &&
                        !situation.RecentServerText.Any(line => line.Text.Contains(towedName, StringComparison.OrdinalIgnoreCase)) &&
                        !situation.RecentServerText.Any(line => line.Text.Contains("Tractor Beam", StringComparison.OrdinalIgnoreCase) &&
                                                                 line.Text.Contains("ON", StringComparison.Ordinal)))
                    {
                        // Home without the FlagShip (the tow dropped on a reconnect): go back for it.
                        _shipUpgrade.Stage = "Retow";
                        await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                            $"Arrived home without the FlagShip; retowing it from sector {_shipUpgrade.RecoverySector}.").ConfigureAwait(false);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }

                    // Let go of the FlagShip here; towing costs 10 turns a warp and it was being dragged along.
                    IReadOnlyList<string> released = await shipyard.ReleaseTowAsync(currentAgentId, cancellationToken)
                        .ConfigureAwait(false);
                    _shipUpgrade.Stage = "Done";
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken,
                        $"FlagShip parked at home sector {towHome.HomeSector} and the tow released: {string.Join(" | ", released.TakeLast(5))}").ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "FlagShip parked at home", "ParkOldShip",
                        $"The FlagShip is parked at home sector {towHome.HomeSector}.");

                default:
                    return null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _shipUpgrade.BlockedUntil = DateTimeOffset.UtcNow + PlanetFailureBackoff;
            string failure = $"Ship upgrade step '{_shipUpgrade.Stage}' failed: {exception.Message}";
            statusStore?.SetActivity(currentAgentId, failure, situation);
            await SaveShipUpgradeAsync(currentAgentId, cancellationToken, failure).ConfigureAwait(false);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private bool _refurbIdleLoaded;
    private DateTimeOffset? _refurbIdleSince;

    private async Task RestoreRefurbIdleAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        CancellationToken cancellationToken)
    {
        if (!_refurbIdleLoaded)
        {
            _refurbIdleLoaded = true;
            try
            {
                AgentContainer? agent = agentStore is null
                    ? null
                    : await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                if (agent is not null &&
                    agent.Configuration.TryGetValue("Refurb:IdleSince", out string? saved) &&
                    DateTimeOffset.TryParse(saved, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset idleSince))
                {
                    _refurbIdleSince = idleSince;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not load the refurb cooldown for agent {AgentId}.", currentAgentId);
            }
        }

        if (sessionState.RefurbRoutineCompletedAt is null &&
            _refurbIdleSince is { } since &&
            DateTimeOffset.UtcNow - since < RefurbRoutineCooldown)
        {
            sessionState.RefurbRoutineCompletedAt = since;
        }
    }

    private async Task SaveRefurbIdleAsync(string currentAgentId, DateTimeOffset? idleSince, CancellationToken cancellationToken)
    {
        _refurbIdleSince = idleSince;
        if (agentStore is null)
        {
            return;
        }

        try
        {
            AgentContainer? agent = await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (agent is null)
            {
                return;
            }

            agent.Configuration["Refurb:IdleSince"] = idleSince?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
            await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not save the refurb cooldown for agent {AgentId}.", currentAgentId);
        }
    }

    private const string HomeSectorConfigurationKey = "Home:Sector";
    private const string HomeGateConfigurationKey = "Home:Gate";
    private static readonly TimeSpan HomeDiscoveryRetryInterval = TimeSpan.FromMinutes(10);
    private AutonomousHomeCandidate? _home;
    private bool _homeLoaded;
    private DateTimeOffset _lastHomeDiscoveryAt = DateTimeOffset.MinValue;

    /// <summary>
    /// The home sector for planets: loaded from the agent configuration, or chosen once from the ranked bubble
    /// candidates and saved there, so every restart builds in the same place.
    /// </summary>
    private async Task<AutonomousHomeCandidate?> EnsureHomeSectorAsync(
        string currentAgentId,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (_home is not null)
        {
            return _home;
        }

        try
        {
            AgentContainer? agent = agentStore is null
                ? null
                : await agentStore.GetAgentAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            if (!_homeLoaded)
            {
                _homeLoaded = true;
                if (agent is not null &&
                    agent.Configuration.TryGetValue(HomeSectorConfigurationKey, out string? savedHome) &&
                    int.TryParse(savedHome, NumberStyles.None, CultureInfo.InvariantCulture, out int savedSector) &&
                    savedSector > 0)
                {
                    int savedGate = agent.Configuration.TryGetValue(HomeGateConfigurationKey, out string? gateText) &&
                        int.TryParse(gateText, NumberStyles.None, CultureInfo.InvariantCulture, out int gate)
                            ? gate
                            : 0;
                    _home = new AutonomousHomeCandidate(savedSector, savedGate, 0, 0, 0, 0, 0, 0);
                    return _home;
                }
            }

            bool teamMode = !string.IsNullOrWhiteSpace(teamId) && teamStore is not null;
            if (teamMode && _team.HomeSector is { } sharedHome)
            {
                // The corporation shares one home: adopt the leader's choice.
                _home = new AutonomousHomeCandidate(sharedHome, _team.HomeGate ?? 0, 0, 0, 0, 0, 0, 0);
                if (agent is not null && agentStore is not null)
                {
                    agent.Configuration[HomeSectorConfigurationKey] = sharedHome.ToString(CultureInfo.InvariantCulture);
                    agent.Configuration[HomeGateConfigurationKey] = (_team.HomeGate ?? 0).ToString(CultureInfo.InvariantCulture);
                    await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
                }
                return _home;
            }
            if (teamMode && !string.Equals(_team.Leader, currentAgentId, StringComparison.OrdinalIgnoreCase))
            {
                // Members wait for the leader's home, but after 30 minutes anyone whose map shows a bubble may
                // propose one (the leader's map can be thin, e.g. after a recreated profile).
                _team.HomeWaitStartedAt ??= DateTimeOffset.UtcNow;
                if (DateTimeOffset.UtcNow - _team.HomeWaitStartedAt < TimeSpan.FromMinutes(30))
                {
                    return null;
                }
            }
            if (gameWorldProvider is null ||
                situation.Authentication != GameAuthenticationState.Authenticated ||
                DateTimeOffset.UtcNow - _lastHomeDiscoveryAt < HomeDiscoveryRetryInterval)
            {
                return null;
            }

            _lastHomeDiscoveryAt = DateTimeOffset.UtcNow;
            IReadOnlyList<AutonomousHomeCandidate> candidates =
                await gameWorldProvider.GetHomeCandidatesAsync(cancellationToken).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Home discovery: no safe one-gate bubble is known yet; will retry as the map fills in",
                    situation);
                return null;
            }

            AutonomousHomeCandidate chosen = candidates[0];
            _home = chosen;
            string summary =
                $"Home sector {chosen.HomeSector} chosen: deepest sector of a {chosen.BubbleSize}-sector bubble behind " +
                $"gate {chosen.GateSector} (depth {chosen.Depth}, {chosen.PortsInside} port(s) inside, " +
                $"{chosen.HopsFromTerra} hops from Terra, {chosen.HopsFromStarDock} from StarDock). Runners-up: " +
                string.Join(", ", candidates.Skip(1).Take(3).Select(candidate =>
                    $"{candidate.HomeSector} (score {candidate.Score})")) + ".";
            statusStore?.RecordDecision(currentAgentId, "Home sector chosen", "ChooseHomeSector", summary, situation);
            logger.LogInformation("Agent {AgentId}: {Summary}", currentAgentId, summary);
            if (agent is not null && agentStore is not null)
            {
                agent.Configuration[HomeSectorConfigurationKey] =
                    chosen.HomeSector.ToString(CultureInfo.InvariantCulture);
                agent.Configuration[HomeGateConfigurationKey] =
                    chosen.GateSector.ToString(CultureInfo.InvariantCulture);
                await agentStore.SaveAgentAsync(agent, cancellationToken).ConfigureAwait(false);
                await agentStore.AppendJournalEntryAsync(
                    currentAgentId,
                    new AgentJournalEntry(DateTimeOffset.UtcNow, "HomeSector", summary),
                    cancellationToken).ConfigureAwait(false);
            }
            if (teamMode)
            {
                await PostTeamAsync(currentAgentId, "home", $"{chosen.HomeSector}|{chosen.GateSector}", cancellationToken)
                    .ConfigureAwait(false);
            }

            return _home;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Home discovery failed for agent {AgentId}.", currentAgentId);
            return _home;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex PortCreditsLine = new(
        @"You have\s+(?<credits>[\d,]+)\s+credits",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Current credits: a fresh synchronized snapshot, else the newest port "You have N credits" line.</summary>
    private static long? GetLatestWorldTradeCredits(GameSituationReport situation)
    {
        if (situation.Snapshot is { SynchronizedCredits: { } snapshotCredits } snapshot &&
            DateTimeOffset.UtcNow - snapshot.ObservedAt <= MaximumSnapshotAge)
        {
            return snapshotCredits;
        }

        foreach (ObservedGameText line in situation.RecentServerText.Reverse())
        {
            if (DateTimeOffset.UtcNow - line.ObservedAt > TimeSpan.FromMinutes(2))
            {
                break;
            }

            System.Text.RegularExpressions.Match match = PortCreditsLine.Match(line.Text);
            if (match.Success &&
                long.TryParse(
                    match.Groups["credits"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long credits))
            {
                return credits;
            }
        }

        return null;
    }

    private async Task StopScriptsAfterGameExitAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (gameScriptRunner is null)
        {
            return;
        }

        try
        {
            if (await gameScriptRunner.IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken)
                    .ConfigureAwait(false))
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not stop World Trade for agent {AgentId}.", currentAgentId);
        }
    }

    private static AutonomousExistingAccountLoginSession? CreateLoginSession(
        AutonomousGameLoginCredentials? credentials) =>
        credentials is null ? null : new AutonomousExistingAccountLoginSession(credentials);

    private static string FormatActionFailure(Exception exception) =>
        string.IsNullOrWhiteSpace(exception.Message)
            ? $"Action failed ({exception.GetType().Name})"
            : $"Action failed ({exception.GetType().Name}): {exception.Message}";

    private static bool IsPortTradeVerified(PendingPortTrade pendingTrade, GameSnapshot result)
    {
        long? startingCredits = pendingTrade.StartingSnapshot.SynchronizedCredits;
        long? resultingCredits = result.SynchronizedCredits;
        int? startingCargo = GetCargoQuantity(
            pendingTrade.StartingSnapshot,
            pendingTrade.Opportunity.Product);
        int? resultingCargo = GetCargoQuantity(result, pendingTrade.Opportunity.Product);
        if (startingCredits is not { } creditsBefore ||
            resultingCredits is not { } creditsAfter ||
            startingCargo is not { } cargoBefore ||
            resultingCargo is not { } cargoAfter)
        {
            return false;
        }

        return pendingTrade.Opportunity.SellingExistingCargo
            ? pendingTrade.Opportunity.FollowUpBuyProduct is { } followUpProduct
                ? cargoAfter < cargoBefore &&
                  GetCargoQuantity(pendingTrade.StartingSnapshot, followUpProduct) is { } followUpBefore &&
                  GetCargoQuantity(result, followUpProduct) is { } followUpAfter &&
                  followUpAfter > followUpBefore
                : cargoAfter < cargoBefore && creditsAfter > creditsBefore
            : cargoAfter > cargoBefore && creditsAfter < creditsBefore;
    }

    private static int? GetCargoQuantity(GameSnapshot snapshot, TradeProduct product) =>
        product switch
        {
            TradeProduct.FuelOre => snapshot.FuelOre,
            TradeProduct.Organics => snapshot.Organics,
            TradeProduct.Equipment => snapshot.Equipment,
            _ => null
        };

    private static bool HasCarriedCargo(GameSnapshot snapshot) =>
        snapshot.FuelOre is > 0 ||
        snapshot.Organics is > 0 ||
        snapshot.Equipment is > 0;

    private async Task<AutonomousTestActionResult> HandleAutopilotConfirmationPromptAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int promptsHandled,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Autopilot declined: game actions are not approved",
                situation);
            return AutonomousTestActionResult.PromptIgnored;
        }
        if (!HasRemainingActionBudget(promptsHandled))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Autopilot declined: autonomous action limit reached",
                situation);
            return AutonomousTestActionResult.PromptIgnored;
        }

        if (!IsAutopilotConfirmationPromptEligible(situation))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Autopilot declined: waiting for a fresh authenticated confirmation prompt",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }

        DateTimeOffset autopilotPromptObservedAt = situation.CurrentPromptObservedAt!.Value;
        if (sessionState.LastHandledAutopilotPromptAt == autopilotPromptObservedAt)
        {
            return AutonomousTestActionResult.PromptIgnored;
        }

        try
        {
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.DeclineAutopilotEngagement),
                cancellationToken).ConfigureAwait(false);
            sessionState.LastHandledAutopilotPromptAt = autopilotPromptObservedAt;
            statusStore?.RecordDecision(
                currentAgentId,
                "Autopilot engagement declined",
                GameCommand.DeclineAutopilotEngagement.ToString(),
                "Declined the multi-hop autopilot prompt; Meridian will resume only from a verified Command prompt and consider one adjacent sector at a time.",
                situation);
            logger.LogInformation(
                "Declined autopilot engagement for agent {AgentId} to preserve verified one-sector movement.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            statusStore?.SetActivity(
                currentAgentId,
                $"Autopilot decline failed: {exception.Message}",
                situation);
            logger.LogError(
                exception,
                "Could not decline autopilot engagement for agent {AgentId}.",
                currentAgentId);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }
    }

    private async Task<AutonomousTestActionDecision> DecideWithTelemetryAsync(
        string currentAgentId,
        IAutonomousTestActionProvider provider,
        AutonomousTestActionContext actionContext,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(teamId))
        {
            if (teamStore is null)
            {
                throw new InvalidOperationException(
                    "Team coordination is configured but its persistent store is unavailable.");
            }

            var situation = actionContext.Situation;
            var snapshot = situation.Snapshot;
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            bool hasFreshSnapshot =
                situation.Presence == GamePresenceState.Connected &&
                situation.Authentication == GameAuthenticationState.Authenticated &&
                situation.Synchronization == GameSynchronizationState.Healthy &&
                snapshot is
                {
                    CurrentSector: > 0,
                    Turns: >= 0,
                    SynchronizedCredits: >= 0
                } &&
                snapshot.ObservedAt <= observedAt &&
                observedAt - snapshot.ObservedAt <= MaximumSnapshotAge;
            GameSnapshot? trustedSnapshot = hasFreshSnapshot ? snapshot : null;
            await teamStore.UpsertStatusAsync(
                new AgentTeamStatus(
                    teamId,
                    currentAgentId,
                    sessionName,
                    observedAt,
                    hasFreshSnapshot,
                    trustedSnapshot?.CurrentSector,
                    trustedSnapshot?.Turns,
                    trustedSnapshot?.SynchronizedCredits,
                    actionContext.ActiveObjective?.Goal),
                cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AgentTeamStatus> teamMembers =
                await teamStore.GetRecentTeamMembersAsync(
                    teamId,
                    currentAgentId,
                    DateTimeOffset.UtcNow - TimeSpan.FromMinutes(15),
                    cancellationToken).ConfigureAwait(false);
            actionContext = actionContext with
            {
                AgentId = currentAgentId,
                TeamId = teamId,
                TeamMembers = teamMembers
            };
        }
        else
        {
            actionContext = actionContext with { AgentId = currentAgentId };
        }

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        statusStore?.MarkModelRequestStarted(currentAgentId, startedAt);
        try
        {
            AutonomousTestActionDecision decision = await provider.DecideAsync(
                new ModelConfiguration(provider.Id, _pilotModelName, modelEndpoint),
                actionContext,
                cancellationToken).ConfigureAwait(false);
            statusStore?.RecordModelRequestCompleted(
                currentAgentId,
                startedAt,
                DateTimeOffset.UtcNow,
                succeeded: true,
                cancelled: false,
                error: null);
            return decision;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            statusStore?.RecordModelRequestCompleted(
                currentAgentId,
                startedAt,
                DateTimeOffset.UtcNow,
                succeeded: false,
                cancelled: true,
                error: null);
            throw;
        }
        catch (Exception exception)
        {
            statusStore?.RecordModelRequestCompleted(
                currentAgentId,
                startedAt,
                DateTimeOffset.UtcNow,
                succeeded: false,
                cancelled: false,
                error: exception.Message);
            throw;
        }
    }

    private async Task RecordTrajectoryStepAsync(
        string currentAgentId,
        GameSituationReport situation,
        AutonomousTestActionDecision decision,
        TrajectoryDecisionSource source,
        AutonomousActionObjective? objective,
        CancellationToken cancellationToken,
        AutonomousRefurbQuote? refurbQuote = null)
    {
        if (trajectoryRecorder is null)
        {
            return;
        }

        await trajectoryRecorder.RecordDecisionAsync(
            currentAgentId,
            _pilotModelName,
            situation,
            decision,
            source,
            objective?.Goal,
            cancellationToken).ConfigureAwait(false);
        if (episodeSupervisor is null || _episodeEnded)
        {
            return;
        }

        EpisodeEndDecision? end = await episodeSupervisor.EvaluateAsync(
            currentAgentId,
            situation,
            _lastKnownStarDockSector,
            refurbQuote,
            cancellationToken).ConfigureAwait(false);
        if (end is not null)
        {
            await EndManagedEpisodeAsync(currentAgentId, end.Status, end.Reason, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private const int UnaffordableOfferLoopThreshold = 3;
    private static readonly TimeSpan UnaffordableOfferWindow = TimeSpan.FromSeconds(20);

    private static int CountRecentUnaffordableOffers(GameSituationReport situation)
    {
        DateTimeOffset since = DateTimeOffset.UtcNow - UnaffordableOfferWindow;
        return situation.RecentServerText.Count(line =>
            line.ObservedAt >= since &&
            line.Text.Contains("You only have", StringComparison.OrdinalIgnoreCase) &&
            line.Text.Contains("credits", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsScriptOwnedPromptSurface(string promptSurface) =>
        promptSurface.Equals("PortTradeQuantity", StringComparison.OrdinalIgnoreCase) ||
        promptSurface.Equals("PortTradeOffer", StringComparison.OrdinalIgnoreCase) ||
        promptSurface.Equals("AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) ||
        promptSurface.Equals("StopInSector", StringComparison.OrdinalIgnoreCase) ||
        promptSurface.Equals("NavPointSelection", StringComparison.OrdinalIgnoreCase) ||
        promptSurface.Equals("FighterEncounter", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> IsReviewedScriptRunningAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (gameScriptRunner is null)
        {
            return false;
        }

        try
        {
            return await gameScriptRunner.IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken)
                       .ConfigureAwait(false) ||
                   await gameScriptRunner.IsStarDockShopperRunningAsync(currentAgentId, cancellationToken)
                       .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not check whether a reviewed script is running for agent {AgentId}.", currentAgentId);
            return false;
        }
    }

    /// <summary>Returns true when the episode ended and the worker should stop.</summary>
    private async Task<bool> EvaluateEpisodeOnHeartbeatAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        try
        {
            GameSituationReport situation = await situationProvider.CaptureSituationAsync(currentAgentId, cancellationToken)
                .ConfigureAwait(false);
            trajectoryRecorder?.ObserveSnapshot(currentAgentId, situation.Snapshot);
            EpisodeEndDecision? end = await episodeSupervisor!.EvaluateAsync(
                currentAgentId,
                situation,
                _lastKnownStarDockSector,
                null,
                cancellationToken).ConfigureAwait(false);
            if (end is null)
            {
                return false;
            }

            await EndManagedEpisodeAsync(currentAgentId, end.Status, end.Reason, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The heartbeat episode check failed for agent {AgentId}.", currentAgentId);
            return false;
        }
    }

    private async Task EndManagedEpisodeAsync(
        string currentAgentId,
        EpisodeStatus status,
        string reason,
        CancellationToken cancellationToken)
    {
        _episodeEnded = true;
        statusStore?.SetActivity(currentAgentId, $"Episode ended: {status} — {reason}");
        TrajectoryEpisode? episode = trajectoryRecorder is null
            ? null
            : await trajectoryRecorder.EndEpisodeAsync(currentAgentId, status, reason, cancellationToken)
                .ConfigureAwait(false);
        if (episode is null || episodeCompletionHandler is null)
        {
            return;
        }

        try
        {
            await episodeCompletionHandler.OnEpisodeEndedAsync(episode, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The episode completion handler failed for agent {AgentId}.", currentAgentId);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // A managed episode is not ended when the worker stops: stopping usually means the user paused the agent or
        // switched to Learn to take over, and ending it would exit MTC. The episode continues when the agent resumes;
        // if MTC itself closes, the harness records the outcome from the process exit.
        if (trajectoryRecorder is not null && !_episodeEnded && episodeSupervisor is null)
        {
            await EndManagedEpisodeAsync(agentId, EpisodeStatus.Stopped, "Worker stopped", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<AutonomousTestActionResult> RunTestActionAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        int promptsHandled,
        CancellationToken cancellationToken)
    {
        var situation = await situationProvider.CaptureSituationAsync(currentAgentId, cancellationToken)
            .ConfigureAwait(false);
        trajectoryRecorder?.ObserveSnapshot(currentAgentId, situation.Snapshot);
        if (situation.Snapshot is { } hunterSnapshot)
        {
            _flyingInterdictorHunter = IsInterdictorHunter(hunterSnapshot);
        }
        // An unverified move pauses movement, but only briefly: a permanent stop left two Enterprises unable to leave
        // their sectors for the rest of the session (observed 2026-11-25, "Travel ... stopped: movement is disabled"
        // for half an hour). After 3 minutes a fresh status shows where the ship really is, so movement resumes.
        if (sessionState.MovementDisabled &&
            sessionState.MovementDisabledAt is { } disabledAt &&
            DateTimeOffset.UtcNow - disabledAt >= MovementVerificationPause)
        {
            sessionState.MovementDisabled = false;
            sessionState.MovementDisabledAt = null;
            sessionState.Travel = null;
            statusStore?.SetActivity(currentAgentId, "Movement resumed after a verification pause", situation);
        }
        if (statusStore is not null)
        {
            AutonomousActionWatchdogObservation watchdogObservation = _actionWatchdog.Observe(
                currentAgentId,
                situation,
                statusStore.GetStatus(currentAgentId).LastAction,
                DateTimeOffset.UtcNow);
            statusStore.SetWatchdogStatus(currentAgentId, watchdogObservation);
            if (watchdogObservation.RecoveryReason is { } recoveryReason)
            {
                actionObjectiveProvider?.RequestStrategicReview(currentAgentId, recoveryReason);
                statusStore.SetActivity(
                    currentAgentId,
                    $"Action watchdog requested strategic recovery after {watchdogObservation.UnchangedCycles} unchanged cycles",
                    situation);
                logger.LogWarning(
                    "Action watchdog requested a strategic recovery review for agent {AgentId} after {UnchangedCycles} unchanged Command cycles.",
                    currentAgentId,
                    watchdogObservation.UnchangedCycles);
            }
        }
        if (situation.Synchronization != GameSynchronizationState.Healthy)
        {
            actionObjectiveProvider?.RequestStrategicReview(
                currentAgentId,
                "Synchronization is not healthy; review the learning objective after recovery.");
        }
        if (await TryCombatReflexAsync(currentAgentId, sessionState, situation, cancellationToken).ConfigureAwait(false) is { } earlyReflex)
        {
            return earlyReflex;
        }
        // Keep the team status board current on every path (it was only written on Pilot decisions, so a member
        // running policy routines vanished from it and mates stopped asking it for funds).
        if (!string.IsNullOrWhiteSpace(teamId) && teamStore is not null &&
            situation.Snapshot is { SynchronizedCredits: { } boardCredits } boardSnapshot &&
            DateTimeOffset.UtcNow >= _nextBoardUpdateAt)
        {
            _nextBoardUpdateAt = DateTimeOffset.UtcNow.AddMinutes(2);
            await teamStore.UpsertStatusAsync(
                new AgentTeamStatus(teamId, currentAgentId, sessionName, DateTimeOffset.UtcNow, true,
                    boardSnapshot.CurrentSector, boardSnapshot.Turns, boardCredits, "Status"),
                cancellationToken).ConfigureAwait(false);
            await ShareClassZeroPortsAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false);
            RecordFuelPorts(situation);
            // The corp's earner (the richest fully armed Enterprise) keeps World Trading (~10M an hour) instead of
            // ferrying colonists, which the others do (observed: it ran Terra trips for an hour, flat at 3.7M).
            IReadOnlyList<AgentTeamStatus> earnerBoard = await teamStore.GetRecentTeamMembersAsync(
                teamId, currentAgentId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            // A role from the CEO decides (observed 2026-11-27 06:13: the assigned colonizer, richest with 9.3M aboard,
            // took itself for the earner and skipped colonizing, while its colonizer role refused World Trade - idle).
            _corpEarner = _myRole is not null
                ? _myRole == RoleEarner
                : boardSnapshot.Ship?.ShipType?.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) == true &&
                  boardSnapshot.Ship?.Fighters is >= 50_000 &&
                  earnerBoard.Count > 0 &&
                  earnerBoard.All(member => member.Credits is not { } mateCredits || mateCredits <= boardCredits);
        }
        if (sessionState.PendingRefurbVerification is { } pendingRefurb)
        {
            if (situation.Presence != GamePresenceState.Connected ||
                situation.Authentication != GameAuthenticationState.Authenticated ||
                situation.Synchronization != GameSynchronizationState.Healthy ||
                situation.Snapshot is not { } refurbSnapshot ||
                !GameSnapshotValidation.IsValid(refurbSnapshot) ||
                refurbSnapshot.ObservedAt <= pendingRefurb.SentAt)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for fresh ship status to verify the Refurb purchase",
                    situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            bool componentIncreased = pendingRefurb.Upgrade switch
            {
                AutonomousRefurbUpgrade.CargoHolds =>
                    refurbSnapshot.HoldsTotal is { } currentHolds &&
                    pendingRefurb.StartingSnapshot.HoldsTotal is { } priorHolds &&
                    currentHolds > priorHolds,
                AutonomousRefurbUpgrade.Fighters =>
                    refurbSnapshot.Ship is { } currentShip &&
                    pendingRefurb.StartingSnapshot.Ship is { } priorShip &&
                    currentShip.Fighters > priorShip.Fighters,
                AutonomousRefurbUpgrade.Shields =>
                    refurbSnapshot.Shields is { } currentShields &&
                    pendingRefurb.StartingSnapshot.Shields is { } priorShields &&
                    currentShields > priorShields,
                _ => false
            };
            bool creditsDecreased =
                refurbSnapshot.SynchronizedCredits is { } currentCredits &&
                pendingRefurb.StartingSnapshot.SynchronizedCredits is { } priorCredits &&
                currentCredits < priorCredits;
            sessionState.PendingRefurbVerification = null;
            statusStore?.RecordDecision(
                currentAgentId,
                componentIncreased && creditsDecreased
                    ? $"Verified {pendingRefurb.Upgrade} Refurb purchase"
                    : $"Could not verify {pendingRefurb.Upgrade} Refurb purchase",
                "Refurb purchase verification",
                componentIncreased && creditsDecreased
                    ? $"Fresh ship status confirms {pendingRefurb.Upgrade} increased and credits decreased."
                    : $"Fresh ship status did not confirm both an increase to {pendingRefurb.Upgrade} and a credit decrease; no purchase is recorded as successful.",
                situation);
            return AutonomousTestActionResult.Handled;
        }

        if (situation.ScriptInputPrompt is not null)
        {
            return await HandleScriptInputPromptAsync(
                currentAgentId,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false);
        }
        if (sessionState.StarDockShopperStage != StarDockShopperStage.Inactive &&
            (sessionState.PendingStarDockShopper is null ||
             DateTimeOffset.UtcNow - sessionState.PendingStarDockShopper.StartedAt > TimeSpan.FromMinutes(5)))
        {
            // Observed on Game X: a blocked script prompt left the shopper "running" for half an hour.
            sessionState.StarDockShopperStage = StarDockShopperStage.Inactive;
            sessionState.LastStarDockShopperAttemptSector = sessionState.PendingStarDockShopper?.Sector;
            sessionState.PendingStarDockShopper = null;
            statusStore?.SetActivity(currentAgentId, "Dock Shopper abandoned after 5 minutes without finishing", situation);
        }
        if (sessionState.StarDockShopperStage != StarDockShopperStage.Inactive)
        {
            return await HandleStarDockShopperStageAsync(
                currentAgentId,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false);
        }
        if (sessionState.RefurbMenuStage != AutonomousRefurbMenuStage.Inactive)
        {
            return await HandleRefurbMenuStageAsync(
                currentAgentId,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false);
        }

        // Watchdog: a script that keeps offering more than the ship has ("You only have N credits!") never leaves the
        // port. Stop it; with no script running, the pending offer is then declined by the untracked-trade recovery.
        if (sessionState.WorldTradeModeStarted &&
            gameScriptRunner is not null &&
            CountRecentUnaffordableOffers(situation) >= UnaffordableOfferLoopThreshold &&
            await gameScriptRunner.IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken).ConfigureAwait(false))
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = situation.Snapshot?.CurrentSector;
            statusStore?.RecordDecision(
                currentAgentId,
                "World Trade stopped: it kept offering more credits than the ship has",
                AutonomousTestAction.StopWorldTradeMode.ToString(),
                "The script repeated offers the server rejected as unaffordable; stopping it lets the pending offer be declined and normal trading resume.",
                situation);
            logger.LogWarning(
                "World Trade for agent {AgentId} was stopped after repeated unaffordable offers.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        if (situation.CurrentPrompt is { } currentPromptSurface &&
            IsScriptOwnedPromptSurface(currentPromptSurface) &&
            await IsReviewedScriptRunningAsync(currentAgentId, cancellationToken).ConfigureAwait(false))
        {
            // A fighter encounter left unanswered means the script is not handling it; resolve it rather than wait for
            // the server to disconnect the idle session.
            if (currentPromptSurface.Equals("FighterEncounter", StringComparison.OrdinalIgnoreCase) &&
                situation.CurrentPromptObservedAt is { } encounterSeenAt &&
                DateTimeOffset.UtcNow - encounterSeenAt >= TimeSpan.FromSeconds(10) &&
                allowGameActions)
            {
                sessionState.LastFighterEncounterAt = DateTimeOffset.UtcNow;
                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.ResolveFighterEncounter),
                    cancellationToken).ConfigureAwait(false);
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Unanswered fighter encounter resolved",
                    GameCommand.ResolveFighterEncounter.ToString(),
                    "The running script left the toll/fighter prompt unanswered; paid the toll or retreated.",
                    situation);
                return AutonomousTestActionResult.Handled;
            }
            statusStore?.SetActivity(
                currentAgentId,
                $"Left the {currentPromptSurface} prompt to the running script",
                situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }

        if (string.Equals(
                situation.CurrentPrompt,
                "AutopilotConfirmation",
                StringComparison.OrdinalIgnoreCase))
        {
            return await HandleAutopilotConfirmationPromptAsync(
                currentAgentId,
                sessionState,
                situation,
                promptsHandled,
                cancellationToken).ConfigureAwait(false);
        }

        statusStore?.SetActivity(currentAgentId, "Checking live session", situation);
        if (sessionState.WorldTradeModeStarted &&
            gameScriptRunner is not null &&
            !IsCommandPromptEligible(situation))
        {
            if (await gameScriptRunner.IsWorldTradeModeRunningAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "TWX World Trade mode is active; waiting for its next Command prompt",
                    situation);
                return AutonomousTestActionResult.ScriptModeRunning;
            }

            sessionState.WorldTradeModeStarted = false;
            sessionState.LastWorldTradeAttemptSector = null;
            sessionState.ActiveScriptObjective = null;
            statusStore?.SetActivity(
                currentAgentId,
                "TWX World Trade mode stopped outside a Command prompt; waiting for the authenticated prompt",
                situation);
        }
        if (!IsCommandPromptEligible(situation))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for a fresh authenticated Command prompt",
                situation);
            logger.LogInformation(
                "Skipping autonomous smoke-test action for agent {AgentId}: session is not connected, authenticated, and at the Command prompt.",
                currentAgentId);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }

        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            if (await gameScriptRunner.IsWorldTradeModeRunningAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false))
            {
                long? worldTradeCredits = GetLatestWorldTradeCredits(situation);
                bool shipHandOffPending = _shipUpgrade.Stage is not ("None" or "Done");
                if (allowGameActions &&
                    (worldTradeCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
                     !IsRefurbBudgetIdle(sessionState) &&
                     !IsNearlyMaxedForRefurb(situation.Snapshot) ||
                     shipHandOffPending) &&
                    IsCommandPromptEligible(situation))
                {
                    // World Trade never refreshes ship status, so a fresh snapshot rarely exists while it runs; the
                    // port's own "You have N credits" line is the current balance. Stopping is a fixed policy step at
                    // the funding target (it used to wait on a stale snapshot and a Pilot call, and ran on past it).
                    var stopDecision = new AutonomousTestActionDecision(
                        AutonomousTestAction.StopWorldTradeMode,
                        worldTradeCredits is { } stopCredits && !shipHandOffPending
                            ? $"World Trade reached the refurb budget ({stopCredits.ToString("N0", CultureInfo.InvariantCulture)} credits); stop it to refurb."
                            : $"Stop World Trade to continue the ship hand-off (stage {_shipUpgrade.Stage}).");
                    await RecordTrajectoryStepAsync(
                        currentAgentId,
                        situation,
                        stopDecision,
                        TrajectoryDecisionSource.Policy,
                        new AutonomousActionObjective(
                            "Stop World Trade once the refurb funding threshold is met.",
                            "Refurb Fighters, Shields, and Holds with the earned budget."),
                        cancellationToken).ConfigureAwait(false);
                    if (_episodeEnded)
                    {
                        return AutonomousTestActionResult.Handled;
                    }

                    await gameScriptRunner.StopWorldTradeModeAsync(
                        currentAgentId,
                        cancellationToken).ConfigureAwait(false);
                    sessionState.WorldTradeModeStarted = false;
                    sessionState.ActiveScriptObjective = null;
                    sessionState.LastWorldTradeAttemptSector = null;
                    sessionState.RefurbUpgradesAttemptedAtCurrentSector.Clear();
                    sessionState.RefurbRoutineCompletedAt = null;
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "TWX World Trade mode stopped at the funding target",
                        stopDecision.Action.ToString(),
                        stopDecision.Rationale,
                        situation);
                    return AutonomousTestActionResult.Handled;
                }

                // The status board is only written on Pilot decisions, so a member in World Trade vanished from it (observed:
                // the corp's 5.5M earner last reported 162k the day before, so no mate ever saw a donor and asked for
                // Enterprise funds). Report the port's live balance every two minutes while the script runs.
                if (!string.IsNullOrWhiteSpace(teamId) && teamStore is not null && worldTradeCredits is { } liveCredits &&
                    DateTimeOffset.UtcNow >= _nextWorldTradeStatusAt)
                {
                    _nextWorldTradeStatusAt = DateTimeOffset.UtcNow.AddMinutes(2);
                    await teamStore.UpsertStatusAsync(
                        new AgentTeamStatus(
                            teamId,
                            currentAgentId,
                            sessionName,
                            DateTimeOffset.UtcNow,
                            true,
                            situation.Snapshot?.CurrentSector,
                            situation.Snapshot?.Turns,
                            liveCredits,
                            "World Trade"),
                        cancellationToken).ConfigureAwait(false);
                }

                // The team channel is only read after this point, so a member trading in World Trade never saw a corp
                // mate's funding request (observed: a bare HoloShip asked for 200k for over an hour while the corp's
                // 715k earner traded on). Peek at the channel and stop the script when this member can pay.
                if (!string.IsNullOrWhiteSpace(teamId) && teamStore is not null &&
                    worldTradeCredits >= UpkeepDonorMinimumCredits &&
                    DateTimeOffset.UtcNow >= _nextWorldTradeNeedPeekAt)
                {
                    _nextWorldTradeNeedPeekAt = DateTimeOffset.UtcNow.AddMinutes(2);
                    IReadOnlyList<AgentTeamMessage> pending = await teamStore
                        .GetMessagesAsync(teamId, _team.LastMessageId, cancellationToken).ConfigureAwait(false);
                    bool mateNeedsFunds = pending.Any(message =>
                        message.Kind == "need" &&
                        !string.Equals(message.FromAgentId, currentAgentId, StringComparison.OrdinalIgnoreCase) &&
                        DateTimeOffset.UtcNow - message.SentAt < TimeSpan.FromMinutes(40) &&
                        // Growth asks (250k+) are only paid by 900k+ members.
                        (message.Body.Split('|') is not [_, _, var askText] ||
                         !long.TryParse(askText, NumberStyles.None, CultureInfo.InvariantCulture, out long ask) ||
                         ask < GrowthAmount || worldTradeCredits >= GrowthDonorMinimumCredits));
                    if (mateNeedsFunds)
                    {
                        // One stop per quarter hour: if a richer mate takes the claim, keep trading meanwhile.
                        _nextWorldTradeNeedPeekAt = DateTimeOffset.UtcNow.AddMinutes(15);
                        await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                        sessionState.WorldTradeModeStarted = false;
                        sessionState.ActiveScriptObjective = null;
                        // A deliberate stop, not a failed start: without clearing this, World Trade could never start
                        // at StarDock again and the 4M donor shuttled in and out of StarDock earning nothing.
                        sessionState.LastWorldTradeAttemptSector = null;
                        statusStore?.SetActivity(currentAgentId, "Stopped World Trade to fund a corp mate", situation);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                }

                statusStore?.SetActivity(
                    currentAgentId,
                    "TWX World Trade mode is scouting and trading",
                    situation);
                return AutonomousTestActionResult.ScriptModeRunning;
            }

            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            sessionState.LastWorldTradeAttemptSector = null;
            statusStore?.SetActivity(
                currentAgentId,
                "TWX World Trade mode ended; resuming autonomous decisions",
                situation);
        }

        if (sessionState.PendingMovementTarget is { } pendingTarget)
        {
            if (situation.Synchronization == GameSynchronizationState.Healthy &&
                situation.Snapshot is { } snapshot &&
                GameSnapshotValidation.IsValid(snapshot) &&
                sessionState.PendingMovementSentAt is { } sentAt &&
                snapshot.ObservedAt > sentAt)
            {
                if (snapshot.CurrentSector != pendingTarget)
                {
                    int? requestedOrigin = sessionState.PendingMovementOrigin;
                    if (snapshot.CurrentSector == requestedOrigin &&
                        DateTimeOffset.UtcNow - sentAt <= MovementVerificationGracePeriod)
                    {
                        statusStore?.SetActivity(
                            currentAgentId,
                            $"Waiting for movement from sector {requestedOrigin} to sector {pendingTarget} to settle",
                            situation);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }

                    // A retreat from a fighter encounter puts the ship back where it started; that is a refused move,
                    // not a desynchronised one, so avoid that sector instead of disabling movement.
                    if (snapshot.CurrentSector == requestedOrigin &&
                        sessionState.LastFighterEncounterAt is { } encounterAt &&
                        encounterAt >= sentAt)
                    {
                        sessionState.HostileSectors.Add(pendingTarget);
                        sessionState.ClearPendingMovement();
                        if (!string.IsNullOrWhiteSpace(teamId) && _team.AvoidSectors.Add(pendingTarget))
                        {
                            // Shared and durable: a restart once forgot the sector and flew back into 125 mines.
                            await PostTeamAsync(currentAgentId, "avoid", $"{pendingTarget}|retreated from guarded sector", cancellationToken)
                                .ConfigureAwait(false);
                        }
                        statusStore?.RecordDecision(
                            currentAgentId,
                            "Retreated from a guarded sector",
                            GameCommand.ResolveFighterEncounter.ToString(),
                            $"Sector {pendingTarget} is guarded by hostile fighters; the ship retreated to sector {requestedOrigin} and will avoid it.",
                            situation);
                        return AutonomousTestActionResult.Handled;
                    }

                    sessionState.MovementDisabled = true;
                    sessionState.MovementDisabledAt = DateTimeOffset.UtcNow;
                    sessionState.ClearPendingMovement();
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "Movement verification failed",
                        GameCommand.MoveToSector.ToString(),
                        $"Requested an adjacent move from sector {requestedOrigin} to {pendingTarget}, but the fresh snapshot shows sector {snapshot.CurrentSector}. Further movement is paused; local game actions remain available.",
                        situation);
                    logger.LogWarning(
                        "Autonomous movement for agent {AgentId} from sector {OriginSector} to {TargetSector} was not verified; the latest snapshot shows sector {ObservedSector}. Further movement is disabled for this session.",
                        currentAgentId,
                        requestedOrigin,
                        pendingTarget,
                        snapshot.CurrentSector);
                    return AutonomousTestActionResult.Handled;
                }

                sessionState.PreviousSector = sessionState.PendingMovementOrigin;
                sessionState.RecentMoveTargets.Add(pendingTarget);
                if (sessionState.RecentMoveTargets.Count > 8)
                {
                    sessionState.RecentMoveTargets.RemoveAt(0);
                }
                sessionState.ClearPendingMovement();
                if (moveTargetProvider?.RequiresCurrentSectorDisplayBeforeMovement == true)
                {
                    sessionState.DisplayedSectors.Remove(pendingTarget);
                }
            }
            else
            {
                if (sessionState.PendingShipStatusRefreshSentAt is { } pendingRefreshAt &&
                    DateTimeOffset.UtcNow - pendingRefreshAt < ShipStatusRefreshRetryInterval)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Waiting for a fresh ship-status response",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.RequestShipInformation),
                    cancellationToken).ConfigureAwait(false);
                logger.LogInformation(
                    "Requested a fresh ship snapshot for agent {AgentId} before considering another movement.",
                    currentAgentId);
                sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
                return AutonomousTestActionResult.StatusRefreshSent;
            }
        }

        if (sessionState.PendingScannerVerification is { } pendingScannerVerification)
        {
            if (situation.Synchronization == GameSynchronizationState.Healthy &&
                situation.Snapshot is { } scannerResultSnapshot &&
                GameSnapshotValidation.IsValid(scannerResultSnapshot) &&
                scannerResultSnapshot.ObservedAt > pendingScannerVerification.SentAt)
            {
                long? creditsSpent = null;
                if (pendingScannerVerification.StartingSnapshot.SynchronizedCredits is { } startingCredits &&
                    scannerResultSnapshot.SynchronizedCredits is { } remainingCredits &&
                    remainingCredits < startingCredits)
                {
                    creditsSpent = startingCredits - remainingCredits;
                }

                if (scannerResultSnapshot.CurrentSector == pendingScannerVerification.Sector &&
                    IsScannerInstalled(scannerResultSnapshot, pendingScannerVerification.Target) &&
                    scannerResultSnapshot.SynchronizedCredits is { } verifiedCredits)
                {
                    string scannerName = GetScannerDisplayName(pendingScannerVerification.Target);
                    statusStore?.RecordDecision(
                        currentAgentId,
                        creditsSpent is > 0
                            ? $"{scannerName} ownership and spend verified"
                            : $"{scannerName} ownership and balance verified",
                        "Dock Shopper scanner verification",
                        creditsSpent is > 0
                            ? $"Verified {scannerName} ownership, a {creditsSpent:N0}-credit reduction, and a remaining balance of {verifiedCredits:N0}."
                            : $"Verified {scannerName} ownership and a remaining balance of {verifiedCredits:N0}; the price could not be established from the observed credit change.",
                        situation);
                    logger.LogInformation(
                        "Verified {ScannerName} ownership for agent {AgentId} at sector {Sector}; observed credit change {CreditChange}, remaining credits {Credits}.",
                        scannerName,
                        currentAgentId,
                        scannerResultSnapshot.CurrentSector,
                        creditsSpent,
                        verifiedCredits);
                }
                else
                {
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "Dock Shopper result not verified",
                        "Dock Shopper scanner verification",
                        $"The fresh ship status did not confirm {GetScannerDisplayName(pendingScannerVerification.Target)} ownership; scanner-dependent play remains disabled.",
                        situation);
                    logger.LogWarning(
                        "The Dock Shopper {ScannerName} result for agent {AgentId} was not verified from fresh ship status.",
                        GetScannerDisplayName(pendingScannerVerification.Target),
                        currentAgentId);
                }

                sessionState.PendingScannerVerification = null;
                sessionState.PendingHoloScannerStatusRefreshSentAt = null;
            }
            else
            {
                if (sessionState.PendingHoloScannerStatusRefreshSentAt is { } scannerRefreshAt &&
                    DateTimeOffset.UtcNow - scannerRefreshAt < ShipStatusRefreshRetryInterval)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Waiting for fresh ship status to verify the Dock Shopper result",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.RequestShipInformation),
                    cancellationToken).ConfigureAwait(false);
                sessionState.PendingHoloScannerStatusRefreshSentAt = DateTimeOffset.UtcNow;
                statusStore?.SetActivity(
                    currentAgentId,
                    "Refreshing ship status to verify the Dock Shopper result",
                    situation);
                return AutonomousTestActionResult.StatusRefreshSent;
            }
        }

        if (sessionState.PendingPortTrade is { } pendingTrade)
        {
            if (situation.Synchronization == GameSynchronizationState.Healthy &&
                situation.Snapshot is { } tradeResultSnapshot &&
                GameSnapshotValidation.IsValid(tradeResultSnapshot) &&
                tradeResultSnapshot.ObservedAt > pendingTrade.SentAt)
            {
                sessionState.PortTradeAttemptedSectors.Add(pendingTrade.Sector);
                bool tradeVerified =
                    tradeResultSnapshot.CurrentSector == pendingTrade.Sector &&
                    IsPortTradeVerified(pendingTrade, tradeResultSnapshot);
                if (tradeVerified)
                {
                    // Cargo and credits changed, so earlier failed attempts (e.g. an unaffordable buy at the port that
                    // now buys this cargo) no longer predict failure; only the port just traded at stays excluded.
                    sessionState.PortTradeAttemptedSectors.Clear();
                    sessionState.PortTradeAttemptedSectors.Add(pendingTrade.Sector);
                    sessionState.RecentMoveTargets.Clear();
                    sessionState.ActivePortTradeAttempt = null;
                    sessionState.PendingTradePartnerSector = pendingTrade.Opportunity.SellingExistingCargo
                        ? pendingTrade.Opportunity.FollowUpPartnerSector
                        : pendingTrade.Opportunity.PartnerSector;
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "Port trade verified",
                        GameCommand.TradeAtCurrentPort.ToString(),
                        $"Verified {pendingTrade.Opportunity.Product} cargo and credits changed as expected.",
                        situation);
                    logger.LogInformation(
                        "Verified port trade for agent {AgentId} at sector {Sector}: {Product} cargo and credits changed as expected.",
                        currentAgentId,
                        pendingTrade.Sector,
                        pendingTrade.Opportunity.Product);
                }
                else
                {
                    sessionState.PendingTradePartnerSector = null;
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "Port trade not verified",
                        GameCommand.TradeAtCurrentPort.ToString(),
                        $"The fresh ship snapshot did not confirm the expected {pendingTrade.Opportunity.Product} and credit changes; another port will be considered.",
                        situation);
                    logger.LogWarning(
                        "Port trade for agent {AgentId} at sector {Sector} was not verified from the fresh ship snapshot; the sector will not be retried this session.",
                        currentAgentId,
                        pendingTrade.Sector);
                }

                sessionState.PendingPortTrade = null;
                sessionState.PendingShipStatusRefreshSentAt = null;
            }
            else
            {
                if (sessionState.PendingShipStatusRefreshSentAt is { } pendingTradeRefreshAt &&
                    DateTimeOffset.UtcNow - pendingTradeRefreshAt < ShipStatusRefreshRetryInterval)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Waiting for a fresh ship-status response to verify the port trade",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.RequestShipInformation),
                    cancellationToken).ConfigureAwait(false);
                sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Trade verification refresh sent",
                    AutonomousTestAction.RequestShipInformation.ToString(),
                    "A fresh ship snapshot is required to confirm the port trade before routing or trading again.",
                    situation);
                logger.LogInformation(
                    "Requested a fresh ship snapshot for agent {AgentId} to verify the port trade at sector {Sector}.",
                    currentAgentId,
                    pendingTrade.Sector);
                return AutonomousTestActionResult.StatusRefreshSent;
            }
        }

        if (NeedsShipStatusRefresh(situation))
        {
            if (sessionState.PendingShipStatusRefreshSentAt is { } refreshSentAt &&
                DateTimeOffset.UtcNow - refreshSentAt < ShipStatusRefreshRetryInterval)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for a fresh ship-status response",
                    situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.RequestShipInformation),
                cancellationToken).ConfigureAwait(false);
            sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
            statusStore?.RecordDecision(
                currentAgentId,
                "Status refresh sent",
                AutonomousTestAction.RequestShipInformation.ToString(),
                "The verified ship snapshot is unavailable or stale; refreshing status before reasoning about gameplay.",
                situation);
            logger.LogInformation(
                "Requested a fresh ship snapshot for agent {AgentId} before invoking the gameplay model.",
                currentAgentId);
            return AutonomousTestActionResult.StatusRefreshSent;
        }

        sessionState.PendingShipStatusRefreshSentAt = null;
        ArgumentException.ThrowIfNullOrWhiteSpace(_pilotModelName);

        int? starDockSector = gameWorldProvider is not null
            ? await gameWorldProvider.GetStarDockSectorAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if (starDockSector is > 0)
        {
            _lastKnownStarDockSector = starDockSector;
        }
        int? currentSector = situation.Snapshot?.CurrentSector;
        if (currentSector is > 0)
        {
            sessionState.VisitedSectors.Add(currentSector.Value);
        }
        if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.NotStarted)
        {
            sessionState.FedSpaceFastStartPhase =
                allowGameActions &&
                !sessionState.FedSpaceFastStartSkipped &&
                currentSector is >= 1 and <= 10 &&
                // The first-login survey is bootstrap behavior; an established ship that merely logs in inside
                // FedSpace (for example at Sol for a refurb) already has a scanner and must not be sent sightseeing.
                situation.Snapshot is not { HoloScannerInstalled: true } &&
                situation.Snapshot is not { DensityScannerInstalled: true }
                    ? FedSpaceFastStartPhase.Sweeping
                    : FedSpaceFastStartPhase.Skipped;
        }
        if (starDockSector is not null)
        {
            sessionState.LastStarDockDiscoverySentAt = null;
        }
        else if (allowGameActions &&
                 gameWorldProvider is not null &&
                 currentSector is > 0 &&
                 sessionState.FedSpaceFastStartPhase is
                     FedSpaceFastStartPhase.Complete or FedSpaceFastStartPhase.Skipped)
        {
            if (sessionState.LastStarDockDiscoverySentAt is { } discoverySentAt &&
                DateTimeOffset.UtcNow - discoverySentAt < CimRefreshRetryInterval)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for the StarDock location lookup response",
                    situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.FindStarDockSector),
                cancellationToken).ConfigureAwait(false);
            sessionState.LastStarDockDiscoverySentAt = DateTimeOffset.UtcNow;
            statusStore?.RecordDecision(
                currentAgentId,
                "StarDock location lookup sent",
                GameCommand.FindStarDockSector.ToString(),
                "StarDock is not in the local database; query its location at the Command prompt before selecting a route.",
                situation);
            return AutonomousTestActionResult.StatusRefreshSent;
        }
        bool? currentSectorIsFederationSpace =
            currentSector is > 0 && gameWorldProvider is not null
                ? await gameWorldProvider.IsFederationSpaceAsync(
                    currentSector.Value,
                    cancellationToken).ConfigureAwait(false)
                : null;
        if (sessionState.LastStarDockShopperAttemptSector != currentSector)
        {
            sessionState.LastStarDockShopperAttemptSector = null;
        }
        if (sessionState.LastStarDockFighterDeploymentAttemptSector != currentSector)
        {
            sessionState.LastStarDockFighterDeploymentAttemptSector = null;
        }

        ScannerPurchaseTarget? scannerTarget = GetScannerPurchaseTarget(situation.Snapshot);
        if (scannerTarget == ScannerPurchaseTarget.Holo &&
            sessionState.FedSpaceFastStartPhase is
                FedSpaceFastStartPhase.Sweeping or
                FedSpaceFastStartPhase.RefreshingCim or
                FedSpaceFastStartPhase.TradingPairs)
        {
            sessionState.FedSpaceFastStartSkipped = true;
            sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.Skipped;
        }
        bool needsFuelOreForDockShopper =
            allowGameActions &&
            NeedsFuelOreForDockShopper(situation.Snapshot, starDockSector, scannerTarget);
        bool preserveFuelOreForDockShopper =
            allowGameActions &&
            starDockSector is > 0 &&
            situation.Snapshot is
            {
                SynchronizedCredits: { } synchronizedCredits,
                HoldsEmpty: 0,
                HoldsTotal: > 0
            } fuelReadySnapshot &&
            synchronizedCredits >=
                AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(scannerTarget) &&
            scannerTarget is not null &&
            fuelReadySnapshot.FuelOre == fuelReadySnapshot.HoldsTotal &&
            fuelReadySnapshot.Organics == 0 &&
            fuelReadySnapshot.Equipment == 0;
        bool starDockHasOwnedFighter = false;
        if (starDockSector is > 0 &&
            currentSector == starDockSector &&
            scannerTarget is not null &&
            gameWorldProvider is not null)
        {
            starDockHasOwnedFighter = await gameWorldProvider.HasFreshOwnedFighterInSectorAsync(
                starDockSector.Value,
                cancellationToken).ConfigureAwait(false);
        }
        bool starDockFighterRequirementSatisfied =
            starDockHasOwnedFighter ||
            currentSector == starDockSector && currentSectorIsFederationSpace is true;
        bool starDockFighterDeploymentAvailable =
            allowGameActions &&
            gameScriptRunner is not null &&
            IsCommandPromptEligible(situation) &&
            starDockSector is > 0 &&
            currentSector == starDockSector &&
            currentSectorIsFederationSpace is false &&
            situation.Synchronization == GameSynchronizationState.Healthy &&
            situation.Snapshot is { } fighterDeploymentSnapshot &&
            GameSnapshotValidation.IsValid(fighterDeploymentSnapshot) &&
            IsScannerTargetAbsent(fighterDeploymentSnapshot, scannerTarget) &&
            fighterDeploymentSnapshot.SynchronizedCredits is { } deploymentCredits &&
            deploymentCredits >=
                AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(scannerTarget) &&
            fighterDeploymentSnapshot.HoldsEmpty == 0 &&
            fighterDeploymentSnapshot.HoldsTotal is > 0 &&
            fighterDeploymentSnapshot.FuelOre == fighterDeploymentSnapshot.HoldsTotal &&
            fighterDeploymentSnapshot.Organics == 0 &&
            fighterDeploymentSnapshot.Equipment == 0 &&
            fighterDeploymentSnapshot.Ship is { Fighters: > 1 } &&
            !starDockHasOwnedFighter &&
            sessionState.LastStarDockFighterDeploymentAttemptSector != currentSector &&
            sessionState.LastStarDockShopperAttemptSector != currentSector &&
            sessionState.StarDockShopperStage == StarDockShopperStage.Inactive;
        bool starDockShopperReady =
            string.IsNullOrWhiteSpace(teamId) &&
            allowGameActions &&
            gameScriptRunner is not null &&
            situation.Synchronization == GameSynchronizationState.Healthy &&
            situation.Snapshot is { } readySnapshot &&
            GameSnapshotValidation.IsValid(readySnapshot) &&
            readySnapshot.CurrentSector == starDockSector &&
            IsScannerTargetAbsent(readySnapshot, scannerTarget) &&
            readySnapshot.SynchronizedCredits is { } readyCredits &&
            readyCredits >= AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(scannerTarget) &&
            readySnapshot.HoldsEmpty == 0 &&
            readySnapshot.HoldsTotal is > 0 &&
            readySnapshot.FuelOre == readySnapshot.HoldsTotal &&
            readySnapshot.Organics == 0 &&
            readySnapshot.Equipment == 0 &&
            starDockFighterRequirementSatisfied &&
            sessionState.LastStarDockShopperAttemptSector != currentSector;

        if (situation.Snapshot?.HoloScannerInstalled is true)
        {
            sessionState.LastHoloScannerStatusRefreshSentAt = null;
        }
        else if (allowGameActions &&
                 starDockSector is > 0 &&
                 currentSector == starDockSector &&
                 situation.Synchronization == GameSynchronizationState.Healthy &&
                 situation.Snapshot is { } scannerSnapshot &&
                 GameSnapshotValidation.IsValid(scannerSnapshot))
        {
            if (!AreScannerStatusesKnown(scannerSnapshot))
            {
                if (sessionState.LastHoloScannerStatusRefreshSentAt is not { } scannerRefreshAt ||
                    DateTimeOffset.UtcNow - scannerRefreshAt >= ShipStatusRefreshRetryInterval)
                {
                    await commandSender.SendAsync(
                        currentAgentId,
                        new GameCommandRequest(GameCommand.RequestShipInformation),
                        cancellationToken).ConfigureAwait(false);
                    sessionState.LastHoloScannerStatusRefreshSentAt = DateTimeOffset.UtcNow;
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Refreshing ship status to verify Holo Scanner ownership",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshSent;
                }

                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for ship status to verify Holo Scanner ownership",
                    situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            sessionState.LastHoloScannerStatusRefreshSentAt = null;
        }

        IReadOnlyList<int> freshAdjacentSectors =
            moveTargetProvider is not null
            ? await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(
                situation.Snapshot?.CurrentSector,
                cancellationToken).ConfigureAwait(false)
            : Array.Empty<int>();
        if (!_serverAvoidedSectors.IsEmpty || !_combatSectors.IsEmpty)
        {
            // Server-avoided sectors ("Do you really want to warp there?") and recent alien-combat sectors are never
            // planned moves.
            freshAdjacentSectors = freshAdjacentSectors
                .Where(sector => !IsAvoidedSector(sector))
                .ToArray();
        }
        if (allowGameActions &&
            (freshAdjacentSectors.Count == 0 ||
             moveTargetProvider?.RequiresCurrentSectorDisplayBeforeMovement == true) &&
            situation.Snapshot?.CurrentSector is { } scanSector &&
            !sessionState.DisplayedSectors.Contains(scanSector))
        {
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.DisplayCurrentSector),
                cancellationToken).ConfigureAwait(false);
            sessionState.DisplayedSectors.Add(scanSector);
            statusStore?.RecordDecision(
                currentAgentId,
                "Current sector displayed",
                GameCommand.DisplayCurrentSector.ToString(),
                "Refreshing local sector and warp information before selecting a route.",
                situation);
            return AutonomousTestActionResult.Handled;
        }

        int? fedSpaceSweepTarget = null;
        if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.Sweeping)
        {
            if (currentSector is not (>= 1 and <= 10) || fedSpaceFastStartProvider is null)
            {
                sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.Skipped;
            }
            else
            {
                sessionState.FedSpaceVisitedSectors.Add(currentSector.Value);
                if (sessionState.FedSpaceVisitedSectors.Count == 10)
                {
                    sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.RefreshingCim;
                }
                else
                {
                    int? nextFedSpaceSector =
                        await fedSpaceFastStartProvider.GetNextFedSpaceSweepSectorAsync(
                            currentSector.Value,
                            sessionState.FedSpaceVisitedSectors,
                            cancellationToken).ConfigureAwait(false);
                    if (nextFedSpaceSector is not > 0 ||
                        !freshAdjacentSectors.Contains(nextFedSpaceSector.Value))
                    {
                        statusStore?.SetActivity(
                            currentAgentId,
                            "Waiting for a fresh in-FedSpace route to finish the sectors 1-10 sweep",
                            situation);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }

                    fedSpaceSweepTarget = nextFedSpaceSector;
                }
            }
        }

        if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.RefreshingCim)
        {
            if (gameScriptRunner is not IAutonomousGameCimRefresher cimRefresher ||
                fedSpaceFastStartProvider is null)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "FedSpace sweep complete; waiting for the configured port-and-warp CIM refresh integration",
                    situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            DateTimeOffset refreshNow = DateTimeOffset.UtcNow;
            if (sessionState.LastFedSpaceCimRefreshAttemptAt is { } lastRefreshAt &&
                refreshNow - lastRefreshAt < CimRefreshRetryInterval)
            {
                bool refreshed = fedSpaceFastStartProvider is IAutonomousPortCimFreshnessProvider freshness &&
                    freshness.IsPortCimFresh();
                if (!refreshed)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Waiting for fresh port and warp CIM data after the FedSpace sweep",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
            }
            else
            {
                sessionState.LastFedSpaceCimRefreshAttemptAt = refreshNow;
                try
                {
                    await cimRefresher.RefreshCimAsync(currentAgentId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        $"FedSpace CIM refresh failed: {exception.Message}",
                        situation);
                    logger.LogError(
                        exception,
                        "Could not refresh port and warp CIM after the FedSpace sweep for agent {AgentId}.",
                        currentAgentId);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                if (fedSpaceFastStartProvider is not IAutonomousPortCimFreshnessProvider refreshedCim ||
                    !refreshedCim.IsPortCimFresh())
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "FedSpace CIM refresh returned without verified fresh port CIM data",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.TradingPairs;
                sessionState.LastFedSpaceCimRefreshAttemptAt = null;
                statusStore?.RecordDecision(
                    currentAgentId,
                    "FedSpace survey complete; port and warp CIM refreshed",
                    "RefreshCim",
                    "Sectors 1-10 were visited before refreshing CIM; compatible port-pair planning is now enabled for sectors 2-10.",
                    situation);
            }

            if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.RefreshingCim &&
                fedSpaceFastStartProvider is IAutonomousPortCimFreshnessProvider currentCim &&
                currentCim.IsPortCimFresh())
            {
                sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.TradingPairs;
                sessionState.LastFedSpaceCimRefreshAttemptAt = null;
            }
        }

        IReadOnlyList<AdjacentSectorKnowledge> adjacentSectorKnowledge =
            freshAdjacentSectors.Count > 0 && moveTargetProvider is not null
                ? await moveTargetProvider.GetSectorKnowledgeAsync(
                    freshAdjacentSectors,
                    cancellationToken).ConfigureAwait(false)
                : Array.Empty<AdjacentSectorKnowledge>();
        var gameActionsEnabled = allowGameActions;
        var movementEnabled = gameActionsEnabled && !sessionState.MovementDisabled;
        IReadOnlyList<int> availableAdjacentSectors = movementEnabled
            ? freshAdjacentSectors
            : Array.Empty<int>();
        if (sessionState.LastWorldTradeAttemptSector != situation.Snapshot?.CurrentSector)
        {
            sessionState.LastWorldTradeAttemptSector = null;
        }
        var activeObjective =
            actionObjectiveProvider is not null &&
            situation.Synchronization == GameSynchronizationState.Healthy &&
            situation.Snapshot is { } validSnapshot &&
            GameSnapshotValidation.IsValid(validSnapshot)
                ? await actionObjectiveProvider.GetOrCreateActiveObjectiveAsync(
                    currentAgentId,
                    situation,
                    cancellationToken).ConfigureAwait(false)
                : null;
        bool scannerAcquisitionRouteRequired =
            gameActionsEnabled &&
            scannerTarget is not null &&
            situation.Snapshot is { } scannerAcquisitionSnapshot &&
            IsScannerTargetAbsent(scannerAcquisitionSnapshot, scannerTarget) &&
            starDockSector is > 0 &&
            currentSector is > 0 &&
            currentSector != starDockSector &&
            sessionState.FedSpaceFastStartPhase is not (
                FedSpaceFastStartPhase.Sweeping or
                FedSpaceFastStartPhase.RefreshingCim or
                FedSpaceFastStartPhase.TradingPairs);
        if (scannerAcquisitionRouteRequired)
        {
            activeObjective = new AutonomousActionObjective(
                $"Reach StarDock sector {starDockSector} to acquire a scanner before World Trade.",
                "No Density or Holo Scanner is verified. Follow the known shortest-hop route and trade only at freshly verified compatible ports.");
        }
        if (movementEnabled &&
            activeObjective is not null &&
            ObjectiveTargetsStarDock(activeObjective) &&
            situation.Snapshot?.CurrentSector is { } routeOriginSector &&
            starDockSector is { } dockSector &&
            routeOriginSector != dockSector &&
            gameWorldProvider is not null)
        {
            int? nextSector = await gameWorldProvider.GetNextSectorTowardStarDockAsync(
                routeOriginSector,
                cancellationToken).ConfigureAwait(false);
            if (nextSector is not > 0 &&
                allowGameActions &&
                ShouldPlotCourse(sessionState, routeOriginSector, dockSector))
            {
                sessionState.CoursePlotAttempts[(routeOriginSector, dockSector)] = DateTimeOffset.UtcNow;
                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.PlotCourseToSector, dockSector),
                    cancellationToken).ConfigureAwait(false);
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Course plotted",
                    GameCommand.PlotCourseToSector.ToString(),
                    $"No charted route reaches StarDock sector {dockSector}; plot it with the ship computer (no turns used) instead of wandering.",
                    situation);
                return AutonomousTestActionResult.StatusRefreshSent;
            }

            availableAdjacentSectors = nextSector is > 0 &&
                freshAdjacentSectors.Contains(nextSector.Value)
                ? [nextSector.Value]
                : [];
        }
        if (sessionState.PreviousSector is { } previousSector &&
            availableAdjacentSectors.Count > 1)
        {
            var nonBacktrackingSectors = availableAdjacentSectors
                .Where(sectorId => sectorId != previousSector)
                .ToArray();
            if (nonBacktrackingSectors.Length > 0)
            {
                availableAdjacentSectors = nonBacktrackingSectors;
            }
        }
        if (preserveFuelOreForDockShopper)
        {
            if (currentSector == starDockSector)
            {
                activeObjective = new AutonomousActionObjective(
                    $"Run the Dock Shopper at StarDock sector {starDockSector}.",
                    "The full Fuel Ore holds are in place; preserve them and use the approved scanner script.")
                {
                    PlannedScripts =
                    [
                        new AutonomousScriptPlan(
                            AutonomousScriptId.StarDockShopper,
                            "Purchase the verified missing Holo Scanner at StarDock.")
                    ]
                };
                availableAdjacentSectors = Array.Empty<int>();
            }
            else
            {
                activeObjective = new AutonomousActionObjective(
                    $"Carry full Fuel Ore holds to StarDock sector {starDockSector}.",
                    "Preserve the Dock Shopper prerequisite cargo until reaching StarDock.")
                {
                    PlannedScripts =
                    [
                        new AutonomousScriptPlan(
                            AutonomousScriptId.StarDockShopper,
                            "Use the approved scanner-upgrade script after reaching StarDock.")
                    ]
                };
                if (movementEnabled &&
                    currentSector is { } fuelRouteOrigin &&
                    gameWorldProvider is not null)
                {
                    int? nextFuelRouteSector = await gameWorldProvider.GetNextSectorTowardStarDockAsync(
                        fuelRouteOrigin,
                        cancellationToken).ConfigureAwait(false);
                    availableAdjacentSectors = nextFuelRouteSector is > 0 &&
                        freshAdjacentSectors.Contains(nextFuelRouteSector.Value)
                        ? [nextFuelRouteSector.Value]
                        : Array.Empty<int>();
                }
            }
        }
        int? currentRefurbPortClass =
            gameWorldProvider is not null && currentSector is { } refurbSector
                ? await gameWorldProvider.GetCurrentRefurbPortClassAsync(
                    refurbSector,
                    cancellationToken).ConfigureAwait(false)
                : null;
        if (gameActionsEnabled &&
            situation.Snapshot is { HoloScannerInstalled: true } postScannerSnapshot)
        {
            long credits = postScannerSnapshot.SynchronizedCredits ?? 0;
            if (credits < AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits)
            {
                activeObjective = new AutonomousActionObjective(
                    $"Earn at least {AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits:N0} credits with World Trade at StarDock.",
                    "Build a verified refurb budget, then travel to StarDock and start the fixed World Trade routine.")
                {
                    PlannedScripts =
                    [
                        new AutonomousScriptPlan(
                            AutonomousScriptId.WorldTrade,
                            "Earn the verified refurb budget with the approved World Trade script.")
                    ]
                };
                if (currentSector != starDockSector &&
                    currentSector is { } earningOrigin &&
                    starDockSector is > 0 &&
                    gameWorldProvider is not null)
                {
                    int? nextEarningSector = await gameWorldProvider.GetNextSectorTowardStarDockAsync(
                        earningOrigin,
                        cancellationToken).ConfigureAwait(false);
                    availableAdjacentSectors = nextEarningSector is > 0 &&
                        freshAdjacentSectors.Contains(nextEarningSector.Value)
                        ? [nextEarningSector.Value]
                        : Array.Empty<int>();
                }
                else if (currentSector != starDockSector)
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
                else if (currentSector == starDockSector)
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
            }
            else
            {
                activeObjective = new AutonomousActionObjective(
                    "Upgrade Cargo Holds, Fighters, and Shields at the nearest verified Class 0 port or StarDock.",
                    $"The current verified funding is {credits:N0} credits; preserve at least {AutonomousTradePolicy.RefurbCreditReserve:N0} credits after each upgrade.");
                if (currentRefurbPortClass is 0 or 9)
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
                else if (currentSector is { } refurbOrigin &&
                         gameWorldProvider is not null)
                {
                    int? nextRefurbSector = await gameWorldProvider.GetNextSectorTowardNearestRefurbPortAsync(
                        refurbOrigin,
                        cancellationToken).ConfigureAwait(false);
                    availableAdjacentSectors = nextRefurbSector is > 0 &&
                        freshAdjacentSectors.Contains(nextRefurbSector.Value)
                        ? [nextRefurbSector.Value]
                        : Array.Empty<int>();
                }
                else
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
            }
        }
        else if (gameActionsEnabled &&
                 situation.Snapshot is
                 {
                     DensityScannerInstalled: true,
                     HoloScannerInstalled: false
                 } preHoloSnapshot &&
                 !IsHoloScannerPurchaseReady(preHoloSnapshot))
        {
            long credits = preHoloSnapshot.SynchronizedCredits ?? 0;
            if (credits < AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits)
            {
                activeObjective = new AutonomousActionObjective(
                    $"Earn at least {AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits:N0} credits with compatible port-pair trading before the Holo Scanner upgrade.",
                    "Keep using fresh, profitable port pairs; prioritize the visible Density Scanner path and improve the ship before purchasing the Holo Scanner.");
            }
            else
            {
                activeObjective = new AutonomousActionObjective(
                    "Improve Fighters and Shields at the nearest verified Class 0 port or StarDock before buying the Holo Scanner.",
                    $"The Density Scanner is verified and the current funding is {credits:N0} credits. Upgrade both Fighters and Shields from live refurb quotes while preserving at least {AutonomousTradePolicy.RefurbCreditReserve:N0} credits; buy Cargo Holds only when a live quote exposes a verified price.");
                if (currentRefurbPortClass is 0 or 9)
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
                else if (currentSector is { } refurbOrigin &&
                         gameWorldProvider is not null)
                {
                    int? nextRefurbSector = await gameWorldProvider.GetNextSectorTowardNearestRefurbPortAsync(
                        refurbOrigin,
                        cancellationToken).ConfigureAwait(false);
                    availableAdjacentSectors = nextRefurbSector is > 0 &&
                        freshAdjacentSectors.Contains(nextRefurbSector.Value)
                        ? [nextRefurbSector.Value]
                        : Array.Empty<int>();
                }
                else
                {
                    availableAdjacentSectors = Array.Empty<int>();
                }
            }
        }
        if (sessionState.RefurbAttemptedSector != currentSector)
        {
            sessionState.RefurbUpgradesAttemptedAtCurrentSector.Clear();
            sessionState.RefurbFailureCounts.Clear();
            sessionState.RefurbAttemptedSector = currentSector;
        }
        if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.Sweeping)
        {
            activeObjective = new AutonomousActionObjective(
                "Visit each FedSpace sector from 1 through 10 before leaving FedSpace.",
                "The first-login FedSpace survey is bounded to sectors 1-10 and uses one verified adjacent move at a time.");
        }
        else if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.TradingPairs)
        {
            activeObjective = new AutonomousActionObjective(
                "Trade compatible port pairs in FedSpace sectors 2 through 10 after refreshing CIM.",
                "Use only known compatible pairs whose endpoints are within three directed hops, and verify every trade before continuing.");
        }
        else if (sessionState.FedSpaceFastStartPhase is
                     FedSpaceFastStartPhase.Complete or FedSpaceFastStartPhase.Skipped &&
                 scannerTarget == ScannerPurchaseTarget.Density &&
                 starDockSector is > 0)
        {
            bool atStarDock = currentSector == starDockSector;
            activeObjective = atStarDock
                ? new AutonomousActionObjective(
                    $"Acquire the Density Scanner at StarDock sector {starDockSector} before World Trade.",
                    "No scanner is verified. Run the approved Dock Shopper when ready; if funding is insufficient, use only a verified compatible port-pair trade whose next hop is in sectors 1-10, StarDock, already explored, or on the charted StarDock route. Never enter sector 99; without a Density or Holo Scanner, enter other unexplored sectors only when exploration is required.")
                : new AutonomousActionObjective(
                    $"Reach StarDock sector {starDockSector} to buy a Density Scanner before leaving safe early-game play.",
                    "The FedSpace survey/trading phase is inactive. Follow the known shortest-hop route and trade only at freshly verified compatible ports.");
            if (movementEnabled &&
                currentSector is { } fastStartOrigin &&
                fastStartOrigin != starDockSector &&
                gameWorldProvider is not null)
            {
                int? nextToDock = await gameWorldProvider.GetNextSectorTowardStarDockAsync(
                    fastStartOrigin,
                    cancellationToken).ConfigureAwait(false);
                availableAdjacentSectors = nextToDock is > 0 &&
                    freshAdjacentSectors.Contains(nextToDock.Value)
                    ? [nextToDock.Value]
                    : [];
            }
        }
        int? tradeSectorNow = situation.Snapshot?.CurrentSector;
        if (preserveFuelOreForDockShopper)
        {
            sessionState.PendingTradePartnerSector = null;
            sessionState.PlannedTradeSellerSector = null;
        }
        int? pendingPartnerSector = sessionState.PendingTradePartnerSector;
        int? forcedTradeRouteSector = null;
        if (tradeSectorNow is { } partnerCheckSector &&
            pendingPartnerSector == partnerCheckSector &&
            (situation.Snapshot is { HoldsEmpty: { } empty, HoldsTotal: { } total } && empty >= total ||
             sessionState.PortTradeAttemptedSectors.Contains(partnerCheckSector)))
        {
            sessionState.PendingTradePartnerSector = null;
            pendingPartnerSector = null;
        }
        if (movementEnabled &&
            pendingPartnerSector is { } partnerTarget &&
            tradeSectorNow is { } currentSectorForPartner &&
            currentSectorForPartner != partnerTarget)
        {
            int? nextTowardPartner = freshAdjacentSectors.Contains(partnerTarget)
                ? partnerTarget
                : sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.TradingPairs &&
                  fedSpaceFastStartProvider is not null
                    ? await fedSpaceFastStartProvider.GetNextSectorTowardFedSpaceTradeTargetAsync(
                        currentSectorForPartner,
                        partnerTarget,
                        cancellationToken).ConfigureAwait(false)
                    : gameWorldProvider is not null
                    ? await gameWorldProvider.GetNextSectorTowardSectorAsync(
                        currentSectorForPartner,
                        partnerTarget,
                        cancellationToken).ConfigureAwait(false)
                    : null;
            if (nextTowardPartner is > 0 && freshAdjacentSectors.Contains(nextTowardPartner.Value))
            {
                availableAdjacentSectors = [nextTowardPartner.Value];
                forcedTradeRouteSector = nextTowardPartner.Value;
            }
        }
        int? plannedTradeSellerSector = sessionState.PlannedTradeSellerSector;
        if (movementEnabled &&
            pendingPartnerSector is null &&
            plannedTradeSellerSector is { } plannedSeller &&
            tradeSectorNow is { } currentSectorForTrade &&
            currentSectorForTrade != plannedSeller)
        {
            int? nextTowardSeller = gameWorldProvider is not null
                ? sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.TradingPairs &&
                  fedSpaceFastStartProvider is not null
                    ? await fedSpaceFastStartProvider.GetNextSectorTowardFedSpaceTradeTargetAsync(
                        currentSectorForTrade,
                        plannedSeller,
                        cancellationToken).ConfigureAwait(false)
                    : await gameWorldProvider.GetNextSectorTowardSectorAsync(
                    currentSectorForTrade,
                    plannedSeller,
                    cancellationToken).ConfigureAwait(false)
                : null;
            if (nextTowardSeller is > 0 && freshAdjacentSectors.Contains(nextTowardSeller.Value))
            {
                availableAdjacentSectors = [nextTowardSeller.Value];
                forcedTradeRouteSector = nextTowardSeller.Value;
            }
            else
            {
                sessionState.PortTradeAttemptedSectors.Add(plannedSeller);
                sessionState.PlannedTradeSellerSector = null;
                plannedTradeSellerSector = null;
            }
        }
        int? nextRouteSector = availableAdjacentSectors.Count == 1
            ? availableAdjacentSectors[0]
            : null;
        AutonomousPortTradeOpportunity? portTradeOpportunity = null;
        if (gameActionsEnabled &&
            !preserveFuelOreForDockShopper &&
            situation.Snapshot is { } tradeSnapshot &&
            GameSnapshotValidation.IsValid(tradeSnapshot) &&
            tradeSnapshot.CurrentSector is { } tradeSector)
        {
            if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.TradingPairs &&
                fedSpaceFastStartProvider is not null)
            {
                portTradeOpportunity = await fedSpaceFastStartProvider.GetFedSpaceTradeOpportunityAsync(
                    tradeSector,
                    nextRouteSector,
                    tradeSnapshot,
                    sessionState.PortTradeAttemptedSectors,
                    needsFuelOreForDockShopper ? TradeProduct.FuelOre : null,
                    cancellationToken).ConfigureAwait(false);
                if (portTradeOpportunity is null)
                {
                    sessionState.FedSpaceFastStartPhase = FedSpaceFastStartPhase.Complete;
                }
            }
            else if (sessionState.FedSpaceFastStartPhase != FedSpaceFastStartPhase.Complete &&
                     portTradeOpportunityProvider is not null)
            {
                RecordCommerceReportStock(situation);
                var excludedSellers = new HashSet<int>(sessionState.PortTradeAttemptedSectors);
                for (int replan = 0; replan < 4; replan++)
                {
                    portTradeOpportunity = await portTradeOpportunityProvider.GetOpportunityAsync(
                        tradeSector,
                        sessionState.PreviousSector,
                        nextRouteSector,
                        tradeSnapshot,
                        cancellationToken,
                        excludedSellers,
                        needsFuelOreForDockShopper ? TradeProduct.FuelOre : null).ConfigureAwait(false);
                    // The map's stock can be stale; a port that just reported nearly none (1-2 Fuel Ore traded
                    // back and forth for a turn each) is skipped and the plan made again without it.
                    if (portTradeOpportunity is not { SellingExistingCargo: false } buyPlan ||
                        !IsRecentlyLowStock(buyPlan.TradeSector ?? tradeSector, buyPlan.Product, tradeSnapshot.HoldsTotal))
                    {
                        break;
                    }
                    excludedSellers.Add(buyPlan.TradeSector ?? tradeSector);
                    portTradeOpportunity = null;
                }
            }
        }
        if (gameActionsEnabled &&
            currentRefurbPortClass == 9 &&
            situation.Snapshot is { CurrentSector: { } starDockTradeSector } starDockTradeSnapshot &&
            !sessionState.PortTradeAttemptedSectors.Contains(starDockTradeSector) &&
            PortTradeCompatibility.FindSellableCargo(9, starDockTradeSnapshot) is { } starDockCargoProduct)
        {
            portTradeOpportunity = new AutonomousPortTradeOpportunity(
                starDockTradeSector,
                starDockCargoProduct,
                SellingExistingCargo: true);
        }
        if (pendingPartnerSector is not null &&
            portTradeOpportunity?.TradeSector is { } deferredTradeTarget &&
            deferredTradeTarget != situation.Snapshot?.CurrentSector)
        {
            portTradeOpportunity = null;
        }
        if (plannedTradeSellerSector is { } sellerAtCurrentSector &&
            sellerAtCurrentSector == tradeSectorNow &&
            (portTradeOpportunity is null ||
             (portTradeOpportunity.TradeSector is { } opportunityTradeSector &&
              opportunityTradeSector != sellerAtCurrentSector)))
        {
            sessionState.PortTradeAttemptedSectors.Add(sellerAtCurrentSector);
            sessionState.PlannedTradeSellerSector = null;
            plannedTradeSellerSector = null;
        }
        if (plannedTradeSellerSector is { } existingSeller &&
            tradeSectorNow != existingSeller &&
            portTradeOpportunity?.TradeSector is { } alternateSeller &&
            alternateSeller != existingSeller &&
            portTradeOpportunity.RouteSector != alternateSeller)
        {
            portTradeOpportunity = null;
        }
        if (movementEnabled &&
            situation.Snapshot is
            {
                DensityScannerInstalled: not true,
                HoloScannerInstalled: not true
            })
        {
            // The next hop of the shortest charted route to StarDock (often plotted by the ship computer) is allowed
            // even if unexplored: reaching StarDock is how a scannerless ship gets its scanner. Sector 99 stays blocked.
            int? starDockRouteHop =
                starDockSector is { } routeDock &&
                currentSector is { } routeFrom &&
                routeFrom != routeDock &&
                gameWorldProvider is not null
                    ? await gameWorldProvider.GetNextSectorTowardStarDockAsync(routeFrom, cancellationToken)
                        .ConfigureAwait(false)
                    : null;
            sessionState.ScannerlessStarDockRouteHop =
                starDockRouteHop is > 0 and not KnownHighRiskSector ? starDockRouteHop : null;
            availableAdjacentSectors = availableAdjacentSectors
                .Where(targetSector =>
                    targetSector == sessionState.ScannerlessStarDockRouteHop ||
                    IsScannerlessDestinationAllowed(
                        targetSector,
                        starDockSector,
                        adjacentSectorKnowledge))
                .ToArray();

            // Same for the next hop toward a Fuel Ore seller when the Dock Shopper needs ore: without that cargo the
            // scanner cannot be bought, and dropping the plan only in some sectors made the ship oscillate.
            bool fuelOreRouteForDockShopper =
                needsFuelOreForDockShopper &&
                portTradeOpportunity is { SellingExistingCargo: false, Product: TradeProduct.FuelOre } &&
                portTradeOpportunity.RouteSector is > 0 and not KnownHighRiskSector;
            sessionState.ScannerlessFuelOreRouteHop =
                fuelOreRouteForDockShopper ? portTradeOpportunity!.RouteSector : null;
            if (portTradeOpportunity?.RouteSector is { } scannerlessTradeRouteSector &&
                !fuelOreRouteForDockShopper &&
                !IsScannerlessDestinationAllowed(
                    scannerlessTradeRouteSector,
                    starDockSector,
                    adjacentSectorKnowledge))
            {
                portTradeOpportunity = null;
            }
        }
        // Once the scanner is affordable and StarDock is reachable, buying more cargo only delays the scanner: back-to-back
        // trades keep a partner pending, which disables the StarDock return. Carried cargo may still be sold.
        if (scannerTarget is not null &&
            starDockSector is { } affordableDock &&
            currentSector is { } affordableFrom &&
            affordableFrom != affordableDock &&
            gameWorldProvider is not null &&
            situation.Snapshot is { } affordableSnapshot &&
            IsScannerTargetAbsent(affordableSnapshot, scannerTarget) &&
            affordableSnapshot.SynchronizedCredits is { } affordableCredits &&
            affordableCredits >= GetScannerGoCredits(affordableSnapshot, scannerTarget) &&
            await gameWorldProvider.GetNextSectorTowardStarDockAsync(affordableFrom, cancellationToken)
                .ConfigureAwait(false) is > 0 and var affordableDockHop)
        {
            // Fuel Ore is still bought: the Dock Shopper requires holds full of it.
            bool fuelOreForDockShopperAvailable =
                needsFuelOreForDockShopper &&
                portTradeOpportunity is { SellingExistingCargo: false, Product: TradeProduct.FuelOre };
            if (portTradeOpportunity is { SellingExistingCargo: false } && !fuelOreForDockShopperAvailable)
            {
                portTradeOpportunity = null;
            }
            if (!HasCarriedCargo(affordableSnapshot) && !fuelOreForDockShopperAvailable)
            {
                sessionState.PendingTradePartnerSector = null;
                sessionState.PlannedTradeSellerSector = null;
                pendingPartnerSector = null;
                plannedTradeSellerSector = null;
                forcedTradeRouteSector = null;
                if (movementEnabled && freshAdjacentSectors.Contains(affordableDockHop))
                {
                    availableAdjacentSectors = [affordableDockHop];
                }
            }
        }
        // Safety net: three A-B-A-B round trips without a verified trade mean two rules are fighting. Drop the trade plan
        // pulling the ship back so a different plan (StarDock, another port, or exploration) can win.
        if (IsOscillating(sessionState.RecentMoveTargets) && portTradeOpportunity is not null)
        {
            logger.LogWarning(
                "Agent {AgentId} oscillated between sectors {First} and {Second}; dropping the trade plan toward sector {TradeSector}.",
                currentAgentId,
                sessionState.RecentMoveTargets[^1],
                sessionState.RecentMoveTargets[^2],
                portTradeOpportunity.TradeSector ?? portTradeOpportunity.PartnerSector);
            if (portTradeOpportunity.TradeSector is { } oscillationTradeSector)
            {
                sessionState.PortTradeAttemptedSectors.Add(oscillationTradeSector);
            }
            if (portTradeOpportunity.RouteSector is { } oscillationRouteSector)
            {
                sessionState.PortTradeAttemptedSectors.Add(oscillationRouteSector);
            }
            portTradeOpportunity = null;
            sessionState.PendingTradePartnerSector = null;
            sessionState.PlannedTradeSellerSector = null;
            pendingPartnerSector = null;
            plannedTradeSellerSector = null;
            forcedTradeRouteSector = null;
            sessionState.RecentMoveTargets.Clear();
        }
        bool remoteTradeOpportunity =
            portTradeOpportunity?.TradeSector is { } tradeTargetSector &&
            tradeTargetSector != situation.Snapshot?.CurrentSector &&
            portTradeOpportunity.RouteSector is { } tradeRouteSector &&
            freshAdjacentSectors.Contains(tradeRouteSector) &&
            !sessionState.PortTradeAttemptedSectors.Contains(tradeTargetSector);
        if (remoteTradeOpportunity &&
            portTradeOpportunity?.TradeSector is { } selectedTradeTargetSector)
        {
            availableAdjacentSectors = [portTradeOpportunity!.RouteSector!.Value];
            forcedTradeRouteSector = portTradeOpportunity.RouteSector.Value;
            sessionState.PlannedTradeSellerSector = selectedTradeTargetSector;
        }
        else if (portTradeOpportunity?.TradeSector is { } invalidTradeTarget &&
                 invalidTradeTarget != situation.Snapshot?.CurrentSector &&
                 sessionState.PendingTradePartnerSector is null)
        {
            portTradeOpportunity = null;
        }
        if (portTradeOpportunity is { } guardedCheck &&
            new[]
            {
                guardedCheck.PartnerSector,
                guardedCheck.TradeSector ?? 0,
                guardedCheck.RouteSector ?? 0,
                guardedCheck.FollowUpPartnerSector ?? 0
            }.Any(sector => sector > 0 && sector != situation.Snapshot?.CurrentSector && IsAvoidedSector(sector)))
        {
            // The plan needs a sector where the ship recently met hostile fighters or an alien; drop it so the
            // agent does not walk back into the encounter (observed: a retreat loop between two toll sectors).
            portTradeOpportunity = null;
            sessionState.PlannedTradeSellerSector = null;
            sessionState.PendingTradePartnerSector = null;
        }
        IAutonomousPortCimFreshnessProvider? cimFreshnessProvider =
            portTradeOpportunityProvider as IAutonomousPortCimFreshnessProvider;
        bool portCimFresh = cimFreshnessProvider?.IsPortCimFresh() == true;
        // A refurb routine about to run here does not need port CIM; refresh after it instead of delaying it ~20s.
        bool refurbRoutineDueHere =
            currentRefurbPortClass is 0 or 9 &&
            situation.Snapshot is { SynchronizedCredits: { } refurbDueCredits, CurrentSector: { } refurbDueSector } &&
            refurbDueCredits > AutonomousTradePolicy.RefurbCreditReserve &&
            (sessionState.RefurbRoutineSector == refurbDueSector ||
             refurbDueCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
             (sessionState.RefurbRoutineCompletedAt is not { } lastRefurbAt ||
              DateTimeOffset.UtcNow - lastRefurbAt >= RefurbRoutineCooldown));
        if (portCimFresh)
        {
            sessionState.LastPortCimRefreshAttemptAt = null;
            sessionState.LastPortCimRefreshError = null;
        }
        else if (gameActionsEnabled &&
                 !refurbRoutineDueHere &&
                 !preserveFuelOreForDockShopper &&
                 portTradeOpportunity is null &&
                 // Not mid-trip: a 4.5-minute CIM refresh at each hop of a planned route turned a donor's trip to
                 // StarDock into one sector per 15-30 minutes.
                 sessionState.Travel is null &&
                 cimFreshnessProvider is not null &&
                 gameScriptRunner is IAutonomousGameCimRefresher cimRefresher)
        {
            bool mayContinueWithoutPortCim =
                situation.Snapshot is { } currentSnapshot &&
                !HasCarriedCargo(currentSnapshot);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (sessionState.LastPortCimRefreshAttemptAt is { } lastRefreshAt &&
                now - lastRefreshAt < CimRefreshRetryInterval)
            {
                string activity = sessionState.LastPortCimRefreshError is { } refreshError
                    ? $"CIM refresh retry scheduled: {refreshError}"
                    : "Waiting for the port and warp CIM refresh to complete";
                if (!mayContinueWithoutPortCim)
                {
                    statusStore?.SetActivity(currentAgentId, activity, situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                statusStore?.SetActivity(
                    currentAgentId,
                    $"{activity}; no cargo is aboard, continuing with non-trade decisions",
                    situation);
            }
            else
            {
                sessionState.LastPortCimRefreshAttemptAt = now;
                statusStore?.SetActivity(
                    currentAgentId,
                    "Refreshing stale port and warp CIM before trade planning",
                    situation);
                try
                {
                    await cimRefresher.RefreshCimAsync(currentAgentId, cancellationToken)
                        .ConfigureAwait(false);
                    sessionState.LastPortCimRefreshAttemptAt = null;
                    sessionState.LastPortCimRefreshError = null;
                    statusStore?.RecordDecision(
                        currentAgentId,
                        "Port and warp CIM refreshed",
                        "RefreshCim",
                        "The port and warp data was stale; refreshed both before resuming trade and movement decisions.",
                        situation);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    sessionState.LastPortCimRefreshError = exception.Message;
                    logger.LogError(
                        exception,
                        "Could not refresh stale port and warp CIM for agent {AgentId}.",
                        currentAgentId);
                    if (!mayContinueWithoutPortCim)
                    {
                        statusStore?.SetActivity(
                            currentAgentId,
                            $"Port and warp CIM refresh failed: {exception.Message}",
                            situation);
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }

                    statusStore?.SetActivity(
                        currentAgentId,
                        $"Port and warp CIM refresh failed: {exception.Message}; no cargo is aboard, continuing with non-trade decisions",
                        situation);
                }

                if (sessionState.LastPortCimRefreshError is null)
                {
                    return AutonomousTestActionResult.StatusRefreshSent;
                }
            }
        }

        if (gameActionsEnabled &&
            situation.Snapshot is { } cargoSnapshot &&
            HasCarriedCargo(cargoSnapshot) &&
            portTradeOpportunity is null &&
            !preserveFuelOreForDockShopper &&
            !portCimFresh &&
            sessionState.Travel is null && // the refresh is skipped mid-trip, so do not wait for it then
            // The CIM refresh above is skipped while a refurb is due here, so waiting for it deadlocked (observed: an
            // Enterprise holding a 1M corp gift sat at StarDock for over an hour, 405 "Waiting for port CIM" cycles).
            !refurbRoutineDueHere)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for fresh port CIM before moving with carried cargo",
                situation);
            statusStore?.RecordDecision(
                currentAgentId,
                "Waiting for port CIM",
                "No fresh compatible buyer is known for carried cargo; refresh CIM before moving.",
                "Hold position until fresh port data identifies a buyer for the cargo already aboard.",
                situation);
            return AutonomousTestActionResult.Handled;
        }
        if (gameActionsEnabled &&
            situation.Snapshot is { } knownCargoSnapshot &&
            HasCarriedCargo(knownCargoSnapshot) &&
            portTradeOpportunity is null &&
            !preserveFuelOreForDockShopper &&
            portCimFresh)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "No compatible cargo buyer in fresh CIM; evaluating adjacent progress",
                situation);
        }
        bool portTradeAttemptedAtCurrentSector =
            situation.Snapshot?.CurrentSector is { } currentTradeSector &&
            sessionState.PortTradeAttemptedSectors.Contains(currentTradeSector);
        long? scannerFundingTargetCredits = null;
        long? scannerFundingShortfallCredits = null;
        if (situation.Snapshot is
            {
                DensityScannerInstalled: false,
                HoloScannerInstalled: false,
                SynchronizedCredits: { } scannerFundingCredits
            })
        {
            scannerFundingTargetCredits = GetScannerGoCredits(situation.Snapshot, scannerTarget);
            scannerFundingShortfallCredits = Math.Max(
                0L,
                scannerFundingTargetCredits.Value - scannerFundingCredits);
        }

        var relevantKnowledge = actionKnowledgeProvider is not null
            ? await actionKnowledgeProvider.GetRelevantKnowledgeAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false)
            : Array.Empty<AutonomousActionKnowledgeItem>();
        var recentReactiveSignals = await GetRecentReactiveSignalsAsync(
            currentAgentId,
            cancellationToken).ConfigureAwait(false);
        if (fedSpaceSweepTarget is { } verifiedSweepTarget && movementEnabled)
        {
            availableAdjacentSectors = [verifiedSweepTarget];
        }
        if (scannerFundingShortfallCredits is > 0 &&
            currentSector != starDockSector &&
            sessionState.FedSpaceFastStartPhase != FedSpaceFastStartPhase.Sweeping)
        {
            long verifiedCredits = situation.Snapshot!.SynchronizedCredits!.Value;
            activeObjective = new AutonomousActionObjective(
                $"Earn at least {scannerFundingTargetCredits!.Value.ToString("N0", CultureInfo.InvariantCulture)} credits through compatible port trades before traveling to StarDock sector {starDockSector} for the Density Scanner.",
                $"The verified balance is {verifiedCredits.ToString("N0", CultureInfo.InvariantCulture)} credits, leaving a scanner funding shortfall of {scannerFundingShortfallCredits.Value.ToString("N0", CultureInfo.InvariantCulture)}. Complete and verify a known compatible trade before resuming the StarDock route.");
        }

        // A reconnect or restart starts a fresh session; restore the refurb cooldown so a maxed ship does not make
        // a pointless round trip to StarDock after every restart.
        await RestoreRefurbIdleAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        if (sessionState.Travel is { } probeArrival && currentSector == probeArrival.Destination.Sector)
        {
            sessionState.Travel = null;
        }

        if (allowGameActions &&
            !_policeHqProbed &&
            DateTimeOffset.UtcNow >= _nextCommissionApplyAt &&
            !_shipUpgrade.Commissioned &&
            // Game X: the FedPolice accept applications from +501 alignment; below that every visit is "not
            // worthy", so team members only apply once they qualify (other games keep the one probe per run).
            (string.IsNullOrWhiteSpace(teamId) || situation.Snapshot?.Alignment is >= CommissionMinimumAlignment) &&
            starDockSector is { } probeDock &&
            currentSector == probeDock &&
            sessionState.Travel is null &&
            !sessionState.WorldTradeModeStarted &&
            gameScriptRunner is IAutonomousPlanetOperations probeOperations)
        {
            // Apply once per run for a Federal Commission at the FedPolice desk (menu option A); the commission
            // unlocks the Imperial StarShip. The server's reply is journaled verbatim.
            _policeHqProbed = string.IsNullOrWhiteSpace(teamId);
            _nextCommissionApplyAt = DateTimeOffset.UtcNow.AddHours(1);
            try
            {
                IReadOnlyList<string> reply = await probeOperations
                    .ApplyForFederalCommissionAsync(currentAgentId, cancellationToken)
                    .ConfigureAwait(false);
                int start = Math.Max(0, reply.ToList().FindIndex(line => line.Contains("<FedPolice>", StringComparison.Ordinal)));
                string text = string.Join(" | ", reply.Skip(start).Take(30));
                if (text.Contains("already are commissioned", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("Congratulations", StringComparison.OrdinalIgnoreCase))
                {
                    // Load first: saving defaults over the stored stage once lost a purchased Imperial.
                    await LoadShipUpgradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    _shipUpgrade.Commissioned = true;
                    await SaveShipUpgradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(
                        currentAgentId,
                        new AgentJournalEntry(DateTimeOffset.UtcNow, "FederalCommission", text),
                        cancellationToken).ConfigureAwait(false);
                }
                return RecordPlanetStep(currentAgentId, situation, "Applied for a Federal Commission", "ApplyFederalCommission",
                    "Applied at the FedPolice desk: " + (text.Length <= 300 ? text : text[..300]));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Police HQ probe failed for agent {AgentId}.", currentAgentId);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }

        await PostShipReportAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false);
        await RunCeoCoordinationAsync(currentAgentId, cancellationToken).ConfigureAwait(false);

        if (RoleAllows(CorpTask.Hunt) && await TryRunHunterPlanetErrandAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } errandResult)
        {
            return errandResult;
        }

        if (await TryBoardSpareCorpShipAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } spareResult)
        {
            return spareResult;
        }

        if (await TryRunCeoMaintenanceAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } ceoResult)
        {
            return ceoResult;
        }

        if (RoleAllows(CorpTask.Defense) && await TryRunHomeDefenseAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } defenseResult)
        {
            return defenseResult;
        }

        if (await TryRunTeamCorporationAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false) is { } teamResult)
        {
            return teamResult;
        }
        if (await TryAnswerDistressAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken).ConfigureAwait(false) is { } distressAnswer)
        {
            return distressAnswer;
        }
        if (await TrySayCorpChatAsync(currentAgentId, sessionState, situation, cancellationToken).ConfigureAwait(false) is { } chatResult)
        {
            return chatResult;
        }
        if (await TryRunEscortAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken).ConfigureAwait(false) is { } escortStep)
        {
            return escortStep;
        }

        if (await TryRunTeamShipSurveyAsync(currentAgentId, situation, currentSector, starDockSector, cancellationToken)
                .ConfigureAwait(false) is { } surveyResult)
        {
            return surveyResult;
        }

        if (await TryHuntVillainAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } huntResult)
        {
            return huntResult;
        }

        if (RoleAllows(CorpTask.Citadel) && await TryWorkHomeCitadelAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } citadelResult)
        {
            return citadelResult;
        }

        if (RoleAllows(CorpTask.CollectFighters) && await TryCollectHomeFightersAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } fighterResult)
        {
            return fighterResult;
        }

        if (await TryBankInCitadelAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } treasuryResult)
        {
            return treasuryResult;
        }

        if (RoleAllows(CorpTask.PortUpgrade) && await TryUpgradeHomePortAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } portResult)
        {
            return portResult;
        }

        // Qualified for the Enterprise but nothing brings the member to StarDock any more (the planet farm stops at 4,096
        // experience and top-ups are skipped): fly there to upgrade (observed: a qualified member traded for an hour).
        if (allowGameActions &&
            !string.IsNullOrWhiteSpace(teamId) &&
            starDockSector is { } upgradeDock &&
            currentSector is { } upgradeFrom && upgradeFrom != upgradeDock &&
            sessionState.Travel is null &&
            DateTimeOffset.UtcNow >= _enterpriseTripAt &&
            situation.Snapshot is { SynchronizedCredits: { } tripCredits } tripSnapshot &&
            tripSnapshot.Alignment is >= CommissionMinimumAlignment &&
            tripSnapshot.Experience is >= EnterpriseMinimumExperience &&
            tripSnapshot.Ship?.ShipType?.Contains("Constellation", StringComparison.OrdinalIgnoreCase) == true &&
            tripCredits + (_bankBalance ?? 300_000) >= 380_000 + LadderArmingMargin)
        {
            _enterpriseTripAt = DateTimeOffset.UtcNow.AddMinutes(30);
            if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
            {
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
            }
            if (await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, upgradeFrom, upgradeDock,
                    "StarDock", "Commissioned and experienced: trade the Constellation in for an Enterprise StarShip.", cancellationToken)
                    .ConfigureAwait(false) is { } tripResult)
            {
                return tripResult;
            }
        }

        // A newly commissioned member draws on its own savings for the Enterprise (Game X's commissioned ship): the
        // ladder needs its budget plus an arming margin on hand, and growth funding stops at the commission line.
        long enterpriseNeed = 380_000 + LadderArmingMargin;
        if (allowGameActions &&
            !string.IsNullOrWhiteSpace(teamId) &&
            starDockSector is { } enterpriseDock &&
            currentSector == enterpriseDock &&
            !sessionState.WorldTradeModeStarted &&
            situation.Snapshot is { SynchronizedCredits: { } shipCredits } commissionSnapshot &&
            commissionSnapshot.Alignment is >= CommissionMinimumAlignment &&
            commissionSnapshot.Experience is >= EnterpriseMinimumExperience &&
            commissionSnapshot.Ship?.ShipType is { } currentType &&
            currentType.Contains("Constellation", StringComparison.OrdinalIgnoreCase) &&
            shipCredits < enterpriseNeed &&
            await TryWithdrawSavingsAsync(currentAgentId, sessionState, situation, shipCredits, cancellationToken,
                enterpriseNeed - shipCredits + 10_000, "for the Enterprise StarShip").ConfigureAwait(false) is { } enterpriseFunds)
        {
            return enterpriseFunds;
        }

        if (await TryBankSavingsAsync(currentAgentId, sessionState, situation, currentSector, starDockSector, cancellationToken)
                .ConfigureAwait(false) is { } bankResult)
        {
            return bankResult;
        }

        // Learn the Galactic Bank (user request: savings let an agent recover on its own). One member reads the
        // bank's help once and shares it on the corp bus; deposits are built on the real menu afterwards.
        if (allowGameActions &&
            !string.IsNullOrWhiteSpace(teamId) &&
            !_bankProbed &&
            !_team.BankHelpPosted &&
            starDockSector is { } bankDock &&
            currentSector == bankDock &&
            !sessionState.WorldTradeModeStarted &&
            gameScriptRunner is IAutonomousPlanetOperations bankOperations)
        {
            _bankProbed = true;
            try
            {
                IReadOnlyList<string> help = await bankOperations.UseGalacticBankAsync(currentAgentId, "?", null, cancellationToken)
                    .ConfigureAwait(false);
                string text = string.Join(" | ", help.Where(line => !line.Contains("TellBorg", StringComparison.OrdinalIgnoreCase)).TakeLast(30));
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId,
                        new AgentJournalEntry(DateTimeOffset.UtcNow, "GalacticBank", text), cancellationToken).ConfigureAwait(false);
                }
                await PostTeamAsync(currentAgentId, "bank", text.Length <= 3000 ? text : text[..3000], cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Galactic Bank surveyed", "SurveyGalacticBank", text);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Galactic Bank survey failed for agent {AgentId}.", currentAgentId);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }

        if (await TryFarmAlignmentAsync(currentAgentId, sessionState, situation, currentSector, starDockSector, cancellationToken)
                .ConfigureAwait(false) is { } alignmentResult)
        {
            return alignmentResult;
        }

        if (await TryRunTeamRescueAsync(currentAgentId, sessionState, situation, currentSector, starDockSector, cancellationToken)
                .ConfigureAwait(false) is { } rescueResult)
        {
            return rescueResult;
        }

        if (await TryRunNewPlayerGoalAsync(
                currentAgentId,
                sessionState,
                situation,
                currentSector,
                starDockSector,
                currentSectorIsFederationSpace,
                movementEnabled,
                cancellationToken).ConfigureAwait(false) is { } newPlayerResult)
        {
            return newPlayerResult;
        }

        if (await TryRunShipUpgradeAsync(
                currentAgentId,
                sessionState,
                situation,
                currentSector,
                starDockSector,
                movementEnabled,
                cancellationToken).ConfigureAwait(false) is { } shipResult)
        {
            return shipResult;
        }

        if (movementEnabled &&
            await TryRearmAtClassZeroPortAsync(currentAgentId, sessionState, situation, currentSector, cancellationToken)
                .ConfigureAwait(false) is { } classZeroResult)
        {
            return classZeroResult;
        }

        if (RoleAllows(CorpTask.Colonize) && await TryRunPlanetRoutineAsync(
                currentAgentId,
                sessionState,
                situation,
                currentSector,
                starDockSector,
                movementEnabled,
                cancellationToken).ConfigureAwait(false) is { } planetResult)
        {
            return planetResult;
        }

        // Maxed ship with credits to spare: World Trade at StarDock is the earning routine. Without this the agent
        // idled away from StarDock (nearby pairs guarded, nothing to refurb) asking the Pilot for moves it rejected.
        // An under-armed Soyuz arms at a Class 0 port first; neither StarDock trip below may pull it to a pirate-camped
        // StarDock (observed 2026-11-26: the refurb trip sent the 0-fighter Soyuz there twice).
        bool soyuzArmingElsewhere = situation.Snapshot is { } armingSnapshot && SoyuzArmsAtClassZero(armingSnapshot);
        if (movementEnabled &&
            sessionState.Travel is null &&
            !soyuzArmingElsewhere &&
            (IsRefurbBudgetIdle(sessionState) || IsNearlyMaxedForRefurb(situation.Snapshot)) &&
            !sessionState.WorldTradeModeStarted &&
            gameScriptRunner is not null &&
            gameWorldProvider is not null &&
            starDockSector is { } worldTradeDock &&
            currentSector is { } worldTradeOrigin &&
            worldTradeOrigin != worldTradeDock &&
            situation.Snapshot is { Turns: >= MinimumExplorationTurns } &&
            await TryCreateTravelDestinationAsync(
                    worldTradeOrigin,
                    worldTradeDock,
                    "StarDock",
                    sessionState,
                    cancellationToken).ConfigureAwait(false) is { } worldTradeDestination)
        {
            sessionState.PendingTradePartnerSector = null;
            sessionState.PlannedTradeSellerSector = null;
            StartTravel(
                currentAgentId,
                sessionState,
                worldTradeDestination,
                "The ship is fully upgraded; travel to StarDock to keep earning with World Trade.",
                situation);
        }

        // Multi-hop travel routine: once a destination is chosen, the worker follows the plotted route one verified
        // adjacent hop per cycle without consulting the Pilot model, and hands control back on arrival or interruption.
        if (movementEnabled &&
            sessionState.Travel is null &&
            !soyuzArmingElsewhere &&
            (sessionState.RefurbRoutineCompletedAt is not { } refurbDoneAt ||
             DateTimeOffset.UtcNow - refurbDoneAt >= RefurbRoutineCooldown) &&
            gameWorldProvider is not null &&
            currentSector is { } refurbTravelOrigin &&
            currentRefurbPortClass is not (0 or 9) &&
            !IsNearlyMaxedForRefurb(situation.Snapshot) &&
            // A trade loop always has a pending partner, which kept the ship trading at 1.4M credits without ever
            // refurbishing; cargo aboard does not get in the way of a refurb, so the trip may start mid-loop.
            situation.Snapshot is
            {
                HoloScannerInstalled: true,
                SynchronizedCredits: >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits,
                Turns: >= MinimumExplorationTurns
            })
        {
            int? nearestRefurbSector = await gameWorldProvider.GetNearestRefurbPortSectorAsync(
                refurbTravelOrigin,
                cancellationToken).ConfigureAwait(false);
            AutonomousTravelDestination? refurbDestination = nearestRefurbSector is { } refurbTarget
                ? await TryCreateTravelDestinationAsync(
                    refurbTravelOrigin,
                    refurbTarget,
                    refurbTarget == starDockSector ? "StarDock refurb" : "Class 0 refurb port",
                    sessionState,
                    cancellationToken).ConfigureAwait(false)
                : null;
            if (refurbDestination is not null)
            {
                sessionState.PendingTradePartnerSector = null;
                sessionState.PlannedTradeSellerSector = null;
                sessionState.AutomaticRefurbTravelStarted = true;
                StartTravel(
                    currentAgentId,
                    sessionState,
                    refurbDestination,
                    "The refurb budget is verified; travel to the nearest refurb port to upgrade Holds, Fighters, and Shields.",
                    situation);
            }
        }

        int? travelNextHop = null;
        if (sessionState.Travel is { } travel && currentSector is { } travelOrigin)
        {
            AutonomousTravelDestination destination = travel.Destination;
            string? travelStopReason = null;
            if (travelOrigin == destination.Sector)
            {
                sessionState.Travel = null;
                statusStore?.SetActivity(
                    currentAgentId,
                    $"Travel complete: arrived at {destination.Label} sector {destination.Sector} after {travel.HopsSent} hop(s)",
                    situation);
                logger.LogInformation(
                    "Travel routine for agent {AgentId} reached {Label} sector {Sector} after {Hops} hop(s).",
                    currentAgentId,
                    destination.Label,
                    destination.Sector,
                    travel.HopsSent);
            }
            else if (!movementEnabled || gameWorldProvider is null)
            {
                travelStopReason = "movement is disabled";
            }
            else if (situation.Snapshot is not { Turns: >= MinimumExplorationTurns })
            {
                travelStopReason = "turns are below the travel reserve";
            }
            else if (sessionState.LastFighterEncounterAt is { } encounterAt && encounterAt >= travel.StartedAt)
            {
                travelStopReason = "a fighter encounter interrupted the route";
            }
            else if (travel.HopsSent >= destination.Hops + MaximumTravelDetourHops)
            {
                travelStopReason = $"the route exceeded {destination.Hops + MaximumTravelDetourHops} hops";
            }
            else
            {
                IReadOnlyList<int> route = await gameWorldProvider.GetRouteAvoidingAsync(
                    travelOrigin,
                    destination.Sector,
                    GetRouteAvoidSectors(sessionState),
                    cancellationToken).ConfigureAwait(false);
                int? nextHop = route.Count > 1 ? route[1] : null;
                if (nextHop is not { } hop)
                {
                    travelStopReason = $"no known route remains from sector {travelOrigin}";
                }
                else if (sessionState.HostileSectors.Contains(hop) || _team.AvoidSectors.Contains(hop) ||
                         await gameWorldProvider.IsSectorHazardousAsync(hop, cancellationToken).ConfigureAwait(false))
                {
                    travelStopReason = $"next hop {hop} has recorded hostile fighters or mines";
                }
                else if (freshAdjacentSectors.Contains(hop))
                {
                    travel.WaitingCycles = 0;
                    travelNextHop = hop;
                    availableAdjacentSectors = [hop];
                    activeObjective = new AutonomousActionObjective(
                        $"Travel to {destination.Label} sector {destination.Sector}.",
                        $"{travel.Reason} The worker follows the plotted route one verified hop at a time; {route.Count - 1} hop(s) remain.");
                }
                else if (++travel.WaitingCycles > MaximumTravelWaitingCycles)
                {
                    travelStopReason = $"next hop {hop} never appeared as a fresh adjacent warp";
                }
                else
                {
                    // Let the next cycle redisplay this sector so its warps become fresh.
                    sessionState.DisplayedSectors.Remove(travelOrigin);
                    statusStore?.SetActivity(
                        currentAgentId,
                        $"Travel to sector {destination.Sector} waiting for fresh warps from sector {travelOrigin}",
                        situation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }
            }

            if (travelStopReason is not null)
            {
                StopTravel(currentAgentId, sessionState, travelStopReason, situation);
            }
        }

        // Refurb routine: at a verified refurb port with the refurb budget, buy Fighters, Shields, and Holds from live
        // quotes before any trading. Each purchase is still verified by fresh status; no Pilot call is needed.
        if (sessionState.RefurbRoutineSector is { } routineSector && routineSector != currentSector)
        {
            sessionState.RefurbRoutineSector = null;
        }
        bool refurbRoutineStep = false;
        if (gameActionsEnabled &&
            gameScriptRunner is not null &&
            sessionState.Travel is null &&
            currentSector is { } refurbRoutineOrigin &&
            currentRefurbPortClass is 0 or 9 &&
            sessionState.RefurbMenuStage == AutonomousRefurbMenuStage.Inactive &&
            sessionState.PendingRefurbVerification is null &&
            situation.Snapshot is { SynchronizedCredits: { } refurbRoutineCredits } refurbRoutineSnapshot &&
            (refurbRoutineSnapshot.HoloScannerInstalled is true || refurbRoutineSnapshot.DensityScannerInstalled is true) &&
            refurbRoutineCredits > AutonomousTradePolicy.RefurbCreditReserve)
        {
            bool routineActiveHere = sessionState.RefurbRoutineSector == refurbRoutineOrigin;
            bool upgradesRemain = RefurbRoutineOrder.Any(upgrade =>
                !sessionState.RefurbUpgradesAttemptedAtCurrentSector.Contains(upgrade));
            if (routineActiveHere && !upgradesRemain)
            {
                sessionState.RefurbRoutineSector = null;
                // Cool down only when the run left the budget unspent (everything maxed or unaffordable). A run that
                // spent it ends near the reserve and cannot re-trigger; with a cooldown after every run, the ship
                // earned the budget back and then shuttled to StarDock and back with nothing to do.
                sessionState.RefurbRoutineCompletedAt =
                    refurbRoutineCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits
                        ? DateTimeOffset.UtcNow
                        : null;
                await SaveRefurbIdleAsync(currentAgentId, sessionState.RefurbRoutineCompletedAt, cancellationToken)
                    .ConfigureAwait(false);
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Refurb routine complete",
                    "RefurbRoutine",
                    $"Finished Fighters, Shields, and Holds at sector {refurbRoutineOrigin}; resuming other work.",
                    situation);
            }
            else if (upgradesRemain &&
                     (routineActiveHere ||
                      refurbRoutineCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
                      (sessionState.RefurbRoutineCompletedAt is not { } lastRefurb ||
                       DateTimeOffset.UtcNow - lastRefurb >= RefurbRoutineCooldown)))
            {
                sessionState.RefurbRoutineSector = refurbRoutineOrigin;
                refurbRoutineStep = true;
            }
        }

        bool scannerlessStarDockHold =
            movementEnabled &&
            currentSector == starDockSector &&
            situation.Snapshot is
            {
                DensityScannerInstalled: not true,
                HoloScannerInstalled: not true,
                FuelOre: 0,
                Organics: 0,
                Equipment: 0
            } &&
            !starDockShopperReady &&
            portTradeOpportunity is null;
        bool scannerReturnToStarDockRequired =
            movementEnabled &&
            scannerAcquisitionRouteRequired &&
            pendingPartnerSector is null &&
            plannedTradeSellerSector is null &&
            scannerTarget is not null &&
            situation.Snapshot?.SynchronizedCredits is { } scannerBudgetCredits &&
            scannerBudgetCredits >= GetScannerGoCredits(situation.Snapshot, scannerTarget) &&
            // The Dock Shopper cannot run without full Fuel Ore holds, so a known Fuel Ore purchase comes first.
            !(needsFuelOreForDockShopper &&
              portTradeOpportunity is { SellingExistingCargo: false, Product: TradeProduct.FuelOre });
        if (scannerlessStarDockHold)
        {
            activeObjective = new AutonomousActionObjective(
                $"Acquire a scanner at StarDock sector {starDockSector} before exploring.",
                "The Dock Shopper is not ready and no verified compatible scanner-funding trade is available. Stay at StarDock; do not leave for a sector merely because it is known or adjacent.");
            availableAdjacentSectors = Array.Empty<int>();
        }

        // Bootstrap exploration: a new character usually knows no route to StarDock and no compatible trade,
        // and every routing rule above then leaves it no move. Holding can never make progress in that state.
        bool explorationRequired = false;
        // A trade at a port already attempted this session cannot be used again, so it must not block exploration.
        bool usableTradeKnown =
            portTradeOpportunity is not null &&
            !(portTradeAttemptedAtCurrentSector &&
              (portTradeOpportunity.TradeSector is null || portTradeOpportunity.TradeSector == currentSector));
        bool noTradeKnown =
            !usableTradeKnown &&
            pendingPartnerSector is null &&
            plannedTradeSellerSector is null;
        // With the scanner budget verified, trades are deliberately skipped in favour of StarDock; if no route step is
        // known, waiting cannot reveal one, so the known trade must not suppress exploration.
        bool starDockRouteUnknown =
            scannerReturnToStarDockRequired &&
            availableAdjacentSectors.Count != 1;
        // A pending sale partner or planned seller elsewhere with no usable move toward it is equally unreachable.
        bool tradeRouteBlocked =
            !usableTradeKnown &&
            availableAdjacentSectors.Count == 0 &&
            (pendingPartnerSector is { } blockedPartner && blockedPartner != currentSector ||
             plannedTradeSellerSector is { } blockedSeller && blockedSeller != currentSector);
        if (movementEnabled &&
            (noTradeKnown || starDockRouteUnknown || tradeRouteBlocked) &&
            freshAdjacentSectors.Count > 0 &&
            fedSpaceSweepTarget is null &&
            sessionState.FedSpaceFastStartPhase != FedSpaceFastStartPhase.Sweeping &&
            (!preserveFuelOreForDockShopper || starDockRouteUnknown) &&
            !starDockShopperReady &&
            situation.Snapshot is { Turns: >= MinimumExplorationTurns } explorationSnapshot &&
            !(currentSector == starDockSector &&
              (explorationSnapshot.DensityScannerInstalled is true || explorationSnapshot.HoloScannerInstalled is true)) &&
            (availableAdjacentSectors.Count == 0 || starDockRouteUnknown))
        {
            IReadOnlyList<int> explorationCandidates = SelectExplorationCandidates(
                freshAdjacentSectors,
                adjacentSectorKnowledge,
                sessionState.PreviousSector,
                sessionState.VisitedSectors);
            if (explorationCandidates.Count > 0)
            {
                explorationRequired = true;
                scannerlessStarDockHold = false;
                scannerReturnToStarDockRequired = false;
                availableAdjacentSectors = explorationCandidates;
                string blockedGoal = activeObjective?.Goal ?? "the current objective";
                activeObjective = new AutonomousActionObjective(
                    "Explore an adjacent sector to chart routes and find compatible ports.",
                    $"From sector {currentSector}, no known route serves '{blockedGoal}' and no compatible trade is known. " +
                    "Holding cannot make progress; each move reveals the new sector's warps and port.");
            }
        }
        if (sessionState.HostileSectors.Count > 0 || _team.AvoidSectors.Count > 0)
        {
            availableAdjacentSectors = availableAdjacentSectors
                .Where(sector => !sessionState.HostileSectors.Contains(sector) && !_team.AvoidSectors.Contains(sector))
                .ToArray();
        }
        IReadOnlyList<AutonomousTravelDestination> travelDestinations =
            await GetTravelDestinationsAsync(
                currentSector,
                starDockSector,
                movementEnabled && activeObjective is not null && sessionState.Travel is null,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false);
        AutonomousHomeCandidate? home = await EnsureHomeSectorAsync(currentAgentId, situation, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<LearnedActionOutcome> learnedOutcomes = trajectoryRecorder is null
            ? []
            : await trajectoryRecorder.GetLearnedOutcomesAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        var actionContext = new AutonomousTestActionContext(situation, availableAdjacentSectors)
        {
            LearnedOutcomes = learnedOutcomes,
            Home = home,
            TravelDestinations = travelDestinations,
            ActiveTravel = sessionState.Travel?.Destination,
            GameActionsEnabled = gameActionsEnabled,
            ActiveObjective = activeObjective,
            StarDockSector = starDockSector,
            PortTradeOpportunity = portTradeOpportunity,
            PortTradeAttemptedAtCurrentSector = portTradeAttemptedAtCurrentSector,
            WorldTradeModeAttemptedAtCurrentSector =
                sessionState.LastWorldTradeAttemptSector == situation.Snapshot?.CurrentSector,
            WorldTradeModeRunning = false,
            CurrentRefurbPortClass = currentRefurbPortClass,
            RefurbMenuStage = sessionState.RefurbMenuStage,
            RefurbQuote = sessionState.RefurbQuote,
            RefurbUpgradesAttemptedAtCurrentSector =
                sessionState.RefurbUpgradesAttemptedAtCurrentSector,
            StarDockShopperReady = starDockShopperReady,
            StarDockShopperAttemptedAtCurrentSector =
                sessionState.LastStarDockShopperAttemptSector == situation.Snapshot?.CurrentSector,
            StarDockSectorHasOwnedFighter = starDockHasOwnedFighter,
            CurrentSectorIsFederationSpace = currentSectorIsFederationSpace,
            StarDockFighterDeploymentAvailable = starDockFighterDeploymentAvailable,
            StarDockShopperStage = sessionState.StarDockShopperStage,
            ScannerTarget = scannerTarget,
            ScannerFundingTargetCredits = scannerFundingTargetCredits,
            ScannerFundingShortfallCredits = scannerFundingShortfallCredits,
            PreferredTradeProduct = needsFuelOreForDockShopper ? TradeProduct.FuelOre : null,
            RecentReactiveSignals = recentReactiveSignals,
            AdjacentSectorKnowledge = adjacentSectorKnowledge,
            RelevantKnowledge = relevantKnowledge,
            ExplorationRequired = explorationRequired
        };
        AutonomousTestActionDecision decision;
        TrajectoryDecisionSource decisionSource = TrajectoryDecisionSource.Policy;
        PendingMoveDecision? pendingMove = sessionState.PendingMoveDecision;
        sessionState.PendingMoveDecision = null;
        if (pendingMove is not null &&
            movementEnabled &&
            pendingMove.OriginSector == currentSector &&
            DateTimeOffset.UtcNow - pendingMove.DecidedAt <= PendingMoveDecisionMaximumAge &&
            freshAdjacentSectors.Contains(pendingMove.Decision.TargetSector) &&
            (pendingMove.Exploration || availableAdjacentSectors.Contains(pendingMove.Decision.TargetSector)))
        {
            decision = pendingMove.Decision;
            decisionSource = pendingMove.Source;
            if (pendingMove.Exploration && !availableAdjacentSectors.Contains(decision.TargetSector))
            {
                availableAdjacentSectors = [decision.TargetSector];
            }
            explorationRequired = pendingMove.Exploration;
            statusStore?.SetActivity(
                currentAgentId,
                $"Resuming the decided move to sector {decision.TargetSector} after the status refresh",
                situation);
        }
        else if (fedSpaceSweepTarget is { } sweepTarget &&
            movementEnabled &&
            availableAdjacentSectors.Contains(sweepTarget))
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                $"Continue the first-login FedSpace survey through verified adjacent sector {sweepTarget}.",
                sweepTarget);
        }
        else if (sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.Sweeping)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for an approved fresh adjacent route to complete the FedSpace survey",
                situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        else if (scannerlessStarDockHold)
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Hold at StarDock until a verified compatible trade can fund the required scanner.");
        }
        else if (travelNextHop is { } travelHop && sessionState.Travel is { } activeTravelPlan)
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                $"Travel routine to {activeTravelPlan.Destination.Label} sector {activeTravelPlan.Destination.Sector}: " +
                $"next verified hop {travelHop} (hop {activeTravelPlan.HopsSent + 1}).",
                travelHop);
            statusStore?.SetActivity(
                currentAgentId,
                $"Traveling to {activeTravelPlan.Destination.Label} sector {activeTravelPlan.Destination.Sector} via {travelHop}",
                situation);
        }
        else if (refurbRoutineStep)
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.InspectRefurbMenu,
                $"Refurb routine at sector {currentSector}: open the live quote and buy the next of Fighters, Shields, and Holds " +
                $"while preserving {AutonomousTradePolicy.RefurbCreditReserve:N0} credits.");
            statusStore?.SetActivity(
                currentAgentId,
                $"Refurb routine at sector {currentSector}",
                situation);
        }
        else if (explorationRequired)
        {
            statusStore?.SetActivity(currentAgentId, "Pilot choosing an adjacent sector to explore", situation);
            AutonomousTestActionDecision explorationDecision = await DecideWithTelemetryAsync(
                currentAgentId,
                actionProvider,
                actionContext,
                cancellationToken).ConfigureAwait(false);
            if (explorationDecision.Action == AutonomousTestAction.MoveToAdjacentSector &&
                availableAdjacentSectors.Contains(explorationDecision.TargetSector))
            {
                decision = explorationDecision;
                decisionSource = TrajectoryDecisionSource.Pilot;
            }
            else
            {
                int explorationTarget = availableAdjacentSectors[0];
                logger.LogInformation(
                    "Pilot chose {PilotAction} while exploration was required for agent {AgentId}; exploring adjacent sector {TargetSector}.",
                    explorationDecision.Action,
                    currentAgentId,
                    explorationTarget);
                decision = new AutonomousTestActionDecision(
                    AutonomousTestAction.MoveToAdjacentSector,
                    $"Explore adjacent sector {explorationTarget}: no known route or compatible trade exists from sector {currentSector}, so holding cannot make progress.",
                    explorationTarget)
                {
                    InteractionId = explorationDecision.InteractionId
                };
                decisionSource = explorationDecision.Action == AutonomousTestAction.None
                    ? TrajectoryDecisionSource.PilotFallbackToPolicy
                    : TrajectoryDecisionSource.PilotOverriddenByPolicy;
            }
        }
        else if (starDockShopperReady)
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.RunStarDockShopper,
                "Start the approved Dock Shopper now; scanner absence, funding, cargo, and StarDock prerequisites are verified.");
        }
        else if (scannerReturnToStarDockRequired &&
                 scannerTarget is { } routeScannerTarget)
        {
            if (availableAdjacentSectors.Count == 1)
            {
                int targetSector = availableAdjacentSectors[0];
                decision = new AutonomousTestActionDecision(
                    AutonomousTestAction.MoveToAdjacentSector,
                    $"The {GetScannerDisplayName(routeScannerTarget)} budget is verified; return to StarDock via adjacent sector {targetSector} before optional port trades.",
                    targetSector);
            }
            else
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for a fresh adjacent route to StarDock; scanner budget is already verified",
                    situation);
                decision = new AutonomousTestActionDecision(
                    AutonomousTestAction.None,
                    "The scanner is affordable, but no fresh adjacent route to StarDock is verified. Wait for route synchronization rather than trading elsewhere.");
            }
        }
        else if (gameActionsEnabled &&
                 gameScriptRunner is not null &&
                 currentSector == starDockSector &&
                 starDockSector is > 0 &&
                 situation.Snapshot is { SynchronizedCredits: { } worldTradeCredits } &&
                 (situation.Snapshot.DensityScannerInstalled is true ||
                  situation.Snapshot.HoloScannerInstalled is true) &&
                 (worldTradeCredits < AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits ||
                  IsRefurbBudgetIdle(sessionState) ||
                  IsNearlyMaxedForRefurb(situation.Snapshot)) &&
                 // World Trade buys at every port pair; with almost no credits it docks endlessly without trading.
                 worldTradeCredits >= AutonomousTradePolicy.MinimumWorldTradeStartCredits &&
                 // Sell leftover cargo (e.g. the Dock Shopper's Fuel Ore) first; World Trade would jettison it. A few
                 // stray units are not worth that (observed: 1 Organics kept a 10M/hour Enterprise out of World Trade).
                 (!HasCarriedCargo(situation.Snapshot!) ||
                  (situation.Snapshot!.FuelOre ?? 0) + (situation.Snapshot.Organics ?? 0) + (situation.Snapshot.Equipment ?? 0) < 10 ||
                  // A maxed earner loses far more by idling than the cargo is worth (observed: 160 holds of leftover
                  // Fuel Ore/Equipment after a funding stop kept a 10M/hour Enterprise out of World Trade).
                  IsNearlyMaxedForRefurb(situation.Snapshot)) &&
                 !sessionState.WorldTradeModeStarted &&
                 !NewPlayerGoalBlocksWorldTrade() &&
                 sessionState.LastWorldTradeAttemptSector != currentSector)
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.StartWorldTradeMode,
                "The active strategy plan is to earn the verified refurb budget with the fixed World Trade script.");
        }
        else if (portTradeOpportunity is not null &&
                 (!portTradeAttemptedAtCurrentSector &&
                      (portTradeOpportunity.TradeSector is null ||
                       portTradeOpportunity.TradeSector == situation.Snapshot?.CurrentSector) ||
                  remoteTradeOpportunity))
        {
            bool tradeAtCurrentSector =
                !portTradeAttemptedAtCurrentSector &&
                (portTradeOpportunity.TradeSector is null ||
                 portTradeOpportunity.TradeSector == situation.Snapshot?.CurrentSector);
            AutonomousTestActionDecision policyDecision;
            if (tradeAtCurrentSector)
            {
                string tradeRationale = portTradeOpportunity.SellingExistingCargo
                    ? $"Sell the {portTradeOpportunity.Product} already aboard at this port, which buys it."
                    : $"Buy {portTradeOpportunity.Product} here for the compatible buyer port in adjacent sector {portTradeOpportunity.PartnerSector}.";
                if (portTradeOpportunity.SellingExistingCargo &&
                    portTradeOpportunity.FollowUpBuyProduct is { } followUpProduct &&
                    portTradeOpportunity.FollowUpPartnerSector is { } followUpPartnerSector)
                {
                    tradeRationale +=
                        $" Then buy {followUpProduct} here for the compatible buyer port in adjacent sector {followUpPartnerSector}.";
                }

                policyDecision = new AutonomousTestActionDecision(
                    AutonomousTestAction.TradeAtCurrentPort,
                    tradeRationale);
            }
            else
            {
                int targetSector = portTradeOpportunity.RouteSector!.Value;
                policyDecision = new AutonomousTestActionDecision(
                    AutonomousTestAction.MoveToAdjacentSector,
                    $"Move to sector {targetSector} to buy {portTradeOpportunity.Product} from a known compatible port pair.",
                    targetSector);
            }

            // The verified plan is enforced unless the Pilot leaves for a travel routine, so a Pilot call on every trade
            // only adds 10-15 seconds. Consult it periodically instead, which still lets it break out of the loop.
            DateTimeOffset tradePlanNow = DateTimeOffset.UtcNow;
            if (sessionState.LastTradePlanPilotReviewAt is { } lastTradeReview &&
                tradePlanNow - lastTradeReview < TradePlanPilotReviewInterval)
            {
                decision = policyDecision;
                decisionSource = TrajectoryDecisionSource.Policy;
            }
            else
            {
                sessionState.LastTradePlanPilotReviewAt = tradePlanNow;
                statusStore?.SetActivity(currentAgentId, "Pilot evaluating the verified port-trade plan", situation);
                AutonomousTestActionDecision pilotDecision = await DecideWithTelemetryAsync(
                    currentAgentId,
                    actionProvider,
                    actionContext,
                    cancellationToken).ConfigureAwait(false);
                if (pilotDecision.Action == AutonomousTestAction.None)
                {
                    logger.LogInformation(
                        "Pilot selected no action for the verified port plan at sector {Sector}; applying its bounded fallback action {Action}.",
                        situation.Snapshot?.CurrentSector,
                        policyDecision.Action);
                    decision = policyDecision with { InteractionId = pilotDecision.InteractionId };
                    decisionSource = TrajectoryDecisionSource.PilotFallbackToPolicy;
                }
                else if (pilotDecision.Action == policyDecision.Action &&
                         (policyDecision.Action != AutonomousTestAction.MoveToAdjacentSector ||
                          pilotDecision.TargetSector == policyDecision.TargetSector))
                {
                    decision = pilotDecision;
                    decisionSource = TrajectoryDecisionSource.Pilot;
                }
                else if (pilotDecision.Action == AutonomousTestAction.TravelToSector &&
                         travelDestinations.Any(destination => destination.Sector == pilotDecision.TargetSector))
                {
                    // A deliberate multi-hop routine choice may leave the bootstrap trade loop.
                    decision = pilotDecision;
                    decisionSource = TrajectoryDecisionSource.Pilot;
                }
                else
                {
                    logger.LogWarning(
                        "Pilot recommended {PilotAction} with target {PilotTarget} instead of the verified port-plan action {PolicyAction} with target {PolicyTarget} for agent {AgentId}; enforcing the verified trade plan.",
                        pilotDecision.Action,
                        pilotDecision.TargetSector,
                        policyDecision.Action,
                        policyDecision.TargetSector,
                        currentAgentId);
                    decision = policyDecision with { InteractionId = pilotDecision.InteractionId };
                    decisionSource = TrajectoryDecisionSource.PilotOverriddenByPolicy;
                }
            }
        }
        else if (forcedTradeRouteSector is { } forcedTargetSector &&
                 availableAdjacentSectors.Contains(forcedTargetSector))
        {
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                $"Continue toward the selected port trade target in sector {sessionState.PlannedTradeSellerSector ?? pendingPartnerSector}.",
                forcedTargetSector);
        }
        else if (movementEnabled &&
                 currentSector != starDockSector &&
                 starDockSector is > 0 &&
                 situation.Snapshot is
                 {
                     DensityScannerInstalled: false,
                     HoloScannerInstalled: false
                 } &&
                 availableAdjacentSectors.Count == 1)
        {
            int targetSector = availableAdjacentSectors[0];
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                $"Prioritize reaching StarDock to buy the required Density Scanner via verified adjacent sector {targetSector}.",
                targetSector);
        }
        else if (movementEnabled &&
                 currentSector != starDockSector &&
                 starDockSector is > 0 &&
                 situation.Snapshot is { SynchronizedCredits: { } routeCredits } &&
                 (situation.Snapshot.DensityScannerInstalled is true ||
                  situation.Snapshot.HoloScannerInstalled is true) &&
                 routeCredits < AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
                 availableAdjacentSectors.Count == 1)
        {
            int targetSector = availableAdjacentSectors[0];
            decision = new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                $"Follow the active World Trade objective toward StarDock via verified adjacent sector {targetSector}.",
                targetSector);
        }
        else
        {
            statusStore?.SetActivity(currentAgentId, "Thinking", situation);
            decision = await DecideWithTelemetryAsync(
                currentAgentId,
                actionProvider,
                actionContext,
                cancellationToken).ConfigureAwait(false);
            decisionSource = TrajectoryDecisionSource.Pilot;
        }
        string decisionRationale = decision.Rationale;
        if (preserveFuelOreForDockShopper &&
            currentSector == starDockSector &&
            decision.Action is AutonomousTestAction.None or AutonomousTestAction.RunStarDockShopper &&
            situation.Snapshot is { } dockShopperSnapshot)
        {
            decisionRationale +=
                $" Dock Shopper readiness: ready={starDockShopperReady}; " +
                $"freshOwnedOrCorporateFighter={starDockHasOwnedFighter}; " +
                $"federationSpace={currentSectorIsFederationSpace}; " +
                $"fighterDeploymentAvailable={starDockFighterDeploymentAvailable}; " +
                $"scannerTarget={scannerTarget}; " +
                $"densityScanner={dockShopperSnapshot.DensityScannerInstalled}; " +
                $"holoScanner={dockShopperSnapshot.HoloScannerInstalled}; " +
                $"credits={dockShopperSnapshot.SynchronizedCredits}; " +
                $"FuelOre={dockShopperSnapshot.FuelOre}/{dockShopperSnapshot.HoldsTotal}; " +
                $"shipFighters={dockShopperSnapshot.Ship?.Fighters}.";
        }
        statusStore?.RecordDecision(
            currentAgentId,
            decision.Action == AutonomousTestAction.None ? "Holding" : "Decision received",
            decision.Action.ToString(),
            decisionRationale,
            situation);
        await RecordTrajectoryStepAsync(
            currentAgentId,
            situation,
            decision,
            decisionSource,
            actionContext.ActiveObjective,
            cancellationToken).ConfigureAwait(false);
        if (_episodeEnded)
        {
            return AutonomousTestActionResult.Handled;
        }
        if (decision.Action == AutonomousTestAction.None)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException("A no-action decision cannot include a target sector.");
            }

            logger.LogInformation(
                "Autonomous smoke-test model chose no action for agent {AgentId}: {Rationale}",
                currentAgentId,
                decision.Rationale);
            return AutonomousTestActionResult.Handled;
        }
        if (decision.Action == AutonomousTestAction.RequestShipInformation)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException(
                    "A ship-information request cannot include a target sector.");
            }

            var refreshedStatusSituation = await situationProvider.CaptureSituationAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false);
            if (!IsCommandPromptEligible(refreshedStatusSituation))
            {
                logger.LogWarning(
                    "Autonomous status request was blocked for agent {AgentId} because its session is no longer eligible.",
                    currentAgentId);
                return AutonomousTestActionResult.Handled;
            }
            if (!NeedsShipStatusRefresh(refreshedStatusSituation))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Status refresh suppressed; snapshot is already fresh",
                    refreshedStatusSituation);
                logger.LogInformation(
                    "Blocked an unnecessary ship-information request for agent {AgentId} because its synchronized snapshot is already fresh.",
                    currentAgentId);
                return AutonomousTestActionResult.Handled;
            }

            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.RequestShipInformation),
                cancellationToken).ConfigureAwait(false);
            statusStore?.RecordDecision(
                currentAgentId,
                "Status refresh sent",
                decision.Action.ToString(),
                decision.Rationale,
                refreshedStatusSituation);
            sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
            logger.LogInformation(
                "Autonomous smoke test sent the allowlisted ship-information request for agent {AgentId}.",
                currentAgentId);
            return AutonomousTestActionResult.StatusRefreshSent;
        }

        if (decision.Action == AutonomousTestAction.TradeAtCurrentPort)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException(
                    "A current-port trade decision cannot include a target sector.");
            }
            if (!allowGameActions ||
                portTradeOpportunityProvider is null ||
                portTradeOpportunity is null ||
                situation.Snapshot?.CurrentSector is not { } tradeCommandSector ||
                sessionState.PortTradeAttemptedSectors.Contains(tradeCommandSector))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Port trade blocked because no fresh compatible port opportunity is available",
                    situation);
                return AutonomousTestActionResult.Handled;
            }

            var refreshedTradeSituation = await situationProvider.CaptureSituationAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false);
            if (!IsCommandPromptEligible(refreshedTradeSituation))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Port trade paused while waiting for a fresh Command prompt",
                    refreshedTradeSituation);
                return AutonomousTestActionResult.Handled;
            }
            if (NeedsShipStatusRefresh(refreshedTradeSituation))
            {
                if (sessionState.PendingShipStatusRefreshSentAt is { } refreshSentAt &&
                    DateTimeOffset.UtcNow - refreshSentAt < ShipStatusRefreshRetryInterval)
                {
                    statusStore?.SetActivity(
                        currentAgentId,
                        "Waiting for a fresh ship-status response before trading",
                        refreshedTradeSituation);
                    return AutonomousTestActionResult.StatusRefreshPending;
                }

                await commandSender.SendAsync(
                    currentAgentId,
                    new GameCommandRequest(GameCommand.RequestShipInformation),
                    cancellationToken).ConfigureAwait(false);
                sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
                statusStore?.RecordDecision(
                    currentAgentId,
                    "Status refresh sent",
                    AutonomousTestAction.RequestShipInformation.ToString(),
                    "The ship snapshot became stale before trading; refresh it before interacting with a port.",
                    refreshedTradeSituation);
                return AutonomousTestActionResult.StatusRefreshSent;
            }

            if (!IsMovementSituationEligible(refreshedTradeSituation) ||
                refreshedTradeSituation.Snapshot!.CurrentSector != tradeCommandSector)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Port trade blocked because the verified ship state changed",
                    refreshedTradeSituation);
                return AutonomousTestActionResult.Handled;
            }
            if (IsEscapePodOrSingleHoldShip(refreshedTradeSituation.Snapshot))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Port trading blocked; recover a viable ship before trading",
                    refreshedTradeSituation);
                return AutonomousTestActionResult.Handled;
            }

            TradeProduct? preferredTradeProduct = NeedsFuelOreForDockShopper(
                refreshedTradeSituation.Snapshot,
                starDockSector,
                GetScannerPurchaseTarget(refreshedTradeSituation.Snapshot))
                ? TradeProduct.FuelOre
                : null;
            AutonomousPortTradeOpportunity? refreshedOpportunity =
                sessionState.FedSpaceFastStartPhase == FedSpaceFastStartPhase.TradingPairs &&
                fedSpaceFastStartProvider is not null
                    ? await fedSpaceFastStartProvider.GetFedSpaceTradeOpportunityAsync(
                        tradeCommandSector,
                        nextRouteSector,
                        refreshedTradeSituation.Snapshot,
                        sessionState.PortTradeAttemptedSectors,
                        preferredTradeProduct,
                        cancellationToken).ConfigureAwait(false)
                    : portTradeOpportunityProvider is not null
                        ? await portTradeOpportunityProvider.GetOpportunityAsync(
                            tradeCommandSector,
                            sessionState.PreviousSector,
                            nextRouteSector,
                            refreshedTradeSituation.Snapshot,
                            cancellationToken,
                            sessionState.PortTradeAttemptedSectors,
                            preferredTradeProduct).ConfigureAwait(false)
                        : null;
            // StarDock buys any cargo, but the port planner only proposes regular ports, so it returns some other
            // plan here. A StarDock sale is verified on its own terms (class 9 and sellable cargo) instead.
            bool verifiedStarDockCargoSale =
                portTradeOpportunity.SellingExistingCargo &&
                portTradeOpportunity.TradeSector is null &&
                portTradeOpportunity.PartnerSector == tradeCommandSector &&
                gameWorldProvider is not null &&
                await gameWorldProvider.GetCurrentRefurbPortClassAsync(
                    tradeCommandSector,
                    cancellationToken).ConfigureAwait(false) == 9 &&
                PortTradeCompatibility.FindSellableCargo(
                    9,
                    refreshedTradeSituation.Snapshot!) == portTradeOpportunity.Product;
            if (refreshedOpportunity != portTradeOpportunity && !verifiedStarDockCargoSale)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Port trade opportunity changed; retrying on the next heartbeat",
                    refreshedTradeSituation);
                return AutonomousTestActionResult.Retryable;
            }

            AutonomousPortTradeOpportunity verifiedOpportunity =
                verifiedStarDockCargoSale ? portTradeOpportunity : refreshedOpportunity!;
            sessionState.PortTradeAttemptedSectors.Add(tradeCommandSector);
            GameSnapshot tradeStartingSnapshot = refreshedTradeSituation.Snapshot!;
            sessionState.ActivePortTradeAttempt = new PortTradeAttempt(
                tradeCommandSector,
                verifiedOpportunity,
                tradeStartingSnapshot,
                DateTimeOffset.UtcNow);
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(
                    GameCommand.TradeAtCurrentPort,
                    Product: verifiedOpportunity.Product)
                {
                    SellingExistingCargo = verifiedOpportunity.SellingExistingCargo,
                    FollowUpBuyProduct = verifiedOpportunity.FollowUpBuyProduct,
                    AvailableCredits = refreshedTradeSituation.Snapshot!.SynchronizedCredits,
                },
                cancellationToken).ConfigureAwait(false);
            sessionState.PendingPortTrade = new PendingPortTrade(
                tradeCommandSector,
                verifiedOpportunity,
                tradeStartingSnapshot,
                DateTimeOffset.UtcNow);
            sessionState.PendingShipStatusRefreshSentAt = null;
            sessionState.PlannedTradeSellerSector = null;
            statusStore?.RecordDecision(
                currentAgentId,
                "Port trade sent; awaiting verification",
                GameCommand.TradeAtCurrentPort.ToString(),
                $"{decision.Rationale} A fresh ship snapshot will be checked before planning the next action.",
                refreshedTradeSituation);
            if (verifiedOpportunity.SellingExistingCargo)
            {
                logger.LogInformation(
                    "Sent one bounded local port-sale command for agent {AgentId} at sector {Sector} to sell carried {Product}.",
                    currentAgentId,
                    tradeCommandSector,
                    verifiedOpportunity.Product);
            }
            else
            {
                logger.LogInformation(
                    "Sent one bounded local port-trade command for agent {AgentId} at sector {Sector}; compatible sector {PartnerSector} buys {Product}.",
                    currentAgentId,
                    tradeCommandSector,
                    verifiedOpportunity.PartnerSector,
                    verifiedOpportunity.Product);
            }
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action == AutonomousTestAction.DeployStarDockShopperPrerequisiteFighter)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException(
                    "A Dock Shopper fighter-deployment decision cannot include a target sector.");
            }
            if (!starDockFighterDeploymentAvailable ||
                starDockSector is not > 0 ||
                gameWorldProvider is null)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "StarDock fighter deployment deferred until its prerequisites are verified",
                    situation);
                return AutonomousTestActionResult.Handled;
            }

            GameSituationReport refreshedDeploymentSituation =
                await situationProvider.CaptureSituationAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false);
            GameSnapshot? refreshedDeploymentSnapshot = refreshedDeploymentSituation.Snapshot;
            bool freshOwnedFighterAlreadyPresent =
                await gameWorldProvider.HasFreshOwnedFighterInSectorAsync(
                    starDockSector.Value,
                    cancellationToken).ConfigureAwait(false);
            bool? refreshedSectorIsFederationSpace =
                await gameWorldProvider.IsFederationSpaceAsync(
                    starDockSector.Value,
                    cancellationToken).ConfigureAwait(false);
            if (!IsCommandPromptEligible(refreshedDeploymentSituation) ||
                NeedsShipStatusRefresh(refreshedDeploymentSituation) ||
                refreshedDeploymentSnapshot is not { } deploymentSnapshot ||
                !GameSnapshotValidation.IsValid(deploymentSnapshot) ||
                deploymentSnapshot.CurrentSector != starDockSector ||
                !IsScannerTargetAbsent(deploymentSnapshot, scannerTarget) ||
                deploymentSnapshot.SynchronizedCredits is not { } refreshedDeploymentCredits ||
                refreshedDeploymentCredits <
                    AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(scannerTarget) ||
                deploymentSnapshot.HoldsEmpty != 0 ||
                deploymentSnapshot.HoldsTotal is not > 0 ||
                deploymentSnapshot.FuelOre != deploymentSnapshot.HoldsTotal ||
                deploymentSnapshot.Organics != 0 ||
                deploymentSnapshot.Equipment != 0 ||
                deploymentSnapshot.Ship is not { Fighters: > 1 } deploymentShip ||
                freshOwnedFighterAlreadyPresent ||
                refreshedSectorIsFederationSpace is not false ||
                sessionState.LastStarDockFighterDeploymentAttemptSector == starDockSector ||
                sessionState.LastStarDockShopperAttemptSector == starDockSector ||
                sessionState.StarDockShopperStage != StarDockShopperStage.Inactive)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "StarDock fighter deployment deferred because a fresh prerequisite changed",
                    refreshedDeploymentSituation);
                return AutonomousTestActionResult.Handled;
            }

            sessionState.LastStarDockFighterDeploymentAttemptSector = starDockSector.Value;
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(
                    GameCommand.DeployOneFighterAtCurrentSector,
                    starDockSector.Value)
                {
                    ExpectedShipFighterCount = deploymentShip.Fighters,
                    CurrentSectorIsFederationSpace = refreshedSectorIsFederationSpace
                },
                cancellationToken).ConfigureAwait(false);
            statusStore?.RecordDecision(
                currentAgentId,
                "One StarDock fighter deployed; verifying the sector record",
                decision.Action.ToString(),
                decision.Rationale,
                refreshedDeploymentSituation);
            logger.LogInformation(
                "Agent {AgentId} deployed one prerequisite fighter at StarDock sector {Sector}; Dock Shopper remains blocked until the fresh sector record confirms ownership.",
                currentAgentId,
                starDockSector.Value);
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action == AutonomousTestAction.RunStarDockShopper)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException(
                    "A Dock Shopper decision cannot include a target sector.");
            }
            if (!allowGameActions || gameWorldProvider is null || gameScriptRunner is null)
            {
                throw new InvalidOperationException(
                    "TWX Dock Shopper requires enabled game actions, verified StarDock prerequisites, and a script runner.");
            }
            if (!starDockShopperReady ||
                sessionState.StarDockShopperStage != StarDockShopperStage.Inactive ||
                scannerTarget is null ||
                situation.Snapshot is not { } shopperStartingSnapshot ||
                shopperStartingSnapshot.CurrentSector is not { } shopperSector)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Dock Shopper deferred until all script prerequisites are verified",
                    situation);
                return AutonomousTestActionResult.Handled;
            }

            try
            {
                await gameScriptRunner.StartStarDockShopperAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false);
                sessionState.StarDockShopperStartFailures = 0;
            }
            catch (InvalidOperationException) when (++sessionState.StarDockShopperStartFailures >= 3)
            {
                // A script that refuses to load was retried ~130 times in 5 minutes; give up for this visit.
                sessionState.LastStarDockShopperAttemptSector = shopperSector;
                sessionState.StarDockShopperStartFailures = 0;
                throw;
            }
            sessionState.PendingStarDockShopper = new PendingStarDockShopper(
                shopperStartingSnapshot,
                shopperSector,
                scannerTarget.Value,
                DateTimeOffset.UtcNow);
            sessionState.ActiveScriptObjective = activeObjective;
            sessionState.StarDockShopperStage = StarDockShopperStage.SelectHoloScanner;
            statusStore?.RecordDecision(
                currentAgentId,
                $"Dock Shopper started for {GetScannerDisplayName(scannerTarget.Value)}; Pilot will reason over each observed script prompt",
                decision.Action.ToString(),
                decision.Rationale,
                situation);
            logger.LogInformation(
                "Started the allowlisted Dock Shopper for agent {AgentId} at StarDock sector {Sector}; awaiting model-selected menu inputs.",
                currentAgentId,
                shopperSector);
            return AutonomousTestActionResult.Handled;
        }

        if (_escortRequest is not null &&
            decision.Action is AutonomousTestAction.StartWorldTradeMode or AutonomousTestAction.MoveToAdjacentSector or AutonomousTestAction.TravelToSector)
        {
            // Holding position at our beacon: the escort TransWarps to this sector to tow us.
            statusStore?.SetActivity(currentAgentId, $"Holding at the beacon for the escort ({decision.Action} deferred)", situation);
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action == AutonomousTestAction.StartWorldTradeMode)
        {
            if (decision.TargetSector != 0)
            {
                throw new InvalidDataException(
                    "A World Trade mode decision cannot include a target sector.");
            }
            if (NewPlayerGoalBlocksWorldTrade())
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "World Trade deferred: the episode's colonize/SSM goal drives the ship",
                    situation);
                return AutonomousTestActionResult.Handled;
            }
            if (!RoleAllows(CorpTask.WorldTrade))
            {
                // The CEO gave this member another role (operations center, hunter, colonizer).
                statusStore?.SetActivity(currentAgentId, $"World Trade deferred: corp role is {_myRole}", situation);
                return AutonomousTestActionResult.Handled;
            }
            if (!allowGameActions || gameWorldProvider is null || gameScriptRunner is null)
            {
                throw new InvalidOperationException(
                    "TWX World Trade mode requires enabled game actions, a StarDock source, and a script runner.");
            }

            int? verifiedStarDockSector = await gameWorldProvider.GetStarDockSectorAsync(
                cancellationToken).ConfigureAwait(false);
            int? worldTradeCurrentSector = situation.Snapshot?.CurrentSector;
            if (situation.Snapshot?.DensityScannerInstalled is not true &&
                situation.Snapshot?.HoloScannerInstalled is not true)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "World Trade deferred until Density or Holo scanning capability is verified",
                    situation);
                return AutonomousTestActionResult.Handled;
            }
            if (situation.Snapshot.SynchronizedCredits is not { } worldTradeCredits ||
                worldTradeCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
                !IsRefurbBudgetIdle(sessionState) &&
                !IsNearlyMaxedForRefurb(situation.Snapshot))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "World Trade deferred because the refurb funding target is already reached",
                    situation);
                return AutonomousTestActionResult.Handled;
            }
            if (verifiedStarDockSector is not > 0 || worldTradeCurrentSector != verifiedStarDockSector)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting to reach the known StarDock before starting World Trade",
                    situation);
                logger.LogInformation(
                    "TWX World Trade mode for agent {AgentId} was deferred until the verified StarDock sector is reached.",
                    currentAgentId);
                return AutonomousTestActionResult.Handled;
            }
            if (sessionState.LastWorldTradeAttemptSector == worldTradeCurrentSector)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "World Trade mode was already attempted in this sector",
                    situation);
                return AutonomousTestActionResult.Handled;
            }

            if (_interdictorOn && situation.Snapshot is { } interdictorSnapshot)
            {
                // Off for other work (user guidance): World Trade is not hunting.
                await SwitchInterdictorAsync(currentAgentId, interdictorSnapshot, on: false, cancellationToken).ConfigureAwait(false);
            }
            try
            {
                await gameScriptRunner.StartWorldTradeModeAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception) when (
                exception.Message.Contains("fresh synchronized ship status", StringComparison.OrdinalIgnoreCase))
            {
                // MTC wants a ship status under 30 seconds old; a long decision cycle outlives it, and retrying on the
                // same stale status failed every cycle (observed: 27 refusals in ten minutes for one Enterprise).
                // Refresh the status now; the next cycle starts World Trade on it.
                await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.RequestShipInformation), cancellationToken)
                    .ConfigureAwait(false);
                statusStore?.SetActivity(currentAgentId, "Refreshing ship status before starting World Trade", situation);
                return AutonomousTestActionResult.StatusRefreshSent;
            }
            sessionState.LastWorldTradeAttemptSector = worldTradeCurrentSector;
            sessionState.WorldTradeModeStarted = true;
            sessionState.ActiveScriptObjective = activeObjective;
            statusStore?.RecordDecision(
                currentAgentId,
                "TWX World Trade mode started",
                decision.Action.ToString(),
                decision.Rationale,
                situation);
            logger.LogInformation(
                "TWX World Trade mode for agent {AgentId} started at StarDock sector {StarDockSector}.",
                currentAgentId,
                verifiedStarDockSector);
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action == AutonomousTestAction.InspectRefurbMenu)
        {
            if (!allowGameActions ||
                gameWorldProvider is null ||
                gameScriptRunner is null ||
                situation.Snapshot is not { CurrentSector: { } purchaseSector } refurbSnapshot ||
                currentRefurbPortClass is not (0 or 9) ||
                refurbSnapshot.HoloScannerInstalled is not true &&
                refurbSnapshot.DensityScannerInstalled is not true ||
                refurbSnapshot.SynchronizedCredits is not { } inspectCredits ||
                // A running refurb routine may continue below the start threshold while above the reserve.
                (sessionState.RefurbRoutineSector == purchaseSector
                    ? inspectCredits <= AutonomousTradePolicy.RefurbCreditReserve
                    : inspectCredits < AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Refurb deferred until the scanner, funding, location, and port are verified",
                    situation);
                return AutonomousTestActionResult.Handled;
            }

            AutonomousRefurbQuote quote;
            try
            {
                quote = await gameScriptRunner.OpenRefurbMenuAsync(
                    currentAgentId,
                    purchaseSector,
                    currentRefurbPortClass.Value,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception openException) when (openException is not OperationCanceledException)
            {
                return await RecoverFromRefurbFailureAsync(
                    currentAgentId,
                    sessionState,
                    currentRefurbPortClass.Value,
                    upgrade: null,
                    openException,
                    situation,
                    cancellationToken).ConfigureAwait(false);
            }
            sessionState.RefurbQuote = quote;
            sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.SelectingUpgrade;
            statusStore?.RecordDecision(
                currentAgentId,
                "Refurb menu opened and quote observed",
                decision.Action.ToString(),
                $"Fresh quote rows were parsed at sector {quote.Sector}; the model will select an affordable component while preserving the credit reserve.",
                situation);
            GameSituationReport quoteSituation = await situationProvider.CaptureSituationAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false);
            if (quoteSituation.Presence != GamePresenceState.Connected ||
                quoteSituation.Authentication != GameAuthenticationState.Authenticated ||
                quoteSituation.Snapshot?.CurrentSector != quote.Sector)
            {
                await gameScriptRunner.CloseRefurbMenuAsync(
                    currentAgentId,
                    quote.PortClass,
                    cancellationToken).ConfigureAwait(false);
                sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
                sessionState.RefurbQuote = null;
                statusStore?.SetActivity(
                    currentAgentId,
                    "Closed Refurb because the authenticated sector changed after quote observation",
                    quoteSituation);
                return AutonomousTestActionResult.WaitingForFreshPrompt;
            }

            return await HandleRefurbMenuStageAsync(
                currentAgentId,
                sessionState,
                quoteSituation,
                cancellationToken).ConfigureAwait(false);
        }

        if (decision.Action == AutonomousTestAction.TravelToSector)
        {
            AutonomousTravelDestination? chosenDestination = travelDestinations
                .FirstOrDefault(destination => destination.Sector == decision.TargetSector);
            if (!allowGameActions ||
                sessionState.MovementDisabled ||
                activeObjective is null ||
                chosenDestination is null)
            {
                logger.LogWarning(
                    "Travel to sector {TargetSector} was blocked for agent {AgentId} because it is not an offered destination.",
                    decision.TargetSector,
                    currentAgentId);
                return AutonomousTestActionResult.Handled;
            }

            StartTravel(currentAgentId, sessionState, chosenDestination, decision.Rationale, situation);
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action != AutonomousTestAction.MoveToAdjacentSector)
        {
            throw new InvalidDataException(
                $"Autonomous smoke-test action '{decision.Action}' is not allowlisted.");
        }

        if (!allowGameActions ||
            sessionState.MovementDisabled ||
            moveTargetProvider is null ||
            activeObjective is null)
        {
            logger.LogWarning(
                "Autonomous movement was blocked for agent {AgentId} because game actions are disabled or there is no active objective.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        // The decision's own situation may be older than the age limit after a slow model call; freshness is checked
        // by the refresh-and-revalidate step below (observed 2026-11-27 06:30: the colonizer's 75 s cycles left every
        // move "not verified for movement" for over 15 minutes, so it never left StarDock).
        bool movementPlausible = IsMovementSituationPlausible(situation);
        if (movementPlausible &&
            !availableAdjacentSectors.Contains(decision.TargetSector) &&
            availableAdjacentSectors.Count > 0)
        {
            // The pilot named a sector it may not enter (an avoided alien sector, or one that is not adjacent).
            // Observed: two members sat in a dead-end pocket for over an hour, "deciding" to move into the avoided
            // exit every cycle while each move was silently dropped. Take an allowed exit instead.
            int fallback = availableAdjacentSectors.First();
            statusStore?.SetActivity(
                currentAgentId,
                $"Move target {decision.TargetSector} is not allowed here; taking allowed exit {fallback} instead",
                situation);
            decision = decision with { TargetSector = fallback };
        }
        if (!movementPlausible ||
            decision.TargetSector <= 0 ||
            !availableAdjacentSectors.Contains(decision.TargetSector))
        {
            statusStore?.SetActivity(
                currentAgentId,
                $"Movement to {decision.TargetSector} blocked: " +
                (movementPlausible ? "no allowed exit from this sector" : "ship state is not verified for movement"),
                situation);
            logger.LogWarning(
                "Autonomous movement was blocked for agent {AgentId} because its target was not eligible in the captured game state.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        if (requireMovementApproval && moveApprovalGate is null)
        {
            logger.LogWarning(
                "Autonomous movement was blocked for agent {AgentId} because no operator approval gate is configured.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        var approvalRequest = new AutonomousMoveApprovalRequest(
            Guid.NewGuid().ToString("N"),
            currentAgentId,
            situation.Snapshot!.CurrentSector!.Value,
            decision.TargetSector,
            TurnCost: 1,
            activeObjective!.Goal);
        if (requireMovementApproval)
        {
            statusStore?.RecordDecision(
                currentAgentId,
                "Awaiting movement approval",
                $"MoveToSector {approvalRequest.TargetSector}",
                decision.Rationale,
                situation);
            logger.LogInformation(
                "Autonomous movement for agent {AgentId} is awaiting operator approval: sector {CurrentSector} to {TargetSector}, costing {TurnCost} turn.",
                currentAgentId,
                approvalRequest.CurrentSector,
                approvalRequest.TargetSector,
                approvalRequest.TurnCost);
            if (!await moveApprovalGate!.RequestApprovalAsync(approvalRequest, cancellationToken)
                    .ConfigureAwait(false))
            {
                statusStore?.SetActivity(currentAgentId, "Movement declined by operator", situation);
                logger.LogInformation(
                    "Autonomous movement for agent {AgentId} was declined by the operator.",
                    currentAgentId);
                return AutonomousTestActionResult.Handled;
            }
        }
        else
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Automatic one-turn movement enabled; revalidating route",
                situation);
        }

        var refreshedMovementSituation = await situationProvider.CaptureSituationAsync(
            currentAgentId,
            cancellationToken).ConfigureAwait(false);
        if (!IsCommandPromptEligible(refreshedMovementSituation))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Movement paused while waiting for a fresh Command prompt",
                refreshedMovementSituation);
            return AutonomousTestActionResult.Handled;
        }
        // A status observed after our own refresh request is as fresh as this session can deliver: accept it even if
        // the slow cycle made it older than the age limit (observed: refresh sent 17:55:35, re-checked 62s later, so a
        // donor re-requested status 31 cycles in a row and never moved).
        bool answeredOurRefresh =
            refreshedMovementSituation.Synchronization is GameSynchronizationState.Healthy or GameSynchronizationState.Stale &&
            refreshedMovementSituation.Snapshot is { } answeredSnapshot &&
            GameSnapshotValidation.IsValid(answeredSnapshot) &&
            sessionState.PendingShipStatusRefreshSentAt is { } askedAt &&
            answeredSnapshot.ObservedAt >= askedAt &&
            DateTimeOffset.UtcNow - answeredSnapshot.ObservedAt < TimeSpan.FromMinutes(3);
        if (NeedsShipStatusRefresh(refreshedMovementSituation) && !answeredOurRefresh)
        {
            if (sessionState.PendingShipStatusRefreshSentAt is { } refreshSentAt &&
                DateTimeOffset.UtcNow - refreshSentAt < ShipStatusRefreshRetryInterval)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for a fresh ship-status response before movement",
                    refreshedMovementSituation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.RequestShipInformation),
                cancellationToken).ConfigureAwait(false);
            sessionState.PendingShipStatusRefreshSentAt = DateTimeOffset.UtcNow;
            // Keep the move so a slow model call does not cause it to be re-decided after every status refresh.
            sessionState.PendingMoveDecision = new PendingMoveDecision(
                decision,
                decisionSource,
                situation.Snapshot!.CurrentSector!.Value,
                explorationRequired,
                DateTimeOffset.UtcNow);
            statusStore?.RecordDecision(
                currentAgentId,
                "Status refresh sent",
                AutonomousTestAction.RequestShipInformation.ToString(),
                "The ship snapshot became stale while the model was reasoning; refresh it before moving.",
                refreshedMovementSituation);
            return AutonomousTestActionResult.StatusRefreshSent;
        }

        var currentAdjacentSectors = await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(
            refreshedMovementSituation.Snapshot?.CurrentSector,
            cancellationToken).ConfigureAwait(false);
        if (!(IsMovementSituationEligible(refreshedMovementSituation) ||
              answeredOurRefresh && IsCommandPromptEligible(refreshedMovementSituation) &&
              refreshedMovementSituation.Snapshot is { CurrentSector: > 0 }) ||
            refreshedMovementSituation.Snapshot!.CurrentSector != situation.Snapshot!.CurrentSector ||
            !currentAdjacentSectors.Contains(decision.TargetSector))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Movement blocked because the verified sector or route changed during reasoning",
                refreshedMovementSituation);
            logger.LogWarning(
                "Autonomous movement was blocked for agent {AgentId} because its session or verified route changed before execution.",
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        // The hop may have been chosen before the latest holo scan arrived (observed 2026-11-27 08:50: a hop home was
        // planned 0.5 s before the scan showed "2,000 (The Klingons) [Offensive]" there; the HoloShip warped in and was
        // destroyed). Read the fresh scan once more and never enter a race's territory it shows.
        if (gameScriptRunner is IAutonomousCombatOperations territoryReader &&
            territoryReader.ReadHostileTerritorySectors(currentAgentId).Contains(decision.TargetSector))
        {
            sessionState.HostileSectors.Add(decision.TargetSector);
            if (!string.IsNullOrWhiteSpace(teamId) && _team.AvoidSectors.Add(decision.TargetSector))
            {
                await PostTeamAsync(currentAgentId, "avoid", $"{decision.TargetSector}|alien territory (defensive fighters or mines)", cancellationToken)
                    .ConfigureAwait(false);
            }
            statusStore?.SetActivity(
                currentAgentId,
                $"Movement to {decision.TargetSector} refused: the latest scan shows a race's fighters there; re-planning around it",
                refreshedMovementSituation);
            return AutonomousTestActionResult.Handled;
        }

        GameSnapshot movementSnapshot = refreshedMovementSituation.Snapshot!;
        if (movementSnapshot.DensityScannerInstalled is not true &&
            movementSnapshot.HoloScannerInstalled is not true &&
            (decision.TargetSector == KnownHighRiskSector ||
             (!explorationRequired &&
              decision.TargetSector != sessionState.ScannerlessStarDockRouteHop &&
              decision.TargetSector != sessionState.ScannerlessFuelOreRouteHop &&
              decision.TargetSector is > 10 &&
              decision.TargetSector != starDockSector)))
        {
            IReadOnlyList<AdjacentSectorKnowledge> targetKnowledge =
                decision.TargetSector == KnownHighRiskSector
                    ? Array.Empty<AdjacentSectorKnowledge>()
                    : await moveTargetProvider.GetSectorKnowledgeAsync(
                        [decision.TargetSector],
                        cancellationToken).ConfigureAwait(false);
            if (!IsScannerlessDestinationAllowed(
                    decision.TargetSector,
                    starDockSector,
                    targetKnowledge))
            {
                string blockReason = decision.TargetSector == KnownHighRiskSector
                    ? $"Movement blocked: sector {decision.TargetSector} requires a verified scanner due to prior ship-loss risk"
                    : $"Movement blocked: no scanner is verified and sector {decision.TargetSector} is not recorded as explored";
                statusStore?.SetActivity(
                    currentAgentId,
                    blockReason,
                    refreshedMovementSituation);
                logger.LogWarning(
                    "Autonomous movement for agent {AgentId} was blocked because sector {TargetSector} requires a verified scanner or fresh safe exploration evidence.",
                    currentAgentId,
                    decision.TargetSector);
                return AutonomousTestActionResult.Handled;
            }
        }

        // Look before leaping (Game X): a Romulan Warbird (106,679 fighters) took 2,500 shields and 25,330 fighters in
        // the single wave it fired as an Enterprise warped in; nothing reacts faster than that. A holo scan from here
        // shows every neighbour, so a sector holding an alien stronger than half our fleet is not entered.
        if (allowGameActions &&
            movementSnapshot.HoloScannerInstalled is true &&
            gameScriptRunner is IAutonomousCombatOperations lookAhead &&
            decision.TargetSector != starDockSector &&
            decision.TargetSector > 10 &&
            situation.Snapshot.CurrentSector is { } lookFrom)
        {
            if (_lookAhead is not { } cached || cached.From != lookFrom || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromSeconds(60))
            {
                try
                {
                    _lookAhead = (lookFrom, DateTimeOffset.UtcNow,
                        await lookAhead.HoloScanAsync(currentAgentId, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Holo scan before moving failed for agent {AgentId}.", currentAgentId);
                    _lookAhead = (lookFrom, DateTimeOffset.UtcNow, new Dictionary<int, IReadOnlyList<SectorAlien>>());
                }
            }
            int ourFighters = movementSnapshot.Ship?.Fighters ?? 0;
            if (_lookAhead!.Value.Aliens.TryGetValue(decision.TargetSector, out IReadOnlyList<SectorAlien>? waiting) &&
                waiting.Where(alien => alien.Fighters > ourFighters / 2 &&
                                       // An alien we beat at the hunt's margin is a target, not a danger (observed: a
                                       // 55,000-fighter Enterprise called off its own hunt of a 32,632 Vulcan Defender).
                                       ourFighters < (int)Math.Ceiling(alien.Fighters * _learnedLossPerKill * 1.3) + CombatFighterReserve)
                    .OrderByDescending(alien => alien.Fighters).FirstOrDefault() is { } danger)
            {
                _combatSectors[decision.TargetSector] = DateTimeOffset.UtcNow + CombatSectorAvoidDuration;
                sessionState.Travel = null;
                string dangerText = $"{danger.Race} {danger.Rank} {danger.Name} ({danger.ShipType ?? "unknown ship"}, {danger.Fighters:N0} fighters)".Replace("  ", " ");
                if (!string.IsNullOrWhiteSpace(teamId))
                {
                    await PostTeamAsync(currentAgentId, "threat", $"{decision.TargetSector}|{dangerText}", cancellationToken).ConfigureAwait(false);
                }
                statusStore?.RecordDecision(currentAgentId, "Move cancelled by holo scan", "AvoidAlienSector",
                    $"Not entering sector {decision.TargetSector}: {dangerText} outguns our {ourFighters:N0} fighters.", refreshedMovementSituation);
                return AutonomousTestActionResult.Handled;
            }
        }

        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.MoveToSector, decision.TargetSector),
            cancellationToken).ConfigureAwait(false);
        _lookAhead = null; // the next sector needs its own look
        statusStore?.RecordDecision(
            currentAgentId,
            "Movement sent; awaiting verified postcondition",
            $"MoveToSector {decision.TargetSector}",
            decision.Rationale,
            refreshedMovementSituation);
        sessionState.PendingMovementTarget = decision.TargetSector;
        sessionState.PendingMovementOrigin = situation.Snapshot.CurrentSector;
        sessionState.PendingMovementSentAt = DateTimeOffset.UtcNow;
        if (sessionState.Travel is { } sentTravel)
        {
            sentTravel.HopsSent++;
        }
        logger.LogInformation(
            "Autonomous movement sent one revalidated adjacent-sector request for agent {AgentId}.",
            currentAgentId);
        return AutonomousTestActionResult.Handled;
    }

    private void StartTravel(
        string agentId,
        AutonomousTestSessionState sessionState,
        AutonomousTravelDestination destination,
        string reason,
        GameSituationReport situation)
    {
        sessionState.Travel = new ActiveTravelPlan(destination, reason, DateTimeOffset.UtcNow);
        sessionState.PendingMoveDecision = null;
        statusStore?.RecordDecision(
            agentId,
            "Travel routine started",
            $"{AutonomousTestAction.TravelToSector} {destination.Sector}",
            $"Travel to {destination.Label} sector {destination.Sector} ({destination.Hops} hop(s)). {reason}",
            situation);
        logger.LogInformation(
            "Travel routine started for agent {AgentId}: {Label} sector {Sector}, {Hops} hop(s).",
            agentId,
            destination.Label,
            destination.Sector,
            destination.Hops);
    }

    private void StopTravel(
        string agentId,
        AutonomousTestSessionState sessionState,
        string reason,
        GameSituationReport situation)
    {
        if (sessionState.Travel is not { } travel)
        {
            return;
        }

        sessionState.Travel = null;
        sessionState.TravelBlockedUntil[travel.Destination.Sector] = DateTimeOffset.UtcNow + TravelBlockDuration;
        statusStore?.SetActivity(
            agentId,
            $"Travel to {travel.Destination.Label} sector {travel.Destination.Sector} stopped: {reason}",
            situation);
        logger.LogWarning(
            "Travel routine for agent {AgentId} to sector {Sector} stopped after {Hops} hop(s): {Reason}.",
            agentId,
            travel.Destination.Sector,
            travel.HopsSent,
            reason);
    }

    private async Task<AutonomousTravelDestination?> TryCreateTravelDestinationAsync(
        int currentSector,
        int targetSector,
        string label,
        AutonomousTestSessionState sessionState,
        CancellationToken cancellationToken)
    {
        if (gameWorldProvider is null ||
            targetSector <= 0 ||
            targetSector == currentSector ||
            (sessionState.TravelBlockedUntil.TryGetValue(targetSector, out DateTimeOffset blockedUntil) &&
             blockedUntil > DateTimeOffset.UtcNow))
        {
            return null;
        }

        IReadOnlySet<int> avoidSectors = GetRouteAvoidSectors(sessionState);
        IReadOnlyList<int> route = await gameWorldProvider.GetRouteAvoidingAsync(
            currentSector,
            targetSector,
            avoidSectors,
            cancellationToken).ConfigureAwait(false);
        if (route.Count < 2)
        {
            // Every clean route is fighter-blocked: go through; encounters are paid, cleared (aliens) or retreated.
            // Only the hard avoids stay: the server's own avoid list and sectors where an alien just attacked.
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var hardAvoids = new HashSet<int>(_serverAvoidedSectors.Keys);
            hardAvoids.UnionWith(_combatSectors.Where(entry => entry.Value > now).Select(entry => entry.Key));
            route = await gameWorldProvider.GetRouteThroughHostilesAsync(
                currentSector,
                targetSector,
                hardAvoids,
                cancellationToken).ConfigureAwait(false);
        }
        int hops = route.Count - 1;
        return hops is >= 1 and <= MaximumTravelRouteHops &&
               route[0] == currentSector &&
               route[^1] == targetSector
            ? new AutonomousTravelDestination(targetSector, label, hops)
            : null;
    }

    private async Task<IReadOnlyList<AutonomousTravelDestination>> GetTravelDestinationsAsync(
        int? currentSector,
        int? starDockSector,
        bool travelAllowed,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (!travelAllowed ||
            gameWorldProvider is null ||
            currentSector is not { } origin ||
            situation.Snapshot is not { Turns: >= MinimumExplorationTurns })
        {
            return [];
        }

        var destinations = new List<AutonomousTravelDestination>();
        if (starDockSector is { } dock &&
            await TryCreateTravelDestinationAsync(origin, dock, "StarDock", sessionState, cancellationToken)
                .ConfigureAwait(false) is { } dockDestination)
        {
            destinations.Add(dockDestination);
        }

        // A Class 0 port is only worth the trip with the refurb budget; otherwise the Pilot travelled there (five
        // hops) and back for nothing.
        bool refurbBudgetAvailable =
            situation.Snapshot.SynchronizedCredits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits &&
            // A near-maxed Enterprise kept being offered (and choosing) the Class 0 trip with nothing to buy.
            !IsNearlyMaxedForRefurb(situation.Snapshot);
        int? refurbSector = refurbBudgetAvailable
            ? await gameWorldProvider.GetNearestRefurbPortSectorAsync(origin, cancellationToken).ConfigureAwait(false)
            : null;
        if (refurbSector is { } refurb &&
            refurb != starDockSector &&
            await TryCreateTravelDestinationAsync(origin, refurb, "Class 0 refurb port", sessionState, cancellationToken)
                .ConfigureAwait(false) is { } refurbDestination)
        {
            destinations.Add(refurbDestination);
        }

        return destinations;
    }

    private static bool IsCommandPromptEligible(GameSituationReport situation) =>
        situation.Presence == GamePresenceState.Connected &&
        situation.Authentication == GameAuthenticationState.Authenticated &&
        string.Equals(situation.CurrentPrompt, "Command", StringComparison.OrdinalIgnoreCase) &&
        situation.CurrentPromptObservedAt is { } promptAt &&
        promptAt <= DateTimeOffset.UtcNow &&
        DateTimeOffset.UtcNow - promptAt <= MaximumCommandPromptAge;

    /// <summary>
    /// Picks the next refurb purchase for the deterministic routine: the first of Fighters, Shields, and Holds that
    /// has not been attempted here and that the live quote and reserve allow; otherwise closes the menu.
    /// </summary>
    private static AutonomousTestActionDecision SelectRefurbRoutinePurchase(
        AutonomousTestSessionState sessionState,
        AutonomousRefurbQuote quote,
        GameSnapshot snapshot)
    {
        long credits = snapshot.SynchronizedCredits ?? 0;
        foreach (AutonomousRefurbUpgrade upgrade in RefurbRoutineOrder)
        {
            if (sessionState.RefurbUpgradesAttemptedAtCurrentSector.Contains(upgrade) ||
                upgrade == AutonomousRefurbUpgrade.Shields && snapshot.Shields is null ||
                upgrade == AutonomousRefurbUpgrade.CargoHolds && snapshot.HoldsTotal is null)
            {
                continue;
            }

            int quantity = AutonomousRefurbPurchasePolicy.GetMaximumPlannedQuantity(quote, upgrade, credits);
            if (quantity <= 0)
            {
                continue;
            }

            AutonomousTestAction action = upgrade switch
            {
                AutonomousRefurbUpgrade.Fighters => AutonomousTestAction.BuyFighters,
                AutonomousRefurbUpgrade.Shields => AutonomousTestAction.BuyShields,
                _ => AutonomousTestAction.BuyCargoHolds
            };
            return new AutonomousTestActionDecision(
                action,
                $"Refurb routine: buy up to {quantity:N0} {upgrade} from the live quote, keeping the " +
                $"{AutonomousTradePolicy.RefurbCreditReserve:N0}-credit reserve.");
        }

        return new AutonomousTestActionDecision(
            AutonomousTestAction.None,
            "Refurb routine: no remaining quoted upgrade is affordable above the credit reserve.");
    }

    private async Task<AutonomousTestActionResult> HandleRefurbMenuStageAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        int portClass = sessionState.RefurbQuote?.PortClass ?? 0;
        try
        {
            return await HandleRefurbMenuStageCoreAsync(
                currentAgentId,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await RecoverFromRefurbFailureAsync(
                currentAgentId,
                sessionState,
                portClass,
                sessionState.RefurbUpgradeInFlight,
                exception,
                situation,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sessionState.RefurbUpgradeInFlight = null;
        }
    }

    /// <summary>
    /// A failed Refurb step must never leave the game parked in the buy menu: the worker only starts a new cycle on a
    /// fresh Command prompt. Close the menu, reset the stage, and request status so a Command prompt follows. A step
    /// is retried once with a fresh quote, then skipped for this visit.
    /// </summary>
    private async Task<AutonomousTestActionResult> RecoverFromRefurbFailureAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        int portClass,
        AutonomousRefurbUpgrade? upgrade,
        Exception exception,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(
            exception,
            "Refurb step {Upgrade} failed for agent {AgentId}; closing the menu and recovering.",
            upgrade?.ToString() ?? "Open",
            currentAgentId);
        if (gameScriptRunner is not null)
        {
            try
            {
                await gameScriptRunner.CloseRefurbMenuAsync(currentAgentId, portClass, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception closeException) when (closeException is not OperationCanceledException)
            {
                logger.LogWarning(
                    closeException,
                    "Closing the Refurb menu after a failure did not reach the Command prompt for agent {AgentId}.",
                    currentAgentId);
            }
        }

        sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
        sessionState.RefurbQuote = null;
        string failureKey = upgrade?.ToString() ?? "Open";
        int failures = sessionState.RefurbFailureCounts.GetValueOrDefault(failureKey) + 1;
        sessionState.RefurbFailureCounts[failureKey] = failures;
        if (failures >= 2)
        {
            if (upgrade is { } failedUpgrade)
            {
                sessionState.RefurbUpgradesAttemptedAtCurrentSector.Add(failedUpgrade);
            }
            else
            {
                // The menu itself cannot be opened here; give up on this visit.
                sessionState.RefurbUpgradesAttemptedAtCurrentSector.UnionWith(RefurbRoutineOrder);
            }
        }

        statusStore?.RecordDecision(
            currentAgentId,
            failures >= 2 ? "Refurb step skipped after repeated failure" : "Refurb step failed; retrying with a fresh quote",
            $"Refurb {failureKey}",
            $"{exception.Message} The Refurb menu was closed (attempt {failures}).",
            situation);
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.RequestShipInformation),
            cancellationToken).ConfigureAwait(false);
        return AutonomousTestActionResult.StatusRefreshSent;
    }

    private async Task<AutonomousTestActionResult> HandleRefurbMenuStageCoreAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (situation.Presence != GamePresenceState.Connected ||
            situation.Authentication != GameAuthenticationState.Authenticated)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for the authenticated session while Refurb is open",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }
        if (!allowGameActions || gameScriptRunner is null ||
            sessionState.RefurbQuote is not { } quote ||
            sessionState.RefurbMenuStage != AutonomousRefurbMenuStage.SelectingUpgrade)
        {
            throw new InvalidOperationException(
                "The active Refurb stage requires approved game actions, a runner, and a verified live quote.");
        }
        if (situation.Snapshot is not { } snapshot ||
            situation.Synchronization != GameSynchronizationState.Healthy ||
            !GameSnapshotValidation.IsValid(snapshot) ||
            snapshot.CurrentSector != quote.Sector ||
            quote.ObservedAt > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - quote.ObservedAt > TimeSpan.FromSeconds(20))
        {
            await gameScriptRunner.CloseRefurbMenuAsync(
                currentAgentId,
                quote.PortClass,
                cancellationToken).ConfigureAwait(false);
            sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
            sessionState.RefurbQuote = null;
            statusStore?.SetActivity(
                currentAgentId,
                "Closed Refurb because its quote or ship snapshot was stale",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }

        var context = new AutonomousTestActionContext(situation, [])
        {
            GameActionsEnabled = true,
            ActiveObjective = new AutonomousActionObjective(
                "Choose one affordable ship component from the live Refurb quote.",
                $"Preserve {AutonomousTradePolicy.RefurbCreditReserve:N0} credits and only use values from this verified quote."),
            RecentReactiveSignals = await GetRecentReactiveSignalsAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false),
            CurrentRefurbPortClass = quote.PortClass,
            RefurbMenuStage = sessionState.RefurbMenuStage,
            RefurbQuote = quote,
            RefurbUpgradesAttemptedAtCurrentSector =
                sessionState.RefurbUpgradesAttemptedAtCurrentSector
        };
        bool routineChoice = sessionState.RefurbRoutineSector == quote.Sector;
        AutonomousTestActionDecision decision = routineChoice
            ? SelectRefurbRoutinePurchase(sessionState, quote, snapshot)
            : await DecideWithTelemetryAsync(
                currentAgentId,
                actionProvider,
                context,
                cancellationToken).ConfigureAwait(false);
        statusStore?.RecordDecision(
            currentAgentId,
            decision.Action == AutonomousTestAction.None ? "Closing Refurb menu" : "Refurb decision received",
            decision.Action.ToString(),
            decision.Rationale,
            situation);
        await RecordTrajectoryStepAsync(
            currentAgentId,
            situation,
            decision,
            routineChoice ? TrajectoryDecisionSource.Policy : TrajectoryDecisionSource.Pilot,
            context.ActiveObjective,
            cancellationToken,
            refurbQuote: quote).ConfigureAwait(false);
        if (_episodeEnded)
        {
            return AutonomousTestActionResult.Handled;
        }

        AutonomousRefurbUpgrade? upgrade = decision.Action switch
        {
            AutonomousTestAction.BuyCargoHolds => AutonomousRefurbUpgrade.CargoHolds,
            AutonomousTestAction.BuyFighters => AutonomousRefurbUpgrade.Fighters,
            AutonomousTestAction.BuyShields => AutonomousRefurbUpgrade.Shields,
            _ => null
        };
        sessionState.RefurbUpgradeInFlight = upgrade;
        if (upgrade is null)
        {
            await gameScriptRunner.CloseRefurbMenuAsync(
                currentAgentId,
                quote.PortClass,
                cancellationToken).ConfigureAwait(false);
            sessionState.RefurbUpgradesAttemptedAtCurrentSector.UnionWith(
                Enum.GetValues<AutonomousRefurbUpgrade>());
            sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
            sessionState.RefurbQuote = null;
            return AutonomousTestActionResult.Handled;
        }

        GameSituationReport refreshedSituation = await situationProvider.CaptureSituationAsync(
            currentAgentId,
            cancellationToken).ConfigureAwait(false);
        if (refreshedSituation.Presence != GamePresenceState.Connected ||
            refreshedSituation.Authentication != GameAuthenticationState.Authenticated ||
            refreshedSituation.Synchronization != GameSynchronizationState.Healthy ||
            refreshedSituation.Snapshot is not { } refreshedSnapshot ||
            !GameSnapshotValidation.IsValid(refreshedSnapshot) ||
            refreshedSnapshot.CurrentSector != quote.Sector ||
            refreshedSnapshot.ObservedAt > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - refreshedSnapshot.ObservedAt > MaximumSnapshotAge)
        {
            await gameScriptRunner.CloseRefurbMenuAsync(
                currentAgentId,
                quote.PortClass,
                cancellationToken).ConfigureAwait(false);
            sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
            sessionState.RefurbQuote = null;
            statusStore?.SetActivity(
                currentAgentId,
                "Closed Refurb because the sector or synchronized ship snapshot changed during model reasoning",
                refreshedSituation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }

        snapshot = refreshedSnapshot;
        if (snapshot.SynchronizedCredits is not { } credits ||
            sessionState.RefurbUpgradesAttemptedAtCurrentSector.Contains(upgrade.Value) ||
            AutonomousRefurbPurchasePolicy.GetMaximumPlannedQuantity(
                quote,
                upgrade.Value,
                credits) <= 0 ||
            upgrade == AutonomousRefurbUpgrade.Shields && snapshot.Shields is null ||
            upgrade == AutonomousRefurbUpgrade.CargoHolds && snapshot.HoldsTotal is null)
        {
            throw new InvalidOperationException(
                $"The selected {upgrade} purchase no longer meets the verified quote, balance, or status prerequisites.");
        }

        await gameScriptRunner.ExecuteRefurbUpgradeAsync(
            currentAgentId,
            upgrade.Value,
            quote,
            credits,
            cancellationToken).ConfigureAwait(false);
        sessionState.RefurbUpgradesAttemptedAtCurrentSector.Add(upgrade.Value);
        sessionState.RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
        sessionState.RefurbQuote = null;
        sessionState.PendingRefurbVerification = new PendingRefurbVerification(
            snapshot,
            upgrade.Value,
            DateTimeOffset.UtcNow);
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.RequestShipInformation),
            cancellationToken).ConfigureAwait(false);
        statusStore?.SetActivity(
            currentAgentId,
            $"Refreshing ship status to verify {upgrade} upgrade",
            refreshedSituation);
        return AutonomousTestActionResult.StatusRefreshSent;
    }

    private async Task<AutonomousTestActionResult> HandleStarDockShopperStageAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        // At the post-landing [Pause] the session reads as unverified because a pause is not an in-game surface. MTC
        // re-checks that the live prompt is a pause before continuing it, so the authentication gate is not needed here.
        if (situation.Presence == GamePresenceState.Connected &&
            string.Equals(situation.CurrentPrompt, "Pause", StringComparison.OrdinalIgnoreCase) &&
            allowGameActions &&
            gameScriptRunner is not null &&
            await gameScriptRunner.IsStarDockShopperRunningAsync(currentAgentId, cancellationToken)
                .ConfigureAwait(false))
        {
            sessionState.StarDockShopperRunningObserved = true;
            await TryContinueStuckScriptPauseAsync(currentAgentId, sessionState, situation, cancellationToken)
                .ConfigureAwait(false);
            statusStore?.SetActivity(
                currentAgentId,
                "Dock Shopper is paused by the server; continuing the pause if it stays stuck",
                situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }
        if (situation.Presence != GamePresenceState.Connected ||
            situation.Authentication != GameAuthenticationState.Authenticated)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for the authenticated session while Dock Shopper is active",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }
        if (!allowGameActions || gameScriptRunner is null)
        {
            throw new InvalidOperationException(
                "The active Dock Shopper stage requires enabled game actions and an MTC script runner.");
        }

        if (sessionState.StarDockShopperStage == StarDockShopperStage.AwaitingCompletion)
        {
            if (await gameScriptRunner.IsStarDockShopperRunningAsync(
                    currentAgentId,
                    cancellationToken).ConfigureAwait(false))
            {
                sessionState.StarDockShopperRunningObserved = true;
                if (sessionState.PendingStarDockShopper is { } runningShopper)
                {
                    sessionState.LastStarDockShopperAttemptSector = runningShopper.Sector;
                }
                if (await TryContinueStuckScriptPauseAsync(
                        currentAgentId,
                        sessionState,
                        situation,
                        cancellationToken).ConfigureAwait(false))
                {
                    return AutonomousTestActionResult.ScriptModeRunning;
                }
                statusStore?.SetActivity(
                    currentAgentId,
                    "Dock Shopper is running; waiting for its result",
                    situation);
                return AutonomousTestActionResult.ScriptModeRunning;
            }
            if (!IsCommandPromptEligible(situation))
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Dock Shopper stopped; waiting for a fresh Command prompt before verification",
                    situation);
                return AutonomousTestActionResult.WaitingForFreshPrompt;
            }
            if (sessionState.PendingStarDockShopper is not { } completedShopper)
            {
                throw new InvalidOperationException(
                    "Dock Shopper completed without a recorded starting snapshot.");
            }

            sessionState.PendingScannerVerification = new PendingScannerVerification(
                completedShopper.StartingSnapshot,
                completedShopper.Sector,
                completedShopper.Target,
                DateTimeOffset.UtcNow);
            sessionState.PendingStarDockShopper = null;
            sessionState.ActiveScriptObjective = null;
            sessionState.StarDockShopperStage = StarDockShopperStage.Inactive;
            sessionState.StarDockShopperRunningObserved = false;
            await commandSender.SendAsync(
                currentAgentId,
                new GameCommandRequest(GameCommand.RequestShipInformation),
                cancellationToken).ConfigureAwait(false);
            sessionState.PendingHoloScannerStatusRefreshSentAt = DateTimeOffset.UtcNow;
            statusStore?.RecordDecision(
                currentAgentId,
                $"Dock Shopper ended; refreshing ship status to verify {GetScannerDisplayName(completedShopper.Target)}",
                "Dock Shopper scanner verification",
                $"The script stopped; a fresh ship snapshot is required to verify {GetScannerDisplayName(completedShopper.Target)} ownership before scanner-dependent play.",
                situation);
            return AutonomousTestActionResult.StatusRefreshSent;
        }

        bool shopperRunning = await gameScriptRunner.IsStarDockShopperRunningAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false);
        if (!shopperRunning)
        {
            if (sessionState.PendingStarDockShopper is { } startingShopper &&
                !sessionState.StarDockShopperRunningObserved &&
                DateTimeOffset.UtcNow - startingShopper.StartedAt < DockShopperStartupGracePeriod)
            {
                statusStore?.SetActivity(
                    currentAgentId,
                    "Waiting for MTC to report the Dock Shopper as running",
                    situation);
                return AutonomousTestActionResult.ScriptModeRunning;
            }

            sessionState.StarDockShopperStage = StarDockShopperStage.AwaitingCompletion;
            if (sessionState.StarDockShopperRunningObserved)
            {
                return await HandleStarDockShopperStageAsync(
                    currentAgentId,
                    sessionState,
                    situation,
                    cancellationToken).ConfigureAwait(false);
            }
            statusStore?.SetActivity(
                currentAgentId,
                "Dock Shopper stopped before the next menu action; checking its result",
                situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }

        if (sessionState.PendingStarDockShopper is null)
        {
            throw new InvalidOperationException(
                "Dock Shopper is active without a recorded starting snapshot.");
        }

        sessionState.StarDockShopperRunningObserved = true;
        sessionState.LastStarDockShopperAttemptSector =
            sessionState.PendingStarDockShopper.Sector;
        if (await TryContinueStuckScriptPauseAsync(
                currentAgentId,
                sessionState,
                situation,
                cancellationToken).ConfigureAwait(false))
        {
            return AutonomousTestActionResult.ScriptModeRunning;
        }
        statusStore?.SetActivity(
            currentAgentId,
            "Dock Shopper is running; waiting for its next observed script prompt",
            situation);
        return AutonomousTestActionResult.ScriptModeRunning;
    }

    /// <summary>
    /// The Dock Shopper waits for the StarDock menu after landing, but this server shows a [Pause] after the landing
    /// art first, which the script never answers. A pause only accepts "continue", so it is continued after a delay.
    /// </summary>
    private async Task<bool> TryContinueStuckScriptPauseAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(situation.CurrentPrompt, "Pause", StringComparison.OrdinalIgnoreCase))
        {
            sessionState.ScriptPauseFirstSeenAt = null;
            return false;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        sessionState.ScriptPauseFirstSeenAt ??= now;
        if (now - sessionState.ScriptPauseFirstSeenAt < StuckScriptPauseDelay)
        {
            return false;
        }

        sessionState.ScriptPauseFirstSeenAt = null;
        await commandSender.SendAsync(
            currentAgentId,
            new GameCommandRequest(GameCommand.ContinuePausePrompt),
            cancellationToken).ConfigureAwait(false);
        statusStore?.RecordDecision(
            currentAgentId,
            "Script pause continued",
            GameCommand.ContinuePausePrompt.ToString(),
            "The running Dock Shopper was stuck at a [Pause] prompt it does not answer; continuing it.",
            situation);
        return true;
    }

    private async Task<AutonomousTestActionResult> HandleScriptInputPromptAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        GameScriptInputPrompt prompt = situation.ScriptInputPrompt!;
        if (!allowGameActions || gameScriptRunner is null)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Script prompt observed; waiting for approved game actions and a script runner",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }
        if (!ScriptInputPromptPolicy.IsApprovedScript(prompt.ScriptName))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Unapproved script prompt observed; no response was sent",
                situation);
            return AutonomousTestActionResult.PromptIgnored;
        }
        if (situation.Presence != GamePresenceState.Connected ||
            situation.Authentication != GameAuthenticationState.Authenticated ||
            prompt.ObservedAt > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - prompt.ObservedAt > MaximumCommandPromptAge)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for a fresh authenticated script input prompt",
                situation);
            return AutonomousTestActionResult.WaitingForFreshPrompt;
        }
        if (sessionState.LastEvaluatedScriptPromptAt == prompt.ObservedAt)
        {
            return AutonomousTestActionResult.ScriptModeRunning;
        }
        if (!await gameScriptRunner.IsApprovedScriptRunningAsync(
                currentAgentId,
                prompt.ScriptName,
                cancellationToken).ConfigureAwait(false))
        {
            sessionState.LastEvaluatedScriptPromptAt = prompt.ObservedAt;
            statusStore?.SetActivity(
                currentAgentId,
                "Script prompt is not from a verified running allowlisted script",
                situation);
            return AutonomousTestActionResult.PromptIgnored;
        }
        if (Path.GetFileName(prompt.ScriptName).Equals(
                "ls-dock-shopper-v33.ts",
                StringComparison.OrdinalIgnoreCase))
        {
            sessionState.StarDockShopperRunningObserved = true;
        }

        ScannerPurchaseTarget? scannerTarget = sessionState.PendingStarDockShopper?.Target;
        string? scannerSelectionResponse = GetDockShopperAutomaticResponse(prompt, scannerTarget);
        if (scannerTarget is { } selectedScannerTarget &&
            scannerSelectionResponse is not null &&
            ScriptInputPromptPolicy.IsSafeResponse(prompt, scannerSelectionResponse))
        {
            await gameScriptRunner.SendScriptInputResponseAsync(
                currentAgentId,
                prompt,
                scannerSelectionResponse,
                cancellationToken).ConfigureAwait(false);
            sessionState.LastEvaluatedScriptPromptAt = prompt.ObservedAt;
            string scannerName = GetScannerDisplayName(selectedScannerTarget);
            string decisionSummary = prompt.Text.Contains(
                    "scanner type",
                    StringComparison.OrdinalIgnoreCase)
                ? $"Selected {scannerName} in Dock Shopper"
                : scannerSelectionResponse switch
                {
                    "R" => "Opened Long Range Scanners in Dock Shopper",
                    "X" => $"Executing the verified affordable {scannerName} purchase",
                    _ => "Approved Dock Shopper price refresh"
                };
            statusStore?.RecordDecision(
                currentAgentId,
                decisionSummary,
                "RespondToScriptInputPrompt",
                $"The observed Dock Shopper prompt supports the approved next step for {scannerName}; responded with {scannerSelectionResponse}.",
                situation);
            logger.LogInformation(
                "Sent the validated response {Response} to approved script {ScriptName}, agent {AgentId}.",
                scannerSelectionResponse,
                prompt.ScriptName,
                currentAgentId);
            return AutonomousTestActionResult.Handled;
        }

        AutonomousActionObjective? activeObjective = sessionState.ActiveScriptObjective;
        if (activeObjective is null &&
            actionObjectiveProvider is not null &&
            situation.Synchronization == GameSynchronizationState.Healthy &&
            situation.Snapshot is { } snapshot &&
            GameSnapshotValidation.IsValid(snapshot))
        {
            activeObjective = await actionObjectiveProvider.GetOrCreateActiveObjectiveAsync(
                currentAgentId,
                situation,
                cancellationToken).ConfigureAwait(false);
            sessionState.ActiveScriptObjective = activeObjective;
        }
        var context = new AutonomousTestActionContext(situation, [])
        {
            GameActionsEnabled = true,
            ActiveObjective = activeObjective,
            RecentReactiveSignals = await GetRecentReactiveSignalsAsync(
                currentAgentId,
                cancellationToken).ConfigureAwait(false),
            StarDockShopperStage = sessionState.StarDockShopperStage,
            ScannerTarget = sessionState.PendingStarDockShopper?.Target,
            WorldTradeModeRunning = Path.GetFileName(prompt.ScriptName).Equals(
                "2-worldtrade.ts",
                StringComparison.OrdinalIgnoreCase)
        };
        AutonomousTestActionDecision decision = await DecideWithTelemetryAsync(
            currentAgentId,
            actionProvider,
            context,
            cancellationToken).ConfigureAwait(false);
        sessionState.LastEvaluatedScriptPromptAt = prompt.ObservedAt;
        await RecordTrajectoryStepAsync(
            currentAgentId,
            situation,
            decision,
            TrajectoryDecisionSource.Pilot,
            context.ActiveObjective,
            cancellationToken).ConfigureAwait(false);
        if (_episodeEnded)
        {
            return AutonomousTestActionResult.Handled;
        }

        if (decision.Action == AutonomousTestAction.None)
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Waiting for a safely supported Pilot response to the script prompt",
                situation);
            return AutonomousTestActionResult.ScriptModeRunning;
        }
        if (decision.Action != AutonomousTestAction.RespondToScriptInputPrompt ||
            decision.TargetSector != 0 ||
            !ScriptInputPromptPolicy.IsSafeResponse(prompt, decision.ScriptInputResponse) ||
            (Path.GetFileName(prompt.ScriptName).Equals(
                 "ls-dock-shopper-v33.ts",
                 StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(
                 GetDockShopperAutomaticResponse(
                     prompt,
                     sessionState.PendingStarDockShopper?.Target),
                 decision.ScriptInputResponse,
                 StringComparison.OrdinalIgnoreCase)) ||
            !IsExpectedScannerSelectionResponse(
                prompt,
                sessionState.PendingStarDockShopper?.Target,
                decision.ScriptInputResponse))
        {
            statusStore?.SetActivity(
                currentAgentId,
                "Blocked an unsupported script prompt response",
                situation);
            logger.LogWarning(
                "Blocked script prompt response action {Action} for agent {AgentId} and script {ScriptName}.",
                decision.Action,
                currentAgentId,
                prompt.ScriptName);
            return AutonomousTestActionResult.ScriptModeRunning;
        }

        await gameScriptRunner.SendScriptInputResponseAsync(
            currentAgentId,
            prompt,
            decision.ScriptInputResponse,
            cancellationToken).ConfigureAwait(false);
        statusStore?.RecordDecision(
            currentAgentId,
            "Approved script prompt answered",
            decision.Action.ToString(),
            decision.Rationale,
            situation);
        logger.LogInformation(
            "Sent a validated response to the observed prompt for approved script {ScriptName}, agent {AgentId}.",
            prompt.ScriptName,
            currentAgentId);
        return AutonomousTestActionResult.Handled;
    }

    private async Task<IReadOnlyList<ReactivePilotSignal>> GetRecentReactiveSignalsAsync(
        string currentAgentId,
        CancellationToken cancellationToken)
    {
        if (reactiveEventStore is null)
        {
            return Array.Empty<ReactivePilotSignal>();
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var events = await reactiveEventStore.GetRecentAsync(
            currentAgentId,
            limit: 20,
            cancellationToken).ConfigureAwait(false);
        return events
            .Where(item =>
                item.ProcessedAt <= now &&
                now - item.ProcessedAt <= TimeSpan.FromMinutes(15))
            .Take(5)
            .Select(item => new ReactivePilotSignal(
                item.ProcessedAt,
                item.Event.Type,
                item.Event.Source,
                item.Event.SectorId,
                item.Decision.Category,
                item.Decision.Urgency,
                item.Decision.Confidence,
                item.Decision.Summary,
                item.Decision.ActionIntents))
            .ToArray();
    }

    private static bool ShouldRetryOnPresenceHeartbeat(
        AutonomousTestActionResult actionResult,
        AutonomousTestSessionState sessionState) =>
        actionResult is
            AutonomousTestActionResult.Retryable or
            AutonomousTestActionResult.WaitingForFreshPrompt or
            AutonomousTestActionResult.StatusRefreshSent or
            AutonomousTestActionResult.StatusRefreshPending ||
        sessionState.PendingMovementTarget is not null ||
        sessionState.PendingShipStatusRefreshSentAt is not null ||
        sessionState.PendingPortTrade is not null ||
        sessionState.PendingScannerVerification is not null ||
        sessionState.StarDockShopperStage != StarDockShopperStage.Inactive ||
        sessionState.WorldTradeModeStarted;

    private static bool IsStopInSectorPromptEligible(GameSituationReport situation) =>
        situation.Presence == GamePresenceState.Connected &&
        situation.Authentication == GameAuthenticationState.Authenticated &&
        string.Equals(situation.CurrentPrompt, "StopInSector", StringComparison.OrdinalIgnoreCase) &&
        situation.CurrentPromptObservedAt is { } promptAt &&
        promptAt <= DateTimeOffset.UtcNow &&
        DateTimeOffset.UtcNow - promptAt <= MaximumCommandPromptAge;

    private static bool IsAutopilotConfirmationPromptEligible(GameSituationReport situation) =>
        situation.Presence == GamePresenceState.Connected &&
        situation.Authentication == GameAuthenticationState.Authenticated &&
        string.Equals(situation.CurrentPrompt, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) &&
        situation.CurrentPromptObservedAt is { } promptAt &&
        promptAt <= DateTimeOffset.UtcNow &&
        DateTimeOffset.UtcNow - promptAt <= MaximumCommandPromptAge;

    private bool HasRemainingActionBudget(int promptsHandled) =>
        maximumActionsPerSession == UnlimitedActionsPerSession ||
        promptsHandled < maximumActionsPerSession;

    /// <summary>Movement eligibility apart from snapshot age: the caller revalidates freshness before moving.</summary>
    public static bool IsMovementSituationPlausible(GameSituationReport situation) =>
        situation.Presence == GamePresenceState.Connected &&
        situation.Authentication == GameAuthenticationState.Authenticated &&
        string.Equals(situation.CurrentPrompt, "Command", StringComparison.OrdinalIgnoreCase) &&
        situation.Synchronization is GameSynchronizationState.Healthy or GameSynchronizationState.Stale &&
        situation.Snapshot is { } snapshot &&
        GameSnapshotValidation.IsValid(snapshot) &&
        snapshot.CurrentSector is > 0 &&
        snapshot.Turns is > 0 &&
        snapshot.ObservedAt <= DateTimeOffset.UtcNow;

    private static bool IsMovementSituationEligible(GameSituationReport situation) =>
        IsCommandPromptEligible(situation) &&
        situation.Synchronization == GameSynchronizationState.Healthy &&
        situation.Snapshot is { } snapshot &&
        GameSnapshotValidation.IsValid(snapshot) &&
        snapshot.CurrentSector is > 0 &&
        snapshot.Turns is > 0 &&
        snapshot.ObservedAt <= DateTimeOffset.UtcNow &&
        DateTimeOffset.UtcNow - snapshot.ObservedAt <= MaximumSnapshotAge;

    /// <summary>
    /// Credits needed to head for the scanner now: with holds already full of Dock Shopper Fuel Ore, the scanner bar;
    /// otherwise the bar plus the ore still to be bought.
    /// </summary>
    private static long GetScannerGoCredits(GameSnapshot? snapshot, ScannerPurchaseTarget? scannerTarget) =>
        snapshot is { HoldsTotal: > 0 } fullOreSnapshot && fullOreSnapshot.FuelOre == fullOreSnapshot.HoldsTotal
            ? AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(scannerTarget)
            : AutonomousTradePolicy.GetScannerFundingCredits(scannerTarget, snapshot?.HoldsTotal);

    private static bool NeedsFuelOreForDockShopper(
        GameSnapshot? snapshot,
        int? starDockSector,
        ScannerPurchaseTarget? scannerTarget) =>
        starDockSector is > 0 &&
        scannerTarget is not null &&
        snapshot is
        {
            SynchronizedCredits: { } synchronizedCredits,
            HoldsTotal: > 0
        } fuelNeedSnapshot &&
        synchronizedCredits >=
            AutonomousTradePolicy.GetScannerFundingCredits(scannerTarget, fuelNeedSnapshot.HoldsTotal) &&
        fuelNeedSnapshot.FuelOre != fuelNeedSnapshot.HoldsTotal;

    private static ScannerPurchaseTarget? GetScannerPurchaseTarget(GameSnapshot? snapshot)
    {
        if (snapshot?.HoloScannerInstalled is true)
        {
            return null;
        }

        if (snapshot?.DensityScannerInstalled is false)
        {
            return ScannerPurchaseTarget.Density;
        }

        if (snapshot is not null &&
            IsHoloScannerPurchaseReady(snapshot))
        {
            return ScannerPurchaseTarget.Holo;
        }

        return null;
    }

    // A Holo bought for the starting Merchant Cruiser is mostly lost at the Colonial Transport trade-in (it is
    // valued at 2,500 of its 25,000), so the starter ship saves for the new ship first.
    private static bool IsHoloScannerPurchaseReady(GameSnapshot snapshot) =>
        snapshot.Ship?.ShipType.Contains(StarterShipType, StringComparison.OrdinalIgnoreCase) != true &&
        snapshot.Ship?.ShipType.Contains("Peregrine Courier", StringComparison.OrdinalIgnoreCase) != true &&
        snapshot.DensityScannerInstalled is true &&
        snapshot.HoloScannerInstalled is false &&
        snapshot.SynchronizedCredits is >= AutonomousTradePolicy.MinimumHoloScannerUpgradeCredits;

    private static bool AreScannerStatusesKnown(GameSnapshot snapshot) =>
        snapshot.HoloScannerInstalled is not null &&
        snapshot.DensityScannerInstalled is not null;

    private static bool IsScannerTargetAbsent(
        GameSnapshot snapshot,
        ScannerPurchaseTarget? target) =>
        target switch
        {
            ScannerPurchaseTarget.Density =>
                snapshot.DensityScannerInstalled is false &&
                snapshot.HoloScannerInstalled is not true,
            ScannerPurchaseTarget.Holo =>
                snapshot.DensityScannerInstalled is true &&
                snapshot.HoloScannerInstalled is false,
            _ => false
        };

    /// <summary>
    /// The prompt line as shown: MTC classifies the surface ("Password") and passes the line in "promptText" metadata
    /// (observed 2026-11-26: the classified surface alone made both login echo guards blind).
    /// </summary>
    private static string? RawPromptText(ProxyGameEvent gameEvent) =>
        gameEvent.Metadata is { } metadata && metadata.TryGetValue("promptText", out string? text) && !string.IsNullOrEmpty(text)
            ? text
            : gameEvent.PromptSurface;

    private DateTimeOffset _retowBlockedUntil;
    private static readonly Regex ShipScanRow = new(@"^\s*\d+\s+(?<sector>\d+)\s+(?<rest>.+)$", RegexOptions.Compiled);

    /// <summary>
    /// The sector of an owned ship in a transporter "Available Ship Scan" ("   5  1617 Galileo   Corp  55T  3T  12
    /// Enterprise StarShip"), matched by name and type (names repeat: a HoloShip and an Enterprise were both "Galileo").
    /// </summary>
    public static int? FindOwnedShipSector(IEnumerable<string> scanLines, string? shipName, string? shipType)
    {
        foreach (string line in scanLines)
        {
            Match row = ShipScanRow.Match(line);
            if (!row.Success)
            {
                continue;
            }
            string rest = row.Groups["rest"].Value;
            if ((string.IsNullOrEmpty(shipName) || rest.Contains(shipName, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrEmpty(shipType) || rest.Contains(shipType, StringComparison.OrdinalIgnoreCase)) &&
                int.TryParse(row.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector))
            {
                return sector;
            }
        }
        return null;
    }

    /// <summary>True for a password prompt line that already shows the masked typed password ("Password? ****").</summary>
    public static bool IsMaskedPasswordEcho(string? rawPrompt)
    {
        if (string.IsNullOrEmpty(rawPrompt))
        {
            return false;
        }
        int question = rawPrompt.LastIndexOf('?');
        return question >= 0 && rawPrompt[(question + 1)..].Trim() is { Length: > 0 } typed && typed.All(character => character == '*');
    }

    /// <summary>
    /// True when the BBS name prompt's echo ("Please enter your name (ENTER for none): XSolis...") holds typed text
    /// that is not the saved login name or a prefix of it while it is being typed.
    /// </summary>
    public static bool IsCorruptedLoginNameEcho(string? rawPrompt, string loginName)
    {
        if (string.IsNullOrEmpty(rawPrompt) || string.IsNullOrEmpty(loginName))
        {
            return false;
        }
        int colon = rawPrompt.LastIndexOf(':');
        if (colon < 0)
        {
            return false;
        }
        string typed = rawPrompt[(colon + 1)..].Trim();
        return typed.Length > 0 && !loginName.StartsWith(typed, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEscapePodOrSingleHoldShip(GameSnapshot? snapshot) =>
        snapshot?.HoldsTotal is <= 1 ||
        snapshot?.Ship?.ShipType.Contains("escape pod", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsScannerInstalled(
        GameSnapshot snapshot,
        ScannerPurchaseTarget target) =>
        target switch
        {
            ScannerPurchaseTarget.Density => snapshot.DensityScannerInstalled is true,
            ScannerPurchaseTarget.Holo => snapshot.HoloScannerInstalled is true,
            _ => false
        };

    /// <summary>
    /// Adjacent sectors worth exploring: known hazards and (when there is a choice) the sector just left are excluded,
    /// and only the best-ranked group is returned — never-visited and unexplored sectors first.
    /// </summary>
    public static IReadOnlyList<int> SelectExplorationCandidates(
        IReadOnlyList<int> freshAdjacentSectors,
        IReadOnlyList<AdjacentSectorKnowledge> sectorKnowledge,
        int? previousSector,
        IReadOnlySet<int> visitedSectors)
    {
        int[] candidates = freshAdjacentSectors
            .Where(sector => sector > 0 && sector != KnownHighRiskSector)
            .Distinct()
            .ToArray();
        if (candidates.Length > 1 && previousSector is { } previous)
        {
            int[] forward = candidates.Where(sector => sector != previous).ToArray();
            if (forward.Length > 0)
            {
                candidates = forward;
            }
        }
        if (candidates.Length == 0)
        {
            return [];
        }

        int Rank(int sector) =>
            visitedSectors.Contains(sector) ? 2
            : sectorKnowledge.Any(item => item.SectorId == sector && item.Exploration == ExplorationStatus.Explored) ? 1
            : 0;
        int best = candidates.Min(Rank);
        return candidates.Where(sector => Rank(sector) == best).Order().ToArray();
    }

    public static bool IsOscillating(IReadOnlyList<int> recentMoveTargets)
    {
        if (recentMoveTargets.Count < 6)
        {
            return false;
        }

        int a = recentMoveTargets[^1];
        int b = recentMoveTargets[^2];
        if (a == b)
        {
            return false;
        }

        for (int index = 1; index <= 6; index++)
        {
            if (recentMoveTargets[^index] != (index % 2 == 1 ? a : b))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>One course plot per origin/target per 10 minutes; a plot that found no route is not retried sooner.</summary>
    private static bool ShouldPlotCourse(AutonomousTestSessionState sessionState, int origin, int target) =>
        !sessionState.CoursePlotAttempts.TryGetValue((origin, target), out DateTimeOffset plottedAt) ||
        DateTimeOffset.UtcNow - plottedAt >= TimeSpan.FromMinutes(10);

    private static bool IsScannerlessDestinationAllowed(
        int targetSector,
        int? starDockSector,
        IReadOnlyList<AdjacentSectorKnowledge> sectorKnowledge) =>
        targetSector != KnownHighRiskSector &&
        (targetSector is >= 1 and <= 10 ||
         targetSector == starDockSector ||
         sectorKnowledge.Any(knowledge =>
             knowledge.SectorId == targetSector &&
             knowledge.Exploration == ExplorationStatus.Explored));

    private static string GetScannerDisplayName(ScannerPurchaseTarget target) =>
        target == ScannerPurchaseTarget.Density ? "Density Scanner" : "Holo Scanner";

    private static bool IsExpectedScannerSelectionResponse(
        GameScriptInputPrompt prompt,
        ScannerPurchaseTarget? target,
        string response)
    {
        if (!prompt.Text.Contains("scanner type", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? expectedResponse = GetScannerSelectionResponse(prompt, target);
        return expectedResponse is not null &&
            response.Equals(expectedResponse, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetScannerSelectionResponse(
        GameScriptInputPrompt prompt,
        ScannerPurchaseTarget? target)
    {
        if (!Path.GetFileName(prompt.ScriptName).Equals(
                "ls-dock-shopper-v33.ts",
                StringComparison.OrdinalIgnoreCase) ||
            !prompt.Text.Contains("scanner type", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return target switch
        {
            ScannerPurchaseTarget.Density => "D",
            ScannerPurchaseTarget.Holo => "Y",
            _ => null
        };
    }

    private static string? GetDockShopperAutomaticResponse(
        GameScriptInputPrompt prompt,
        ScannerPurchaseTarget? target)
    {
        if (!Path.GetFileName(prompt.ScriptName).Equals(
                "ls-dock-shopper-v33.ts",
                StringComparison.OrdinalIgnoreCase) ||
            target is null)
        {
            return null;
        }

        if (prompt.Text.Contains(
                "Item Costs Need To Be Updated",
                StringComparison.OrdinalIgnoreCase))
        {
            return "Y";
        }

        string? scannerSelectionResponse = GetScannerSelectionResponse(prompt, target);
        if (scannerSelectionResponse is not null)
        {
            return scannerSelectionResponse;
        }

        string? scannerMenuLine = prompt.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.Contains(
                "Long Range Scanners",
                StringComparison.OrdinalIgnoreCase));
        if (scannerMenuLine is null)
        {
            return null;
        }

        bool targetAlreadySelected = target switch
        {
            ScannerPurchaseTarget.Density =>
                scannerMenuLine.Contains("Density", StringComparison.OrdinalIgnoreCase),
            ScannerPurchaseTarget.Holo =>
                scannerMenuLine.Contains("Yes", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
        if (!targetAlreadySelected)
        {
            return "R";
        }

        return IsDisplayedScannerPriceAffordable(prompt.Text, scannerMenuLine)
            ? "X"
            : null;
    }

    private static bool IsDisplayedScannerPriceAffordable(
        string promptText,
        string scannerMenuLine)
    {
        int cashLabelIndex = promptText.IndexOf(
            "Cash On Hand",
            StringComparison.OrdinalIgnoreCase);
        return cashLabelIndex >= 0 &&
            TryParseDisplayedAmount(scannerMenuLine, 0, out int scannerPrice) &&
            TryParseDisplayedAmount(promptText, cashLabelIndex, out int cashOnHand) &&
            scannerPrice > 0 &&
            cashOnHand >= scannerPrice;
    }

    private static bool TryParseDisplayedAmount(
        string text,
        int startIndex,
        out int amount)
    {
        amount = 0;
        int currencyIndex = text.IndexOf('$', startIndex);
        if (currencyIndex < 0)
        {
            return false;
        }

        int valueStart = currencyIndex + 1;
        int valueEnd = valueStart;
        while (valueEnd < text.Length &&
               (char.IsAsciiDigit(text[valueEnd]) || text[valueEnd] == ','))
        {
            valueEnd++;
        }
        if (valueEnd == valueStart)
        {
            return false;
        }

        string normalizedAmount = text[valueStart..valueEnd]
            .Replace(",", string.Empty, StringComparison.Ordinal);
        return int.TryParse(normalizedAmount, out amount);
    }

    private static bool NeedsShipStatusRefresh(GameSituationReport situation) =>
        situation.Synchronization != GameSynchronizationState.Healthy ||
        situation.Snapshot is not { } snapshot ||
        !GameSnapshotValidation.IsValid(snapshot) ||
        snapshot.ObservedAt > DateTimeOffset.UtcNow ||
        DateTimeOffset.UtcNow - snapshot.ObservedAt > MaximumSnapshotAge;

    private static bool ObjectiveTargetsStarDock(AutonomousActionObjective objective) =>
        objective.Goal.Contains("StarDock", StringComparison.OrdinalIgnoreCase) ||
        objective.Rationale.Contains("StarDock", StringComparison.OrdinalIgnoreCase);

    private enum AutonomousTestActionResult
    {
        Handled,
        PromptIgnored,
        Retryable,
        ScriptModeRunning,
        StatusRefreshSent,
        StatusRefreshPending,
        WaitingForFreshPrompt
    }

    private enum FedSpaceFastStartPhase
    {
        NotStarted,
        Sweeping,
        RefreshingCim,
        TradingPairs,
        Complete,
        Skipped
    }

    private sealed record PendingPortTrade(
        int Sector,
        AutonomousPortTradeOpportunity Opportunity,
        GameSnapshot StartingSnapshot,
        DateTimeOffset SentAt);

    private sealed record PortTradeAttempt(
        int Sector,
        AutonomousPortTradeOpportunity Opportunity,
        GameSnapshot StartingSnapshot,
        DateTimeOffset StartedAt);

    private sealed record PendingScannerVerification(
        GameSnapshot StartingSnapshot,
        int Sector,
        ScannerPurchaseTarget Target,
        DateTimeOffset SentAt);

    private sealed record PendingStarDockShopper(
        GameSnapshot StartingSnapshot,
        int Sector,
        ScannerPurchaseTarget Target,
        DateTimeOffset StartedAt);

    private sealed record PendingRefurbVerification(
        GameSnapshot StartingSnapshot,
        AutonomousRefurbUpgrade Upgrade,
        DateTimeOffset SentAt);

    private sealed record PendingMoveDecision(
        AutonomousTestActionDecision Decision,
        TrajectoryDecisionSource Source,
        int OriginSector,
        bool Exploration,
        DateTimeOffset DecidedAt);

    private sealed class AutonomousTestSessionState
    {
        public int? PendingMovementTarget { get; set; }
        public int? PendingMovementOrigin { get; set; }
        public DateTimeOffset? PendingMovementSentAt { get; set; }
        public DateTimeOffset? PendingShipStatusRefreshSentAt { get; set; }
        public bool MovementDisabled { get; set; }
        public DateTimeOffset? MovementDisabledAt { get; set; }
        public int? PreviousSector { get; set; }
        public HashSet<int> DisplayedSectors { get; } = [];
        public HashSet<int> PortTradeAttemptedSectors { get; } = [];
        public PortTradeAttempt? ActivePortTradeAttempt { get; set; }
        public PendingPortTrade? PendingPortTrade { get; set; }
        public PendingScannerVerification? PendingScannerVerification { get; set; }
        public PendingStarDockShopper? PendingStarDockShopper { get; set; }
        public AutonomousActionObjective? ActiveScriptObjective { get; set; }
        public PendingRefurbVerification? PendingRefurbVerification { get; set; }
        public StarDockShopperStage StarDockShopperStage { get; set; }
        public AutonomousRefurbMenuStage RefurbMenuStage { get; set; }
        public AutonomousRefurbQuote? RefurbQuote { get; set; }
        public int? RefurbAttemptedSector { get; set; }
        public HashSet<AutonomousRefurbUpgrade> RefurbUpgradesAttemptedAtCurrentSector { get; } = [];
        public int? PendingTradePartnerSector { get; set; }
        public int? PlannedTradeSellerSector { get; set; }
        public DateTimeOffset? LastPortCimRefreshAttemptAt { get; set; }
        public string? LastPortCimRefreshError { get; set; }
        public DateTimeOffset? LastStarDockDiscoverySentAt { get; set; }
        public DateTimeOffset? LastHandledStopPromptAt { get; set; }
        public DateTimeOffset? LastHandledAutopilotPromptAt { get; set; }
        public DateTimeOffset? LastEvaluatedScriptPromptAt { get; set; }
        public int? LastWorldTradeAttemptSector { get; set; }
        public int? LastStarDockShopperAttemptSector { get; set; }
        public int? LastStarDockFighterDeploymentAttemptSector { get; set; }
        public DateTimeOffset? LastHoloScannerStatusRefreshSentAt { get; set; }
        public DateTimeOffset? PendingHoloScannerStatusRefreshSentAt { get; set; }
        public bool WorldTradeModeStarted { get; set; }
        public bool StarDockShopperRunningObserved { get; set; }
        public FedSpaceFastStartPhase FedSpaceFastStartPhase { get; set; }
        public bool FedSpaceFastStartSkipped { get; set; }
        public HashSet<int> FedSpaceVisitedSectors { get; } = [];
        public HashSet<int> VisitedSectors { get; } = [];
        public PendingMoveDecision? PendingMoveDecision { get; set; }
        public DateTimeOffset? LastFedSpaceCimRefreshAttemptAt { get; set; }
        public Dictionary<(int Origin, int Target), DateTimeOffset> CoursePlotAttempts { get; } = [];
        public int? ScannerlessStarDockRouteHop { get; set; }
        public int? ScannerlessFuelOreRouteHop { get; set; }
        /// <summary>Verified move destinations, oldest first; cleared by a verified trade.</summary>
        public List<int> RecentMoveTargets { get; } = [];
        public DateTimeOffset? ScriptPauseFirstSeenAt { get; set; }
        public DateTimeOffset? LastFighterEncounterAt { get; set; }
        public int StarDockShopperStartFailures { get; set; }
        /// <summary>Sectors the ship retreated from because of hostile (non-toll) fighters.</summary>
        public HashSet<int> HostileSectors { get; } = [];
        /// <summary>The multi-hop travel routine in progress; hops run without Pilot model calls.</summary>
        public ActiveTravelPlan? Travel { get; set; }
        /// <summary>Destinations whose travel was interrupted, with the time they become eligible again.</summary>
        public Dictionary<int, DateTimeOffset> TravelBlockedUntil { get; } = [];
        /// <summary>The automatic refurb trip runs once per session so the ship does not bounce back to the port.</summary>
        public bool AutomaticRefurbTravelStarted { get; set; }
        /// <summary>The refurb port where the deterministic upgrade routine is running, if any.</summary>
        public DateTimeOffset? LastTradePlanPilotReviewAt { get; set; }
        public int? RefurbRoutineSector { get; set; }
        public DateTimeOffset? RefurbRoutineCompletedAt { get; set; }
        /// <summary>The upgrade being purchased while the Refurb menu is open, for failure recovery.</summary>
        public AutonomousRefurbUpgrade? RefurbUpgradeInFlight { get; set; }
        /// <summary>Failed Refurb steps at the current sector, keyed by upgrade name or "Open" for the menu itself.</summary>
        public Dictionary<string, int> RefurbFailureCounts { get; } = [];

        public void ClearPendingMovement()
        {
            PendingMovementTarget = null;
            PendingMovementOrigin = null;
            PendingMovementSentAt = null;
        }

        public void Reset()
        {
            ClearPendingMovement();
            PendingShipStatusRefreshSentAt = null;
            MovementDisabled = false;
            PreviousSector = null;
            DisplayedSectors.Clear();
            PortTradeAttemptedSectors.Clear();
            ActivePortTradeAttempt = null;
            PendingPortTrade = null;
            PendingScannerVerification = null;
            PendingStarDockShopper = null;
            ActiveScriptObjective = null;
            PendingRefurbVerification = null;
            StarDockShopperStage = StarDockShopperStage.Inactive;
            RefurbMenuStage = AutonomousRefurbMenuStage.Inactive;
            RefurbQuote = null;
            RefurbAttemptedSector = null;
            RefurbUpgradesAttemptedAtCurrentSector.Clear();
            PendingTradePartnerSector = null;
            PlannedTradeSellerSector = null;
            LastPortCimRefreshAttemptAt = null;
            LastPortCimRefreshError = null;
            LastStarDockDiscoverySentAt = null;
            LastHandledStopPromptAt = null;
            LastHandledAutopilotPromptAt = null;
            LastEvaluatedScriptPromptAt = null;
            LastWorldTradeAttemptSector = null;
            LastStarDockShopperAttemptSector = null;
            LastStarDockFighterDeploymentAttemptSector = null;
            LastHoloScannerStatusRefreshSentAt = null;
            PendingHoloScannerStatusRefreshSentAt = null;
            WorldTradeModeStarted = false;
            StarDockShopperRunningObserved = false;
            FedSpaceFastStartPhase = FedSpaceFastStartPhase.NotStarted;
            FedSpaceFastStartSkipped = false;
            CoursePlotAttempts.Clear();
            ScannerlessStarDockRouteHop = null;
            ScannerlessFuelOreRouteHop = null;
            RecentMoveTargets.Clear();
            ScriptPauseFirstSeenAt = null;
            LastFighterEncounterAt = null;
            HostileSectors.Clear();
            FedSpaceVisitedSectors.Clear();
            VisitedSectors.Clear();
            PendingMoveDecision = null;
            LastFedSpaceCimRefreshAttemptAt = null;
            Travel = null;
            TravelBlockedUntil.Clear();
            AutomaticRefurbTravelStarted = false;
            RefurbRoutineSector = null;
            LastTradePlanPilotReviewAt = null;
            RefurbRoutineCompletedAt = null;
            RefurbUpgradeInFlight = null;
            RefurbFailureCounts.Clear();
        }
    }

    private sealed class ActiveTravelPlan(
        AutonomousTravelDestination destination,
        string reason,
        DateTimeOffset startedAt)
    {
        public AutonomousTravelDestination Destination { get; } = destination;
        public string Reason { get; } = reason;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public int HopsSent { get; set; }
        public int WaitingCycles { get; set; }
    }
}
