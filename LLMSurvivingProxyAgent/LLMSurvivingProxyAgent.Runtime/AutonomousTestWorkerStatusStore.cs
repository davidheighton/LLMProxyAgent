using System.Collections.Concurrent;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed record AutonomousTestWorkerStatus(
    string AgentId,
    bool IsConnected,
    string Activity,
    DateTimeOffset UpdatedAt,
    GameSituationReport? Situation,
    string? LastAction,
    string? LastRationale,
    int WatchdogUnchangedCycles = 0,
    DateTimeOffset? WatchdogNextReviewAt = null,
    string ModelProvider = "",
    string ModelName = "",
    string ModelThinkingMode = "",
    DateTimeOffset? ModelRequestStartedAt = null,
    DateTimeOffset? LastModelRequestAt = null,
    TimeSpan? LastModelRequestDuration = null,
    int ModelRequestsCompleted = 0,
    int ModelRequestFailures = 0,
    string? LastModelRequestError = null,
    DateTimeOffset? LastHeartbeatAt = null);

public sealed class AutonomousTestWorkerStatusStore
{
    private readonly ConcurrentDictionary<string, AutonomousTestWorkerStatus> _statuses =
        new(StringComparer.OrdinalIgnoreCase);

    public AutonomousTestWorkerStatus GetStatus(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return _statuses.TryGetValue(agentId, out var status)
            ? status
            : new AutonomousTestWorkerStatus(
                agentId,
                IsConnected: false,
                Activity: "Offline",
                UpdatedAt: DateTimeOffset.MinValue,
                Situation: null,
                LastAction: null,
                LastRationale: null);
    }

    public void MarkConnected(string agentId) =>
        Update(agentId, current => current with
        {
            IsConnected = true,
            Activity = "Waiting for authenticated Command prompt",
            UpdatedAt = DateTimeOffset.UtcNow,
            Situation = null,
            LastAction = null,
            LastRationale = null,
            WatchdogUnchangedCycles = 0,
            WatchdogNextReviewAt = null,
            LastHeartbeatAt = null
        });

    public void MarkHeartbeat(string agentId) =>
        Update(agentId, current => current with
        {
            IsConnected = true,
            UpdatedAt = DateTimeOffset.UtcNow,
            LastHeartbeatAt = DateTimeOffset.UtcNow
        });

    public void MarkDisconnected(string agentId) =>
        Update(agentId, current => current with
        {
            IsConnected = false,
            Activity = "Disconnected",
            UpdatedAt = DateTimeOffset.UtcNow
        });

    public void SetActivity(
        string agentId,
        string activity,
        GameSituationReport? situation = null) =>
        Update(agentId, current => current with
        {
            Activity = activity,
            UpdatedAt = DateTimeOffset.UtcNow,
            Situation = situation ?? current.Situation
        });

    public void RecordDecision(
        string agentId,
        string activity,
        string action,
        string rationale,
        GameSituationReport situation) =>
        Update(agentId, current => current with
        {
            IsConnected = situation.Presence == GamePresenceState.Connected,
            Activity = activity,
            UpdatedAt = DateTimeOffset.UtcNow,
            Situation = situation,
            LastAction = action,
            LastRationale = rationale
        });

    public void SetWatchdogStatus(
        string agentId,
        AutonomousActionWatchdogObservation observation) =>
        Update(agentId, current => current with
        {
            WatchdogUnchangedCycles = observation.UnchangedCycles,
            WatchdogNextReviewAt = observation.NextReviewEligibleAt
        });

    public void SetModelConfiguration(
        string agentId,
        string provider,
        string model,
        string thinkingMode) =>
        Update(agentId, current => current with
        {
            ModelProvider = provider,
            ModelName = model,
            ModelThinkingMode = thinkingMode
        });

    public void MarkModelRequestStarted(string agentId, DateTimeOffset startedAt) =>
        Update(agentId, current => current with
        {
            ModelRequestStartedAt = startedAt,
            LastModelRequestAt = startedAt,
            LastModelRequestError = null
        });

    public void RecordModelRequestCompleted(
        string agentId,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        bool succeeded,
        bool cancelled,
        string? error) =>
        Update(agentId, current => current with
        {
            ModelRequestStartedAt = null,
            LastModelRequestAt = startedAt,
            LastModelRequestDuration = completedAt - startedAt,
            ModelRequestsCompleted = current.ModelRequestsCompleted + (succeeded ? 1 : 0),
            ModelRequestFailures = current.ModelRequestFailures + (!succeeded && !cancelled ? 1 : 0),
            LastModelRequestError = cancelled ? "Cancelled" : error
        });

    private void Update(
        string agentId,
        Func<AutonomousTestWorkerStatus, AutonomousTestWorkerStatus> update)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(update);
        _statuses.AddOrUpdate(
            agentId,
            key => update(new AutonomousTestWorkerStatus(
                key,
                IsConnected: false,
                Activity: "Offline",
                UpdatedAt: DateTimeOffset.MinValue,
                Situation: null,
                LastAction: null,
                LastRationale: null)),
            (_, current) => update(current));
        if (ActivityLogDirectory is { } directory &&
            _statuses.TryGetValue(agentId, out AutonomousTestWorkerStatus? latest))
        {
            AppendActivity(directory, latest);
        }
    }

    /// <summary>
    /// When set, every activity or decision change is appended to activity-YYYYMMDD.log in this directory, so a
    /// stalled or looping session can be reconstructed afterwards (the dashboard only shows the latest status).
    /// </summary>
    public string? ActivityLogDirectory { get; init; }

    private readonly object _activityLogGate = new();
    private readonly ConcurrentDictionary<string, string> _lastLoggedActivity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _recentLines = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RepeatedLineSpacing = TimeSpan.FromSeconds(30);

    private void AppendActivity(string directory, AutonomousTestWorkerStatus status)
    {
        string entry = $"{status.Activity} | {status.LastAction} | {status.LastRationale}";
        if (_lastLoggedActivity.TryGetValue(status.AgentId, out string? previous) && previous == entry)
        {
            return;
        }

        _lastLoggedActivity[status.AgentId] = entry;
        try
        {
            lock (_activityLogGate)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                string line = status.Activity + (status.LastAction is null ? string.Empty : $" | action={status.LastAction}");
                // World Trade alternates a few lines several times a second ("scouting and trading", "Left the PortTradeOffer
                // prompt to the running script"), which the last-line check never caught: the 2026-12-22 log reached 189 MB and
                // searching it took minutes. The same line for the same member is written at most every 30 s.
                if (!_recentLines.TryGetValue(status.AgentId, out Dictionary<string, DateTimeOffset>? recent))
                {
                    _recentLines[status.AgentId] = recent = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
                }
                if (recent.TryGetValue(line, out DateTimeOffset written) && now - written < RepeatedLineSpacing)
                {
                    return;
                }
                if (recent.Count > 64)
                {
                    foreach (string stale in recent.Where(pair => now - pair.Value >= RepeatedLineSpacing).Select(pair => pair.Key).ToArray())
                    {
                        recent.Remove(stale);
                    }
                }
                recent[line] = now;
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, $"activity-{now:yyyyMMdd}.log"),
                    $"{now:HH:mm:ss.fff} [{status.AgentId}] {line}" + Environment.NewLine);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
