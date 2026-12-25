using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed record MovementEvidence(
    string StepId, string? InteractionId, TrajectoryDecisionSource Source,
    int? Origin, AutonomousTestAction Proposed, int ProposedTarget, int SelectedTarget,
    int? AuthorizedTarget = null, int? SubmittedTarget = null, string? ApprovalId = null,
    int? ObservedSector = null, DateTimeOffset? ObservedAt = null, string? Reason = null,
    string? OpportunityId = null, int? Segment = null, string? ObjectiveId = null,
    IReadOnlyList<int>? ExplorationOptions = null);

public sealed class MovementTrace(
    ITacticalJournal journal, string agentId, string? episodeId, string epoch, MovementEvidence initial)
{
    private readonly string _id = Guid.NewGuid().ToString("N");
    private int _sequence;
    private MovementEvidence _evidence = initial;
    private bool _dispatching;
    private bool _accepted;
    private bool _moveKeyAccepted;
    private bool _sectorPrompt;
    public bool Terminal { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }

    public void Record(string phase, bool terminal = false, string? reason = null)
    {
        if (Terminal)
            return;
        Terminal = terminal;
        journal.Record(new TacticalEvent(agentId, episodeId, epoch, _id, ++_sequence,
            DateTimeOffset.UtcNow, "movement", phase, terminal, _evidence with { Reason = reason }));
    }

    public void Resume(string stepId)
    {
        _evidence = _evidence with { StepId = stepId, AuthorizedTarget = null, ApprovalId = null };
        Record("Resumed");
    }

    public void Authorize(int target, string? approvalId)
    {
        _evidence = _evidence with { AuthorizedTarget = target, ApprovalId = approvalId };
        Record("Authorized", reason: target != _evidence.SelectedTarget ? "TargetSubstitution" : null);
    }

    public void RequestApproval(string approvalId)
    {
        _evidence = _evidence with { ApprovalId = approvalId };
        Record("ApprovalRequested");
    }

    public void Dispatch()
    {
        _dispatching = true;
        Record("DispatchAttempted");
    }

    public void Observe(MovementPhase phase)
    {
        if (Terminal)
            return;
        if (phase == MovementPhase.MoveKeyAccepted)
            _moveKeyAccepted = _dispatching;
        if (phase == MovementPhase.SectorPromptObserved)
            _sectorPrompt = _moveKeyAccepted;
        if (phase == MovementPhase.TargetAttempted)
            _evidence = _evidence with { SubmittedTarget = _evidence.AuthorizedTarget };
        if (phase == MovementPhase.TargetAccepted)
            _accepted = _sectorPrompt && _evidence.SubmittedTarget.HasValue;
        Record(phase.ToString(), phase is MovementPhase.MoveKeyRejected or MovementPhase.TargetRejected);
    }

    public void AwaitEvidence(DateTimeOffset sentAt)
    {
        SentAt = sentAt;
        Record("AwaitingEvidence");
    }

    public void Resolve(int pendingTarget, DateTimeOffset sentAt, GameSnapshot snapshot, bool retreat = false)
    {
        if (snapshot.ObservedAt <= sentAt || !GameSnapshotValidation.IsValid(snapshot))
            return;
        _evidence = _evidence with { ObservedAt = snapshot.ObservedAt, ObservedSector = snapshot.CurrentSector };
        if (!_accepted || SentAt != sentAt || _evidence.SubmittedTarget != pendingTarget ||
            snapshot.Authenticated == false || _evidence.Origin == pendingTarget ||
            snapshot.CurrentSector is null || snapshot.ObservedAt > DateTimeOffset.UtcNow)
            Record("Unknown", true, "InsufficientCorrelation");
        else if (retreat)
            Record("Refused", true, "Retreat");
        else
            Record(snapshot.CurrentSector == pendingTarget ? "Confirmed" : "Contradicted", true);
    }

    public void Interrupt(string reason) => Record(_dispatching ? "Unknown" : "NotSent", true, reason);
}
