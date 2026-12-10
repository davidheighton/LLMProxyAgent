using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The reflex monitor's worker side (2026-12-06): every member posts the outcome of each escape on the corp bus, the CEO
/// scores them each strategist cycle, and repeated failures from one sector go to the developer feedback file.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    /// <summary>Patterns already written to the developer feedback file, so a repeated summary does not repeat them.</summary>
    private readonly HashSet<string> _reportedReflexPatterns = new(StringComparer.Ordinal);

    /// <summary>Posts one reflex outcome to the corp bus (solo play keeps no corp monitor).</summary>
    private async Task RecordReflexAsync(
        string agentId,
        ReflexKind kind,
        int sector,
        bool succeeded,
        string threat,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(teamId))
        {
            return;
        }
        var record = new ReflexRecord(DateTimeOffset.UtcNow, agentId, kind, sector, succeeded, threat);
        await PostTeamAsync(agentId, "reflex", ReflexMonitor.Encode(record), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Keeps the corp's recent reflex records, bounded; called when a "reflex" bus post is replayed.</summary>
    private void IngestReflex(AgentTeamMessage message)
    {
        if (ReflexMonitor.Decode(message.FromAgentId, message.SentAt, message.Body) is not { } record ||
            DateTimeOffset.UtcNow - message.SentAt > ReflexMonitor.Window)
        {
            return;
        }
        _team.RecentReflexes.Add(record);
        if (_team.RecentReflexes.Count > 80)
        {
            _team.RecentReflexes.RemoveAt(0);
        }
    }

    /// <summary>The monitor's lines for the strategist's digest.</summary>
    private IReadOnlyList<string> ReflexSignals() =>
        ReflexMonitor.Summarize(_team.RecentReflexes, DateTimeOffset.UtcNow).Lines;

    /// <summary>
    /// Writes each repeated escape failure to the developer feedback file once. Called by the CEO when it builds the
    /// strategist's digest, so the developers hear about a sector the rules keep failing in.
    /// </summary>
    private void ReportReflexPatterns(string agentId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (string pattern in ReflexMonitor.Summarize(_team.RecentReflexes, now).Patterns)
        {
            if (!_reportedReflexPatterns.Add(pattern))
            {
                continue;
            }
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(now, agentId, "reflex-monitor", "reflex-pattern", pattern,
                "The rules keep failing to get the ship out here; review the escape rules for this sector."));
        }
    }

    /// <summary>One line of the corp's recent escapes for the pilot's brief, or null when there were none.</summary>
    private string? ReflexBriefLine()
    {
        ReflexSummary summary = ReflexMonitor.Summarize(_team.RecentReflexes, DateTimeOffset.UtcNow);
        return summary.Total == 0
            ? null
            : $"Corp escapes in the last hour: {summary.Total}, {summary.Succeeded} got out of the sector.";
    }
}
