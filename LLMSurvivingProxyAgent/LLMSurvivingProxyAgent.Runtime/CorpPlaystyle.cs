using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Which side a corp plays (user, 2026-12-28: "dedicate this game to learning evil play, both corps"). The launcher sets
/// <c>LLMCONTROL_PLAYSTYLE</c> from the corp's <c>playstyle</c> in corps.json and every member process picks it up; without it a corp
/// plays the good side as before.
/// </summary>
public static class CorpPlaystyle
{
    public const string Variable = "LLMCONTROL_PLAYSTYLE";

    /// <summary>
    /// The alignment an evil member works down to. The classic rule opens Rob and Steal at -100; not yet confirmed on Game X.
    /// </summary>
    public const long StealAlignment = -100;

    /// <summary>Planets made at home raise alignment (+10 each), so an evil corp makes them only with this much to spare.</summary>
    public const long PlanetMakingAlignment = -200;

    public static bool Evil { get; } = IsEvil(Environment.GetEnvironmentVariable(Variable));

    public static bool IsEvil(string? playstyle) => string.Equals(playstyle?.Trim(), "evil", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a member still has to lose alignment.</summary>
    public static bool MustTurn(bool evil, long? alignment) => evil && alignment > StealAlignment;

    /// <summary>
    /// Whether the member may start losing alignment: the corp is founded and joined first (user, 2026-12-28), since a member whose side is
    /// opposite the CEO's is put out of the corporation. A corp that cannot be formed holds nobody back for more than 90 minutes.
    /// </summary>
    public static bool MayTurn(bool hasTeam, bool inCorp, TimeSpan running) => !hasTeam || inCorp || running >= TimeSpan.FromMinutes(90);

    /// <summary>Whether routines that raise alignment (planet making) may run.</summary>
    public static bool MayMakePlanets(bool evil, long? alignment) => !evil || alignment <= PlanetMakingAlignment;

    /// <summary>
    /// Whether an alien's rank makes it prey. The good side hunts criminal ranks. The evil side hunts the others, whose defeat lowers
    /// alignment (Bajoran Chief Warrant Officer -523, Vulcan Lieutenant J.G. -2,500 in earlier games), and never in FedSpace. A pilot
    /// without a rank (Species 8472) raised alignment by thousands, so it is nobody's prey here.
    /// </summary>
    public static bool IsPrey(bool evil, string rank, bool criminal, bool federationSpace) =>
        evil ? !criminal && !federationSpace && !string.IsNullOrWhiteSpace(rank) : criminal;

    /// <summary>
    /// Whether dumping colonists is still worth a trip: untried, or it cost alignment. Two loads that cost none end it, and the port attacks
    /// take over.
    /// </summary>
    public static bool ColonistsWorthDumping(int measuredDumps, long alignmentLost) => measuredDumps < 2 || alignmentLost > 0;

    /// <summary>What the strategist is told about the corp's side; null for a good corp.</summary>
    public static string? Describe(bool evil, IReadOnlyDictionary<string, long> alignments) => !evil ? null :
        "evil: this game is for learning evil play. Members below " + StealAlignment + " alignment can steal from ports. " +
        (alignments.Count == 0
            ? "No alignment has been read yet."
            : string.Join(", ", alignments.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key} {pair.Value} ({(pair.Value > StealAlignment ? "still turning" : "evil")})")) + ".");
}
