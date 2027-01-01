namespace LLMSurvivingProxyAgent.Core;

public static class AutonomousTradePolicy
{
    public const int DensityScannerPurchaseCost = 2_000;
    public const int MinimumPostDensityScannerTradeReserveCredits = 500;
    public const int MinimumDensityScannerUpgradeCredits =
        DensityScannerPurchaseCost + MinimumPostDensityScannerTradeReserveCredits;
    public const int MinimumHoloScannerUpgradeCredits = 25_000;
    public const int MinimumScannerUpgradeCredits = MinimumDensityScannerUpgradeCredits;
    public const int MinimumWorldTradeUpgradeCredits = 1_000_000;
    public const int RefurbCreditReserve = 500_000;

    /// <summary>Below this balance the agent trades Fuel Ore, the cheapest cargo, to rebuild credits.</summary>
    public const int LowCreditFuelOreThreshold = 500;

    /// <summary>World Trade buys a full hold at every port pair; with less it docks without trading or overbids.</summary>
    public const int MinimumWorldTradeStartCredits = 1_500;

    public static int GetMinimumScannerUpgradeCredits(ScannerPurchaseTarget? target) =>
        target == ScannerPurchaseTarget.Holo
            ? MinimumHoloScannerUpgradeCredits
            : MinimumDensityScannerUpgradeCredits;

    /// <summary>Budget per cargo hold for the Fuel Ore the Dock Shopper requires (observed ~14-22 credits/unit).</summary>
    public const int DockShopperFuelOreCreditsPerHold = 25;

    /// <summary>
    /// Credits needed before collecting the Dock Shopper's Fuel Ore: the scanner bar plus the ore itself, so the scanner
    /// is still bought with the post-purchase trading reserve intact. Starting at the bare bar left the ore purchase
    /// below it, and bypassing the bar left the agent with ~12 credits that nothing (World Trade included) could use.
    /// </summary>
    public static int GetScannerFundingCredits(ScannerPurchaseTarget? target, int? holdsTotal) =>
        GetMinimumScannerUpgradeCredits(target) + Math.Max(0, holdsTotal ?? 0) * DockShopperFuelOreCreditsPerHold;
}

public enum AutonomousTestAction
{
    None,
    RequestShipInformation,
    MoveToAdjacentSector,
    TradeAtCurrentPort,
    DeployStarDockShopperPrerequisiteFighter,
    RunStarDockShopper,
    RespondToScriptInputPrompt,
    SelectStarDockHoloScanner,
    ConfirmStarDockHoloScanner,
    ExecuteStarDockShopperPurchase,
    StartWorldTradeMode,
    StopWorldTradeMode,
    InspectRefurbMenu,
    BuyCargoHolds,
    BuyFighters,
    BuyShields,
    CloseRefurbMenu,
    TravelToSector
}

public enum StarDockShopperStage
{
    Inactive,
    SelectHoloScanner,
    ConfirmHoloScanner,
    ExecutePurchase,
    AwaitingCompletion
}

public enum ScannerPurchaseTarget
{
    Density,
    Holo
}

public enum AutonomousRefurbMenuStage
{
    Inactive,
    SelectingUpgrade
}

public enum AutonomousRefurbUpgrade
{
    CargoHolds,
    Fighters,
    Shields
}

public sealed record AutonomousRefurbQuote(
    int Sector,
    int PortClass,
    int CargoHoldUnitCost,
    int CargoHoldsAvailable,
    int FighterUnitCost,
    int FightersAvailable,
    int ShieldUnitCost,
    int ShieldsAvailable,
    DateTimeOffset ObservedAt);

