using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MTC;

/// <summary>
/// Checks on the keys the agent sends. On 2026-12-25 13:07 a radio line was sent while World Trade was sending its own keys: the radio
/// key took the script's next key, the ship's computer opened, and the line's own letters chose "B" (self-destruct) and answered "Y".
/// The Galaxy, 318,211 experience and 16M credits were gone.
/// </summary>
internal static class GameKeySafety
{
    private static readonly Regex SelfDestructKeys = new(@"^\s*C\s*B\s*Y", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SelfDestructFromComputer = new(@"B.*Y", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Why these keys may not be sent at this prompt (its text as the game shows it, not the short label: that is blank for a question
    /// the decoder does not know), or null. The agent never has a reason to destroy its own ship.
    /// </summary>
    public static string? SelfDestructRefusal(string? promptText, string keys)
    {
        string prompt = promptText?.Trim() ?? string.Empty;
        bool blocked =
            prompt.Contains("ARE YOU SURE CAPTAIN", StringComparison.OrdinalIgnoreCase) ? keys.Contains('y', StringComparison.OrdinalIgnoreCase)
            : prompt.StartsWith("Computer command", StringComparison.OrdinalIgnoreCase) ? SelfDestructFromComputer.IsMatch(keys)
            : SelfDestructKeys.IsMatch(keys);
        return blocked ? "Refused: these keys could start or confirm the ship's self-destruct." : null;
    }

    /// <summary>Why the radio must stay quiet, or null: a running script's keys and the message would mix.</summary>
    public static string? RadioRefusal(IReadOnlyList<string> runningScripts) =>
        runningScripts.Count == 0 ? null : $"The radio stays quiet while {string.Join(", ", runningScripts)} is running.";

    /// <summary>The radio key and the message as one write, so that nothing else can be typed between them.</summary>
    public static string RadioKeys(char radioKey, string message) => radioKey + message;
}
