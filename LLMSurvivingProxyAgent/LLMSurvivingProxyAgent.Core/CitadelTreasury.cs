using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>Citadel treasury arithmetic shared by the worker and the MTC session.</summary>
public static class CitadelTreasury
{
    private static readonly Regex TreasuryHas = new(@"the Treasury has (?<n>[\d,]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A withdrawal that leaves at least <paramref name="keep"/> in the treasury when its live balance is known (observed
    /// 2026-12-01 09:26: the Soyuz drew 1,434,436 sized from a stale balance and left 3,789,229 under the 4M reserve).
    /// </summary>
    public static long CappedWithdrawal(long requested, long? treasuryNow, long keep) =>
        treasuryNow is { } balance ? Math.Max(0, Math.Min(requested, balance - keep)) : Math.Max(0, requested);

    /// <summary>The balance in the citadel's last "You have X credits, and the Treasury has N" line, if any.</summary>
    public static long? LastBalance(IEnumerable<string> lines) =>
        lines.Select(line => TreasuryHas.Match(line))
            .Where(match => match.Success)
            .Select(match => long.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None,
                CultureInfo.InvariantCulture, out long balance) ? (long?)balance : null)
            .LastOrDefault(balance => balance is not null);
}

/// <summary>Reading combat text.</summary>
public static class CombatText
{
    /// <summary>
    /// Whether a round's text says the enemy ship was destroyed. Our own ship's loss is not that (observed 2026-12-01 21:49:
    /// "For getting blown up, you lost 8354 experience points" and "Ferengi Sereb destroyed your Soyuz Destroyer!!!" were
    /// journaled as "the enemy ship was destroyed").
    /// </summary>
    public static bool EnemyDestroyed(IEnumerable<string> lines)
    {
        string[] text = lines.ToArray();
        if (OurShipDestroyed(text) || Captured(text) ||
            text.Any(line => line.Contains("For getting blown up", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return text.Any(line => line.Contains("destroyed the", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("obliterated the target", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("For defeating this", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("ship explodes", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("blown up", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether a round's text says the enemy ship was captured: "The ship is abandoned! Its all yours!" (observed 2026-12-02
    /// 00:51: the Galaxy took Bokton's D'Kora Marauder, and "For defeating this villain" in the same round had it journaled
    /// as destroyed).
    /// </summary>
    public static bool Captured(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("captur", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("is abandoned", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("all yours", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a round's text says our own ship was destroyed.</summary>
    public static bool OurShipDestroyed(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("destroyed your", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("fled in your Escape Pod", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the round's text says the target warped out. With a known target only a line naming it counts: a corp mate
    /// leaving the sector prints the same words (observed 2026-12-01 12:13: "VORTEXCLIMB warps out of the sector." ended a
    /// capture while Vulcan Sewick sat there with 1,554 fighters).
    /// </summary>
    public static bool TargetWarpedOut(IEnumerable<string> lines, string? targetName)
    {
        string? surname = targetName?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return lines.Any(text =>
            text.Contains("warps out of the sector", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(surname) || text.Contains(surname, StringComparison.OrdinalIgnoreCase)));
    }
}
