using System.Text;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Federation comm-link banter (user, 2026-12-24): members taunt rivals and talk with each other on the public channel in
/// words their own model chooses. This class reads the channel from the server's lines and keeps what is said safe: no
/// sector numbers, homes, planets, routes or plans, and nothing that gives away that the speaker is not a human player.
/// </summary>
public static class FedBanter
{
    /// <summary>The game takes 155 characters a line; the model is asked for under 120.</summary>
    public const int MaximumLength = 150;

    // A Fed comm line as the game prints it with compact messages: "F <short name> <text>" (sub-space radio is "R ...").
    private static readonly Regex FedLine = new(@"^F (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);

    // The other radio lines: "R <short name> <text>" on the corp's sub-space channel, "P <short name> <text>" a private hail.
    private static readonly Regex RadioLine = new(@"^R (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);
    private static readonly Regex HailLine = new(@"^P (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);

    private static readonly Regex OwnCorpLine = new(@"^\s*Corp\s+#\s*\d+,\s*(?<name>\S.*?)\s*$", RegexOptions.Compiled);
    private static readonly Regex OtherCorpMention = new(@"belong to Corp#\d+,\s*(?<name>[^)\]]+?)\s*\)", RegexOptions.Compiled);

    // Anything that could place the corp or its plans: sector numbers (and any number past one digit), homes and bases,
    // farm planets, where someone is or is going.
    private static readonly Regex Revealing = new(
        @"\d{2,}|\bsector|\bsect\b|\bhome\b|\bhomes\b|\bbase\b|\bhideout|\blair\b|\bfarm|\bcoordinates|\blocation|\bheading\b|\bheaded\b|" +
        @"\ben route\b|\bbound for\b|\bon my way\b|\bon our way\b|\bwarp(?:ing)? (?:to|into|in)\b|\bgoing to\b|\bnav ?point|\broute\b|\bdeadend|\bdead end|\bbubble",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Travel plans and strength in plain words ("I'll visit Terra tomorrow", "our citadel has a million fighters"): named places,
    // someone of ours going somewhere, and written-out quantities. Withholding a harmless line costs nothing, so this errs wide.
    private static readonly Regex PlansOrStrength = new(
        @"\bterra\b|\bstar ?dock\b|\brylos\b|\balpha centauri\b|\bfed(?:eration)? ?space\b|\bcitadel|\bgenesis\b|" +
        @"\b(?:I|we)(?:'ll|'m|'re|'d)?\b[^.!?]{0,30}\b(?:visit|travel|fly|flying|head|leave|leaving|arriv|return|dock|land(?:ing)?\b|jump|cruis|sail)|" +
        @"\b(?:I|we)(?:'ll| will|'m going| are going|'re going| am going)\b[^.!?]*\b(?:tomorrow|tonight|soon|later|next)\b|" +
        @"\b(?:dozens?|hundreds?|thousands?|millions?|billions?|trillions?)\b|" +
        @"\b(?:two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|\w+teen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)\b" +
        @"[^.!?]{0,20}\b(?:fighters?|shields?|holds?|planets?|ships?|credits?|mines?|torpedo\w*|warps?|hops?|days?|hours?|minutes?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Anything that gives away an automated player, or our own machinery.
    private static readonly Regex Unhuman = new(
        @"\bartificial|\bintelligence\b|\bmachines?\b|\bcomputers?\b|\bprogram(?:s|med|ming)?\b|\balgorithm|\bneural\b|\bnot (?:a )?(?:real )?human\b|\bA\.?I\b|\bbots?\b|\bLLM\b|\blanguage model|\bmodel\b|\bagents?\b|\bprompt|\bautomated|\blearner|\bharness|\bcorp-[ab]\b|\bollama|\bJSON\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The Fed comm, corp radio and private hail lines among the server's lines, newest last, each marked as ours or a corp mate's where it is.</summary>
    public static IReadOnlyList<FedCommLine> Read(
        IEnumerable<(DateTimeOffset At, string Text)> lines,
        string? ownTrader,
        IEnumerable<string> corpMates)
    {
        string[] mates = corpMates.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        var heard = new List<FedCommLine>();
        foreach ((DateTimeOffset at, string text) in lines)
        {
            string channel = CommsChannels.Federation;
            Match match = FedLine.Match(text.Trim());
            if (!match.Success)
            {
                channel = CommsChannels.Corp;
                match = RadioLine.Match(text.Trim());
            }
            if (!match.Success)
            {
                channel = CommsChannels.Hail;
                match = HailLine.Match(text.Trim());
            }
            if (!match.Success)
            {
                continue;
            }
            string sender = match.Groups["sender"].Value;
            heard.Add(new FedCommLine(at, sender, match.Groups["text"].Value.Trim(),
                IsShortNameOf(sender, ownTrader),
                mates.Any(mate => IsShortNameOf(sender, mate)),
                channel));
        }
        return heard;
    }

    /// <summary>The game shows a trader by the first characters of the name.</summary>
    public static bool IsShortNameOf(string sender, string? trader) =>
        !string.IsNullOrWhiteSpace(trader) && sender.Length >= 3 &&
        trader.Replace(" ", string.Empty, StringComparison.Ordinal).StartsWith(sender, StringComparison.OrdinalIgnoreCase);

    /// <summary>Our corporation's name from an Info display ("Corp # 1, Meridian Collective").</summary>
    public static string? OwnCorporation(IEnumerable<string> lines) =>
        lines.Select(line => OwnCorpLine.Match(line)).LastOrDefault(match => match.Success)?.Groups["name"].Value;

    /// <summary>Other corporations named on fighters or planets ("belong to Corp#2, Halcyon Syndicate").</summary>
    public static IEnumerable<string> CorporationsSeen(IEnumerable<string> lines) =>
        lines.SelectMany(line => OtherCorpMention.Matches(line)).Select(match => match.Groups["name"].Value.Trim()).Where(name => name.Length > 0);

    /// <summary>
    /// The model's line made sendable: plain printable ASCII on one line, no leading command character, within the game's
    /// limit. Null when nothing is left, or when it could reveal a place, a plan or a private name, or sound automated.
    /// </summary>
    public static string? Safe(string? said, IEnumerable<string> privateTerms) =>
        Plain(said) is { } line && !Revealing.IsMatch(line) && !PlansOrStrength.IsMatch(line) && !Unhuman.IsMatch(line) &&
        !privateTerms.Any(term => !string.IsNullOrWhiteSpace(term) && term.Length >= 3 &&
                                  line.Contains(term, StringComparison.OrdinalIgnoreCase))
            ? line
            : null;

    /// <summary>
    /// The same for the corp's private radio. Mates may talk about home and the farms; numbers stay out, because the model is
    /// given none and an invented sector or amount would mislead a mate.
    /// </summary>
    public static string? SafeForCorp(string? said) =>
        Plain(said) is { } line && !Unhuman.IsMatch(line) && !Regex.IsMatch(line, @"\d{2,}") ? line : null;

    /// <summary>One line of plain printable ASCII within the game's limit, or null when nothing is left.</summary>
    private static string? Plain(string? said)
    {
        if (string.IsNullOrWhiteSpace(said))
        {
            return null;
        }
        var text = new StringBuilder(said.Length);
        foreach (char character in said.Replace('\r', ' ').Replace('\n', ' '))
        {
            char plain = character switch
            {
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' => '-',
                '\u2026' => '.',
                _ => character
            };
            if (plain is >= ' ' and <= '~' and not '*' and not '^' and not '`')
            {
                text.Append(plain);
            }
        }
        string line = Regex.Replace(text.ToString(), @"\s+", " ").Trim().Trim('"').Trim();
        // A leading ' ` = # / ! would be read as a command; drop such characters.
        line = line.TrimStart('\'', '=', '#', '/', '!', '?', '.', '-', ' ');
        if (line.Length < 2)
        {
            return null;
        }
        if (line.Length > MaximumLength)
        {
            int cut = line.LastIndexOf(' ', MaximumLength);
            line = (cut > MaximumLength / 2 ? line[..cut] : line[..MaximumLength]).TrimEnd();
        }
        return line;
    }
}
