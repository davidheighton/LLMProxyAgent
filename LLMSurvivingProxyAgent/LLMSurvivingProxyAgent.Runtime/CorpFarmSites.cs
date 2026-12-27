using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Planet farm sites for the members who do not earn (user, 2026-11-27): "one home sector is good, but multiple home
/// sectors is better. Planets in surrounding sectors or in deep tunnel bubbles are great; the deeper the tunnel the more
/// planets can be farmed, with only a single entryway into the bubble." Sites come first from the home bubble's other
/// sectors (behind the same gate, deepest first), then from the best other one-gate bubbles as backup homes.
/// </summary>
public static class CorpFarmSites
{
    /// <summary>Sites taken inside the home bubble before backup bubbles are used.</summary>
    public const int MaximumHomeBubbleSites = 3;

    /// <summary>Candidate farm sites, best first: home-bubble sectors deepest first, then backup bubbles' deepest sector.</summary>
    public static IReadOnlyList<int> Sites(
        int home, IReadOnlyList<AutonomousHomeCandidate> candidates, IReadOnlyList<int>? homeBubbleSectors = null)
    {
        AutonomousHomeCandidate? homeBubble = candidates.FirstOrDefault(candidate =>
            candidate.HomeSector == home || candidate.SectorsDeepestFirst.Contains(home));
        // The home bubble itself is often missing from the candidates (our own planets stand in it), so it is passed in.
        IReadOnlyList<int> inside = homeBubbleSectors is { Count: > 0 } given
            ? given
            : homeBubble?.SectorsDeepestFirst ?? [];
        var sites = new List<int>(inside
            .Where(sector => sector != home && sector != homeBubble?.GateSector)
            .Take(MaximumHomeBubbleSites));
        foreach (AutonomousHomeCandidate backup in candidates
                     .Where(candidate => !ReferenceEquals(candidate, homeBubble) &&
                                         candidate.HomeSector != home &&
                                         !candidate.SectorsDeepestFirst.Contains(home) &&
                                         !inside.Contains(candidate.HomeSector))
                     .OrderByDescending(candidate => candidate.Score))
        {
            if (!sites.Contains(backup.HomeSector))
            {
                sites.Add(backup.HomeSector);
            }
        }
        return sites;
    }

    /// <summary>
    /// The candidate sites with every held site that is still ours added at the end. The candidate list leaves out a bubble once the corp's own
    /// planets stand in it, so each re-plan sent the farmer to a new empty bubble: corp-a's CEO held 23 sites in 14 hours, launched 224 planets
    /// there and destroyed 153 of them (2026-12-26).
    /// </summary>
    public static IReadOnlyList<int> WithHeldSites(IReadOnlyList<int> sites, IEnumerable<int> held, IReadOnlySet<int> lost) =>
        [.. sites, .. held.Where(site => site > 0 && !lost.Contains(site) && !sites.Contains(site)).Distinct()];

    /// <summary>
    /// One site per farmer. A farmer keeps a site it already holds while that site is still a candidate; the rest take
    /// the best free sites in order.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Assign(
        IReadOnlyList<string> farmers,
        IReadOnlyList<int> sites,
        IReadOnlyDictionary<string, int> current,
        IReadOnlyCollection<int>? homeBubbleSites = null)
    {
        var assigned = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Home-bubble sites are held first; a farmer on a far backup site moves into a free one (observed 2026-11-27: the
        // colonist runs to a backup bubble crossed pirate sectors and cost the defender 40,000 fighters in three hours).
        bool InHomeBubble(int site) => homeBubbleSites?.Contains(site) ?? true;
        int freeHomeSites = sites.Count(site => InHomeBubble(site) && !current.Values.Contains(site));
        foreach (string farmer in farmers)
        {
            if (current.TryGetValue(farmer, out int held) && sites.Contains(held) && !assigned.ContainsValue(held))
            {
                if (!InHomeBubble(held) && freeHomeSites > 0)
                {
                    freeHomeSites--;
                    continue; // takes a free home-bubble site below
                }
                assigned[farmer] = held;
            }
        }
        foreach (string farmer in farmers.Where(farmer => !assigned.ContainsKey(farmer)))
        {
            int free = sites.FirstOrDefault(site => !assigned.ContainsValue(site));
            if (free > 0)
            {
                assigned[farmer] = free;
            }
        }
        return assigned;
    }

    /// <summary>The farm sites inside the home bubble (the first ones <see cref="Sites"/> returns).</summary>
    public static IReadOnlyList<int> HomeBubbleSites(int home, IReadOnlyList<int> homeBubbleSectors) =>
        homeBubbleSectors.Where(sector => sector != home).Take(MaximumHomeBubbleSites).ToArray();

    /// <summary>Corp bus body of a "farm-site" post: "member|sector".</summary>
    public static string Format(string member, int sector) => $"{member}|{sector}";

    public static (string Member, int Sector)? Parse(string body)
    {
        string[] parts = body.Split('|');
        return parts.Length >= 2 && parts[0].Length > 0 && int.TryParse(parts[1], out int sector) && sector >= 0
            ? (parts[0], sector)
            : null;
    }
}
