using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed record BuyerObservation(AutonomousPortTradeOpportunity Sale, int Demand, DateTimeOffset ObservedAt);

public interface ITacticalMarketSource
{
    BuyerObservation? LastBuyer { get; }
    IReadOnlyList<int>? LastClearDirectRoute { get; }
}

public sealed partial class AutonomousTestWorker
{
    private void RecordBrainOutcome(string? interactionId, string outcome)
    {
        if (interactionHistory is null || string.IsNullOrWhiteSpace(interactionId))
            return;
        try
        {
            interactionHistory.RecordAppliedOutcome(interactionId, outcome);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or KeyNotFoundException)
        {
            logger.LogWarning(ex, "Could not link model decision {InteractionId} to its outcome.", interactionId);
        }
    }

    private static string? ObjectiveFingerprint(AutonomousActionObjective? objective) =>
        objective is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(objective.Goal)))[..24];

    private sealed class OpportunityTrace(ITacticalJournal journal, string agent, string? episode, string epoch)
    {
        private string? _fingerprint;
        private string _operation = "";
        private int _sequence;
        private bool _closed;

        public string? Id => _closed ? null : _operation;

        public void Open(EconomicFork fork, object evidence)
        {
            if (_fingerprint == fork.MaterialFingerprint)
                return;
            Close("Superseded", new { });
            _operation = Guid.NewGuid().ToString("N");
            _fingerprint = fork.MaterialFingerprint;
            _sequence = 0;
            _closed = false;
            Write(fork.Kind.ToString(), false, evidence);
        }

        public void Note(string phase, object evidence)
        {
            if (_fingerprint is not null && !_closed)
                Write(phase, false, evidence);
        }

        public void Close(string phase, object evidence)
        {
            if (_fingerprint is null || _closed)
                return;
            Write(phase, true, evidence);
            _closed = true;
        }

        private void Write(string phase, bool terminal, object evidence) =>
            journal.Record(new TacticalEvent(agent, episode, epoch, _operation, ++_sequence,
                DateTimeOffset.UtcNow, "economic", phase, terminal, evidence));
    }

    private sealed record TradeBoundary(EconomicFork Fork, object Evidence);

    private TradeBoundary CaptureTradeBoundary(AutonomousTestSessionState state,
        AutonomousTestActionContext context, bool travelAssessed, bool reserved, bool movementEnabled,
        IReadOnlySet<string> tags, PlaybookGuidance guidance)
    {
        var now = DateTimeOffset.UtcNow;
        var report = context.Situation;
        var snapshot = report.Snapshot;
        var buyer = (portTradeOpportunityProvider as ITacticalMarketSource)?.LastBuyer;
        var sale = context.PortTradeOpportunity;
        bool? demand = null;
        if (buyer is not null && ReferenceEquals(buyer.Sale, sale) && buyer.ObservedAt <= now &&
            now - buyer.ObservedAt < TimeSpan.FromMinutes(15) && snapshot is not null &&
            GetCargoQuantity(snapshot, buyer.Sale.Product) is { } quantity)
            demand = buyer.Demand >= quantity;
        bool? needsUpgrade = snapshot is { Ship: { } ship, Shields: not null, HoldsTotal: not null } &&
            CorpFleetPlanner.SpecFor(ship.ShipType, _team.ShipSpecs) is { MaxHolds: > 0, MaxFighters: > 0 } spec
                ? !HullAtMaximums(ship.Fighters, snapshot.Shields, snapshot.HoldsTotal, spec) : null;
        var constraints = new List<EconomicConstraint>();
        if (PlaybookRuleGate.FindViolation(guidance.Rules, tags, AutonomousTestAction.TradeAtCurrentPort) is not null)
            constraints.Add(new("coach", EconomicRule.Prohibit, EconomicOptionKind.Sell, "sale"));
        if (PlaybookRuleGate.FindViolation(guidance.Rules, tags, AutonomousTestAction.TravelToSector) is not null ||
            PlaybookRuleGate.FindViolation(guidance.Rules, tags, AutonomousTestAction.MoveToAdjacentSector) is not null)
            constraints.Add(new("coach", EconomicRule.Prohibit, EconomicOptionKind.Travel, "travel"));
        bool committed = _escortRequest is not null || _swapRequest is not null || state.PendingTradePartnerSector is not null ||
            state.PlannedTradeSellerSector is not null || state.Travel is not null || state.PendingMoveDecision is not null ||
            state.FedSpaceFastStartPhase is FedSpaceFastStartPhase.TradingPairs or FedSpaceFastStartPhase.Sweeping;
        bool fundedGoal = context.ActiveObjective?.AllowsFundedUpgrade == true;
        var client = report.IntegratedGameClient;
        DateTimeOffset freshUntil = new[]
        {
            snapshot?.ObservedAt.AddSeconds(30) ?? now,
            report.CurrentPromptObservedAt?.AddSeconds(45) ?? now,
            buyer is not null && ReferenceEquals(buyer.Sale, sale) ? buyer.ObservedAt.AddMinutes(15) : DateTimeOffset.MaxValue
        }.Min();
        var facts = new EconomicForkEvidence(now, freshUntil)
        {
            ScopeKey = state.Epoch,
            Emergency = false,
            MandatoryReason = committed ? "pending-work" : null,
            ControlAvailable = client is not { ScriptServiceAvailable: true, TerminalConnected: true }
                ? null : !client.RunningScripts.Any(s => !s.IsSystemScript && !s.IsBot),
            PromptReady = IsMovementSituationEligible(report) && client?.CurrentSector == snapshot?.CurrentSector,
            RoleAllowed = string.IsNullOrWhiteSpace(teamId) || RoleAllows(CorpTask.WorldTrade),
            ShipViable = snapshot?.HoldsTotal is null ? null : !IsEscapePodOrSingleHoldShip(snapshot),
            SaleVerified = demand,
            CargoReserved = reserved,
            GoalAllowsSale = fundedGoal ? true : null,
            GoalAllowsUpgrade = fundedGoal ? true : null,
            UpgradeNeeded = needsUpgrade,
            UpgradeFunded = snapshot?.SynchronizedCredits is { } credits
                ? credits >= AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits : null,
            MoveWithinBudget = movementEnabled && snapshot?.Turns >= MinimumExplorationTurns &&
                (!requireMovementApproval || moveApprovalGate is not null),
            ClassZeroSector = context.TravelDestinations.FirstOrDefault(d => d.Label == "Class 0 refurb port")?.Sector,
            TravelAssessed = travelAssessed,
            Constraints = constraints
        };
        var fork = EconomicForkClassifier.Classify(context with
        {
            AgentId = agentId, TeamId = teamId ?? "", CorpRole = _myRole
        }, facts);
        return new TradeBoundary(fork, new
        {
            EconomicFork.Version, fork.MaterialFingerprint, fork.Sector, fork.Reasons, fork.Options,
            fork.FreshUntil, snapshot?.ObservedAt, snapshot?.Turns, snapshot?.SynchronizedCredits,
            Objective = fundedGoal ? "funded-upgrade" : "unclassified",
            ObjectiveId = ObjectiveFingerprint(context.ActiveObjective), travelAssessed, demand,
            BuyerObservedAt = demand.HasValue ? buyer?.ObservedAt : null,
            BuyerDemand = demand.HasValue ? buyer?.Demand : null,
            report.CurrentPromptObservedAt, facts.RoleAllowed, facts.CargoReserved, facts.PromptReady,
            facts.ShipViable, facts.GoalAllowsSale, facts.GoalAllowsUpgrade, Segment = _traceSegment,
            facts.UpgradeNeeded, facts.UpgradeFunded, facts.MoveWithinBudget, facts.ControlAvailable
        });
    }
}
