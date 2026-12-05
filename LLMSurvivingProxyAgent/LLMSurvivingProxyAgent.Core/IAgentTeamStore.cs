namespace LLMSurvivingProxyAgent.Core;

public sealed record AgentTeamStatus(
    string TeamId,
    string AgentId,
    string SessionName,
    DateTimeOffset UpdatedAt,
    bool HasFreshSnapshot,
    int? CurrentSector,
    int? Turns,
    long? Credits,
    string? ActiveGoal);

/// <summary>
/// One message on the team's private channel. The channel lives in the local agent database, so nothing said on it
/// is visible to other players on the game server.
/// </summary>
public sealed record AgentTeamMessage(
    long Id,
    string TeamId,
    string FromAgentId,
    string? ToAgentId,
    string Kind,
    string Body,
    DateTimeOffset SentAt);

public interface IAgentTeamStore
{
    /// <summary>Posts a message to the team channel (to one member, or everyone when toAgentId is null).</summary>
    Task<long> PostMessageAsync(
        string teamId,
        string fromAgentId,
        string? toAgentId,
        string kind,
        string body,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(0L);

    /// <summary>Team messages with an Id above afterId, oldest first.</summary>
    Task<IReadOnlyList<AgentTeamMessage>> GetMessagesAsync(
        string teamId,
        long afterId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentTeamMessage>>([]);

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task UpsertStatusAsync(
        AgentTeamStatus status,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentTeamStatus>> GetRecentTeamMembersAsync(
        string teamId,
        string excludingAgentId,
        DateTimeOffset updatedSince,
        CancellationToken cancellationToken = default);
}
