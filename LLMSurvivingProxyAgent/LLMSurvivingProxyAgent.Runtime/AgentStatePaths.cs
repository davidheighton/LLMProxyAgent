namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Where the agents keep what they learned about one game: sector lists, planet records, refresh markers, developer feedback
/// and the ship catalog. A corp's files go under <c>games\&lt;team id&gt;</c>, so a new game does not inherit the last one's
/// sector numbers and hull stats (Game X, 2026-12-16). Without a team id the old shared folders are used.
/// </summary>
public static class AgentStatePaths
{
    /// <summary>Overrides the data folder; the tests set it so they never write into the real one.</summary>
    public const string RootVariable = "LLMSPA_STATE_ROOT";

    public static string Root => Environment.GetEnvironmentVariable(RootVariable) is { Length: > 0 } root
        ? root
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LLMSurvivingProxyAgent");

    public static string Feedback => Path.Combine(GameRoot(Root, TeamIdFrom(Environment.GetCommandLineArgs())), "feedback");

    public static string Catalog => Path.Combine(GameRoot(Root, TeamIdFrom(Environment.GetCommandLineArgs())), "catalog");

    public static string GameRoot(string root, string? teamId) =>
        teamId is null ? root : Path.Combine(root, "games", teamId);

    /// <summary>The "--team-id" an MTC was started with, or null. A value that is not a plain folder name is ignored.</summary>
    public static string? TeamIdFrom(IReadOnlyList<string> args)
    {
        for (int index = 0; index < args.Count; index++)
        {
            string? value =
                args[index].StartsWith("--team-id=", StringComparison.OrdinalIgnoreCase) ? args[index]["--team-id=".Length..]
                : string.Equals(args[index], "--team-id", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Count ? args[index + 1]
                : null;
            if (value is { Length: > 0 and <= 64 } && value[0] != '.' &&
                value.All(letter => char.IsLetterOrDigit(letter) || letter is '.' or '_' or '-'))
            {
                return value;
            }
        }
        return null;
    }
}
