using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>A change the reflexive layer proposes. It proposes only: the strategist decides, and developers read it in the feedback file.</summary>
/// <param name="Key">Stable identity, so one finding is reported once in a while, not every cycle.</param>
/// <param name="Kind">"starved-rule", "crowding-rule" or "idle-member".</param>
/// <param name="Target">The rule or tunable the proposal is about.</param>
/// <param name="Text">The finding and the suggested change, in plain words, with its evidence.</param>
public sealed record RuleProposal(string Key, string Kind, string Target, string Text);

/// <summary>
/// The reflexive layer's analysis (2026-12-06, step 6 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md). It reads the rule ledger (which
/// rules ran, which gates stopped the others) and proposes changes: a tunable to move, a rule to lift or lower, or a member that
/// found nothing to do. It never sets a weight or a value: proposals go to the strategist's digest and to the developer feedback file.
/// </summary>
public static class ReflexAnalyst
{
    /// <summary>A rule that never ran must have been stopped by one gate at least this often before it is reported.</summary>
    public const int StarvedGateCount = 50;

    /// <summary>The gate phrase of a routine that belongs to another member (the CEO's).</summary>
    public const string NotThisMembersRoutine = "routine belongs to the corp CEO";

    /// <summary>One rule taking at least this share of all the claimed cycles (and at least <see cref="CrowdingMinimumClaims"/>) is reported.</summary>
    public const double CrowdingShare = 0.7;
    public const int CrowdingMinimumClaims = 100;

    /// <summary>The tunable a gate phrase points to, and the direction a change would go.</summary>
    private static readonly (string Phrase, string Tunable, string Direction)[] GateTunables =
    [
        ("waiting for the next sell-off interval", "sell_off.interval_minutes", "lower"),
        ("waiting for the next trade interval", "planet_trade.interval_minutes", "lower"),
        ("no fresh survey of", "sell_off.survey_max_age_hours", "raise")
    ];

    /// <summary>
    /// Whether a kept proposal of this member still holds: "RunPlanetSellOff never ran in the last 1 h" stood beside "Rule RunPlanetSellOff: ran 1"
    /// in one prompt, and the strategist acted on the older line (corp-a, 2026-12-27 05:27). A mate's proposal is judged by its own ledger.
    /// </summary>
    public static bool StillHolds(string proposal, string agentId, IReadOnlyList<RuleStats> stats)
    {
        // A gate that counts as a normal wait since is no proposal either.
        if (IsItsOwnJob(proposal) || proposal.Contains("its top gate was 'no TransWarp drive on", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        Match starved = NeverRan.Match(proposal);
        return !starved.Success || !proposal.StartsWith(agentId + " ", StringComparison.OrdinalIgnoreCase) ||
            !stats.Any(rule => rule.Claimed > 0 && string.Equals(rule.Rule, starved.Groups["rule"].Value, StringComparison.Ordinal));
    }

    /// <summary>
    /// A colonizer whose cycles go to colonists crowds nothing out. Told to "consider lowering it", corp-c's strategist took the duty off its only
    /// colonizer (2026-12-27 13:24).
    /// </summary>
    public static bool IsItsOwnJob(string proposal) =>
        proposal.Contains("(colonizer): RunPlanetRoutine took ", StringComparison.OrdinalIgnoreCase) ||
        // In the evil game, evil play is what a member is for: the strategist was told to lower it for taking 72% of the cycles (2026-12-29).
        proposal.Contains("): PlayEvil took ", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex NeverRan = new(@"(?<rule>\w+) never ran in the last", RegexOptions.Compiled);

    /// <summary>The proposals for a window of ledger stats.</summary>
    public static IReadOnlyList<RuleProposal> Analyze(IReadOnlyList<RuleStats> stats, TimeSpan window)
    {
        var proposals = new List<RuleProposal>();
        string hours = window.TotalHours >= 1 ? $"{window.TotalHours:0.#} h" : $"{window.TotalMinutes:0} min";
        foreach (RuleStats rule in stats)
        {
            RuleDefinition? definition = PolicyRegistry.Rule(rule.Rule);
            if (definition is not { Class: RuleClass.Work } || rule.Claimed > 0 || rule.Blocked.Count == 0)
            {
                continue;
            }
            KeyValuePair<string, int> top = rule.Blocked[0];
            // A routine only the corp CEO runs is not starved on the other members.
            if (top.Value < StarvedGateCount || top.Key.StartsWith(NotThisMembersRoutine, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var tunable = GateTunables.FirstOrDefault(item => top.Key.StartsWith(item.Phrase, StringComparison.OrdinalIgnoreCase));
            if (tunable.Tunable is null && RuleLedger.IsNormalWait(top.Key))
            {
                continue; // the CEO out on its work: "lift the rule" was no answer to that (both corps, 2026-12-26)
            }
            string advice = tunable.Tunable is { } id && PolicyRegistry.Tunable(id) is { } definitionOfTunable
                ? $"The gate points to the tunable {id} (now {definitionOfTunable.Default:0.##} {definitionOfTunable.Unit} by default): {tunable.Direction} it, or lift the rule."
                : "No tunable covers that gate: lift the rule, or the developers should look at the gate.";
            proposals.Add(new RuleProposal($"starved:{rule.Rule}:{top.Key}", "starved-rule", rule.Rule,
                $"{rule.Rule} never ran in the last {hours}; its top gate was '{top.Key}' ({top.Value} cycles). {advice}"));
        }
        int claims = stats.Sum(rule => rule.Claimed);
        if (claims >= CrowdingMinimumClaims)
        {
            RuleStats top = stats.OrderByDescending(rule => rule.Claimed).First();
            double share = (double)top.Claimed / claims;
            if (share >= CrowdingShare && PolicyRegistry.Rule(top.Rule) is { Class: RuleClass.Work } crowder)
            {
                proposals.Add(new RuleProposal($"crowding:{top.Rule}", "crowding-rule", top.Rule,
                    $"{top.Rule} took {share:P0} of the {claims} cycles claimed in the last {hours}; the other work rules got little time. " +
                    (crowder.Holdable ? "Consider lowering it for a while." : "It is upkeep that cannot be held; consider moving it later or check why it keeps claiming.")));
            }
        }
        else if (claims == 0 && stats.Sum(rule => rule.Passed) >= 200)
        {
            proposals.Add(new RuleProposal("idle-member", "idle-member", "cascade",
                $"No rule claimed a cycle in the last {hours} while {stats.Sum(rule => rule.Passed)} passes were counted: the member had nothing to do. " +
                "Check the gates in the ledger and consider a priority that gives it work."));
        }
        return proposals;
    }
}
