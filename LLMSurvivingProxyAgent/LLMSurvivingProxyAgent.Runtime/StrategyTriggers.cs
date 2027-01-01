using System.Globalization;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// What wakes the CEO's strategist between its regular reviews (user, 2026-12-27: "make the strategist respond to important events, such as a big
/// treasury change, a finished citadel or an attack").
/// </summary>
public sealed class StrategyTriggers
{
    /// <summary>The least time between two calls, however much happens.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromMinutes(10);

    /// <summary>The same event (one sector under attack) wakes the strategist once in this time.</summary>
    public static readonly TimeSpan SameEventRests = TimeSpan.FromMinutes(45);

    public const long SmallestTreasuryMove = 5_000_000;

    private readonly Dictionary<string, DateTimeOffset> _wokenAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pending = [];

    /// <summary>Notes an event; false when the same one woke the strategist a short while ago.</summary>
    public bool Note(string key, string what, DateTimeOffset now)
    {
        if (_wokenAt.TryGetValue(key, out DateTimeOffset at) && now - at < SameEventRests)
        {
            return false;
        }
        _wokenAt[key] = now;
        _pending.Add(what);
        return true;
    }

    /// <summary>A treasury that moved by a quarter since the last review, and by five million at least.</summary>
    public static string? TreasuryMoved(long? before, long? now)
    {
        if (before is not { } then || now is not { } balance || Math.Abs(balance - then) < Math.Max(SmallestTreasuryMove, then / 4))
        {
            return null;
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"The treasury {(balance > then ? "rose" : "fell")} from {then:N0} to {balance:N0} credits since the last review.");
    }

    /// <summary>
    /// Citadels that were built or reached a higher level between two looks at the home sector. A first look says nothing, and a planet the
    /// last look did not list counts only as newly built: a partial landing list made old citadels "reach" their level again (corp-f's two
    /// level 4 citadels, twice on 2026-12-30).
    /// </summary>
    public static IReadOnlyList<string> CitadelsFinished(IReadOnlyList<(string Name, int Level)> before, IReadOnlyList<(string Name, int Level)> now) =>
        before.Count == 0
            ? []
            : now.Where(citadel => before.Where(old => string.Equals(old.Name, citadel.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(old => (int?)old.Level).Max() is { } known ? citadel.Level > known : citadel.Level == 1)
                .Select(citadel => $"The citadel on {citadel.Name} reached level {citadel.Level}.").ToArray();

    /// <summary>What to ask the strategist about now, or null: nothing happened, or the last call is too recent (it is then kept).</summary>
    public string? Take(string? treasury, DateTimeOffset lastCall, DateTimeOffset now)
    {
        if (now - lastCall < Spacing || _pending.Count == 0 && treasury is null)
        {
            return null;
        }
        return Drain(treasury);
    }

    /// <summary>Everything noted since the last call, for a regular review too; null when nothing was.</summary>
    public string? Drain(string? treasury)
    {
        string text = string.Join(" ", _pending.TakeLast(4).Append(treasury).Where(item => item is not null));
        _pending.Clear();
        return text.Length == 0 ? null : text;
    }
}