public static class AutonomousRefurbPurchasePolicy
{
    public static int GetMaximumPlannedQuantity(
        AutonomousRefurbQuote quote,
        AutonomousRefurbUpgrade upgrade,
        long synchronizedCredits)
    {
        ArgumentNullException.ThrowIfNull(quote);
        int unitCost;
        int available;
        switch (upgrade)
        {
            case AutonomousRefurbUpgrade.CargoHolds:
                unitCost = quote.CargoHoldUnitCost;
                available = quote.CargoHoldsAvailable;
                break;
            case AutonomousRefurbUpgrade.Fighters:
                unitCost = quote.FighterUnitCost;
                available = quote.FightersAvailable;
                break;
            case AutonomousRefurbUpgrade.Shields:
                unitCost = quote.ShieldUnitCost;
                available = quote.ShieldsAvailable;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(upgrade));
        }

        long perUpgradeBudget = synchronizedCredits > AutonomousTradePolicy.RefurbCreditReserve
            ? (synchronizedCredits - AutonomousTradePolicy.RefurbCreditReserve) / 3
            : 0;
        long conservativeUnitCost = upgrade == AutonomousRefurbUpgrade.Fighters
            ? (long)unitCost * 2
            : unitCost;
        if (conservativeUnitCost <= 0 || available <= 0)
        {
            return 0;
        }

        long plannedQuantity = perUpgradeBudget / conservativeUnitCost;
        if (plannedQuantity > 0)
        {
            plannedQuantity--;
        }

        return (int)Math.Min(available, plannedQuantity);
    }
}

public sealed record AutonomousTestActionDecision(
    AutonomousTestAction Action,
    string Rationale,
    int TargetSector = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TraceStepId { get; init; }
    public string CitedKnowledgeNodeId { get; init; } = string.Empty;
    /// <summary>
    /// Optional note for the developers (2026-12-06): what the pilot wanted that the rules or the information withheld
    /// from it made impossible. Recorded to the developer feedback file; it never changes the action.
    /// </summary>
    public string? DeveloperFeedback { get; init; }
    public string ScriptInputResponse { get; init; } = string.Empty;
    public string? InteractionId { get; init; }

    /// <summary>
    /// Optional (2026-12-06, step 5 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md): the kind of work the pilot wants to do next, one of
    /// <see cref="PilotFocus.Focuses"/>. It nudges the member's own rule order for a few minutes, below the strategist's settings;
    /// it never changes the action chosen now.
    /// </summary>
    public string? NextFocus { get; init; }

    /// <summary>Playbook tip id (from relevantKnowledge) the Pilot chose not to follow, if any.</summary>
    public string OverriddenPlaybookEntryId { get; init; } = string.Empty;

    /// <summary>Required whenever <see cref="OverriddenPlaybookEntryId"/> is set.</summary>
    public string OverrideReason { get; init; } = string.Empty;
}

