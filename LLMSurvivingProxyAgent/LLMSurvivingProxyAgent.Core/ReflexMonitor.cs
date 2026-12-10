namespace LLMSurvivingProxyAgent.Core;

/// <summary>The reflexes a member fires when a stronger alien threatens it (monitor, 2026-12-06).</summary>
public enum ReflexKind
{
    /// <summary>A TransWarp straight out of the threatened sector to a refuge.</summary>
    TransWarpEscape,
    /// <summary>No TransWarp: a warp out of the threatened sector.</summary>
    WarpEscape,
    /// <summary>The alien followed; a TransWarp to the refuge.</summary>
    PursuitTransWarp,
    /// <summary>The alien followed and no TransWarp went; a warp step away.</summary>
    PursuitStep,
    /// <summary>No safe warp out: the member stayed under fire.</summary>
    NoEscape,
    /// <summary>The game refused the flee move; retried next cycle.</summary>
    EscapeRefused,
    /// <summary>The flee routine itself failed.</summary>
    FleeFailed
}

/// <summary>One reflex outcome, as the monitor scores it.</summary>
/// <param name="At">When the reflex fired (UTC).</param>
/// <param name="AgentId">The member that fired it.</param>
/// <param name="Kind">Which reflex.</param>
/// <param name="Sector">The sector it fired from.</param>
/// <param name="Succeeded">Whether the member left the threatened sector (or, for NoEscape and failures, false).</param>
/// <param name="Threat">A short description of the threat, for the patterns report.</param>
public sealed record ReflexRecord(
    DateTimeOffset At,
    string AgentId,
    ReflexKind Kind,
    int Sector,
    bool Succeeded,
    string Threat);

/// <summary>The monitor's view of recent reflexes: counts, success, and repeated patterns worth a developer's look.</summary>
public sealed record ReflexSummary(
    int Total,
    int Succeeded,
    IReadOnlyList<string> Lines,
    IReadOnlyList<string> Patterns);

/// <summary>
/// Scores reflex outcomes (2026-12-06). The reflexes still act on their own rules, at once; the monitor only reads what
/// they did, so the strategist and the developers can see whether the rules are working.
/// </summary>
public static class ReflexMonitor
{
    /// <summary>The window the summary covers.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>A sector where this many reflexes failed to get the member out is reported as a pattern.</summary>
    public const int PatternFailures = 3;

    /// <summary>Encodes a record for the corp bus: "kind|sector|succeeded|threat" (the threat is kept short).</summary>
    public static string Encode(ReflexRecord record)
    {
        string threat = record.Threat.Replace('|', '/');
        if (threat.Length > 120)
        {
            threat = threat[..120];
        }
        return $"{record.Kind}|{record.Sector}|{(record.Succeeded ? 1 : 0)}|{threat}";
    }

    /// <summary>Decodes a bus body; null when it is not a reflex record.</summary>
    public static ReflexRecord? Decode(string agentId, DateTimeOffset at, string body)
    {
        string[] parts = body.Split('|', 4);
        if (parts.Length < 3 ||
            !Enum.TryParse(parts[0], ignoreCase: false, out ReflexKind kind) ||
            !int.TryParse(parts[1], out int sector) ||
            (parts[2] is not "0" and not "1"))
        {
            return null;
        }
        return new ReflexRecord(at, agentId, kind, sector, parts[2] == "1", parts.Length == 4 ? parts[3] : string.Empty);
    }

    /// <summary>Scores the records inside the window and finds the sectors where escapes keep failing.</summary>
    public static ReflexSummary Summarize(IEnumerable<ReflexRecord> records, DateTimeOffset now)
    {
        ReflexRecord[] recent = records
            .Where(record => now - record.At <= Window && record.At <= now.AddMinutes(5))
            .ToArray();
        int succeeded = recent.Count(record => record.Succeeded);
        var lines = new List<string>();
        if (recent.Length == 0)
        {
            lines.Add("Reflexes in the last hour: none.");
        }
        else
        {
            lines.Add($"Reflexes in the last hour: {recent.Length}, {succeeded} got the ship out of the sector.");
            foreach (IGrouping<ReflexKind, ReflexRecord> group in recent.GroupBy(record => record.Kind).OrderByDescending(group => group.Count()))
            {
                lines.Add($"  {group.Key}: {group.Count()} ({group.Count(record => record.Succeeded)} succeeded).");
            }
        }
        var patterns = recent
            .Where(record => !record.Succeeded)
            .GroupBy(record => record.Sector)
            .Where(group => group.Count() >= PatternFailures)
            .Select(group =>
            {
                string kinds = string.Join(", ", group.Select(record => record.Kind).Distinct().Select(kind => kind.ToString()));
                string threat = group.Select(record => record.Threat).FirstOrDefault(text => text.Length > 0) ?? "an alien";
                return $"{group.Count()} failed escapes from sector {group.Key} in the last hour ({kinds}); threat: {threat}.";
            })
            .ToArray();
        return new ReflexSummary(recent.Length, succeeded, lines, patterns);
    }
}
