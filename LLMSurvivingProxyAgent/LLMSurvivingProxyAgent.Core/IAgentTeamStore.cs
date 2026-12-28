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

    /// <summary>All messages of one kind from every other team, oldest first: what earlier corps measured.</summary>
    Task<IReadOnlyList<AgentTeamMessage>> GetOtherTeamsMessagesAsync(string teamId, string kind, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentTeamMessage>>([]);

    /// <summary>
    /// Remembers a line of conversation for the whole team. The same line heard by several members within a minute and a half
    /// is kept once. Returns false when it was already known.
    /// </summary>
    Task<bool> RecordCommsLineAsync(string teamId, CommsLine line, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>The newest remembered lines with an Id above afterId (at most limit), oldest first.</summary>
    Task<IReadOnlyList<CommsLine>> GetCommsLinesAsync(
        string teamId,
        long afterId,
        int limit,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CommsLine>>([]);

    /// <summary>Saves what a member remembers about a player, replacing its earlier note about them.</summary>
    Task SaveCommsNoteAsync(string teamId, string agentId, CommsNote note, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task<IReadOnlyList<CommsNote>> GetCommsNotesAsync(
        string teamId,
        string agentId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CommsNote>>([]);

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
