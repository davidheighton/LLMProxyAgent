namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// The game's refusal of a move out of a sector where another ship's Interdictor Generator is on. It answers the M key at once and
/// returns to the Command prompt, so waiting for the destination prompt only ran out the 30 s limit: corp-a's CEO was held in
/// 26571 by corp-b's capture pilot and timed out nine times in six minutes (2026-12-26 12:18-12:24).
/// </summary>
public static class InterdictorText
{
    /// <summary>The failure message of a move that was refused this way.</summary>
    public const string HeldMessage = "An Interdictor Generator in this sector holds the ship; the move was not made.";

    public static bool HoldsShip(string serverLine) =>
        serverLine.TrimStart().StartsWith("An Interdictor Generator in this sector holds you", StringComparison.OrdinalIgnoreCase);
}
