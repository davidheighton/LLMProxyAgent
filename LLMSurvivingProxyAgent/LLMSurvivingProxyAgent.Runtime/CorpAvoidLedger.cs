using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The corp's avoided sectors with why each was added, so avoids expire by how dangerous they were (user, 2026-12-02:
/// "alien sectors could remain avoided but open space with a single alien that's probably moved on may not need to remain
/// avoided"). Observed 2026-12-02: 293 sectors avoided, only 30 of them race space; 97 had been avoided for fewer than
/// 1,000 roaming alien fighters (some for one Borg fighter) and 111 had since been seen holding only our own toll fighter.
/// A fresh sighting refreshes an entry; race space never expires.
/// </summary>
public sealed class CorpAvoidLedger
{
    public sealed record Entry(int Sector, AvoidKind Kind, long Fighters, DateTimeOffset ConfirmedAt, string Reason);

    private readonly Dictionary<int, Entry> _entries = [];

    public IReadOnlyCollection<Entry> Entries => _entries.Values;

    public bool TryGet(int sector, out Entry entry) => _entries.TryGetValue(sector, out entry!);

    /// <summary>
    /// Records an "avoid" post; a later post for the same sector replaces the older one. Race space stays race space:
    /// a later, weaker sighting there (a retreat, a fighter stack, an old post) only refreshes it, so permanent territory
    /// never gains a lifetime and expires. Only an "unavoid" removes it.
    /// </summary>
    public Entry Record(int sector, AvoidKind kind, long fighters, DateTimeOffset at, string reason)
    {
        var entry = new Entry(sector, kind, fighters, at, reason);
        if (_entries.TryGetValue(sector, out Entry? known) && known.ConfirmedAt > at)
        {
            return known;
        }
        if (known is { Kind: AvoidKind.RaceSpace } && kind != AvoidKind.RaceSpace)
        {
            entry = known with { ConfirmedAt = at };
        }
        _entries[sector] = entry;
        return entry;
    }

    /// <summary>
    /// Whether a hop leads on through the race space the ship already stands in. Asked only when no clean route is left: the way out of alien
    /// territory goes through more of it, and race space never expires. Corp-d's pod and its 26,541-fighter mate fled into Klingon space and sat
    /// in 13954 for the last quarter of an hour of that game, every exit "avoided" (2026-12-28 04:56-05:11).
    /// </summary>
    public bool LeadsOnThroughRaceSpace(int from, int hop) =>
        _entries.TryGetValue(from, out Entry? here) && here.Kind == AvoidKind.RaceSpace &&
        _entries.TryGetValue(hop, out Entry? next) && next.Kind == AvoidKind.RaceSpace;

    public bool Remove(int sector) => _entries.Remove(sector);

    /// <summary>A race's fighter stack smaller than this is not worth a corp-wide avoid.</summary>
    public const long MinimumAvoidFighters = 500;

    /// <summary>
    /// Whether a sighting is worth a corp-wide avoid. Race space, mines and retreats always are; a race's fighters only from
    /// <see cref="MinimumAvoidFighters"/> up. The ship that saw a smaller stack still refuses to enter it on its own scan,
    /// but the corp does not stop World Trade to avoid it and then rebuild every list when it expires (observed 2026-12-02
    /// 08:23-08:46: avoids for 1, 1, 1, 1 and 50 alien fighters, each stopping every member's World Trade to add it).
    /// </summary>
    public static bool WorthAvoiding(HostileTerritoryEvidence evidence) =>
        evidence.Kind != AvoidKind.RaceFighters || evidence.Fighters >= MinimumAvoidFighters;

    /// <summary>Entries whose lifetime has run out at <paramref name="now"/>; the caller removes them.</summary>
    public IReadOnlyList<Entry> Expired(DateTimeOffset now) =>
        _entries.Values.Where(entry => IsExpired(entry, now)).OrderBy(entry => entry.Sector).ToArray();

    public static bool IsExpired(Entry entry, DateTimeOffset now) =>
        Lifetime(entry.Kind, entry.Fighters) is { } lifetime && now - entry.ConfirmedAt >= lifetime;

