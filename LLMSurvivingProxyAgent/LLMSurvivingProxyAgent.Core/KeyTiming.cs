using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>When a key may be sent, so that it is not read by the prompt after the one it was meant for.</summary>
public static partial class KeyTiming
{
    /// <summary>How long a yes to the same question is held back: a second sighting of the question within it is the same one.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(2);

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
    /// Whether a question seen now still needs its yes. The toll question was seen as a prompt and 6 ms later in a session
    /// report; the second Y fell on the Command prompt and opened the NavPoint menu (corp-a's CEO, 2026-12-26 13:42).
    /// </summary>
    public static bool MayAnswer(DateTimeOffset seenAt, DateTimeOffset? lastAnsweredAt) =>
        lastAnsweredAt is not { } answered || seenAt - answered > RepeatAfter;
}
