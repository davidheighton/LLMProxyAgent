using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

public enum TollAnswer
{
    Attack,
    Pay,
    Retreat
}

/// <summary>
/// What a ship does at another corporation's fighters (user, 2026-12-28: "Default should be to attack tolls for other corps unless the CEO's
/// come to a truce agreement"). The scripts keep the same rule in tolls.ts and <see cref="SellStealMoveScript"/>.
/// </summary>
public static class RivalTolls
{
    /// <summary>The parameter of sector 1 in which the TWX scripts find the corporations we have a truce with, as ",2,5,".</summary>
    public const string Parameter = "TRUCE";

    /// <summary>More than this is a guard, not a toll post: the war orders decide about those.</summary>
    public const int LargestPost = 100;

    private static readonly Regex CorpFighters = new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\(belong to Corp#(?<corp>\d+),", RegexOptions.Compiled);
    private static readonly Regex AnyFighters = new(@"^\s*Fighters\s*:\s*[\d,]+\s*\(", RegexOptions.Compiled);

    /// <summary>The other corporation whose fighters the newest sector display shows; null for ours, a lone player's or an alien race's.</summary>
    public static (int Corp, int Fighters)? Guard(IEnumerable<string> lines) =>
        lines.LastOrDefault(line => AnyFighters.IsMatch(line)) is { } newest && CorpFighters.Match(newest) is { Success: true } match &&
        int.TryParse(match.Groups["corp"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int corp) &&
        int.TryParse(match.Groups["n"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int fighters)
            ? (corp, fighters)
            : null;

    public static TollAnswer Answer(bool truce, long ours, long theirs, bool tollOffered)
    {
        TollAnswer peaceful = tollOffered ? TollAnswer.Pay : TollAnswer.Retreat;
        return truce ? peaceful
            : theirs > LargestPost ? TollAnswer.Retreat
            : ours >= theirs * 3 + 10 ? TollAnswer.Attack
            : peaceful; // too weak to fight one fighter: an escape pod must still get home
    }

    /// <summary>
    /// Whether a corporation's post is left standing. Until the agent has said whom it has a truce with, everyone's is: at its login corp-f's CEO
    /// destroyed two posts of a truced corporation, not yet told of the truce (2026-12-30 07:26).
    /// </summary>
    public static bool Peace(IReadOnlySet<int>? truces, int corp) => truces is null || truces.Contains(corp);

    public const string Attack = "attack";
    public const string Retreat = "retreat";
    public const string Wait = "wait";

    /// <summary>After this many retreats in one encounter, going back again is no longer offered: the ship ran to and fro for hours.</summary>
    public const int MostRetreats = 3;

    /// <summary>What a trapped ship can do: attack only a post it wins against.</summary>
    public static IReadOnlyList<string> Choices(long ours, long theirs, int retreats)
    {
        var choices = new List<string>();
        if (theirs <= LargestPost && ours >= theirs * 3 + 10)
        {
            choices.Add(Attack);
        }
        if (retreats < MostRetreats)
        {
            choices.Add(Retreat);
        }
        choices.Add(Wait);
        return choices;
    }

    /// <summary>The warps of the sector last shown.</summary>
    public static int Exits(IEnumerable<string> lines) =>
        lines.LastOrDefault(line => line.Contains("Warps to Sector(s)", StringComparison.OrdinalIgnoreCase)) is { } warps
            ? Regex.Matches(warps[(warps.IndexOf(':') + 1)..], @"\d+").Count
            : 0;

    /// <summary>The largest post a trapped ship destroys to get out when no model judges.</summary>
    public const int TokenPost = 10;

    /// <summary>
    /// What a ship does that could not pay a toll, retreated, and met another post: it is trapped. Corp-f's CEO, down to no credits between two
    /// single fighters of a truced corporation, ran to and fro for almost six hours (2026-12-30). One token post is then destroyed, truce or not
    /// (user, 2026-12-30): the one in a sector with a way onward, so it retreats out of a dead end first. Null: the post is not to be fought.
    /// </summary>
    public static TollAnswer? Trapped(long ours, long theirs, IEnumerable<string> lines, int retreats)
    {
        if (theirs > TokenPost || ours < theirs * 3 + 10)
        {
            return null;
        }
        int exits = Exits(lines);
        return exits >= 2 || retreats >= 2 ? TollAnswer.Attack : TollAnswer.Retreat;
    }

    /// <summary>Fighters to send: one toll fighter has cost a ship up to nine (2026-12-28 18:08).</summary>
    public static int Wave(long ours, long theirs) => (int)Math.Max(1, Math.Min(ours, theirs * 3 + 50));

    public static string Mark(IEnumerable<int> truceCorps)
    {
        string list = string.Join(',', truceCorps.Distinct().Order());
        return list.Length == 0 ? string.Empty : $",{list},";
    }
}
