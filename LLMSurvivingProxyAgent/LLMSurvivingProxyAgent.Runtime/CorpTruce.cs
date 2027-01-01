using System.Globalization;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

public enum TruceStatus
{
    None,
    WeOffered,
    TheyOffered,
    Agreed
}

/// <summary>
/// Where we stand with another corporation (user, 2026-12-28): its toll fighters are attacked by default; once the CEOs have agreed on a truce
/// they are paid, until one of the CEOs says that it is over.
/// </summary>
public sealed record CorpTruce(int Corp, string Name, TruceStatus Status, DateTimeOffset Since, string Speaker = "")
{
    /// <summary>
    /// Whether a line of this speaker counts. Whoever offered or agreed for the other side speaks for it while that stands: a stranger who
    /// names the corporation ends no truce.
    /// </summary>
    public bool Heeds(string speaker, DateTimeOffset at) =>
        At(at) == TruceStatus.None || Speaker.Length == 0 || CommsMemory.SamePerson(speaker, Speaker);

    /// <summary>An offer nobody answered is forgotten.</summary>
    public static readonly TimeSpan OfferLasts = TimeSpan.FromHours(3);

    /// <summary>An unanswered offer may be made again after this long.</summary>
    public static readonly TimeSpan OfferRepeats = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether their line leaves us with a truce they may not know of: they still offer one. Then we say that it stands, or we pay tolls while
    /// they shoot.
    /// </summary>
    public bool NeedsOurWord(TruceMove move) => move == TruceMove.Offer && Status == TruceStatus.Agreed;

    /// <summary>How long a ship may go on attacking after its CEO agreed: a script that is running keeps the orders it began with.</summary>
    public static readonly TimeSpan SpreadsWithin = TimeSpan.FromMinutes(10);

    /// <summary>A fresh truce is kept at least this long, unless the other side attacks.</summary>
    public static readonly TimeSpan KeptAtLeast = TimeSpan.FromHours(1);

    public TruceStatus At(DateTimeOffset now) =>
        Status is TruceStatus.WeOffered or TruceStatus.TheyOffered && now - Since > OfferLasts ? TruceStatus.None : Status;

    /// <summary>The state after a move. Two offers that cross are an agreement: each side then has the other's word.</summary>
    public CorpTruce After(TruceMove move, bool ours, DateTimeOffset at, string speaker = "")
    {
        TruceStatus now = At(at);
        TruceStatus next = (move, now) switch
        {
            (TruceMove.Refuse or TruceMove.Break, _) => TruceStatus.None,
            (_, TruceStatus.Agreed) => TruceStatus.Agreed,
            (_, TruceStatus.TheyOffered) when ours => TruceStatus.Agreed,
            (_, TruceStatus.WeOffered) when !ours => TruceStatus.Agreed,
            (TruceMove.Accept, _) when ours => now, // there is nothing to accept
            _ => ours ? TruceStatus.WeOffered : TruceStatus.TheyOffered
        };
        bool repeated = move == TruceMove.Offer && next is TruceStatus.WeOffered or TruceStatus.TheyOffered;
        string spoke = next == TruceStatus.None ? "" : ours || speaker.Length == 0 ? now == TruceStatus.None ? "" : Speaker : speaker;
        return next == Status && !repeated && spoke == Speaker ? this
            : this with { Status = next, Since = next == Status && !repeated ? Since : at, Speaker = spoke };
    }

    /// <summary>What the CEO may say now.</summary>
    public IReadOnlyList<string> Choices(DateTimeOffset now, bool attacked, bool wantsWar) => At(now) switch
    {
        TruceStatus.TheyOffered => ["accept", "refuse", "talk", "silent"],
        // Their CEO may have been away: corp-f's was logged off when corp-e's first offer went out (2026-12-28 22:19).
        TruceStatus.WeOffered => now - Since >= OfferRepeats ? ["offer", "talk", "silent"] : ["talk", "silent"],
        TruceStatus.Agreed => attacked || wantsWar || now - Since >= KeptAtLeast ? ["break", "talk", "silent"] : ["talk", "silent"],
        _ => ["offer", "talk", "silent"]
    };

    public string Describe(DateTimeOffset now) => At(now) switch
    {
        TruceStatus.Agreed => $"truce with {Name} since {Since.UtcDateTime:HH:mm} UTC: our ships pay its tolls and leave its ships and planets alone",
        TruceStatus.WeOffered => $"no truce with {Name}: we offered one and wait for an answer; its toll fighters are attacked until then",
        TruceStatus.TheyOffered => $"no truce with {Name}: it offered one and waits for our answer; its toll fighters are attacked until then",
        _ => $"no truce with {Name}: its toll fighters are attacked"
    };

    /// <summary>The bus form: "corp|status|since|name|their speaker".</summary>
    public string Encode() => string.Create(CultureInfo.InvariantCulture,
        $"{Corp}|{Status}|{Since.UtcDateTime:O}|{Name.Replace('|', '/')}|{Speaker.Replace('|', '/')}");

    public static CorpTruce? Decode(string body) =>
        body.Split('|') is [var corp, var status, var since, var name, .. var spoke] && spoke.Length <= 1 &&
        int.TryParse(corp, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
        Enum.TryParse(status, out TruceStatus known) && Enum.IsDefined(known) &&
        DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at)
            ? new CorpTruce(number, name, known, at, spoke.Length == 1 ? spoke[0] : "")
            : null;

    /// <summary>The corporation a speaker outside ours stands for: the one the line names, else the only one we know. Null when it could be several.</summary>
    public static int? SpeaksFor(string line, IReadOnlyDictionary<int, string> others)
    {
        if (others.Count == 1)
        {
            return others.Keys.First();
        }
        int[] named = others.Where(corp => line.Contains(corp.Value, StringComparison.OrdinalIgnoreCase)).Select(corp => corp.Key).ToArray();
        return named.Length == 1 ? named[0] : null;
    }
}
