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
        "treasury", "strike", "strike-cancel", "strike-softened", "ship-odds", "villain", "distress", "distress-failed",
        "swap-done", "upgrade", "yard", "colonize-full", "soyuz", "escort-done"
    };

    private void RecordStrategyEvent(AgentTeamMessage message)
    {
        if (!StrategyEventKinds.Contains(message.Kind))
        {
            return;
        }
        string body = CorpStrategist.Plain(message.Body);
        _team.RecentEvents.Add($"{message.SentAt:HH:mm} {message.FromAgentId[^2..]} {message.Kind}: {(body.Length <= 160 ? body : body[..160])}");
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
        if (_strategyTask is not null || DateTimeOffset.UtcNow < _nextStrategyAt)
        {
            return;
        }
        _nextStrategyAt = DateTimeOffset.UtcNow + CorpStrategist.Interval;
        CorpStrategyDigest digest = await BuildStrategyDigestAsync(currentAgentId, situation, solo, cancellationToken).ConfigureAwait(false);
        _treasuryAtLastStrategy = _lastTreasuryBalance;
        var model = new ModelConfiguration("Ollama", strategicModelName, modelEndpoint);
        ICorpStrategyProvider provider = corpStrategyProvider;
        _strategyTask = Task.Run(() => provider.AdviseAsync(model, digest, CancellationToken.None), CancellationToken.None);
        statusStore?.SetActivity(currentAgentId, "CEO strategist: reviewing the corp in the background", situation);
    }

    private async Task<CorpStrategyDigest> BuildStrategyDigestAsync(
        string currentAgentId, GameSituationReport situation, bool solo, CancellationToken cancellationToken)
    {
        GameSnapshot? own = situation.Snapshot;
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
                    self ? own?.Ship?.ShipType : _team.ShipTypes.GetValueOrDefault(id),
                    self ? own?.Ship?.Fighters : _team.ShipFighters.TryGetValue(id, out int fighters) ? fighters : null,
                    self ? own?.SynchronizedCredits : status?.Credits,
                    self ? own?.Experience : _team.Experience.TryGetValue(id, out long experience) ? experience : null,
                    self ? own?.CurrentSector : status?.CurrentSector,
                    status?.ActiveGoal);
            })
            .ToArray();
        CorpStrategyThreat[] threats = _team.Threats
            .Where(pair => DateTimeOffset.UtcNow - pair.Value.At < TimeSpan.FromHours(1))
            .OrderByDescending(pair => pair.Value.At)
            .Take(8)
            .Select(pair => new CorpStrategyThreat(pair.Key, CorpStrategist.Plain(pair.Value.Text), pair.Value.Fighters, pair.Value.At))
            .ToArray();
        return new CorpStrategyDigest(
            DateTimeOffset.UtcNow,
            solo,
            _lastTreasuryBalance,
            _lastTreasuryBalance is { } now && _treasuryAtLastStrategy is { } before ? now - before : null,
            _team.HomeSector ?? _home?.HomeSector,
            members,
            threats,
            _team.RecentEvents.ToArray(),
            _team.Lessons.TakeLast(10).ToArray(),
            Strategy,
            CorpDuties.NotYetAvailable.Select(CorpDuties.Name).ToArray());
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
        CorpStrategyDirectives advice = CorpStrategist.Sanitize(finished.Result, Strategy, members);
        _team.Strategy = advice.Settings;
        _team.StrategyPriority = advice.Priority;
        // Only lessons the corp has not learned already (observed 2026-12-01 09:06: the second answer repeated both of the
        // first answer's lessons, and both were posted again).
        string[] newLessons = advice.Lessons
            .Where(lesson => !_team.Lessons.Contains(lesson, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        foreach (string lesson in newLessons)
        {
            _team.AddLesson(lesson);
        }
        advice = advice with { Lessons = newLessons };
        if (!solo)
        {
            await PostTeamAsync(currentAgentId, "strategy", CorpStrategist.Encode(advice.Settings, advice.Priority, advice.CorpMessage),
                cancellationToken).ConfigureAwait(false);
            foreach (string lesson in advice.Lessons)
            {
                await PostTeamAsync(currentAgentId, "lesson", lesson, cancellationToken).ConfigureAwait(false);
            }
        }
        string recommendations = advice.RoleRecommendations.Count == 0
            ? string.Empty
            : " Role advice: " + string.Join("; ", advice.RoleRecommendations.Select(item => $"{item.Member} -> {item.Role} ({item.Why})"));
        await JournalStrategyAsync(currentAgentId,
            $"CEO strategy ({advice.Priority}): {advice.Assessment} Hunt budget {advice.Settings.HuntBudgetShare:P1} of the treasury, " +
            $"colonizing {(advice.Settings.Colonizing ? "on" : "held")}, treasury reserve {advice.Settings.TreasuryReserve:N0}." +
            (advice.Lessons.Count > 0 ? " Lessons: " + string.Join(" / ", advice.Lessons) : string.Empty) + recommendations,
            cancellationToken).ConfigureAwait(false);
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
