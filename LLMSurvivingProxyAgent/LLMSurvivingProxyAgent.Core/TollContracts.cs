namespace LLMSurvivingProxyAgent.Core;

/// <summary>What the client sees at a toll it cannot pay, after a retreat that only reached another post.</summary>
public sealed record TollQuestion(int Corp, long OurFighters, long TheirFighters, int Exits, int Retreats);

/// <summary>What the CEO's model is told before it says what a trapped ship does.</summary>
public sealed record TollContext(
    string You, string OtherCorporation, bool Truce, long? Treasury, long OurFighters, long TheirFighters, int ExitsHere, int RetreatsSoFar,
    IReadOnlyList<string> Choices)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string AgentId { get; init; } = string.Empty;
}

/// <summary>One of <see cref="RivalTolls.Attack"/>, <see cref="RivalTolls.Retreat"/> and <see cref="RivalTolls.Wait"/>, and why.</summary>
public sealed record TollVerdict(string Choice, string Reason);

/// <summary>The model that judges a toll the fixed rules should not settle.</summary>
public interface ITollJudgeProvider
{
    Task<TollVerdict> JudgeAsync(ModelConfiguration configuration, TollContext context, CancellationToken cancellationToken = default);
}
