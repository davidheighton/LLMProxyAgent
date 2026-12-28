namespace LLMSurvivingProxyAgent.Core;

/// <summary>Where a line was said. Private hails are remembered only by the member that heard them.</summary>
public static class CommsChannels
{
    public const string Federation = "fed";
    public const string Corp = "corp";
    public const string Hail = "hail";
}

/// <summary>One remembered line of conversation. The game shows other traders by a short name (its first characters).</summary>
public sealed record CommsLine(
    long Id,
    DateTimeOffset At,
    string Channel,
    string Speaker,
    string Text,
    string HeardBy);

/// <summary>What one member remembers about another player, in its own words.</summary>
public sealed record CommsNote(string About, string Note, DateTimeOffset UpdatedAt);

/// <summary>
/// The member's own message settings as the game last showed them (Computer, Personal Settings). Null is not known yet:
/// the game keeps these settings between logins, so a new session must look before it trusts them.
/// </summary>
public sealed record CommsSettings(bool? Silenced = null, bool? FederationOn = null, bool? HailsOn = null, int? Channel = null)
{
    /// <summary>In plain words, for the member's own model and the status display. The channel number is private.</summary>
    public string Describe() =>
        (Silenced switch
        {
            true => "ALL messages are silenced: you hear nobody",
            false => "messages are on",
            null => "whether messages are silenced is not known yet"
        }) +
        (FederationOn == false ? "; the Federation comm-link is switched off" : string.Empty) +
        (HailsOn == false ? "; private hails are switched off" : string.Empty) +
        (Channel == 0 ? "; the corp radio is switched off" : string.Empty);
}
