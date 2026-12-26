using System.Security.Cryptography;
using System.Text;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// An agent's personality, drawn at birth with its trader name (user, 2026-11-27): a temperament, a way of speaking
/// and a catchphrase. It flavors the agent's corp chatter; the facts in a line never change, only how they are said.
/// </summary>
public sealed record AgentPersonality(string Temperament, string Speech, string Catchphrase)
{
    public static readonly string[] Temperaments = ["cheerful", "gruff", "calm", "anxious", "brash"];
    public static readonly string[] Speeches = ["formal", "terse", "chatty", "salty"];
    public static readonly string[] Catchphrases =
    [
        "Clear skies.", "Credits are king.", "Stay frosty.", "Onward.", "By the Federation!", "Fortune favors the bold.",
        "Mind the warp lanes.", "Fly smart.", "Figs up!", "Keep the lights on at home.", "Another day, another sector.",
        "No guts, no glory.", "Steady as she goes.", "Watch your six.", "The void provides."
    ];

    public string Describe() => $"{Temperament}, {Speech}-spoken; says \"{Catchphrase}\"";

    /// <summary>The way of speaking, without the catchphrase.</summary>
    public string Manner() => $"{Temperament}, {Speech}-spoken";

    /// <summary>"Temperament|speech|catchphrase", for the agent's saved profile.</summary>
    public string Serialize() => $"{Temperament}|{Speech}|{Catchphrase}";

    public static AgentPersonality? Parse(string? saved) =>
        saved?.Split('|') is [var temperament, var speech, var catchphrase] &&
        Temperaments.Contains(temperament) && Speeches.Contains(speech) && catchphrase.Length > 0
            ? new AgentPersonality(temperament, speech, catchphrase)
            : null;

    /// <summary>A fresh personality for a newly born character.</summary>
    public static AgentPersonality Draw(Random? random = null)
    {
        int Pick(int count) => random?.Next(count) ?? RandomNumberGenerator.GetInt32(count);
        return new AgentPersonality(Temperaments[Pick(Temperaments.Length)], Speeches[Pick(Speeches.Length)],
            Catchphrases[Pick(Catchphrases.Length)]);
    }

    /// <summary>
    /// Says a corp chat line in this personality's voice. Deterministic per line, so the same news reads the same way
    /// from the same agent, and the catchphrase comes up about one line in three.
    /// </summary>
    public string Flavor(string line)
    {
        int roll = StableHash(line);
        string text = Speech switch
        {
            "terse" => Terse(line),
            "formal" => line.Replace("you're", "you are", StringComparison.Ordinal)
                            .Replace("I'm", "I am", StringComparison.Ordinal)
                            .Replace("Heads up:", "Advisory:", StringComparison.Ordinal),
            "salty" => line.Replace("fighters", "figs", StringComparison.Ordinal)
                           .Replace("credits", "creds", StringComparison.Ordinal)
                           .Replace("Heads up:", "Oi, heads up:", StringComparison.Ordinal),
            _ => line
        };
        string opener = (Temperament, Speech) switch
        {
            (_, "terse") => string.Empty,
            ("cheerful", _) => Pick(roll, "Good news, crew! ", "Hey team! ", string.Empty),
            ("gruff", _) => Pick(roll, "Listen up. ", string.Empty, "Right. "),
            ("calm", _) => Pick(roll, string.Empty, "Steady now. ", string.Empty),
            ("anxious", _) => Pick(roll, "Careful out there - ", "Um, quick one: ", string.Empty),
            ("brash", _) => Pick(roll, "Ha! ", "Out of the way - ", string.Empty),
            _ => string.Empty
        };
        if (Speech == "chatty" && opener.Length == 0)
        {
            opener = Pick(roll, "So, crew - ", "Quick update: ", "You'll want to hear this: ");
        }
        if (Temperament is "cheerful" or "brash" && text.EndsWith('.'))
        {
            text = text[..^1] + "!";
        }
        string closer = roll % 3 == 0 ? " " + Catchphrase : string.Empty;
        return CorpChat.Clean(opener + text + closer);
    }

    private static string Terse(string line)
    {
        // First sentence (or clause) only: the terse say the news and nothing else.
        int stop = line.IndexOfAny(['.', '!']);
        string first = stop > 0 ? line[..(stop + 1)] : line;
        int colon = first.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && first.StartsWith("Heads up", StringComparison.Ordinal) ? first[(colon + 2)..] : first;
    }

    private static string Pick(int roll, params string[] options) => options[roll % options.Length];

    private static int StableHash(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return BitConverter.ToInt32(hash, 0) & int.MaxValue;
    }
}
