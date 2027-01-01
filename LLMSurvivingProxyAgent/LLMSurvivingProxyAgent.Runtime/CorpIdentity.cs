namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// How a corp names itself in the game: the corporation, its ships and its planets. Two corps on one server must not share
/// a name or a naming pattern, so each corp's launcher sets <c>LLMCONTROL_CORP_NAME</c> (and optionally
/// <c>LLMCONTROL_CORP_PREFIX</c>) and every member process picks it up. Without them the original "Meridian Collective" / "MC"
/// names apply.
/// </summary>
public static class CorpIdentity
{
    public const string NameVariable = "LLMCONTROL_CORP_NAME";
    public const string PrefixVariable = "LLMCONTROL_CORP_PREFIX";

    public const string SizeVariable = "LLMCONTROL_TEAM_SIZE";

    /// <summary>
    /// How many members the leader's election waits for: the launcher's count, else five. Corps of three waited five minutes for two
    /// members that do not exist (corp-e, 2026-12-28).
    /// </summary>
    public static int ResolveSize(string? size) => int.TryParse(size, out int members) && members is >= 1 and <= 20 ? members : 5;

    public static string Name { get; private set; } = Resolve(
        Environment.GetEnvironmentVariable(NameVariable), Environment.GetEnvironmentVariable(PrefixVariable)).Name;

    /// <summary>Ship name prefix, at most four characters ("MC"): ship lists show only 15 characters of a name.</summary>
    public static string ShipPrefix { get; private set; } = Resolve(
        Environment.GetEnvironmentVariable(NameVariable), Environment.GetEnvironmentVariable(PrefixVariable)).Prefix;

    /// <summary>The first word of the corp name, used to name planets ("Meridian 02-1530-1").</summary>
    public static string PlanetWord => Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

    /// <summary>Applies a corp name and prefix; a missing prefix is the initials of the name's words.</summary>
    public static void Configure(string? name, string? prefix)
    {
        (Name, ShipPrefix) = Resolve(name, prefix);
    }

    public static (string Name, string Prefix) Resolve(string? name, string? prefix)
    {
        string corpName = string.IsNullOrWhiteSpace(name) ? "Meridian Collective" : name.Trim();
        if (corpName.Length > 30)
        {
            corpName = corpName[..30].Trim();
        }
        string shipPrefix = prefix?.Trim() ?? string.Empty;
        if (shipPrefix.Length == 0)
        {
            shipPrefix = string.IsNullOrWhiteSpace(name)
                ? "MC"
                : new string(corpName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => char.ToUpperInvariant(word[0])).Take(3).ToArray());
        }
        return (corpName, shipPrefix.Length > 4 ? shipPrefix[..4] : shipPrefix);
    }
}
