namespace LLMSurvivingProxyAgent.Core;

/// <summary>One line heard on the Federation comm-link. The game shows the sender's short name (its first characters).</summary>
public sealed record FedCommLine(DateTimeOffset At, string Sender, string Text, bool FromSelf, bool FromCorpMate,
    string Channel = CommsChannels.Federation);

/// <summary>
/// Someone the speaker knows (user, 2026-12-26: past conversations are remembered, so the agents can build a rapport with
/// each other and with other players): how long they have talked, what was said before, and the speaker's own note.
/// </summary>
public sealed record CommsAcquaintance(
    string Name,
    string Relation,
    string? FirstSpoke,
    int LinesRemembered,
    IReadOnlyList<string> Earlier,
    string? YourNote);

/// <summary>What the model answers: a line to say, a note to keep about one player, and whether it wants quiet.</summary>
public sealed record FedBanterAnswer(string? Say, string? About = null, string? Remember = null, bool Quiet = false);

/// <summary>
/// What a member may say on the Federation comm-link (user, 2026-12-24: "the models should choose what to say, there should
/// be no canned messages"). It carries only who the speaker is, what was said and whom it knows: no sectors, credits, fighters, planets or
/// plans, so the model has nothing to give away.
/// </summary>
public sealed record FedBanterContext(
    string Speaker,
    string Personality,
    string? Corporation,
    string? Ship,
    string? Alignment,
    IReadOnlyList<string> CorpMates,
    IReadOnlyList<string> RivalCorporations,
    IReadOnlyList<FedCommLine> Heard,
    string Occasion,
    string Channel = CommsChannels.Federation,
    string? YourMessageSettings = null,
    IReadOnlyList<CommsAcquaintance>? People = null,
    bool MayAskForQuiet = false,
    IReadOnlyList<string>? News = null,
    string? Subject = null);

/// <summary>The model that writes a member's Federation comm-link banter and corp radio talk. A null or empty Say means say nothing.</summary>
public interface IFedBanterProvider
{
    Task<FedBanterAnswer?> SpeakAsync(ModelConfiguration configuration, FedBanterContext context, CancellationToken cancellationToken = default);

    /// <summary>The CEO's talks with another corporation's CEO. Null when the provider holds none.</summary>
    Task<TruceAnswer?> TalkTruceAsync(ModelConfiguration configuration, TruceContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<TruceAnswer?>(null);
}
