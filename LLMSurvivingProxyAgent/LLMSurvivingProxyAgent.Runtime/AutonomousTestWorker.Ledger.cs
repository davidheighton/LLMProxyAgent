using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

// ------------------------------------------------------------------------------------------------------------
// The per-rule ledger (docs/POLICY_PRIORITY_GAP_ANALYSIS.md, step 1). Counts, for each routine in the decision cascade, the
// cycles it claimed and the cycles it passed, and the gate that stopped it when it names one. No behaviour changes.
// ------------------------------------------------------------------------------------------------------------

public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan LedgerReportEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan LedgerWindow = TimeSpan.FromHours(1);

    private readonly RuleLedger _ruleLedger = new();
    private readonly PolicyValues _policy = new();

    /// <summary>The value in force of a registered tunable (the default until a model changes it).</summary>
    private double Tunable(string id) => _policy.Get(id, DateTimeOffset.UtcNow);

    private static TimeSpan Minutes(double minutes) => TimeSpan.FromMinutes(minutes);
    private DateTimeOffset _nextLedgerReportAt = DateTimeOffset.UtcNow + LedgerReportEvery;

    /// <summary>Runs one rule of the cascade and counts whether it claimed the cycle.</summary>
    private async Task<T> Ledger<T>(string rule, Task<T> run)
    {
        T result = await run.ConfigureAwait(false);
        bool claimed = result is bool flag ? flag : result is not null;
        _ruleLedger.Record(rule, claimed, DateTimeOffset.UtcNow);
        return result;
    }

    private static readonly TimeSpan SlowRuleThreshold = TimeSpan.FromSeconds(20);

    /// <summary>Where the decision cycle is, for the 100 s stuck note: corp-b's CEO sat 100 s a cycle with no input, no slow
    /// routine and almost no model calls, and nothing said where (2026-12-22 18:13-18:23).</summary>
    private volatile string _cycleStage = "starting";

    /// <summary>
    /// Runs a cascade step and counts it (the step runs when this is called, so a held rule never starts). A step slower than
    /// <see cref="SlowRuleThreshold"/> is said in the activity log: corp-b's CEO lost about 140 s a cycle somewhere in the
    /// cascade with nothing logged (2026-12-22 09:03-09:11).
    /// </summary>
    private async Task<T> Ledger<T>(string rule, Func<Task<T>> run)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        _cycleStage = $"in routine {rule}";
        try
        {
            return await Ledger(rule, run()).ConfigureAwait(false);
        }
        finally
        {
            _cycleStage = $"after routine {rule}";
            TimeSpan took = DateTimeOffset.UtcNow - startedAt;
            if (took >= SlowRuleThreshold)
            {
                statusStore?.SetActivity(agentId, $"Slow routine: {rule} took {took.TotalSeconds:0}s");
                logger.LogWarning("Agent {AgentId}: routine {Rule} took {Seconds:0} s.", agentId, rule, took.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// The cascade in the order to try it now: the registry's default order, with the strategist's priority theme and rule levels
    /// moving work rules inside their stretch between safety rules (<see cref="PolicyOrder"/>).
    /// </summary>
    private IReadOnlyList<OrderedRule> OrderedCascade() =>
        PolicyOrder.Order(PolicyRegistry.Rules, _team.StrategyPriority, _policy.Levels(DateTimeOffset.UtcNow), ActivePilotFocus());

    private string? _pilotFocus;
    private DateTimeOffset _pilotFocusUntil;

    /// <summary>The pilot's current nudge, null once it has expired.</summary>
    private string? ActivePilotFocus() => _pilotFocus is not null && DateTimeOffset.UtcNow < _pilotFocusUntil ? _pilotFocus : null;

    /// <summary>Takes the focus the pilot named with its decision (step 5): a short nudge for this member's own rule order.</summary>
    private void NotePilotFocus(string currentAgentId, AutonomousTestActionDecision decision)
    {
        if (PilotFocus.Parse(decision.NextFocus) is not { } focus)
        {
            return;
        }
        _pilotFocus = focus;
        _pilotFocusUntil = DateTimeOffset.UtcNow + PilotFocus.Lasts;
        GateBlocked("PilotFocus", $"pilot wants {focus} next");
    }

    /// <summary>A rule of the favoured groups just ran: the nudge has done its work.</summary>
    private void ConsumePilotFocus(RuleDefinition rule)
    {
        if (_pilotFocus is { } focus && PilotFocus.Focuses.TryGetValue(focus, out string[]? groups) &&
            groups.Contains(rule.Group, StringComparer.OrdinalIgnoreCase))
        {
            _pilotFocus = null;
        }
    }

    /// <summary>A rule says which gate stopped it (a short stable phrase, so counts add up).</summary>
    private void GateBlocked(string rule, string reason) => _ruleLedger.NoteBlocked(rule, reason, DateTimeOffset.UtcNow);

    /// <summary>The ledger's lines for the strategist's digest.</summary>
    private IReadOnlyList<string> LedgerSignals() => WithoutOthersRoutines(CorpStrategist.WorthAnAnswer(_ruleLedger.Lines(DateTimeOffset.UtcNow, LedgerWindow, 20))).Take(8).ToArray();

    /// <summary>
    /// Without the rules stopped only because the routine is the CEO's: said before the CEO knew its own role after a start, it
    /// was read as "the CEO is not home" and became a lesson (corp-b, 2026-12-26).
    /// </summary>
    public static IEnumerable<string> WithoutOthersRoutines(IEnumerable<string> lines) =>
        lines.Where(line => !(line.Contains(": ran 0,", StringComparison.Ordinal) &&
                              line.Contains($"blocked by '{ReflexAnalyst.NotThisMembersRoutine}'", StringComparison.Ordinal)));

    /// <summary>Writes the hour's ledger to the developer feedback file, one line per member, so a starved rule shows.</summary>
    private void ReportRuleLedger(string agentId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now < _nextLedgerReportAt)
        {
            return;
        }
        _nextLedgerReportAt = now + LedgerReportEvery;
        IReadOnlyList<string> lines = _ruleLedger.Lines(now, LedgerWindow, 20);
        if (lines.Count == 0)
        {
            return;
        }
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(now, agentId, "ledger", "rule-ledger",
            string.Join(" ", lines), $"last hour; role {_myRole ?? "none"}"));
    }

    /// <summary>
    /// The first gate that stops a CEO planet routine (the sell-off and planet trade share them), as a short stable phrase.
    /// Mirrors the routines' own gate lists, so the ledger can say why a routine never ran.
    /// </summary>
    private string PlanetRoutineGate(string agentId, int? currentSector, GameSituationReport situation) =>
        !string.IsNullOrWhiteSpace(teamId) && !IsCorpCeo(agentId) ? ReflexAnalyst.NotThisMembersRoutine
        : !allowGameActions ? "game actions off"
        : !CeoFreeToHunt ? "CEO flagship not free (escort, swap, distress or strike)"
        : !_team.CaughtUp ? "corp bus not caught up"
        : TowActive ? "tow active"
        : _flyingInterdictorHunter ? "flying the interdictor"
        : currentSector is null ? "sector unknown"
        : (_team.HomeSector ?? _home?.HomeSector) is null ? "home sector unknown"
        : situation.Snapshot is null ? "no snapshot"
        : GameplayRewardCalculator.IsEscapePod(situation.Snapshot) ? "in an escape pod"
        : gameScriptRunner is not IAutonomousPlanetOperations ? "no planet operations"
        : gameWorldProvider is null ? "no world provider"
        : !IsCommandPromptEligible(situation) ? "no eligible command prompt"
        : "other gate";
}
