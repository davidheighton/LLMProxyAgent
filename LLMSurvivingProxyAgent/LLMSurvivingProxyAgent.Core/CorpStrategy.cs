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
    string? Activity,
    // Verified facts about the hull and standing (holds, scanners, TransWarp, commission); unknown stays unknown.
    string? Facts = null);

/// <summary>A threat the corp knows about.</summary>
public sealed record CorpStrategyThreat(int Sector, string Description, int? Fighters, DateTimeOffset SeenAt);

/// <summary>The knobs the strategist sets; the worker's routines read them.</summary>
public sealed record CorpStrategySettings(
    /// <summary>Share of the treasury a solo hunt may spend on fighters (0 to 5%).</summary>
    double HuntBudgetShare,
    /// <summary>Whether colonist runs continue (false holds them).</summary>
    bool Colonizing,
    /// <summary>Credits the corp treasury keeps for rebuilding lost ships; draws stop above it.</summary>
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
    IReadOnlyList<string> DutiesNotYetAvailable,
    // Refusals by reason and watchdog stalls over the last hour (P3, 2026-12-06): evidence the digest was missing.
    IReadOnlyList<string>? Signals = null,
    // How the corp treats other corporations now: defensive, opportunistic or war (the CEO switches it).
    string? RivalPosture = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RequestingAgentId { get; init; }
    /// <summary>The side an evil corp plays and how far each member has turned; null for a good corp.</summary>
    public string? Playstyle { get; init; }
    /// <summary>Where the CEOs' truce talks with each other corporation stand, in words.</summary>
    public IReadOnlyList<string> OtherCorporations { get; init; } = [];
    /// <summary>What the treasury is at present, in words.</summary>
    public string? TreasuryNow { get; init; }
    /// <summary>What just happened that the strategist is asked about; null for a regular review.</summary>
    public string? WokenBy { get; init; }
    /// <summary>The home planets as the CEO last saw them: citadel level, what is being built, daily output.</summary>
    public IReadOnlyList<string> HomePlanets { get; init; } = [];
    /// <summary>What the home citadels lack for their next levels, in words; null when the CEO has not looked yet.</summary>
    public string? HomeNeeds { get; init; }
    /// <summary>What the capture pilot does at present, in words.</summary>
    public string? CapturePilotNow { get; init; }
    public IReadOnlyDictionary<string, string[]> RoleOptions { get; init; } = new Dictionary<string, string[]>();
}

/// <summary>
/// A role or duty change the strategist directs for one member (step 4 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md): the CEO validates it
/// against <c>CorpDirectives</c>, applies it for three hours on top of the fleet plan, and journals what it refused and why.
/// </summary>
public sealed record CorpRoleRecommendation(string Member, string Role, string Why)
{
    /// <summary>Duties to add to the member's bundle (veteran names: Trader, Gridder, Explorer, Colonizer, Builder, Hunter, Killer).</summary>
    public IReadOnlyList<string> AddDuties { get; init; } = [];
    /// <summary>Duties to take out of the member's bundle.</summary>
    public IReadOnlyList<string> RemoveDuties { get; init; } = [];
}

/// <summary>A tunable the strategist asks to move (step 6): the registry id, a value, and why. It is clamped to the tunable's range and expires.</summary>
public sealed record CorpTunableAdjustment(string Tunable, double Value, string Why);

/// <summary>A rule level the strategist asks for: the rule id, one of hold, low, normal, high, and why.</summary>
public sealed record CorpRuleAdjustment(string Rule, string Level, string Why);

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
    /// <summary>The posture toward other corporations the strategist asks for (defensive, opportunistic, war); null keeps the current one.</summary>
    public string? RivalPosture { get; init; }
    /// <summary>Optional note for the developers (2026-12-06): what the strategist wanted the rules to allow.</summary>
    public string? DeveloperFeedback { get; init; }
    /// <summary>Rule levels for the next few hours (step 3 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md).</summary>
    public IReadOnlyList<CorpRuleAdjustment> RuleAdjustments { get; init; } = [];
    /// <summary>Tunable moves for the next few hours (step 6 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md).</summary>
    public IReadOnlyList<CorpTunableAdjustment> TunableAdjustments { get; init; } = [];
}

/// <summary>The model behind the CEO strategist.</summary>
public interface ICorpStrategyProvider
{
    Task<CorpStrategyDirectives> AdviseAsync(
        ModelConfiguration configuration,
        CorpStrategyDigest digest,
        CancellationToken cancellationToken = default);
}
