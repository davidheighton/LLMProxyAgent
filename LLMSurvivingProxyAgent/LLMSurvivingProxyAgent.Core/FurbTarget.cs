using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// The one ship a pirate may destroy for its holds: an empty hull that a corpmate brought (user, 2026-12-29: furbing). The game offers every ship in the
/// sector in turn, our own corporation's too, as "Attack CalaxMiris [1]'s unmanned Colonial HoloShip (0-0) (Y/N)" (read from mombot's
/// combat.ts; not yet seen on Game X). A manned ship, the owner's flagship among them, never matches.
/// </summary>
public static class FurbTarget
{
    private static readonly Regex Offer = new(
        @"^\s*Attack\s+(?<owner>.+?)(?:\s+\[\d+\])?'s?\s+unmanned\s+(?<ship>.+?)\s*(?:\([\d,\s-]*\)\s*)?\(Y/N\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Whether this offer is the empty <paramref name="hull"/> that <paramref name="owner"/> brought.</summary>
    public static bool Matches(string offer, string owner, string hull)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(hull) || Offer.Match(offer) is not { Success: true } match)
        {
            return false;
        }
        string named = match.Groups["owner"].Value;
        return (named.Equals(owner, StringComparison.OrdinalIgnoreCase) || named.EndsWith(' ' + owner, StringComparison.OrdinalIgnoreCase)) && // a rank before it
            match.Groups["ship"].Value.Contains(hull, StringComparison.OrdinalIgnoreCase);
    }
}
