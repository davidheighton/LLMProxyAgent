using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>When a key may be sent, so that it is not read by the prompt after the one it was meant for.</summary>
public static partial class KeyTiming
{
    /// <summary>
    /// Whether the fighters' toll was refused for want of money. Corp-e's 03, in a pod with 0 credits, paid a rival's toll of 5 over and over
    /// for minutes at "Option? (A,D,I,R,P,S,?)" (2026-12-28 14:17).
    /// </summary>
    public static bool TollRefused(System.Collections.Generic.IEnumerable<string> lines) =>
        System.Linq.Enumerable.Any(lines, line => line.Contains("do not have enough credits", System.StringComparison.OrdinalIgnoreCase));

    /// <summary>How long a yes to the same question is held back: a second sighting of the question within it is the same one.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"\bHow many\b.*\?\s*(?<n>[\d,]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AnsweredAmount();

    /// <summary>
    /// The amount the game took for an answer, from its echo. It ignores each digit that would make the number too large: "175" typed on a planet
    /// with 99 units came out as 17, and with 16 as 15 (corp-c's CEO, 27 loads of 27, 2026-12-27 23:20).
    /// </summary>
    public static int AcceptedAmount(IEnumerable<string> lines, int typed) =>
        lines.Select(line => AnsweredAmount().Match(line)).LastOrDefault(match => match.Success) is { } answer &&
        int.TryParse(answer.Groups["n"].Value, System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out int echoed)
            ? Math.Min(echoed, typed)
            : typed;