public sealed record AutonomousTestActionContext(
    GameSituationReport Situation,
    IReadOnlyList<int> AvailableAdjacentSectors)
{
    public ObservationDelta? ObservationDelta { get; init; }
    public string AgentId { get; init; } = string.Empty;
    public string TeamId { get; init; } = string.Empty;
    public IReadOnlyList<AgentTeamStatus> TeamMembers { get; init; } = [];
    /// <summary>The corp role the CEO gave this member (ops, earner, colonizer, defender, capturer); null in solo play.</summary>
    public string? CorpRole { get; init; }
    /// <summary>
    /// Verified facts about this member's ship and standing (holds against the hull's maximum, scanners with unknown kept
    /// as unknown, TransWarp, commission, StarDock). The pilot's ground truth: a fact here overrides a guess.
    /// </summary>
    public IReadOnlyList<string> ShipFacts { get; init; } = [];
    /// <summary>
    /// The corp's situation for this member, in short lines: the CEO's priority and knobs, this member's duties, a pending
    /// CEO order, recent threats and the teammates. Empty in solo play.
    /// </summary>
    public IReadOnlyList<string> CorpBrief { get; init; } = [];
    /// <summary>False when the corp role leaves World Trade to another member; always true in solo play.</summary>
    public bool WorldTradeAllowed { get; init; } = true;
    public bool GameActionsEnabled { get; init; }
    public AutonomousActionObjective? ActiveObjective { get; init; }
    public int? StarDockSector { get; init; }
    public AutonomousPortTradeOpportunity? PortTradeOpportunity { get; init; }
    public bool PortTradeAttemptedAtCurrentSector { get; init; }
    public bool WorldTradeModeAttemptedAtCurrentSector { get; init; }
    public bool WorldTradeModeRunning { get; init; }
    public bool WorldTradeStopReady { get; init; }
    public int? CurrentRefurbPortClass { get; init; }
    public AutonomousRefurbMenuStage RefurbMenuStage { get; init; }
    public AutonomousRefurbQuote? RefurbQuote { get; init; }
    public IReadOnlySet<AutonomousRefurbUpgrade> RefurbUpgradesAttemptedAtCurrentSector { get; init; } =
        new HashSet<AutonomousRefurbUpgrade>();
    public bool StarDockShopperReady { get; init; }
    public bool StarDockShopperAttemptedAtCurrentSector { get; init; }
    public bool StarDockSectorHasOwnedFighter { get; init; }
    public bool? CurrentSectorIsFederationSpace { get; init; }
    public bool StarDockFighterDeploymentAvailable { get; init; }
    public StarDockShopperStage StarDockShopperStage { get; init; }
    public ScannerPurchaseTarget? ScannerTarget { get; init; }
    public long? ScannerFundingTargetCredits { get; init; }
    public long? ScannerFundingShortfallCredits { get; init; }
    public TradeProduct? PreferredTradeProduct { get; init; }
    public IReadOnlyList<ReactivePilotSignal> RecentReactiveSignals { get; init; } = [];
    public IReadOnlyList<AdjacentSectorKnowledge> AdjacentSectorKnowledge { get; init; } = [];
    public IReadOnlyList<AutonomousActionKnowledgeItem> RelevantKnowledge { get; init; } = [];
    public bool ExplorationRequired { get; init; }
    /// <summary>Multi-hop destinations the worker can travel to without further model calls.</summary>
    public IReadOnlyList<AutonomousTravelDestination> TravelDestinations { get; init; } = [];
    /// <summary>The travel routine currently in progress, if any.</summary>
    public AutonomousTravelDestination? ActiveTravel { get; init; }

    /// <summary>Per-action results learned from this agent's recent episodes (best first).</summary>
    public IReadOnlyList<LearnedActionOutcome> LearnedOutcomes { get; init; } = [];

    /// <summary>The chosen home sector (deepest sector of the best bubble) where planets are built, if known.</summary>
    public AutonomousHomeCandidate? Home { get; init; }

    /// <summary>Situation tags used to select playbook entries for this decision.</summary>
    public IReadOnlyList<string> SituationTags { get; init; } = [];
}

/// <summary>
/// A destination for the TravelToSector routine. The worker follows the plotted route one verified
/// adjacent hop at a time and only returns to the Pilot on arrival or when the route is interrupted.
/// </summary>
public sealed record AutonomousTravelDestination(
    int Sector,
    string Label,
    int Hops)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool VerifiedDirectRoute { get; init; }

    /// <summary>Planned past the ship computer's avoid list, because no other way out of here exists; each hop may do the same.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PastAvoids { get; init; }
}

public sealed record AutonomousActionObjective(
    string Goal,
    string Rationale)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AllowsFundedUpgrade { get; init; }
    public IReadOnlyList<AutonomousScriptPlan> PlannedScripts { get; init; } = [];
}

public sealed record ReactivePilotSignal(
    DateTimeOffset ProcessedAt,
    ReactiveEventType Type,
    ReactiveEventSource Source,
    int? SectorId,
    ReactiveClassificationCategory? Category,
    ReactiveUrgency? Urgency,
    decimal? Confidence,
    string Summary,
    IReadOnlyList<ReactiveActionIntent> ActionIntents);