    /// <summary>
    /// How long an avoid lasts without a fresh sighting: race space for good; mines and a race's strongholds (20,000+
    /// fighters, e.g. 50,000 Vulcans) two days; smaller fighter stacks hours, down to one hour for a few hundred roaming
    /// fighters that aliens drop and leave; a retreat three hours; an old post with no kind six hours (a later scan
    /// re-adds it with a kind if it is still dangerous).
    /// </summary>
    public static TimeSpan? Lifetime(AvoidKind kind, long fighters) => kind switch
    {
        AvoidKind.RaceSpace => null,
        AvoidKind.Mines => TimeSpan.FromHours(48),
        AvoidKind.RaceFighters when fighters >= 20_000 => TimeSpan.FromHours(48),
        AvoidKind.RaceFighters when fighters >= 5_000 => TimeSpan.FromHours(12),
        AvoidKind.RaceFighters when fighters >= 1_000 => TimeSpan.FromHours(4),
        AvoidKind.RaceFighters => TimeSpan.FromHours(1),
        AvoidKind.Retreat => TimeSpan.FromHours(3),
        _ => TimeSpan.FromHours(6)
    };

    /// <summary>
    /// A sighting worth posting again: the corp has no live entry, or the one it has is past half its lifetime, or this
    /// sighting is more dangerous (race space, or more fighters) than the one on record.
    /// </summary>
    public bool NeedsPost(HostileTerritoryEvidence evidence, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(evidence.Sector, out Entry? known) || IsExpired(known, now))
        {
            return true;
        }
        if (Rank(evidence.Kind, evidence.Fighters) > Rank(known.Kind, known.Fighters))
        {
            return true;
        }
        return Lifetime(known.Kind, known.Fighters) is { } lifetime && now - known.ConfirmedAt >= lifetime / 2;
    }

    private static double Rank(AvoidKind kind, long fighters) =>
        Lifetime(kind, fighters) is { } lifetime ? lifetime.TotalHours : double.MaxValue;

    /// <summary>The body of an "avoid" post: "sector|reason|kind|fighters".</summary>
    public static string FormatPost(HostileTerritoryEvidence evidence) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{evidence.Sector}|{Describe(evidence)}|{evidence.Kind}|{evidence.Fighters}");

    public static string Describe(HostileTerritoryEvidence evidence) => evidence.Kind switch
    {
        AvoidKind.RaceSpace => "race space",
        AvoidKind.Mines => "space mines detonated",
        AvoidKind.RaceFighters => string.Create(CultureInfo.InvariantCulture, $"{evidence.Fighters:N0} alien fighters"),
        AvoidKind.Retreat => "retreated from guarded sector",
        _ => "alien territory (defensive fighters or mines)"
    };

    /// <summary>
    /// Reads an "avoid" post. Posts before the ledger had only "sector|reason": "retreated" is a retreat, "Vulcans
    /// Space: 50,000 fighters" race space, anything else a legacy avoid.
    /// </summary>
    public static bool TryParsePost(string body, out int sector, out AvoidKind kind, out long fighters, out string reason)
    {
        string[] parts = body.Split('|');
        kind = AvoidKind.Legacy;
        fighters = 0;
        reason = parts.Length > 1 ? parts[1] : string.Empty;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out sector) || sector < 1)
        {
            return false;
        }
        if (parts.Length >= 4 &&
            Enum.TryParse(parts[2], ignoreCase: true, out AvoidKind posted) &&
            long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long postedFighters))
        {
            kind = posted;
            fighters = postedFighters;
            return true;
        }
        if (reason.Contains("retreated", StringComparison.OrdinalIgnoreCase))
        {
            kind = AvoidKind.Retreat;
        }
        else if (Regex.IsMatch(reason, @"\w+ Space\b") && !reason.Contains("uncharted", StringComparison.OrdinalIgnoreCase))
        {
            kind = AvoidKind.RaceSpace;
        }
        return true;
    }
}