    [GeneratedRegex(@"^\s*Command \[.*\]:\[\d+\] \(\?=Help\)\? :\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex WaitingCommandPrompt();

    /// <summary>
    /// Whether the game is back at a waiting Command prompt since a key was sent there. The echo of the key ("... : D") is not
    /// one. A port visit's P sent 55 ms after a sector display took the display's prompt for the end of the visit, and the port
    /// menu stayed open for a minute (corp-a's CEO, 2026-12-26 13:40).
    /// </summary>
    public static bool CommandAnswered(IEnumerable<(DateTimeOffset At, string Text)> prompts, DateTimeOffset sentAt) =>
        prompts.Any(prompt => prompt.At > sentAt && WaitingCommandPrompt().IsMatch(prompt.Text));

    /// <summary>
    /// Whether a prompt was seen before all of it had arrived: a later one starts with the same words and goes on. "Which would you
    /// like? " came 60 ms ahead of its "(1/2/U/Quit)", and the TransWarp drive was not bought (corp-a 02, 2026-12-26 14:11).
    /// </summary>
    public static bool WasCutShort(string seen, IEnumerable<string> later) =>
        seen.Trim().Length > 0 && later.Any(text => text.TrimEnd().Length > seen.TrimEnd().Length &&
                                                    text.StartsWith(seen.TrimEnd(), StringComparison.Ordinal));

    /// <summary>
    /// Whether what looked like a prompt has since been finished as an ordinary line, so it was a display caught half-printed. "Trade-in
    /// Value        :" came just ahead of its "66,469": the sale stopped there and corp-a 02 stood in the shipyards for five minutes (2026-12-27
    /// 01:38). Some twenty scans, purchases and jumps ended the same way in the day before. A real prompt that a fighter report pushes
    /// up into a line is printed again, and that copy is read next.
    /// </summary>
    public static bool BecameALine(string seen, IEnumerable<string> laterLines) =>
        seen.Trim() is { Length: > 0 } text && laterLines.Any(line => line.Trim().StartsWith(text, StringComparison.Ordinal));

    /// <summary>
    /// Whether the prompt is a radio message this ship is just sending: its text is already on the way and the prompt before it comes back.
    /// Corp-c 01's landing and corp-d 01's credit transfers were given up there (2026-12-27 09:09, 09:26, 09:31).
    /// </summary>
    public static bool IsRadioMessageUnderWay(string prompt) =>
        prompt.TrimStart().StartsWith("Sub-space radio", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The key that leaves a tow question nobody answers, or null for any other prompt. Corp-d's CEO sat at the first one for over six
    /// minutes while two back-outs sent nothing (2026-12-27 10:23-10:30). N to it brings the list of empty ships, which Q leaves.
    /// </summary>
    public static string? TowQuestionExit(string prompt) =>
        prompt.Contains("wish to tow a manned ship", StringComparison.OrdinalIgnoreCase) ? "N"
        : prompt.Contains("which ship to tow", StringComparison.OrdinalIgnoreCase) ||
          prompt.Contains("Which ship do you want to tow", StringComparison.OrdinalIgnoreCase) ? "Q"
        : null;

    /// <summary>
    /// Whether an unfinished line is a question though it ends in none of the usual signs: nothing came after it for a second, and it is not the
    /// echo of our own answer. Guido's '"Great, what is it?" >' held corp-f's 02 and corp-e's 03 (2026-12-28 11:18), the second of his questions
    /// to end in a way not seen before.
    /// </summary>
    public static bool IsSettledQuestion(string text, string? lastAnswered, TimeSpan age, bool newerText) =>
        !newerText && age >= TimeSpan.FromSeconds(1) && text.Trim() is { Length: > 0 } line &&
        // The Grimy Trader asks with a bare ">" each time (corp-f's 02, 2026-12-28 11:52): the same line again is a new question, a longer one the echo.
        !(lastAnswered is { Length: > 0 } answered && line.Length > answered.Length && line.StartsWith(answered, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The key that leaves a question of evil play nobody answers, or null for any other prompt. All of corp-e and corp-f's 02 froze at Guido's
    /// question behind the Underground's door: the back-out sent nothing, and the server dropped them only after 24 minutes (2026-12-28 10:24).
    /// </summary>
    public static string? EvilQuestionExit(string prompt) =>
        prompt.Contains("give me a new password", StringComparison.OrdinalIgnoreCase) ||
        prompt.Contains("kill off some Colonists", StringComparison.OrdinalIgnoreCase) ? "N"
        : prompt.Contains("<Underground>", StringComparison.OrdinalIgnoreCase) ||
          prompt.Contains("Planetary Attack Command", StringComparison.OrdinalIgnoreCase) ? "Q"
        // The Grimy Trader: "blank to exit". A half-typed subject ("> Y") goes in with the same Enter; his next bare ">" is then left.
        : System.Text.RegularExpressions.Regex.IsMatch(prompt, @"^\s*>\s*[A-Za-z]{0,12}\s*$") ? string.Empty
        : null;

    /// <summary>
    /// The prompt the ship is at after a fighter encounter that is already answered, or null while the encounter may still be open. The newest
    /// text can be half a key echo ("Command ...: I"), which is no known prompt; the last known one before it counts then. Corp-d's 03, its toll
    /// paid and two Genesis torpedoes aboard, gave up its trip home over that (2026-12-27 10:06), as did nine others that day.
    /// </summary>
    /// <param name="prompts">The recent prompts, oldest first, each with the name of its kind or null when it is not known.</param>
    public static string? PromptAfterEncounter(IReadOnlyList<(string Text, string? Surface)> prompts)
    {
        const string Encounter = "FighterEncounter";
        if (prompts.Count == 0 || prompts[^1].Surface is null && prompts[^1].Text.Contains("Option?", StringComparison.OrdinalIgnoreCase))
        {
            return null; // the question itself, not fully printed yet
        }
        string? last = prompts.LastOrDefault(prompt => prompt.Surface is not null).Surface;
        return string.Equals(last, Encounter, StringComparison.OrdinalIgnoreCase) ? null : last;
    }

    [GeneratedRegex(@"Stop in this sector \([^)]*\)[^\[]*\[N\] \?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex WaitingStopQuestion();

    /// <summary>
    /// Whether the autopilot asks to stop here, with no answer echoed yet. It asks after a toll paid on the way, where the toll's answer waited
    /// for the Command prompt alone: 15 seconds lost, about three times an hour for each colonizer (2026-12-27).
    /// </summary>
    public static bool AsksToStopHere(string prompt) => WaitingStopQuestion().IsMatch(prompt);

    /// <summary>How long a routine waits for the Command prompt before it gives up.</summary>
    public static readonly TimeSpan PromptGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Whether the condition comes true in time. A colonizer was at Terra between two status displays, 0.3 seconds from its prompt, and flew home
    /// empty (corp-d 03, 2026-12-27 18:24, and five times before that day).
    /// </summary>
    public static async Task<bool> WithinAsync(Func<bool> condition, TimeSpan limit, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + limit;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// Whether a question seen now still needs its yes. The toll question was seen as a prompt and 6 ms later in a session
    /// report; the second Y fell on the Command prompt and opened the NavPoint menu (corp-a's CEO, 2026-12-26 13:42).
    /// </summary>
    public static bool MayAnswer(DateTimeOffset seenAt, DateTimeOffset? lastAnsweredAt) =>
        lastAnsweredAt is not { } answered || seenAt - answered > RepeatAfter;
}
