using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

// ------------------------------------------------------------------------------------------------------------
// The reflexive layer's proposals (docs/POLICY_PRIORITY_GAP_ANALYSIS.md, step 6). Every member reads its own rule ledger and
// proposes changes (ReflexAnalyst); the proposals go to the developer feedback file and, over the corp bus, to the CEO's strategist
// digest. The layer never sets a weight or a value: the strategist decides, and developers see what the rules were doing.
// ------------------------------------------------------------------------------------------------------------

public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan ProposalEvery = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan ProposalRepeat = TimeSpan.FromHours(3);
    private static readonly TimeSpan ProposalWindow = TimeSpan.FromHours(1);

    private DateTimeOffset _nextProposalAt = DateTimeOffset.UtcNow + ProposalWindow;
    private readonly Dictionary<string, DateTimeOffset> _proposalReported = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(DateTimeOffset At, string Text)> _receivedProposals = [];

    /// <summary>Reads the ledger, reports each new finding once, and shares it with the CEO.</summary>
    private async Task ReportRuleProposalsAsync(string agentId, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now < _nextProposalAt)
        {
            return;
        }
        _nextProposalAt = now + ProposalEvery;
        foreach (RuleProposal proposal in ReflexAnalyst.Analyze(_ruleLedger.Snapshot(now, ProposalWindow), ProposalWindow))
        {
            if (_proposalReported.TryGetValue(proposal.Key, out DateTimeOffset last) && now - last < ProposalRepeat)
            {
                continue;
            }
            _proposalReported[proposal.Key] = now;
            string text = $"{agentId} ({_myRole ?? "no role"}): {proposal.Text}";
            if (ReflexAnalyst.IsItsOwnJob(text))
            {
                continue;
            }
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(now, agentId, "reflex", "rule-proposal", proposal.Text,
                $"{proposal.Kind}; target {proposal.Target}; role {_myRole ?? "none"}"));
            if (IsCorpCeo(agentId))
            {
                KeepProposal(now, text);
            }
            else if (!string.IsNullOrWhiteSpace(teamId))
            {
                await PostTeamAsync(agentId, "proposal", text.Length <= 500 ? text : text[..500], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void KeepProposal(DateTimeOffset at, string text)
    {
        _receivedProposals.RemoveAll(item => at - item.At > ProposalRepeat);
        if (!_receivedProposals.Any(item => item.Text == text))
        {
            _receivedProposals.Add((at, text));
        }
        if (_receivedProposals.Count > 12)
        {
            _receivedProposals.RemoveAt(0);
        }
    }

    /// <summary>The strategist's digest lines: the reflex layer's proposals, and the policy changes now in force.</summary>
    private IReadOnlyList<string> ProposalSignals(string currentAgentId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<RuleStats> stats = _ruleLedger.Snapshot(now, ProposalWindow);
        return _receivedProposals
            .Where(item => now - item.At <= ProposalRepeat && ReflexAnalyst.StillHolds(item.Text, currentAgentId, stats))
            .TakeLast(6)
            .Select(item => $"Reflex proposal: {item.Text}")
            .Concat(_policy.Describe(now).Where(line => !(_transWarpOwned && line.Contains("FitTransWarpFirst", StringComparison.Ordinal))).Select(line => $"Policy in force: {line}"))
            .ToArray();
    }
}