public enum AutonomousScriptId
{
    StarDockShopper,
    WorldTrade
}

public sealed record AutonomousScriptPlan(
    AutonomousScriptId Script,
    string Purpose);

public sealed record AutonomousPortTradeOpportunity(
    int PartnerSector,
    TradeProduct Product,
    bool SellingExistingCargo)
{
    public int? TradeSector { get; init; }
    public int? RouteSector { get; init; }
    public TradeProduct? FollowUpBuyProduct { get; init; }
    public int? FollowUpPartnerSector { get; init; }
}

public sealed record AutonomousActionKnowledgeItem(
    string NodeId,
    string Layer,
    string Title,
    string Summary,
    decimal Confidence,
    string ExtractionBasis,
    IReadOnlyList<string> Evidence);

public enum GameCommand
{
    RequestShipInformation,
    MoveToSector,
    DisplayCurrentSector,
    FindStarDockSector,
    StopAtCurrentSector,
    DeclineAutopilotEngagement,
    ExitNavPointSelection,
    DeployOneFighterAtCurrentSector,
    TradeAtCurrentPort,
    PlotCourseToSector,
    ContinuePausePrompt,
    ResolveFighterEncounter,
    DeclineWarpConfirmation,
    FleeCombat,
    LeaveFighterDeploymentUnchanged,
    BackOutOfStalledMenu
}

public enum MovementPhase
{
    MoveKeyAttempted, MoveKeyRejected, MoveKeyAccepted, SectorPromptObserved,
    TargetAttempted, TargetRejected, TargetAccepted
}

public sealed record GameCommandRequest(
    GameCommand Command,
    int? TargetSector = null,
    TradeProduct? Product = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<MovementPhase>? ObserveMovement { get; init; }
    /// <summary>Travel chose this hop although the sector is marked to be avoided: the warp warning that names it is answered with yes.</summary>
    public bool EnterAvoided { get; init; }
    public bool SellingExistingCargo { get; init; }
    public TradeProduct? FollowUpBuyProduct { get; init; }
    public long? AvailableCredits { get; init; }
    public int? ExpectedShipFighterCount { get; init; }
    public bool? CurrentSectorIsFederationSpace { get; init; }
}

public interface IAutonomousTestActionProvider
{
    string Id { get; }

