namespace LLMSurvivingProxyAgent.Core;

/// <summary>One member as the CEO strategist sees it (Phase 2). In solo play the only member is the player.</summary>
public sealed record CorpStrategyMember(
    string AgentId,
    string? Trader,
    string? Role,
    string? Duties,
    string? Ship,
    int? Fighters,
    long? Credits,
    long? Experience,
    int? Sector,
    string? Activity);

/// <summary>A threat the corp knows about.</summary>
public sealed record CorpStrategyThreat(int Sector, string Description, int Fighters, DateTimeOffset SeenAt);

/// <summary>The knobs the strategist sets; the worker's routines read them.</summary>
public sealed record CorpStrategySettings(
    /// <summary>Share of the treasury a solo hunt may spend on fighters (0 to 5%).</summary>
    double HuntBudgetShare,
    /// <summary>Whether colonist runs continue (false holds them).</summary>
    bool Colonizing,
    /// <summary>Credits the Farm 2 treasury keeps for rebuilding lost ships; draws stop above it.</summary>
    long TreasuryReserve);

/// <summary>
/// The compact picture the CEO strategist reasons over (Phase 2, user 2026-12-01): who flies what with which duties, the
/// treasury and its trend, threats, what happened lately, what the corp has learned, and the settings now in force.
/// </summary>
public sealed record CorpStrategyDigest(
    DateTimeOffset At,
    bool Solo,
    long? Treasury,
    long? TreasuryChange,
    int? HomeSector,
    IReadOnlyList<CorpStrategyMember> Members,
    IReadOnlyList<CorpStrategyThreat> Threats,
    IReadOnlyList<string> RecentEvents,
    IReadOnlyList<string> Lessons,
    CorpStrategySettings Current,
    IReadOnlyList<string> DutiesNotYetAvailable);

/// <summary>A role change the strategist suggests; version 1 journals it for the CEO's planner rather than applying it.</summary>
public sealed record CorpRoleRecommendation(string Member, string Role, string Why);

/// <summary>The strategist's answer: a fixed vocabulary that the worker validates and carries out.</summary>
public sealed record CorpStrategyDirectives(
    string Assessment,
    string Priority,
    CorpStrategySettings Settings,
    IReadOnlyList<string> Lessons,
    string? CorpMessage,
    IReadOnlyList<CorpRoleRecommendation> RoleRecommendations)
{
    public string? InteractionId { get; init; }
}

/// <summary>The model behind the CEO strategist.</summary>
public interface ICorpStrategyProvider
{
    Task<CorpStrategyDirectives> AdviseAsync(
        ModelConfiguration configuration,
        CorpStrategyDigest digest,
        CancellationToken cancellationToken = default);
}
