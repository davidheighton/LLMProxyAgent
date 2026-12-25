using System.Collections.Immutable;

namespace LLMSurvivingProxyAgent.Core;

public enum EconomicForkKind { Indeterminate, Emergency, Mandatory, Blocked, Single, Multiple }
public enum EconomicOptionKind { Sell, Travel, Wait }
public enum EconomicRule { Prohibit, Require, Prefer }
public sealed record EconomicConstraint(string RuleId, EconomicRule Rule, EconomicOptionKind Approach, string Reason);

/// <summary>
/// Facts already captured by the worker; null predicates mean unknown. FreshUntil is the earliest
/// expiry across prompt, snapshot, market, route, control and budget proofs. ScopeKey identifies
/// the session, objective revision and ownership generation, not an individual heartbeat.
/// </summary>
public sealed record EconomicForkEvidence(DateTimeOffset Now, DateTimeOffset FreshUntil)
{
    public string ScopeKey { get; init; } = "";
    public bool? Emergency { get; init; }
    public string? MandatoryReason { get; init; }
    public bool? ControlAvailable { get; init; }
    public bool? PromptReady { get; init; }
    public bool? RoleAllowed { get; init; }
    public bool? ShipViable { get; init; }
    public bool SaleAssessed { get; init; } = true;
    public bool TravelAssessed { get; init; } = true;
    /// <summary>Current port will buy the entire carried quantity of the specified product.</summary>
    public bool? SaleVerified { get; init; }
    public bool? CargoReserved { get; init; }
    public bool? UpgradeNeeded { get; init; }
    public bool? UpgradeFunded { get; init; }
    public bool? MoveWithinBudget { get; init; }
    public bool? GoalAllowsSale { get; init; }
    public bool? GoalAllowsUpgrade { get; init; }
    public int? ClassZeroSector { get; init; }
    public IReadOnlyList<EconomicConstraint> Constraints { get; init; } = [];
}

public sealed record EconomicOption(
    string Id, EconomicOptionKind Kind, int TargetSector, TradeProduct? Product = null, int Quantity = 0)
{
    public int Hops => Kind == EconomicOptionKind.Travel ? 1 : 0;
    public string RequiredProof => Kind switch
    {
        EconomicOptionKind.Sell => "Current buyer, unreserved carried quantity and no follow-up purchase",
        EconomicOptionKind.Travel => "Clear direct route, available turns and funded upgrade need",
        _ => "Pending external observation before expiry"
    };
    public string FailureCondition => Kind switch
    {
        EconomicOptionKind.Sell => "Sale refused or cargo reduction not verified",
        EconomicOptionKind.Travel => "Hazard, route loss or arrival not verified; stop at arrival",
        _ => "Observation withdrawn or expired; reassess without sending input"
    };
}

public sealed class EconomicFork
{
    public const int Version = 1;
    public EconomicForkKind Kind { get; }
    public bool IsFork => Kind == EconomicForkKind.Multiple;
    public string MaterialFingerprint { get; }
    public ImmutableArray<EconomicOption> Options { get; }
    public ImmutableArray<string> Reasons { get; }
    public string ScopeKey { get; }
    public string AgentId { get; }
    public string? Goal { get; }
    public int? Sector { get; }
    public DateTimeOffset ObservedAt { get; }
    public DateTimeOffset FreshUntil { get; }
    public bool WaitProhibited { get; }

    internal EconomicFork(EconomicForkKind kind, string fingerprint, ImmutableArray<EconomicOption> options,
        ImmutableArray<string> reasons, AutonomousTestActionContext context, EconomicForkEvidence evidence)
    {
        Kind = kind;
        MaterialFingerprint = fingerprint;
        Options = options;
        Reasons = reasons;
        ScopeKey = evidence.ScopeKey;
        AgentId = context.AgentId;
        Goal = context.ActiveObjective?.Goal;
        Sector = context.Situation.Snapshot?.CurrentSector;
        ObservedAt = evidence.Now;
        FreshUntil = evidence.FreshUntil;
        WaitProhibited = evidence.Constraints.Any(c => c is { Rule: EconomicRule.Prohibit, Approach: EconomicOptionKind.Wait });
    }
}
