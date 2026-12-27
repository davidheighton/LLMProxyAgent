namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// Tells an alien from a player in a fighter report. The game puts the race before an alien's name ("Bajoran Basso Kag's Impulse
/// Ship entered sector.") and gives a player's bare name ("Vexalax's Galaxy StarShip entered sector."). Corp-a's capture pilot
/// chased two rival players across the map as "reported aliens" while the corp's posture was defensive (2026-12-26 09:39-10:02).
/// </summary>
public static class AlienNames
{
    // The races "on the move" in Game X's player list, the short forms its displays use, and the others known from this server.
    private static readonly string[] Races =
    [
        "Bajoran", "Borg", "Breen", "Cardassian", "Cardassi", "Dominion", "Ferengi", "Gorn", "Hirogen", "Jem'Hadar", "Kazon", "Klingon",
        "Maquis", "Orion", "Romulan", "Romulen", "Species 8472", "Tholian", "Vidiian", "Vulcan"
    ];

    /// <summary>Whether a name as a fighter report gives it is an alien's: it starts with a race and has a name after it.</summary>
    public static bool IsAlien(string? reportedName) =>
        reportedName?.Trim() is { Length: > 0 } name &&
        Races.Any(race => name.StartsWith(race + " ", StringComparison.OrdinalIgnoreCase));
}
