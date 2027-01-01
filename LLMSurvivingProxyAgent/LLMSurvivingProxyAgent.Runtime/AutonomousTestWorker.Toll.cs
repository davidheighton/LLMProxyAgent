using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed partial class AutonomousTestWorker
{
    /// <summary>
    /// The CEO's decision for a ship trapped at a toll it cannot pay (user, 2026-12-30: "why can't the LLM help make the decision"). It is asked
    /// on the strategist's model, and whether a truce is worth keeping is the CEO's to say.
    /// </summary>
    private async Task<TollVerdict?> JudgeTollAsync(TollQuestion question, CancellationToken cancellationToken)
    {
        CorpTruce truce = TruceWith(question.Corp);
        var context = new TollContext(
            _team.OwnTraderName ?? agentId, truce.Name, truce.Status == TruceStatus.Agreed, _lastTreasuryBalance, question.OurFighters,
            question.TheirFighters, question.Exits, question.Retreats,
            RivalTolls.Choices(question.OurFighters, question.TheirFighters, question.Retreats)) { AgentId = agentId };
        TollVerdict verdict = await tollJudgeProvider!.JudgeAsync(StrategistModel(strategicModelName!), context, cancellationToken)
            .ConfigureAwait(false);
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(agentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Toll",
                $"Trapped at {truce.Name}'s {question.TheirFighters} fighter(s){(context.Truce ? ", under a truce" : string.Empty)}: " +
                $"{verdict.Choice}. {verdict.Reason}"), cancellationToken).ConfigureAwait(false);
        }
        return verdict;
    }
}
