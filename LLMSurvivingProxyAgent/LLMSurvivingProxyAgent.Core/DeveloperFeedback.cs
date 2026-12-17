namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// One note for the developers (2026-12-06): written by a brain (the pilot or the CEO strategist) or by the worker when a
/// rule overrode what the pilot chose. Kept so future development can follow what the brains wanted to do.
/// </summary>
/// <param name="At">When it was recorded (UTC).</param>
/// <param name="AgentId">The member the note came from.</param>
/// <param name="Source">Who wrote it: "pilot", "strategist" or "rules".</param>
/// <param name="Kind">"brain-note" for the model's own words, or "rule-override" when a rule replaced the pilot's choice.</param>
/// <param name="Text">The note itself, in plain words.</param>
/// <param name="Context">The situation the note refers to: the action the brain chose, the rule that replaced it, the sector.</param>
public sealed record DeveloperFeedbackEntry(
    DateTimeOffset At,
    string AgentId,
    string Source,
    string Kind,
    string Text,
    string? Context);
