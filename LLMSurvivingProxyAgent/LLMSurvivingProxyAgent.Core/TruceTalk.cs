using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

public enum TruceMove
{
    Offer,
    Accept,
    Refuse,
    Break
}

/// <summary>What the CEO's model reads before it speaks to another corporation's CEO on the Federation comm-link.</summary>
public sealed record TruceContext(
    string Speaker,
    string Personality,
    string? YourCorporation,
    string TheirCorporation,
    string Relations,
    IReadOnlyList<string> PrivateFacts,
    IReadOnlyList<FedCommLine> Heard,
    string Occasion,
    IReadOnlyList<string> Choices);

/// <summary>The CEO's decision and the line it says for it.</summary>
public sealed record TruceAnswer(string Choice, string? Say, string? Why);

/// <summary>
/// What a line on the comm-link means for a truce. Only the spoken words count, on both sides: the other corporation may be human players,
/// so a truce is offered, agreed and ended by lines anyone would understand.
/// </summary>
public static class TruceTalk
{
    private const string Truce = @"(?:truce|cease-?\s?fire|armistice|peace (?:deal|treaty|pact))";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly Regex Named = new($@"\b{Truce}\b", Options);
    private static readonly Regex Refusal = new(
        $@"\bno (?:deal, no )?{Truce}\b(?! (?:is )?broken)|\b(?:refuse|reject|decline|turn(?:ing)? down|forget|keep(?= your\b)|shove|not interested in)\b[^.!?]{{0,25}}\b{Truce}\b|" +
        $@"\b{Truce}\b[^.!?]{{0,12}}\b(?:refused|rejected|denied|declined)\b", Options);
    private static readonly Regex Ending = new(
        $@"\b{Truce}\b(?:'s| is| has| just)?(?: now| officially)? (?:over|off|done|dead|finished|broken|ended|void)\b|\b{Truce}\b ends?\b|\bno more {Truce}\b|" +
        $@"\b(?:break(?:ing)?|end(?:ing)?|call(?:ing)? off|cancel(?:l?ing)?|tear(?:ing)? up|scrap(?:ping)?|drop(?:ping)?)\b[^.!?]{{0,25}}\b{Truce}\b", Options);
    // "If you break the truce", "don't break the truce", "you broke it": talk about an end, not an end.
    private static readonly Regex NotAnEnd = new(@"\b(?:if|unless|until|when|don't|do not|never|won't|will not|not|you|your|try)\b", Options);
    private static readonly Regex PlainOffer = new($@"\b(?:offer(?:s|ing)?|propos(?:e|es|ing|al)|suggest(?:s|ing)?|call(?:s|ing)? for)\b:? (?:(?!of\b)[\w']+ ){{0,4}}{Truce}\b", Options);
    private static readonly Regex Negation = new(@"\b(?:no|not|never|won't|will not|don't|do not|can't|cannot|wouldn't|doesn't|isn't|aren't)\b", Options);
    private static readonly Regex Condition = new(@"\b(?:if|unless|until)\b", Options);
    private static readonly Regex Agreement = new(@"\b(?:agreed?|accept(?:s|ed)?|deal|done|you have|you've got|you got|shake on)\b", Options);
    private static readonly Regex Proposal = new(
        $@"\b(?:how about|what about|let's|let us|shall we|we want|i want|care for|up for|consider|agree|accept|ready for|time for)\b[^.!]{{0,40}}\b{Truce}\b|\b{Truce}\b[^.!]{{0,30}}\?",
        Options);

    public static bool Mentions(string? line) => line is not null && Named.IsMatch(line);

    /// <summary>The move a line makes; null for any other talk, also talk about a truce.</summary>
    public static TruceMove? Read(string? line)
    {
        if (!Mentions(line))
        {
            return null;
        }
        string text = line!.Replace('\u2019', '\'');
        bool asks = text.Contains('?', StringComparison.Ordinal);
        if (Ending.Match(text) is { Success: true } ending)
        {
            int start = text.LastIndexOfAny(['.', '!', '?', ';'], ending.Index) + 1;
            return asks || NotAnEnd.IsMatch(text[start..ending.Index]) ? null : TruceMove.Break;
        }
        if (Refusal.IsMatch(text) && !asks)
        {
            return TruceMove.Refuse;
        }
        if (PlainOffer.Match(text) is { Success: true } offer)
        {
            // "We will never offer a truce" offers none, and one on a condition is not yet one: agreed to, we would pay their tolls.
            int start = text.LastIndexOfAny(['.', '!', '?', ';', ','], offer.Index) + 1;
            int opens = text.LastIndexOfAny(['.', '!', '?', ';'], offer.Index) + 1;
            int closes = text.IndexOfAny(['.', '!', '?', ';'], offer.Index + offer.Length) is var at && at < 0 ? text.Length : at;
            return Negation.IsMatch(text[start..(offer.Index + offer.Length)]) || Condition.IsMatch(text[opens..closes]) ? null : TruceMove.Offer;
        }
        if (asks && Proposal.IsMatch(text))
        {
            return TruceMove.Offer;
        }
        if (!asks && Agreement.IsMatch(text) && !Regex.IsMatch(text, @"\b(?:if|unless|never|won't|not|don't)\b", RegexOptions.IgnoreCase))
        {
            return TruceMove.Accept;
        }
        return !asks && Regex.IsMatch(text, @"\b(?:if|unless|never|won't|not|don't)\b", RegexOptions.IgnoreCase) || !Proposal.IsMatch(text) ? null : TruceMove.Offer;
    }

    /// <summary>Whether the line says what the CEO chose: "talk" must not make a move by accident.</summary>
    public static bool Fits(string choice, string line) =>
        string.Equals(choice, "talk", StringComparison.OrdinalIgnoreCase)
            ? Read(line) is null
            : Enum.TryParse(choice, ignoreCase: true, out TruceMove move) && Read(line) == move;
}
