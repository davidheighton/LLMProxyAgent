using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Phase 2 (user, 2026-12-01): the CEO strategist. About every 45 minutes the CEO (or a solo player) hands the larger
/// model a compact digest of the corp and gets back a priority, three knobs, lessons and a corp message. The call runs in
/// the background so the CEO's own cycle never waits on it; the answer is clamped, posted on the corp bus (so every
/// member and every restart applies it) and journaled.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private Task<CorpStrategyDirectives>? _strategyTask;
    private DateTimeOffset _nextStrategyAt = DateTimeOffset.UtcNow + CorpStrategist.FirstCallDelay;
    /// <summary>
    /// The digest's events, none older than three hours: corp-a's strategist planned at 21:31 around "farms are full (recent event)" of 17:44
    /// (2026-12-26). They carried a time and no date, so the evening before ("20:47") was listed
    /// among the same morning's (corp-b, 2026-12-26 15:13).
    /// </summary>
    public static IReadOnlyList<string> EventsOfTheLastHours(IEnumerable<string> events, DateTimeOffset now)
    {
        string oldest = $"{now.UtcDateTime.AddHours(-3):yyyy-MM-dd HH:mm}";
        // A refused deposit is no news once one has gone through: corp-c's strategist still found the corp "struggling with treasury deposits"
        // half an hour after 6,032,977 were banked (2026-12-27 18:52).
        string? banked = events.LastOrDefault(line => line.Contains("Banked ", StringComparison.Ordinal) ||
            line.Contains(" and deposited ", StringComparison.Ordinal));
        events = events.Where(line => banked is null || !line.Contains("Did not deposit", StringComparison.Ordinal) ||
            string.CompareOrdinal(line, 0, banked, 0, 16) > 0).ToArray();
        // The same news once, at its last time: corp-c's list was six times the same refused deposit (2026-12-27 12:39).
        return events.Where(line => string.CompareOrdinal(line, oldest) >= 0)
            .Reverse().DistinctBy(line => line.Length > 16 ? line[16..] : line).Reverse().ToArray();
    }

    private long? _treasuryAtLastStrategy;

    /// <summary>The settings in force: the strategist's last answer, else today's hand-tuned values.</summary>
    private CorpStrategySettings Strategy => SettingsInForce(
        _team.Strategy,
        corpPlay: !string.IsNullOrWhiteSpace(teamId),
        _corpPostsReplayed,
        CorpStrategist.Defaults(CorpStrike.SoloHuntBudgetShare, TreasuryRebuildReserve));

    private bool _corpPostsReplayed;

    /// <summary>
    /// In corp play, until the startup replay of the corp bus has applied the CEO's last strategy, the treasury reserve is
    /// the maximum: nothing is drawn on a default the strategist may have raised (observed 2026-12-01 16:28: five seconds
    /// after a restart the Soyuz drew 9,655,010 and left the 2M default, not the strategist's 8M reserve).
    /// </summary>
    public static CorpStrategySettings SettingsInForce(CorpStrategySettings? strategy, bool corpPlay, bool replayed, CorpStrategySettings defaults) =>
        strategy ?? (corpPlay && !replayed ? defaults with { TreasuryReserve = CorpStrategist.MaximumTreasuryReserve } : defaults);

    /// <summary>Bus posts worth the strategist's attention, kept as a short recent-events list.</summary>
    private static readonly HashSet<string> StrategyEventKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "treasury", "strike", "strike-cancel", "strike-softened", "ship-odds", "villain", "alien-gone", "distress", "distress-failed", "prize", "prize-done",
        "swap-done", "upgrade", "yard", "colonize-full", "soyuz", "escort-done"
    };

    private readonly StrategyTriggers _strategyTriggers = new();
    // As if the last call had been a while ago, but never before the corp has settled after a start.
    private DateTimeOffset _lastStrategyAt = DateTimeOffset.UtcNow + CorpStrategist.FirstCallDelay - StrategyTriggers.Spacing;

    /// <summary>An alien or a rival at a mate's ship or at the home sector, minutes old.</summary>
    private void NoteAttacks()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if ((_team.HomeSector ?? _home?.HomeSector) is { } home && _team.Threats.TryGetValue(home, out var threat) &&
            threat.Fighters > 0 && now - threat.At < TimeSpan.FromMinutes(10))
        {
            _strategyTriggers.Note($"home {home}", $"An enemy with {threat.Fighters.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} fighters is in the home sector.", now);
        }
    }

    private void RecordStrategyEvent(AgentTeamMessage message)
    {
        if (message.Kind.Equals("distress", StringComparison.OrdinalIgnoreCase) && DateTimeOffset.UtcNow - message.SentAt < TimeSpan.FromMinutes(10))
        {
            _strategyTriggers.Note($"distress {message.FromAgentId}", $"{_team.TraderNames.GetValueOrDefault(message.FromAgentId) ?? message.FromAgentId} is under attack and called for help.",
                DateTimeOffset.UtcNow);
        }
        if (!StrategyEventKinds.Contains(message.Kind))
        {
            return;
        }
        string body = CorpStrategist.EventText(message.Kind, CorpStrategist.Plain(message.Body));
        _team.RecentEvents.Add($"{message.SentAt.UtcDateTime:yyyy-MM-dd HH:mm} {message.FromAgentId[^2..]} {message.Kind}: {(body.Length <= 160 ? body : body[..160])}");
        if (_team.RecentEvents.Count > 15)
        {
            _team.RecentEvents.RemoveAt(0);
        }
    }

    private async Task RunStrategistAsync(string currentAgentId, GameSituationReport situation, CancellationToken cancellationToken)
    {
        if (corpStrategyProvider is null || string.IsNullOrWhiteSpace(strategicModelName))
        {
            return;
        }
        bool solo = string.IsNullOrWhiteSpace(teamId);
        if (!solo && (!IsCorpCeo(currentAgentId) || !_team.CaughtUp))
        {
            return;
        }
        if (_strategyTask is { IsCompleted: true } finished)
        {
            _strategyTask = null;
            await ApplyStrategyAsync(currentAgentId, finished, solo, cancellationToken).ConfigureAwait(false);
            return;
        }
        NoteAttacks();
        if (_strategyTask is not null)
        {
            return;
        }
        string? treasuryMoved = StrategyTriggers.TreasuryMoved(_treasuryAtLastStrategy, _lastTreasuryBalance);
        string? wokenBy = DateTimeOffset.UtcNow >= _nextStrategyAt
            ? _strategyTriggers.Drain(treasuryMoved)
            : _strategyTriggers.Take(treasuryMoved, _lastStrategyAt, DateTimeOffset.UtcNow);
        if (wokenBy is null && DateTimeOffset.UtcNow < _nextStrategyAt)
        {
            return;
        }
        _lastStrategyAt = DateTimeOffset.UtcNow;
        _nextStrategyAt = DateTimeOffset.UtcNow + CorpStrategist.Interval;
        CorpStrategyDigest digest = await BuildStrategyDigestAsync(currentAgentId, situation, solo, cancellationToken).ConfigureAwait(false) with { WokenBy = wokenBy };
        _treasuryAtLastStrategy = _lastTreasuryBalance;
        var model = StrategistModel(strategicModelName);
        ICorpStrategyProvider provider = corpStrategyProvider;
        _strategyTask = Task.Run(() => provider.AdviseAsync(model, digest, CancellationToken.None), CancellationToken.None);
        statusStore?.SetActivity(currentAgentId, wokenBy is null
            ? "CEO strategist: reviewing the corp in the background"
            : $"CEO strategist: reviewing the corp in the background, for: {wokenBy}", situation);
    }

    private async Task<CorpStrategyDigest> BuildStrategyDigestAsync(
        string currentAgentId, GameSituationReport situation, bool solo, CancellationToken cancellationToken)
    {
        GameSnapshot? own = situation.Snapshot;
        if (!solo)
        {
            ReportReflexPatterns(currentAgentId);
        }
        var statuses = new Dictionary<string, AgentTeamStatus>(StringComparer.OrdinalIgnoreCase);
        if (!solo && teamStore is not null && !string.IsNullOrWhiteSpace(teamId))
        {
            foreach (AgentTeamStatus status in await teamStore.GetRecentTeamMembersAsync(
                         teamId, currentAgentId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false))
            {
                statuses[status.AgentId] = status;
            }
        }
        IEnumerable<string> ids = solo
            ? [currentAgentId]
            : _team.Roles.Keys.Concat(_team.ShipTypes.Keys).Append(currentAgentId).Distinct(StringComparer.OrdinalIgnoreCase);
        CorpStrategyMember[] members = ids
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .Select(id =>
            {
                bool self = string.Equals(id, currentAgentId, StringComparison.OrdinalIgnoreCase);
                string? role = solo ? null : _team.Roles.GetValueOrDefault(id);
                IReadOnlySet<CorpDuty> duties = self ? MyDuties : _team.Duties.GetValueOrDefault(id) ?? CorpDuties.DefaultBundle(role);
                statuses.TryGetValue(id, out AgentTeamStatus? status);
                return new CorpStrategyMember(
                    id,
                    self ? _team.OwnTraderName : _team.TraderNames.GetValueOrDefault(id),
                    role,
                    CorpDuties.Format(duties),
                    HullName(self ? own?.Ship?.ShipType : _team.ShipTypes.GetValueOrDefault(id)) is { Length: > 0 } hullFlown ? hullFlown : null,
                    self ? own?.Ship?.Fighters : _team.ShipFighters.TryGetValue(id, out int fighters) ? fighters : null,
                    self ? own?.SynchronizedCredits : status?.Credits,
                    self ? own?.Experience : _team.Experience.TryGetValue(id, out long experience) ? experience : null,
                    self ? own?.CurrentSector : status?.CurrentSector,
                    status?.ActiveGoal,
                    self ? string.Join(" ", BuildShipFacts(id, own)) : OtherMemberFacts(id, self ? own?.Ship?.ShipType : _team.ShipTypes.GetValueOrDefault(id)));
            })
            .ToArray();
        CorpStrategyThreat[] threats = _team.Threats
            .Where(pair => DateTimeOffset.UtcNow - pair.Value.At < TimeSpan.FromHours(1))
            .Select(pair => CorpStrategist.Threat(pair.Key, pair.Value.Text, pair.Value.Fighters, pair.Value.At))
            .OrderByDescending(threat => threat.SeenAt)
            // One ship crossing the grid is one threat, where it was last seen, not eight.
            .DistinctBy(threat => threat.Description, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            // The CEO raised its hunt budget for "three nearby pirate threats" in an evil game (2026-12-30 00:26).
            .Select(threat => CorpPlaystyle.CorpEvil && !MayStrike(true, threat.Description)
                ? threat with { Description = threat.Description + " - a villain: a danger only, not prey for our evil pilots" }
                : threat)
            .ToArray();
        return new CorpStrategyDigest(
            DateTimeOffset.UtcNow,
            solo,
            _lastTreasuryBalance,
            _lastTreasuryBalance is { } now && _treasuryAtLastStrategy is { } before ? now - before : null,
            _team.HomeSector ?? _home?.HomeSector,
            members,
            threats,
            EventsOfTheLastHours(_team.RecentEvents, DateTimeOffset.UtcNow),
            CorpStrategist.DistinctLessons(_team.Lessons.Where(lesson => !(_transWarpOwned && CorpStrategist.AsksForADrive(lesson)) &&
                !(!HomeHasNoCitadelYet && CorpStrategist.SaysThereIsNoCitadel(lesson)) &&
                !CorpStrategist.QuotesFigures(lesson))).TakeLast(10).ToArray(),
            Strategy,
            CorpDuties.NotYetAvailable.Select(CorpDuties.Name).ToArray(),
            RecentSignals(situation.Snapshot?.SynchronizedCredits).Concat(ReflexSignals()).Concat(LedgerSignals()).Concat(ProposalSignals(currentAgentId)).ToArray(),
            _team.RivalPosture.ToString().ToLowerInvariant())
        {
            RequestingAgentId = currentAgentId,
            OtherCorporations = _team.OtherCorps.Keys.Select(corp => TruceWith(corp).Describe(DateTimeOffset.UtcNow)).ToArray(),
            Playstyle = CorpPlaystyle.Describe(CorpPlaystyle.CorpEvil,
                CorpPlaystyle.WithOwn(_corpAlignments, currentAgentId, situation.Snapshot?.Alignment), CorpPlaystyle.Mixed, currentAgentId),
            TreasuryNow = CorpStrategist.TreasuryNow(_lastTreasuryBalance, solo, _team.EarnerMode,
                (long)Tunable("earner.on_below"), (long)Tunable("earner.off_above")),
            HomePlanets = _homeCitadelPlanets.Select(planet => CorpStrategist.HomePlanet(planet.Name, planet.Level,
                _planetSurvey.TryGetValue(planet.Name, out var seen) ? seen.Report : null)).ToArray(),
            HomeNeeds = CorpStrategist.HomeNeeds(_homeGoodsAsked, AllHomeCitadelsBuild, _homeCitadelPlanets.Count > 0),
            CapturePilotNow = CorpStrategist.CapturePilotNow(solo ? null : CapturePilot, _team.EarnerMode),
            RoleOptions = CorpDirectives.RoleOptions(currentAgentId, CapturePilot,
                solo ? Array.Empty<string>() : _team.ShipTypes.Keys, _team.Roles, Strategy.Colonizing, CorpPlaystyle.CorpEvil)
        };
    }

    private readonly Dictionary<string, int> _refusalTally = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _refusalTallySince = DateTimeOffset.UtcNow;
    private int _watchdogStalls;

    private void ResetSignalsIfStale()
    {
        if (DateTimeOffset.UtcNow - _refusalTallySince <= TimeSpan.FromHours(1))
        {
            return;
        }
        _refusalTally.Clear();
        _watchdogStalls = 0;
        _refusalTallySince = DateTimeOffset.UtcNow;
    }

    /// <summary>Counts a TransWarp that did not arrive, by its reason (NoDrive, NotEnoughFuel, Refused, ...).</summary>
    private void TallyRefusal(string reason)
    {
        ResetSignalsIfStale();
        _refusalTally[reason] = _refusalTally.GetValueOrDefault(reason) + 1;
    }

    /// <summary>Counts a watchdog stall: a member whose Command cycles did not change for several cycles.</summary>
    private void TallyStall()
    {
        ResetSignalsIfStale();
        _watchdogStalls++;
    }

    private readonly Dictionary<TrajectoryDecisionSource, int> _decisionSourceTally = [];
    private int _decisionsTallied;

    /// <summary>
    /// Counts each decision by its source (P6, 2026-12-06: how often the pilot is asked against the rules) and logs the mix
    /// every 200 decisions, so the LLM's share of the work can be measured.
    /// </summary>
    private void TallyDecisionSource(string agentId, TrajectoryDecisionSource source)
    {
        _decisionSourceTally[source] = _decisionSourceTally.GetValueOrDefault(source) + 1;
        _decisionsTallied++;
        if (_decisionsTallied % 200 == 0)
        {
            string mix = string.Join(", ", _decisionSourceTally.OrderByDescending(pair => pair.Value)
                .Select(pair => $"{pair.Key} {pair.Value}"));
            logger.LogInformation("Decision sources for {AgentId} over {Count} decisions this run: {Mix}", agentId, _decisionsTallied, mix);
        }
    }

    /// <summary>Whether a refusal of the last hour still says something about the ship.</summary>
    public static bool RefusalStillHolds(string reason, bool driveFitted) =>
        // The ship refuels or walks by itself, whatever the strategist says: told of it, corp-d's kept raising "fit the drive first" for a ship
        // whose drive was fitted (2026-12-27 11:53, 12:38).
        !string.Equals(reason, nameof(TransWarpOutcome.NotEnoughFuel), StringComparison.OrdinalIgnoreCase) &&
        (!driveFitted || !string.Equals(reason, nameof(TransWarpOutcome.NoDrive), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The last hour's refusals by reason and stalls, in plain words for the strategist. They are counted by the CEO's own process, for its
    /// own ship: without saying so, corp-b's strategist blamed the capture pilot for them in every answer of 2026-12-26.
    /// </summary>
    private IReadOnlyList<string> RecentSignals(long? credits)
    {
        ResetSignalsIfStale();
        var lines = _refusalTally
            // A drive bought since answers it. Corp-d's strategist read "drive FITTED" beside "the ship has no TransWarp drive" and told the corp to
            // fix the drive first (2026-12-27 10:49).
            .Where(pair => RefusalStillHolds(pair.Key, _transWarpOwned))
            .OrderByDescending(pair => pair.Value)
            .Select(pair => $"The CEO's own ship: TransWarp refused {pair.Value} time(s) in the last hour: {pair.Key}{CorpStrategist.RefusalMeaning(pair.Key)}.")
            .ToList();
        if (_firstCitadelNeeds is { } citadelNeeds)
        {
            lines.Add(citadelNeeds);
        }
        else if (!HomeHasPlanet && _home is { HomeSector: > 0 })
        {
            lines.Add(NoHomePlanetNeeds(credits));
        }
        if (_watchdogStalls > 0)
        {
            lines.Add($"The CEO's own ship: {_watchdogStalls} stalled cycles (no change for several Command cycles) in the last hour. The code recovers from these by itself; no rule or setting causes or cures them.");
        }
        return lines;
    }

    /// <summary>
    /// The CEO's rival posture: the strategist's request passes the doctrine's guardrails (dwell time, war only from
    /// opportunistic and only with the treasury to pay for it), and a change goes on the bus for every member.
    /// </summary>
    private async Task ApplyRivalPostureAsync(string currentAgentId, string? requested, bool solo, CancellationToken cancellationToken)
    {
        RivalPosture before = _team.RivalPosture;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        RivalPosture chosen = RivalDoctrine.Choose(before, RivalDoctrine.Parse(requested), _team.RivalPostureChangedAt, now, _lastTreasuryBalance);
        if (chosen == before)
        {
            return;
        }
        _team.RivalPosture = chosen;
        _team.RivalPostureChangedAt = now;
        if (!solo)
        {
            await PostTeamAsync(currentAgentId, "posture", chosen.ToString().ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
        }
        await JournalStrategyAsync(currentAgentId,
            $"CEO rival posture: {before.ToString().ToLowerInvariant()} -> {chosen.ToString().ToLowerInvariant()} (treasury {_lastTreasuryBalance:N0}).",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyStrategyAsync(
        string currentAgentId, Task<CorpStrategyDirectives> finished, bool solo, CancellationToken cancellationToken)
    {
        if (finished.IsFaulted || finished.IsCanceled)
        {
            string why = finished.Exception?.GetBaseException().Message ?? "cancelled";
            logger.LogWarning("The CEO strategist failed for agent {AgentId}: {Reason}", currentAgentId, why);
            await JournalStrategyAsync(currentAgentId, $"CEO strategist failed: {why}", cancellationToken).ConfigureAwait(false);
            return;
        }
        IEnumerable<string> members = solo ? [currentAgentId] : _team.Roles.Keys.Append(currentAgentId);
        CorpStrategyDirectives advice = CorpStrategist.Sanitize(finished.Result, Strategy, members, string.IsNullOrWhiteSpace(teamId) || !HomeHasNoCitadelYet);
        var refused = new List<string>();
        advice = advice with { Settings = _strategistGuard.Steady(advice.Settings, Strategy, DateTimeOffset.UtcNow, refused) };
        if (!solo && CorpStrategist.CapturePriorityIsIdle(advice.Priority, CapturePilot, _lastTreasuryBalance))
        {
            refused.Add("priority capture: the corp has no capture pilot and gets its first one at 60M; economy instead");
            advice = advice with { Priority = "economy" };
        }
        if (CorpStrategist.OutfitPriorityIsIdle(advice.Priority, _transWarpOwned))
        {
            refused.Add("priority outfit: the CEO's ship has its TransWarp drive; economy instead");
            advice = advice with { Priority = "economy" };
        }
        RecordStrategistNote(currentAgentId, finished.Result);
        // Outfit priority (P4): the drive fit runs ahead of hunting in any case; holding the hunt budget at zero for the
        // hour keeps the treasury for the fit and lets the members reach StarDock.
        if (CorpStrategist.OutfitHoldsHunts(advice.Priority, _lastTreasuryBalance))
        {
            advice = advice with { Settings = advice.Settings with { HuntBudgetShare = 0 } };
        }
        _team.Strategy = advice.Settings;
        _team.StrategyPriority = advice.Priority;
        await ApplyRivalPostureAsync(currentAgentId, advice.RivalPosture, solo, cancellationToken).ConfigureAwait(false);
        // Only lessons the corp has not learned already (observed 2026-12-01 09:06: the second answer repeated both of the
        // first answer's lessons, and both were posted again).
        string[] newLessons = advice.Lessons
            .Where(lesson => !_team.Lessons.Any(known => CorpStrategist.SameLesson(known, lesson)))
            .Where(lesson => !CorpStrategist.MisstatesEarnerMode(lesson, _team.EarnerMode))
            .ToArray();
        foreach (string lesson in newLessons)
        {
            _team.AddLesson(lesson);
        }
        advice = advice with
        {
            Lessons = newLessons,
            CorpMessage = CorpStrategist.MisstatesEarnerMode(advice.CorpMessage, _team.EarnerMode) ? null : advice.CorpMessage
        };
        if (!solo)
        {
            await PostTeamAsync(currentAgentId, "strategy", CorpStrategist.Encode(advice.Settings, advice.Priority, advice.CorpMessage),
                cancellationToken).ConfigureAwait(false);
            foreach (string lesson in advice.Lessons)
            {
                await PostTeamAsync(currentAgentId, "lesson", lesson, cancellationToken).ConfigureAwait(false);
            }
        }
        // The strategist's role advice can switch earner mode: "earner" for the capture pilot, or "capturer" to end it.
        foreach (CorpRoleRecommendation recommendation in advice.RoleRecommendations)
        {
            bool aboutCapturePilot = string.Equals(recommendation.Member, CapturePilot, StringComparison.OrdinalIgnoreCase);
            if (!aboutCapturePilot)
            {
                continue;
            }
            if (recommendation.Role.Contains("earner", StringComparison.OrdinalIgnoreCase))
            {
                if (!EarnerAdviceAllowed(_lastTreasuryBalance))
                {
                    continue;
                }
                await SetEarnerModeAsync(currentAgentId, true, $"strategist advice: {recommendation.Why}", cancellationToken).ConfigureAwait(false);
            }
            else if (recommendation.Role.Contains("captur", StringComparison.OrdinalIgnoreCase))
            {
                await SetEarnerModeAsync(currentAgentId, false, $"strategist advice: {recommendation.Why}", cancellationToken).ConfigureAwait(false);
            }
        }
        int rules = await ApplyRuleAdjustmentsAsync(currentAgentId, advice.RuleAdjustments, solo, refused, cancellationToken).ConfigureAwait(false);
        int tunables = await ApplyTunableAdjustmentsAsync(currentAgentId, advice.TunableAdjustments, solo, refused, cancellationToken).ConfigureAwait(false);
        int directives = await ApplyMemberDirectivesAsync(currentAgentId, advice.RoleRecommendations, solo, cancellationToken).ConfigureAwait(false);
        if (refused.Count > 0)
        {
            await JournalStrategyAsync(currentAgentId, "CEO strategist, not applied: " + string.Join("; ", refused), cancellationToken).ConfigureAwait(false);
        }
        RecordBrainOutcome(finished.Result.InteractionId,
            $"Applied priority {advice.Priority}, hunt share {advice.Settings.HuntBudgetShare:P1}, " +
            $"treasury reserve {advice.Settings.TreasuryReserve:N0}, colonizing {(advice.Settings.Colonizing ? "on" : "held")}. " +
            $"Applied rules {rules}/{finished.Result.RuleAdjustments.Count}, tunables {tunables}/{finished.Result.TunableAdjustments.Count}, " +
            $"member directives {directives}/{finished.Result.RoleRecommendations.Count} (capture-pilot mode handled separately)." +
            (refused.Count > 0 ? " Not applied: " + string.Join("; ", refused) + "." : string.Empty));
        string recommendations = advice.RoleRecommendations.Count == 0
            ? string.Empty
            : " Role advice: " + string.Join("; ", advice.RoleRecommendations.Select(item => $"{item.Member} -> {item.Role} ({item.Why})"));
        await JournalStrategyAsync(currentAgentId,
            $"CEO strategy ({advice.Priority}): {advice.Assessment} Hunt budget {advice.Settings.HuntBudgetShare:P1} of the treasury, " +
            $"colonizing {(advice.Settings.Colonizing ? "on" : "held")}, treasury reserve {advice.Settings.TreasuryReserve:N0}." +
            (advice.Lessons.Count > 0 ? " Lessons: " + string.Join(" / ", advice.Lessons) : string.Empty) + recommendations,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the strategist's role and duty advice (CorpDirectives) and holds what passes for three hours; the next coordination
    /// pass (at once) applies it on top of the fleet plan. What is refused is journaled with the reason, so the strategist's
    /// next digest and the developers can see it.
    /// </summary>
    private async Task<int> ApplyMemberDirectivesAsync(
        string currentAgentId, IReadOnlyList<CorpRoleRecommendation> recommendations, bool solo, CancellationToken cancellationToken)
    {
        if (solo || recommendations.Count == 0 || !IsCorpCeo(currentAgentId))
        {
            return 0;
        }
        int applied = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var notes = new List<string>();
        foreach (CorpRoleRecommendation recommendation in recommendations)
        {
            (MemberDirective? directive, string? refusal) = CorpDirectives.Validate(
                recommendation, currentAgentId, CapturePilot, _team.ShipTypes.Keys, now, Strategy.Colonizing, _team.Roles);
            if (directive is null)
            {
                // Advice about the capture pilot's earning was acted on above, through earner mode.
                bool earnerAdvice = string.Equals(recommendation.Member, CapturePilot, StringComparison.OrdinalIgnoreCase) &&
                                    (recommendation.Role.Contains("earner", StringComparison.OrdinalIgnoreCase) ||
                                     recommendation.Role.Contains("captur", StringComparison.OrdinalIgnoreCase));
                if (!earnerAdvice)
                {
                    notes.Add($"not applied: {recommendation.Member} -> {recommendation.Role} ({refusal})");
                }
                continue;
            }
            _team.MemberDirectives[directive.Member] = directive;
            applied++;
            notes.Add($"{directive.Member}: {(directive.Role is null ? "role kept" : "role " + directive.Role)}" +
                      (directive.Add.Count > 0 ? $", add {string.Join('/', directive.Add)}" : string.Empty) +
                      (directive.Remove.Count > 0 ? $", remove {string.Join('/', directive.Remove)}" : string.Empty) +
                      $" for {CorpDirectives.Lasts.TotalHours:0} h ({directive.Why})");
            _nextCeoCoordinationAt = DateTimeOffset.MinValue;
        }
        if (notes.Count > 0)
        {
            await JournalStrategyAsync(currentAgentId, "CEO directives: " + string.Join("; ", notes), cancellationToken).ConfigureAwait(false);
        }
        return applied;
    }

    /// <summary>
    /// Applies the strategist's tunable moves (clamped into each tunable's range, three hours) and shares them on the corp bus
    /// ("tunables": "id=value;id=value|why") so every member reads the same values.
    /// </summary>
    private async Task<int> ApplyTunableAdjustmentsAsync(
        string currentAgentId, IReadOnlyList<CorpTunableAdjustment> adjustments, bool solo, List<string> refused, CancellationToken cancellationToken)
    {
        if (adjustments.Count == 0)
        {
            return 0;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var applied = new List<string>();
        IReadOnlyList<RuleStats> lastHour = _ruleLedger.Snapshot(now, LedgerWindow);
        foreach (CorpTunableAdjustment item in adjustments)
        {
            // The strategist's own two settings are not registry tunables; Sanitize has taken them over.
            if (PolicyRegistry.Tunable(item.Tunable) is not { } definition)
            {
                continue;
            }
            double inForce = _policy.Get(item.Tunable, now);
            double value = Math.Clamp(item.Value, definition.Minimum, definition.Maximum);
            string? why = string.IsNullOrWhiteSpace(item.Why) ? "no reason given" : StrategistGuard.TunableRequestIsIdle(item.Tunable, item.Value, inForce, _policy.IsChanged(item.Tunable, now), lastHour) ??
                (_strategistGuard.MayMove(item.Tunable, inForce, value, now) ? null : $"changed less than {StrategistGuard.Hold.TotalHours:0} h ago");
            if (why is not null)
            {
                refused.Add($"{item.Tunable} {item.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}: {why}");
                continue;
            }
            PolicyChangeResult result = _policy.Set(item.Tunable, item.Value, "strategist", item.Why, now + RuleAdjustmentLasts, now);
            if (result is PolicyChangeResult.Accepted or PolicyChangeResult.Clamped)
            {
                applied.Add($"{item.Tunable}={_policy.Get(item.Tunable, now).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }
        if (applied.Count == 0)
        {
            return 0;
        }
        string reasons = string.Join(" / ", adjustments.Select(item => item.Why).Where(why => why.Length > 0).Take(3));
        if (!solo)
        {
            await PostTeamAsync(currentAgentId, "tunables", $"{string.Join(';', applied)}|{reasons.Replace('|', '/')}", cancellationToken).ConfigureAwait(false);
        }
        await JournalStrategyAsync(currentAgentId, $"CEO tunables for {RuleAdjustmentLasts.TotalHours:0} h: {string.Join(", ", applied)}. {reasons}", cancellationToken)
            .ConfigureAwait(false);
        return applied.Count;
    }

    private static readonly TimeSpan RuleAdjustmentLasts = StrategistGuard.Hold;
    private readonly StrategistGuard _strategistGuard = new();

    /// <summary>
    /// Applies the strategist's rule levels here and shares them on the corp bus ("rule-levels": "rule=level;rule=level|reason"), so
    /// every member runs the same order. Each lasts three hours unless the strategist renews it; safety rules are refused.
    /// </summary>
    private async Task<int> ApplyRuleAdjustmentsAsync(
        string currentAgentId, IReadOnlyList<CorpRuleAdjustment> adjustments, bool solo, List<string> refused, CancellationToken cancellationToken)
    {
        if (adjustments.Count == 0)
        {
            return 0;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var applied = new List<string>();
        IReadOnlyList<RuleStats> lastHour = _ruleLedger.Snapshot(now, LedgerWindow);
        IReadOnlyDictionary<string, RuleLevel> levels = _policy.Levels(now);
        foreach (CorpRuleAdjustment item in adjustments)
        {
            if (!Enum.TryParse(item.Level, ignoreCase: true, out RuleLevel level))
            {
                continue;
            }
            // A request the policy would refuse must not count as a change of the rule's level.
            string? why = level == RuleLevel.Hold && PolicyRegistry.Rule(item.Rule) is { Holdable: false } ? "an upkeep rule cannot be held"
                : string.IsNullOrWhiteSpace(item.Why) ? "no reason given"
                : CorpStrategist.DriveRequestIsIdle(item.Rule, _transWarpOwned) ? "the CEO's ship has its drive"
                : StrategistGuard.MayNotBeLowered(item.Rule, level) ?? StrategistGuard.NeedsACapturePilot(item.Rule, level, CapturePilot) ??
                  StrategistGuard.RuleRequestIsIdle(item.Rule, level, lastHour) ??
                (_strategistGuard.MayMove("rule " + item.Rule, (int)levels.GetValueOrDefault(item.Rule, RuleLevel.Normal), (int)level, now)
                    ? null
                    : $"changed less than {StrategistGuard.Hold.TotalHours:0} h ago");
            if (why is not null)
            {
                refused.Add($"{item.Rule} {item.Level}: {why}");
                continue;
            }
            if (_policy.SetLevel(item.Rule, level, "strategist", item.Why, now + RuleAdjustmentLasts, now) == PolicyChangeResult.Accepted)
            {
                applied.Add($"{item.Rule}={level.ToString().ToLowerInvariant()}");
            }
        }
        if (applied.Count == 0)
        {
            return 0;
        }
        string reasons = string.Join(" / ", adjustments.Select(item => item.Why).Where(why => why.Length > 0).Take(3));
        if (!solo)
        {
            await PostTeamAsync(currentAgentId, "rule-levels", $"{string.Join(';', applied)}|{reasons.Replace('|', '/')}", cancellationToken).ConfigureAwait(false);
        }
        await JournalStrategyAsync(currentAgentId, $"CEO rule levels for {RuleAdjustmentLasts.TotalHours:0} h: {string.Join(", ", applied)}. {reasons}", cancellationToken)
            .ConfigureAwait(false);
        return applied.Count;
    }

    private async Task JournalStrategyAsync(string currentAgentId, string text, CancellationToken cancellationToken)
    {
        if (agentStore is null)
        {
            return;
        }
        await agentStore.AppendJournalEntryAsync(currentAgentId,
            new AgentJournalEntry(DateTimeOffset.UtcNow, "Strategy", text.Length <= 1_800 ? text : text[..1_800]), cancellationToken)
            .ConfigureAwait(false);
    }
}