    Task<AutonomousTestActionDecision> DecideAsync(
        ModelConfiguration configuration,
        AutonomousTestActionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>The fighter encounter was already answered (a move answers the one it runs into): the game is at a later prompt.</summary>
public sealed class FighterEncounterAnsweredException(string message) : InvalidOperationException(message);

/// <summary>The port-trade prompt was already answered (the ship's own purchase answers its prompts): the game is at a later one.</summary>
public sealed class PortTradeAnsweredException(string message) : InvalidOperationException(message);

public interface IGameCommandSender
{
    Task SendAsync(
        string agentId,
        GameCommandRequest request,
        CancellationToken cancellationToken = default);
}

public interface IAutonomousPortTradePromptRecovery
{
    Task RecoverUntrackedPortTradeAsync(
        string agentId,
        DateTimeOffset promptObservedAt,
        TradeProduct? followUpBuyProduct = null,
        CancellationToken cancellationToken = default,
        long? availableCredits = null,
        TradeProduct? requestedProduct = null,
        bool sellingExistingCargo = false);
}

public static class SectorOwners
{
    /// <summary>
    /// Whether fighters or mines recorded under this owner are the player's, its corporation's or a corp mate's. A blank owner is the
    /// player's too: maps recorded before 2026-12-27 left it out when a player without a corporation dropped a fighter, and nothing else
    /// records fighters without an owner.
    /// </summary>
    public static bool IsFriendly(string? owner, IReadOnlyCollection<string> mates)
    {
        string name = (owner ?? string.Empty).Trim();
        if (name.Length == 0 || name.Equals("yours", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("belong to your Corp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        const string Prefix = "belong to ";
        if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            name = name[Prefix.Length..].Trim();
        }
        return mates.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The most toll fighters a trip passes without a better route: the toll is a few credits a fighter.</summary>
    public const int SmallTollGuard = 25;

    /// <summary>Whether a sector's guard only asks for a small toll: a few fighters set to toll, and no mines of others.</summary>
    public static bool IsSmallToll(int fighters, bool toll, bool hostileMines) =>
        toll && !hostileMines && fighters is > 0 and <= SmallTollGuard;

    /// <summary>
    /// Whether a ship breaks through a race's few guard fighters: one Breen fighter in 8363 closed corp-f's 03, 886 fighters aboard, off from
    /// StarDock and home for twenty minutes (2026-12-28 09:35).
    /// </summary>
    public static bool IsSmallRaceGuard(string? owner, long fighters, long ourFighters, bool hostileMines = false) =>
        !hostileMines && fighters is > 0 and <= SmallTollGuard && ourFighters >= 600 + fighters * 20 &&
        owner?.Trim() is { } name && name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("Federation", StringComparison.OrdinalIgnoreCase);

    /// <summary>The fighters sent against <paramref name="guards"/>: well more than they are, and at least half stay aboard.</summary>
    public static int GuardWave(int guards, int ourFighters) => Math.Max(0, Math.Min(Math.Max(ourFighters - 1000, ourFighters / 2), guards * 3 + 50));
}

public interface IAutonomousGameWorldProvider
{
    Task<int?> GetStarDockSectorAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sectors one warp from <paramref name="sector"/> (warping into it) where the map records our own or our corp's
    /// fighters. TWX keeps these from sector displays, the deployed-fighter scan (G) and fighter-loss reports.
    /// </summary>
    /// <summary>Our own or our corp's fighters the map records in a sector (null when unknown or not ours).</summary>
    Task<int?> GetOwnedFighterCountAsync(int sector, CancellationToken cancellationToken = default) =>
        Task.FromResult<int?>(null);

    Task<IReadOnlyList<int>> GetOwnedFighterSectorsNextToAsync(int sector, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>Class 0 ports this member's map knows (Sol, Rylos, Alpha Centauri): sector to port name.</summary>
    Task<IReadOnlyDictionary<int, string>> GetClassZeroPortsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());

    Task<int?> GetNextSectorTowardStarDockAsync(
        int currentSector,
        CancellationToken cancellationToken = default);

    Task<int?> GetNextSectorTowardSectorAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default);

    Task<bool> HasFreshOwnedFighterInSectorAsync(
        int sector,
        CancellationToken cancellationToken = default);

    Task<bool?> IsFederationSpaceAsync(
        int sector,
        CancellationToken cancellationToken = default);

    Task<int?> GetCurrentRefurbPortClassAsync(
        int sector,
        CancellationToken cancellationToken = default);

    /// <summary>The recorded trading port class (1-8) of a sector, or null when no live port is recorded.</summary>
    Task<int?> GetPortClassAsync(
        int sector,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<int?>(null);

    Task<int?> GetNextSectorTowardNearestRefurbPortAsync(
        int currentSector,
        CancellationToken cancellationToken = default);

    /// <summary>Shortest known route including both endpoints, or empty when no route is known.</summary>
    Task<IReadOnlyList<int>> GetRouteAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());

    /// <summary>Shortest known route that never enters <paramref name="avoidSectors"/> (endpoints excepted).</summary>
    Task<IReadOnlyList<int>> GetRouteAvoidingAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default) =>
        avoidSectors.Count == 0
            ? GetRouteAsync(currentSector, targetSector, cancellationToken)
            : Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());

    /// <summary>
    /// Like <see cref="GetRouteAvoidingAsync"/>, but a sector whose guard asks only a small toll counts as a few hops instead of being closed.
    /// The sectors in <paramref name="avoidSectors"/> stay closed.
    /// </summary>
    Task<IReadOnlyList<int>> GetRoutePayingTollsAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default) =>
        GetRouteAvoidingAsync(currentSector, targetSector, avoidSectors, cancellationToken);

    /// <summary>
    /// Like <see cref="GetRouteAvoidingAsync"/> but allowed through sectors that only hold recorded hostile fighters
    /// or mines; the fighter-encounter handler pays, clears (aliens only) or retreats there. Used when every route
    /// is fighter-blocked (observed: all approaches to a busy StarDock).
    /// </summary>
    Task<IReadOnlyList<int>> GetRouteThroughHostilesAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());

