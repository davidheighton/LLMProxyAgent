using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Harness;

/// <summary>What <see cref="CorpOperations.ResetAsync"/> did to one member's episode.</summary>
public sealed record CorpResetResult(
    HarnessEpisode Episode,
    HarnessEpisodeState Before,
    EpisodeStatus? TrajectoryBefore,
    bool Reset,
    string Note);

/// <summary>One corp member as the launcher shows it: its harness episode plus its latest live team status.</summary>
public sealed record CorpMemberReport(
    HarnessEpisode Episode,
    EpisodeStatus? TrajectoryStatus,
    string? EndReason,
    AgentTeamStatus? Live);

/// <summary>
/// The operator's corp chores, so a corp can be started, held and inspected without hand-written SQL: putting members'
/// episodes back to Paused so <c>resume</c> picks them up, posting a maintenance hold before a restart, and reading
/// every member's state in one place.
/// </summary>
public static class CorpOperations
{
    /// <summary>The operator's name on the corp channel.</summary>
    public const string OperatorId = "operator";

    /// <summary>The longest hold the agents accept (AutonomousTestWorker.MaintenanceHoldEnds).</summary>
    public const int MaximumHoldMinutes = 30;

    /// <summary>
    /// The batch's episodes for the members named in <paramref name="agents"/>: a comma-separated list of agent ids or
    /// their ordinal suffixes ("02,03" or "learner-e109e0-02"). Null or empty means every member.
    /// </summary>
    public static IReadOnlyList<HarnessEpisode> SelectMembers(IReadOnlyList<HarnessEpisode> episodes, string? agents)
    {
        if (string.IsNullOrWhiteSpace(agents))
        {
            return episodes;
        }

        var selected = new List<HarnessEpisode>();
        foreach (string token in agents.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            HarnessEpisode[] matches = episodes
                .Where(episode => string.Equals(episode.AgentId, token, StringComparison.OrdinalIgnoreCase) ||
                                  episode.AgentId.EndsWith("-" + token, StringComparison.OrdinalIgnoreCase) ||
                                  int.TryParse(token, out int ordinal) && episode.Ordinal == ordinal)
                .ToArray();
            if (matches.Length == 0)
            {
                throw new ArgumentException(
                    $"No member matches '{token}'. Members: {string.Join(", ", episodes.Select(episode => episode.AgentId))}.");
            }
            selected.AddRange(matches.Where(match => !selected.Contains(match)));
        }
        return selected.OrderBy(episode => episode.Ordinal).ToArray();
    }

    /// <summary>
    /// Puts each selected member's episode back to Paused (harness) and PausedOutOfTurns (trajectory), with no resume
    /// wait, so the next <c>resume</c> starts it. Both tables must change: when MTC closes it records the episode as
    /// Stopped, Error or Completed, and the recorder refuses to resume those. A member the harness still shows as
    /// Running is left alone unless <paramref name="force"/> is set, because its MTC may still be playing; the launcher
    /// forces only after checking that no MTC for that member is running.
    /// </summary>
    public static async Task<IReadOnlyList<CorpResetResult>> ResetAsync(
        HarnessStore harnessStore,
        ITrajectoryStore trajectoryStore,
        IReadOnlyList<HarnessEpisode> members,
        bool force,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var results = new List<CorpResetResult>();
        foreach (HarnessEpisode episode in members)
        {
            TrajectoryEpisode? trajectory = await trajectoryStore.GetEpisodeAsync(episode.EpisodeId, cancellationToken)
                .ConfigureAwait(false);
            if (episode.State == HarnessEpisodeState.Running && !force)
            {
                results.Add(new CorpResetResult(episode, episode.State, trajectory?.Status, false,
                    "still Running; stop its MTC first, or pass --force true if it is not running"));
                continue;
            }

            HarnessEpisode paused = episode with
            {
                State = HarnessEpisodeState.Paused,
                ResumeAfter = null,
                UpdatedAt = now
            };
            await harnessStore.UpsertEpisodeAsync(paused, cancellationToken).ConfigureAwait(false);
            if (trajectory is not null && trajectory.Status != EpisodeStatus.PausedOutOfTurns)
            {
                await trajectoryStore.UpsertEpisodeAsync(
                    trajectory with { Status = EpisodeStatus.PausedOutOfTurns, EndedAt = null, EndReason = null },
                    cancellationToken).ConfigureAwait(false);
            }
            results.Add(new CorpResetResult(paused, episode.State, trajectory?.Status, true,
                trajectory is null ? "paused (no trajectory yet; it starts fresh)" : "paused"));
        }
        return results;
    }

    /// <summary>
    /// Posts an operator "maintenance" hold on the corp channel: for <paramref name="minutes"/> no member starts a hunt,
    /// patrol or strike call, so no ship is mid-jump when its session is closed.
    /// </summary>
    public static Task<long> HoldAsync(
        IAgentTeamStore teamStore,
        string teamId,
        int minutes,
        CancellationToken cancellationToken = default)
    {
        if (minutes is < 1 or > MaximumHoldMinutes)
        {
            throw new ArgumentException($"--minutes must be 1-{MaximumHoldMinutes}.");
        }
        return teamStore.PostMessageAsync(teamId, OperatorId, null, "maintenance", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);
    }

    /// <summary>Calls every member home: each finishes its job, stops World Trade, flies home and posts "docked" (AutonomousTestWorker.TryCallHomeAsync).</summary>
    public static Task<long> CallHomeAsync(IAgentTeamStore teamStore, string teamId, CancellationToken cancellationToken = default) =>
        teamStore.PostMessageAsync(teamId, OperatorId, null, "callhome", "now", cancellationToken);

    /// <summary>Ends a call home: members go back to work.</summary>
    public static Task<long> ResumeAsync(IAgentTeamStore teamStore, string teamId, CancellationToken cancellationToken = default) =>
        teamStore.PostMessageAsync(teamId, OperatorId, null, "resume", "now", cancellationToken);

    /// <summary>The members that posted "docked" after the given message (the call home's id), with the sector they docked in.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> DockedAsync(
        IAgentTeamStore teamStore, string teamId, long afterMessageId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentTeamMessage> posts = await teamStore.GetMessagesAsync(teamId, afterMessageId, cancellationToken).ConfigureAwait(false);
        var docked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentTeamMessage post in posts.Where(post => post.Kind == "docked"))
        {
            docked[post.FromAgentId] = post.Body;
        }
        return docked;
    }

    /// <summary>Each selected member's harness episode, trajectory status and latest live team status.</summary>
    public static async Task<IReadOnlyList<CorpMemberReport>> GetStatusAsync(
        ITrajectoryStore trajectoryStore,
        IAgentTeamStore? teamStore,
        string? teamId,
        IReadOnlyList<HarnessEpisode> members,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentTeamStatus> live = teamStore is not null && !string.IsNullOrWhiteSpace(teamId)
            ? await teamStore.GetRecentTeamMembersAsync(teamId, OperatorId, DateTimeOffset.MinValue, cancellationToken)
                .ConfigureAwait(false)
            : [];
        var statuses = new List<CorpMemberReport>();
        foreach (HarnessEpisode episode in members)
        {
            TrajectoryEpisode? trajectory = await trajectoryStore.GetEpisodeAsync(episode.EpisodeId, cancellationToken)
                .ConfigureAwait(false);
            statuses.Add(new CorpMemberReport(
                episode,
                trajectory?.Status,
                trajectory?.EndReason,
                live.FirstOrDefault(status => string.Equals(status.AgentId, episode.AgentId, StringComparison.OrdinalIgnoreCase))));
        }
        return statuses;
    }
}
