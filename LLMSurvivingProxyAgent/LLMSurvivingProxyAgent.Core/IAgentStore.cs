namespace LLMSurvivingProxyAgent.Core;

public interface IAgentStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    /// <summary>All agents, without their journals.</summary>
    Task<IReadOnlyList<AgentContainer>> GetAgentsAsync(CancellationToken cancellationToken = default);
    /// <summary>One agent, with its newest journal entries only; <see cref="GetWholeJournalAsync"/> gives all of them.</summary>
    Task<AgentContainer?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default);
    async Task<IReadOnlyList<AgentJournalEntry>> GetWholeJournalAsync(string agentId, CancellationToken cancellationToken = default) =>
        (await GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false))?.Journal ?? [];
    Task SaveAgentAsync(AgentContainer agent, CancellationToken cancellationToken = default);
    Task AppendJournalEntryAsync(
        string agentId,
        AgentJournalEntry entry,
        CancellationToken cancellationToken = default);
}
