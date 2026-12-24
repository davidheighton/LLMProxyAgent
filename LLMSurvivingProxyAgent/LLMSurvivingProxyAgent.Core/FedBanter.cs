namespace LLMSurvivingProxyAgent.Core;

/// <summary>One line heard on the Federation comm-link. The game shows the sender's short name (its first characters).</summary>
public sealed record FedCommLine(DateTimeOffset At, string Sender, string Text, bool FromSelf, bool FromCorpMate);

/// <summary>
/// What a member may say on the Federation comm-link (user, 2026-12-24: "the models should choose what to say, there should
/// be no canned messages"). It carries only who the speaker is and what was said: no sectors, credits, fighters, planets or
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
    string Occasion);

/// <summary>The model that writes a member's Federation comm-link banter. Null or empty means stay quiet.</summary>
public interface IFedBanterProvider
{
    Task<string?> SpeakAsync(ModelConfiguration configuration, FedBanterContext context, CancellationToken cancellationToken = default);
}
