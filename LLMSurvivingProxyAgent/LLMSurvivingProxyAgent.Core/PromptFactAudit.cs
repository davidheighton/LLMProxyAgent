using System.Text;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>The verified facts a prompt is checked against (null = unknown, never a contradiction).</summary>
/// <param name="ScannerInstalled">A Density or Holo scanner is installed (Holo includes density scanning).</param>
/// <param name="Credits">Synchronized credits.</param>
public sealed record PromptFacts(bool? ScannerInstalled, long? Credits);

/// <summary>One instruction the facts contradict.</summary>
public sealed record PromptContradiction(string RuleId, string Why, string Sentence);

/// <summary>
/// Audit of the instructions sent to the LLM each round against the facts sent with them (user, 2026-12-07: "why does the
/// LLM still think 01 and other agents need a scanner"). The static system prompts were written for a first-hour player: they
/// still told every veteran to buy a Density Scanner. A small model follows the instruction over the fact. Each rule here
/// names a family of sentences and the fact that makes them false; <see cref="Apply"/> removes those sentences from the prompt
/// and returns what it removed, so the worker can log the contradiction for the developers. Add a rule whenever a feedback
/// note or a loop pass finds the model following an instruction the facts have outdated.
/// </summary>
public static class PromptFactAudit
{
    private sealed record Rule(string Id, string Why, Regex Sentence, Func<PromptFacts, bool> Contradicted);

    private static readonly Regex ScannerAcquisition = new(
        @"neither scanner|neither (?:Density|Holo)|before either scanner|buy and verify the\s+Density|prioritize the Density Scanner|" +
        @"for the Density Scanner|buying Density|first scanner|scannerFunding|unaffordable scanner|scanner budget|" +
        @"scanner is absent|scanner prompt|needed for the scanner|toward StarDock before|Do not resume StarDock travel|" +
        @"fast-start|first-login FedSpace|bootstrap income",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AlreadyNegative = new(
        @"\bdo not (?:buy|purchase|choose|start|stop)\b|\bnever\b|requires verified|is available only",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Rule[] Rules =
    [
        new("scanner-already-owned",
            "the ship already has a Density or Holo scanner (Holo includes density scanning); no scanner is to be bought or funded",
            ScannerAcquisition,
            facts => facts.ScannerInstalled is true),
        new("funding-reached",
            "the ship holds over 1,000,000 credits; the early-game scanner funding trades are over",
            new Regex(@"unaffordable scanner|bootstrap income|fund the first scanner|scanner funding", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            facts => facts.Credits is >= 1_000_000)
    ];

    private static readonly Regex SentenceBreak = new(@"(?<=[.!?])(\s+)(?=\S)", RegexOptions.Compiled);

    /// <summary>Returns the prompt without the sentences the facts contradict, and the sentences removed.</summary>
    public static (string Prompt, IReadOnlyList<PromptContradiction> Removed) Apply(string prompt, PromptFacts facts)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.ScannerInstalled is not true && facts.Credits is not >= 1_000_000)
        {
            return (prompt, []);
        }
        var removed = new List<PromptContradiction>();
        var result = new StringBuilder(prompt.Length);
        int position = 0;
        foreach (Match gap in SentenceBreak.Matches(prompt).Cast<Match>().Append(null!))
        {
            int end = gap is null ? prompt.Length : gap.Index;
            string sentence = prompt[position..end];
            Rule? broken = Rules.FirstOrDefault(rule =>
                rule.Contradicted(facts) && rule.Sentence.IsMatch(sentence) && !AlreadyNegative.IsMatch(sentence));
            if (broken is null)
            {
                result.Append(sentence);
                if (gap is not null)
                {
                    result.Append(gap.Value);
                }
            }
            else
            {
                removed.Add(new PromptContradiction(broken.Id, broken.Why, Regex.Replace(sentence.Trim(), @"\s+", " ")));
            }
            position = gap is null ? prompt.Length : gap.Index + gap.Length;
        }
        return (result.ToString(), removed);
    }

    /// <summary>Where contradictions are written (the runtime points it at the developer feedback file).</summary>
    public static Action<DeveloperFeedbackEntry>? Sink { get; set; }

    private static readonly Dictionary<string, DateTimeOffset> LastLogged = new(StringComparer.Ordinal);
    // The same removal repeats every round for a veteran (455 entries in two days, 2026-12-18): once per six hours is enough.
    private static readonly TimeSpan LogEvery = TimeSpan.FromHours(6);

    /// <summary>Writes each contradiction to the developer feedback file, once per rule per agent per six hours.</summary>
    public static void Log(string agentId, string promptName, IReadOnlyList<PromptContradiction> removed)
    {
        foreach (IGrouping<string, PromptContradiction> group in removed.GroupBy(item => item.RuleId))
        {
            string key = $"{agentId}|{promptName}|{group.Key}";
            lock (LastLogged)
            {
                if (LastLogged.TryGetValue(key, out DateTimeOffset last) && DateTimeOffset.UtcNow - last < LogEvery)
                {
                    continue;
                }
                LastLogged[key] = DateTimeOffset.UtcNow;
            }
            PromptContradiction first = group.First();
            Sink?.Invoke(new DeveloperFeedbackEntry(
                DateTimeOffset.UtcNow, agentId, "audit", "prompt-contradiction",
                $"The {promptName} prompt carried {group.Count()} instruction(s) the facts contradict ({first.Why}); removed. First: {first.Sentence}",
                group.Key));
        }
    }
}