    /// <summary>
    /// Ranked home-sector candidates: the deepest sector of single-gate bubbles free of hostile fighters, mines, and
    /// foreign planets, best first. Empty when the provider has no map.
    /// </summary>
    Task<IReadOnlyList<AutonomousHomeCandidate>> GetHomeCandidatesAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AutonomousHomeCandidate>>([]);

    /// <summary>
    /// Empty dead-end sectors (one way out, no port, planet or fighters, outside FedSpace) within <paramref name="maxHops"/> warps, nearest first.
    /// </summary>
    Task<IReadOnlyList<int>> GetEmptyDeadEndsAsync(int sector, int maxHops, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// The sectors of the one-gate bubble holding <paramref name="sector"/>, deepest first (gate excluded); empty when
    /// it lies in no such bubble. Unlike the home candidates, the corp's own planets and fighters never rule it out.
    /// </summary>
    Task<IReadOnlyList<int>> GetBubbleSectorsDeepestFirstAsync(
        int sector,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// Live trading ports (classes 1-8) the map knows within <paramref name="maxHops"/> warps of
    /// <paramref name="sector"/>, nearest first, with the trading amounts last seen on each (null when never seen).
    /// </summary>
    Task<IReadOnlyList<AutonomousNearbyPort>> GetPortsWithinHopsAsync(
        int sector,
        int maxHops,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AutonomousNearbyPort>>([]);

    /// <summary>The nearest reachable StarDock or fresh Class 0 port, or null.</summary>
    Task<int?> GetNearestRefurbPortSectorAsync(
        int currentSector,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<int?>(null);

    /// <summary>
    /// The corp mates by trader name. Fighters a mate dropped before joining the corporation show under its own name for good.
    /// </summary>
    void SetFriendlyTraders(IReadOnlyCollection<string> traderNames)
    {
    }

    /// <summary>True when all that makes the sector hazardous is a small toll guard, which a trip pays when it has no other route.</summary>
    Task<bool> IsSmallTollSectorAsync(int sector, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Whether only a race's few guard fighters, which this ship breaks through, hold the sector.</summary>
    Task<bool> IsSmallRaceGuardSectorAsync(int sector, long ourFighters, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>True when recorded sector data shows hostile fighters or mines.</summary>
    Task<bool> IsSectorHazardousAsync(
        int sector,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

public interface IAutonomousPortTradeOpportunityProvider
{
    Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
        int currentSector,
        int? previousSector,
        int? nextSector,
        GameSnapshot snapshot,
        CancellationToken cancellationToken = default,
        IReadOnlySet<int>? excludedTradeSectors = null,
        TradeProduct? preferredProduct = null);
}

public interface IAutonomousPortCimFreshnessProvider
{
    bool IsPortCimFresh();
}

public interface IAutonomousFedSpaceFastStartProvider
{
    Task<int?> GetNextFedSpaceSweepSectorAsync(
        int currentSector,
        IReadOnlySet<int> visitedSectors,
        CancellationToken cancellationToken = default);

    Task<AutonomousPortTradeOpportunity?> GetFedSpaceTradeOpportunityAsync(
        int currentSector,
        int? nextSector,
        GameSnapshot snapshot,
        IReadOnlySet<int> excludedTradeSectors,
        TradeProduct? preferredProduct = null,
        CancellationToken cancellationToken = default);

    Task<int?> GetNextSectorTowardFedSpaceTradeTargetAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default);
}

public interface IAutonomousGameScriptRunner
{
    Task StartWorldTradeModeAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>Tells the scripts which ports have busted this trader; they dock at none of them.</summary>
    Task MarkBustedPortsAsync(string agentId, IReadOnlyCollection<int> ports, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Who says what a trapped ship does at a toll it cannot pay. Null from the judge, or no judge, leaves it to <see cref="RivalTolls.Trapped"/>.
    /// </summary>
    Task SetTollJudgeAsync(string agentId, Func<TollQuestion, CancellationToken, Task<TollVerdict?>> judge) => Task.CompletedTask;

    /// <summary>Whose toll fighters are paid: the corporations the CEOs have a truce with. Every other corporation's are attacked.</summary>
    Task SetTruceCorpsAsync(string agentId, IReadOnlyCollection<int> corps, CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task StopWorldTradeModeAsync(string agentId, CancellationToken cancellationToken = default);

    Task<bool> IsWorldTradeModeRunningAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    Task StartStarDockShopperAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    Task<bool> IsStarDockShopperRunningAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    Task SendStarDockShopperInputAsync(
        string agentId,
        char input,
        CancellationToken cancellationToken = default);

    Task<bool> IsApprovedScriptRunningAsync(
        string agentId,
        string scriptName,
        CancellationToken cancellationToken = default) =>
        Path.GetFileName(scriptName).Equals(
            "ls-dock-shopper-v33.ts",
            StringComparison.OrdinalIgnoreCase)
            ? IsStarDockShopperRunningAsync(agentId, cancellationToken)
            : Path.GetFileName(scriptName).Equals(
                "2-worldtrade.ts",
                StringComparison.OrdinalIgnoreCase)
                ? IsWorldTradeModeRunningAsync(agentId, cancellationToken)
                : Path.GetFileName(scriptName).Equals(
                    MassColoniseScriptFileName,
                    StringComparison.OrdinalIgnoreCase)
                    ? IsMassColoniseRunningAsync(agentId, cancellationToken)
                    : Task.FromResult(false);

    /// <summary>The Pack2 Mass Colonise script (TransWarp colonising from the home sector's planets).</summary>
    const string MassColoniseScriptReference = "planet-citadel/2-masscolonise--twx30-scripts-pack2.ts";
    const string MassColoniseScriptFileName = "2-masscolonise--twx30-scripts-pack2.ts";

    /// <summary>
    /// At the home sector's Command prompt: starts the Pack2 Mass Colonise script (its GO! option selected). It
    /// TransWarps between FedSpace and the sector, using planet or port Fuel Ore, until every planet is overfull.
    /// </summary>
    Task StartMassColoniseAsync(string agentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Mass Colonise is not supported by this session.");

    Task<bool> IsMassColoniseRunningAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    const string MassUpgradeScriptReference = "trading-cashing/2-massupgrade-agent.ts";
    const string MassUpgradeScriptFileName = "2-massupgrade-agent.ts";

    /// <summary>
    /// At a Command prompt in a sector with corp planets: starts the Pack2 Mass Upgrade script (its GO! option
    /// selected, Seek on). It builds or upgrades every planet's citadel there, gathering the colonists, Fuel Ore,
    /// Organics and Equipment each needs from other planets and from ports instead of stopping short (user, 2026-11-27).
    /// </summary>
    Task StartMassUpgradeAsync(string agentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Mass Upgrade is not supported by this session.");

    Task<bool> IsMassUpgradeRunningAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// At the Command prompt at <paramref name="first"/>, with Equipment aboard: starts the script that sells, steals back and moves between two
    /// neighbouring ports (<see cref="SellStealMoveScript"/>).
    /// </summary>
    Task StartSellStealMoveAsync(string agentId, int first, int second, int holds, int steals, CancellationToken cancellationToken = default,
        int viaFirst = 0, int viaSecond = 0) =>
        throw new NotSupportedException("The sell-steal-move script is not supported by this session.");

    Task<bool> IsSellStealMoveRunningAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>What the last run of the sell-steal-move script did.</summary>
    Task<SellStealMoveResult> ReadSellStealMoveAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(SellStealMoveScript.Read([]));

    /// <summary>Stops a running script by its file name (for a script that overran its time limit).</summary>
    Task StopScriptByNameAsync(string agentId, string scriptFileName, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task SendScriptInputResponseAsync(
        string agentId,
        GameScriptInputPrompt prompt,
        string response,
        CancellationToken cancellationToken = default)
    {
        if (!ScriptInputPromptPolicy.IsSafeResponse(prompt, response) ||
            !prompt.SingleKey ||
            !Path.GetFileName(prompt.ScriptName).Equals(
                "ls-dock-shopper-v33.ts",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "This script runner cannot safely send the requested script prompt response.");
        }

        return SendStarDockShopperInputAsync(
            agentId,
            char.ToUpperInvariant(response[0]),
            cancellationToken);
    }

    Task<AutonomousRefurbQuote> OpenRefurbMenuAsync(
        string agentId,
        int currentSector,
        int portClass,
        CancellationToken cancellationToken = default);

    Task ExecuteRefurbUpgradeAsync(
        string agentId,
        AutonomousRefurbUpgrade upgrade,
        AutonomousRefurbQuote quote,
        long synchronizedCredits,
        CancellationToken cancellationToken = default);

    Task CloseRefurbMenuAsync(
        string agentId,
        int portClass,
        CancellationToken cancellationToken = default);
}

public interface IAutonomousGameCimRefresher
{
    Task RefreshCimAsync(string agentId, CancellationToken cancellationToken = default);
}

public sealed record AutonomousLoginIdentityContext(
    string ServerHost,
    int ServerPort,
    string GameProfile,
    string GameLetter,
    string? ServerLoginName = null,
    string? TraderAlias = null);

public interface IAutonomousLoginIdentityProvider
{
    Task<string> ChooseServerLoginNameAsync(
        ModelConfiguration configuration,
        AutonomousLoginIdentityContext context,
        CancellationToken cancellationToken = default);

    Task<string> ChooseTraderAliasAsync(
        ModelConfiguration configuration,
        AutonomousLoginIdentityContext context,
        CancellationToken cancellationToken = default);

    Task<string> ChooseShipNameAsync(
        ModelConfiguration configuration,
        AutonomousLoginIdentityContext context,
        CancellationToken cancellationToken = default);

    Task<string> ChooseHomePlanetNameAsync(
        ModelConfiguration configuration,
        AutonomousLoginIdentityContext context,
        CancellationToken cancellationToken = default);

    Task<string> GenerateGamePasswordAsync(
        ModelConfiguration configuration,
        AutonomousLoginIdentityContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A place to build planets: the deepest sector of a one-gate bubble. Hops are by known warps; colonists come from
/// Terra (sector 1) and Genesis torpedoes from StarDock, so short trips to both make ferrying cheaper.
/// </summary>
public sealed record AutonomousHomeCandidate(
    int HomeSector,
    int GateSector,
    int BubbleSize,
    int Depth,
    int HopsFromTerra,
    int HopsFromStarDock,
    int PortsInside,
    double Score)
{
    /// <summary>The bubble's sectors behind the gate, deepest first (planet farm sites; the gate itself excluded).</summary>
    public IReadOnlyList<int> SectorsDeepestFirst { get; init; } = [];
}

/// <summary>
/// A trading port near a sector: its class (1-8), warps away, and the units it last showed trading of each product
/// (for a product it buys, how much more it will take; null when the port's report was never seen).
/// </summary>
public sealed record AutonomousNearbyPort(
    int Sector,
    int PortClass,
    int Hops,
    int? FuelOreAmount = null,
    int? OrganicsAmount = null,
    int? EquipmentAmount = null);
