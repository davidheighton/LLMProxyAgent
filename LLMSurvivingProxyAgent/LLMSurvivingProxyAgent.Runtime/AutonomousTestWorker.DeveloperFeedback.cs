using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Developer feedback (2026-12-06): the brains' own notes, and the record of every time a rule replaced what the pilot
/// chose, so the developers can see what the brains wanted that the rules or the withheld information prevented.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    /// <summary>Records the pilot's own note, when its answer carried one.</summary>
    private void RecordPilotNote(string agentId, AutonomousTestActionDecision decision, GameSituationReport situation)
    {
        if (string.IsNullOrWhiteSpace(decision.DeveloperFeedback))
        {
            return;
        }
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(
            DateTimeOffset.UtcNow,
            agentId,
            "pilot",
            "brain-note",
            decision.DeveloperFeedback,
            $"chose {decision.Action} to sector {decision.TargetSector}; in sector {situation.Snapshot?.CurrentSector?.ToString() ?? "unknown"}; " +
            $"rationale: {decision.Rationale}"));
    }

    /// <summary>Records that a rule replaced the pilot's choice, with the pilot's own words when it gave any.</summary>
    private void RecordRuleOverride(
        string agentId,
        AutonomousTestActionDecision brainDecision,
        string replacedBy,
        GameSituationReport situation)
    {
        string note = string.IsNullOrWhiteSpace(brainDecision.DeveloperFeedback)
            ? string.Empty
            : $" The pilot added: {brainDecision.DeveloperFeedback}";
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(
            DateTimeOffset.UtcNow,
            agentId,
            "rules",
            "rule-override",
            $"The pilot wanted {brainDecision.Action} to sector {brainDecision.TargetSector} ({brainDecision.Rationale}), " +
            $"but {replacedBy}.{note}",
            $"in sector {situation.Snapshot?.CurrentSector?.ToString() ?? "unknown"}; objective: " +
            $"{situation.Snapshot?.Ship?.ShipType ?? "unknown hull"}"));
    }

    /// <summary>Records the CEO strategist's note, when its answer carried one.</summary>
    private void RecordStrategistNote(string agentId, CorpStrategyDirectives advice)
    {
        if (string.IsNullOrWhiteSpace(advice.DeveloperFeedback))
        {
            return;
        }
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(
            DateTimeOffset.UtcNow,
            agentId,
            "strategist",
            "brain-note",
            advice.DeveloperFeedback,
            $"priority {advice.Priority}; hunt budget {advice.Settings.HuntBudgetShare:P1}, colonizing " +
            $"{(advice.Settings.Colonizing ? "on" : "held")}, reserve {advice.Settings.TreasuryReserve:N0}"));
    }
}
