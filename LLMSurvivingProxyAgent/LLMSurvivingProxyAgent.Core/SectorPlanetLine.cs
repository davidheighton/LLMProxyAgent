using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>A planet in a sector display: "Planets : (M) Farm 1", or "<<<< (M) Farm 1 >>>> (Shielded)" once it has shields.</summary>
public sealed record SectorPlanetLine(char ClassLetter, string Name, bool Shielded)
{
    private static readonly Regex Line = new(
        @"^\s*(?:Planets\s*:\s*)?(?:<<<<\s*)?\((?<class>[A-Z])\)\s*(?<name>.+?)\s*(?<shielded>>>>>.*)?$", RegexOptions.Compiled);

    /// <summary>
    /// The planet on this line, or null. The shield marks are not part of the name: the landing list has the bare one, so a
    /// colonizer that took "Farm 1 >>>> (Shielded)" for a new planet failed to land and was blocked for 15 minutes at a time
    /// (corp-a 02, 2026-12-24 to 26).
    /// </summary>
    public static SectorPlanetLine? Parse(string text) =>
        Line.Match(text) is { Success: true } match
            ? new SectorPlanetLine(match.Groups["class"].Value[0], match.Groups["name"].Value, match.Groups["shielded"].Success)
            : null;
}
