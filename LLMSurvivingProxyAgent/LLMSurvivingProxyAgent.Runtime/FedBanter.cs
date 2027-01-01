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

    /// <summary>
    /// The line without its speaker's introduction and character sheet: "I'm MirisBrenix, part of the Meridian Collective. I'm gruff, terse, and I
    /// say 'Credits are king.'", told to its own corp mates (2026-12-27 22:15; three of twenty lines began so). Null when nothing else was said.
    /// A rule in the prompt made no difference in a trial.
    /// </summary>
    public static string? WithoutIntroduction(string line, string speaker, string manner)
    {
        string[] traits = manner.Split([' ', ',', '-'], StringSplitOptions.RemoveEmptyEntries).Where(word => word.Length > 3 && word != "spoken").ToArray();
        string kept = string.Join(' ', Regex.Split(line.Trim(), @"(?<=[.!?]['""]?)\s+").Where(sentence =>
            !Regex.IsMatch(sentence, @"^\W*(?:\w+[,!]?\s+){0,2}(?:I['’]?m|I am|This is)\s+" + Regex.Escape(speaker) + @"\b", RegexOptions.IgnoreCase) &&
            !(Regex.IsMatch(sentence, @"\bI(?:['’]?m| am)\b", RegexOptions.IgnoreCase) &&
              traits.Any(trait => Regex.IsMatch(sentence, $@"\b{Regex.Escape(trait)}\b", RegexOptions.IgnoreCase)))));
        return kept.Length > 0 ? kept : null;
    }

    // A Fed comm line as the game prints it with compact messages: "F <short name> <text>" (sub-space radio is "R ...").
    private static readonly Regex FedLine = new(@"^F (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);

    // The other radio lines: "R <short name> <text>" on the corp's sub-space channel, "P <short name> <text>" a private hail.
    private static readonly Regex RadioLine = new(@"^R (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);
    private static readonly Regex HailLine = new(@"^P (?<sender>[A-Za-z0-9_.\-]{1,12}) (?<text>\S.*)$", RegexOptions.Compiled);

    private static readonly Regex OwnCorpLine = new(@"^\s*Corp\s+#\s*\d+,\s*(?<name>\S.*?)\s*$", RegexOptions.Compiled);
    private static readonly Regex OtherCorpMention = new(@"belong to Corp#(?<corp>\d+),\s*(?<name>[^)\]]+?)\s*\)", RegexOptions.Compiled);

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

    // Stage directions, not speech: "[keep a light tone and add a joke or something]" went out on the public channel (2026-12-26 09:53).
    private static readonly Regex StageDirection = new(@"[\[\]{}<>]|\blight tone\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A remembered line that is an instruction read aloud: shown to a model again, it is copied again.</summary>
    public static bool IsStageDirection(string line) => StageDirection.IsMatch(line);

    /// <summary>
    /// Whether a line says again what one of these already said. By 2026-12-26 10:26 all six members were passing round "Hail
    /// the Meridians! We've got the skills, let's keep things light and on track!". Short lines may share their few words.
    /// </summary>
    public static bool Echoes(string line, IEnumerable<string> said)
    {
        HashSet<string> words = CorpStrategist.LessonWords(line);
        return said.Any(other =>
        {
            HashSet<string> theirs = CorpStrategist.LessonWords(other);
            int fewest = Math.Min(words.Count, theirs.Count);
            return fewest < 4
                ? string.Equals(line.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase)
                : words.Count(theirs.Contains) >= Math.Ceiling(fewest * 0.7);
        });
    }

    /// <summary>
    /// Whether a line takes over five words in a row from one of these. New first halves got past <see cref="Echoes"/>: "colder than my last
    /// meal" and "see who's actually burning tonight" went round five members and both channels (2026-12-27 05:13-05:26).
    /// </summary>
    public static bool BorrowsPhrase(string line, IEnumerable<string> said)
    {
        const int run = 5;
        string[] words = Spoken(line);
        HashSet<string> phrases = Enumerable.Range(0, Math.Max(0, words.Length - run + 1))
            .Select(start => string.Join(' ', words[start..(start + run)])).ToHashSet(StringComparer.Ordinal);
        return phrases.Count > 0 && said.Select(other => $" {string.Join(' ', Spoken(other))} ")
            .Any(other => phrases.Any(phrase => other.Contains($" {phrase} ", StringComparison.Ordinal)));
    }

    private static string[] Spoken(string line) =>
        Regex.Matches(line.Replace('\u2019', '\'').ToLowerInvariant(), "[a-z0-9']+").Select(match => match.Value).ToArray();

    private static readonly Regex ContentWord = new(@"[a-z']{3,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> PlainWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "that", "this", "with", "have", "your", "you're", "from", "what", "when", "where", "they", "them", "then", "there", "just", "like",
        "the", "and", "you", "our", "for", "are", "was", "but", "not", "now", "out", "all", "can", "got", "get", "has", "had", "who", "how",
        "why", "its", "she", "him", "her", "his", "any", "too", "yes", "aye", "one", "let",
        "been", "were", "will", "would", "could", "some", "about", "we've", "we're", "let's", "who's", "it's", "i've", "don't", "ain't"
    };

    /// <summary>
    /// The words the last lines keep coming back to: each in at least four different ones of the newest forty. The names of the
    /// speakers do not count, as people are meant to call each other by name.
    /// </summary>
    public static IReadOnlySet<string> WornWords(IEnumerable<string> lines, IEnumerable<string> names)
    {
        string[] people = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return lines.TakeLast(40).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(line => Content(line).Distinct(StringComparer.OrdinalIgnoreCase))
            .Where(word => !people.Any(name => name.StartsWith(word, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(word => word, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 4)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The jokes that ran for hours, though the newest lines have left them: words in a fifth of the last three hundred. Two hours after the
    /// fridge joke had worn out, the notes kept from it ("fridge jokes are a running gag") were shown again and three members told it anew
    /// (2026-12-28 01:01).
    /// </summary>
    public static IReadOnlySet<string> OldJokes(IEnumerable<string> lines, IEnumerable<string> names)
    {
        string[] people = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] said = lines.TakeLast(300).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return said.SelectMany(line => Content(line).Distinct(StringComparer.OrdinalIgnoreCase))
            .Where(word => !people.Any(name => name.StartsWith(word, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(word => word, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= Math.Max(8, said.Length / 5))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The sayings that keep coming back: two content words side by side in four different lines of the last three hundred. "The Bold Ones" stood
    /// in only 15 of them, too few for a worn word, yet four times in one prompt, and two members said it again within two seconds, 18 hours
    /// after it was new (2026-12-28 02:51).
    /// </summary>
    public static IReadOnlySet<string> OldSayings(IEnumerable<string> lines, IEnumerable<string> names)
    {
        string[] people = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return lines.TakeLast(300).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(line => Pairs(line).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(pair => pair, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 4 &&
                            !group.Key.Split(' ').Any(word => people.Any(name => name.StartsWith(word, StringComparison.OrdinalIgnoreCase))))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool HasSaying(string line, IReadOnlySet<string> sayings) => Pairs(line).Any(sayings.Contains);

    private static IEnumerable<string> Pairs(string line)
    {
        string[] words = Content(line).ToArray();
        return words.Zip(words.Skip(1), (first, second) => $"{first} {second}");
    }

    /// <summary>
    /// The lines to show the model: without the older ones made of worn words, which it says again (all three of corp-b answered
    /// "on track" and "stars checked" with the same, 2026-12-26 14:19-14:30). The line being answered always stays, or the last
    /// one of somebody else: with only a later public line left, the model was told that a mate had just spoken on the corp radio and spent two
    /// minutes on the contradiction (corp-b, 2026-12-27 00:44 and 00:51).
    /// </summary>
    public static IReadOnlyList<FedCommLine> WithoutWorn(IReadOnlyList<FedCommLine> heard, IEnumerable<string> names, IReadOnlySet<string>? knownWorn = null,
        FedCommLine? replyTo = null, bool keepLast = true)
    {
        IReadOnlySet<string> worn = knownWorn ?? WornWords(heard.Select(line => line.Text), names);
        FedCommLine? kept = replyTo ?? (keepLast ? heard.LastOrDefault(line => !line.FromSelf) : null);
        return heard.Where(line => ReferenceEquals(line, kept) || !HasWorn(line.Text, worn)).ToArray();
    }

    /// <summary>
    /// What a member may start talking about when nobody spoke: only a subject, the words are the model's own (user, 2026-12-24: no
    /// canned messages). Asked to "pick up something you talked about before", six members passed "heat", "frosty" and "on track" round
    /// for a day, and with those withheld they hardly spoke (2026-12-26).
    /// </summary>
    private static readonly string[] Subjects =
    [
        "the ship someone else flies, and what you would change about it", "the ship you would fly if money were no matter",
        "the oddest alien name you have come across", "how you got into this trade", "a superstition you have about flying",
        "the worst food you have had at a port", "the best bargain or the worst swindle of your trading days",
        "what you will do on your first week away from the wheel", "music for a long haul", "the closest call you ever had",
        "the alien race you trust least, and why", "what you would name a planet of your own", "a mistake that taught you something",
        "what makes a good wingman", "something you wonder about the person you are talking to", "a tall tale from the edge of space"
    ];

    /// <summary>A subject not among the ones used lately, which it joins.</summary>
    public static string NextSubject(Queue<string> used, Random random)
    {
        string[] fresh = Subjects.Where(subject => !used.Contains(subject)).ToArray();
        string next = fresh[random.Next(fresh.Length)];
        used.Enqueue(next);
        while (used.Count > Subjects.Length / 2)
        {
            used.Dequeue();
        }
        return next;
    }

    /// <summary>Whether a line has any worn word in it: too much to put before the model again, though it may still say one itself.</summary>
    public static bool HasWorn(string line, IReadOnlySet<string> worn) => Content(line).Any(worn.Contains);

    /// <summary>
    /// Whether answering a line would only carry an old joke on: it has two worn words. One joke about a fridge went round both corps from 15:09
    /// to 20:57 on 2026-12-27. With the worn line and the worn notes before it qwen3:1.7b told it again 18 times in 18, with neither not once.
    /// </summary>
    public static bool CarriesOldJoke(string line, IReadOnlySet<string> worn) =>
        Content(line).Where(worn.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2;

    /// <summary>Whether half of what a line says is in worn words.</summary>
    public static bool IsWorn(string line, IReadOnlySet<string> worn)
    {
        string[] content = Content(line).ToArray();
        return content.Length > 0 && content.Count(worn.Contains) * 2 >= content.Length;
    }

    private static IEnumerable<string> Content(string line) =>
        ContentWord.Matches(line).Select(match => Regex.Replace(match.Value.Trim('\''), "'s$", string.Empty)).Where(word => word.Length >= 3).Where(word => !PlainWords.Contains(word)).Select(Stem).Select(OneJoke);

    /// <summary>
    /// The two jokes the model always comes back to, each counted as one word: with "cold", "chill", "frosty", "ice" and "froze" counted apart,
    /// both corps told the cold one for hours and none of its words wore out (2026-12-27 02:09-02:56).
    /// </summary>
    private static string OneJoke(string word) =>
        Regex.IsMatch(word, "^(?:cold|cool|chill|frost|freez|froz|ic[ey]|ice-)", RegexOptions.IgnoreCase) ? "cold"
        : Regex.IsMatch(word, "^(?:hot|heat|warm|burn|fire|melt|thaw)", RegexOptions.IgnoreCase) ? "heat"
        : word;

    /// <summary>"check", "checks", "checked" and "checking" are one word: counted apart, none of them wore out (2026-12-26).</summary>
    private static string Stem(string word) =>
        Regex.Match(word, "^(?<stem>[a-z]{3,}?)(?:ing|in'|ed|s)$", RegexOptions.IgnoreCase) is { Success: true } match &&
        !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase)
            ? match.Groups["stem"].Value
            : word;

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

    /// <summary>The same with their numbers, by which the scripts know whose fighters they meet.</summary>
    public static IEnumerable<(int Corp, string Name)> CorporationNumbersSeen(IEnumerable<string> lines) =>
        lines.SelectMany(line => OtherCorpMention.Matches(line))
            .Where(match => match.Groups["name"].Value.Trim().Length > 0 && int.TryParse(match.Groups["corp"].Value, out _))
            .Select(match => (int.Parse(match.Groups["corp"].Value, System.Globalization.CultureInfo.InvariantCulture), match.Groups["name"].Value.Trim()));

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

    /// <summary>
    /// A line too long for the radio, ended where a thought ends: after its last whole sentence that fits, else at a comma, else marked as
    /// trailing off. Cut at the last word, 152 of 262 lines heard on 2026-12-30 stopped mid-thought ("...and always keep").
    /// </summary>
    private static string Shorten(string line)
    {
        string head = line[..(MaximumLength + 1)];
        if (Regex.Matches(head, @"[.!?][""']?(?= )").LastOrDefault() is { } sentence && sentence.Index >= 20)
        {
            return head[..(sentence.Index + sentence.Length)];
        }
        int clause = head.LastIndexOfAny([',', ';', ':'], MaximumLength - 1);
        if (clause >= 40)
        {
            return head[..clause].TrimEnd() + ".";
        }
        int word = head.LastIndexOf(' ', MaximumLength - 3);
        return head[..(word > MaximumLength / 2 ? word : MaximumLength - 3)].TrimEnd(' ', '-') + "...";
    }

    /// <summary>
    /// A model also stops mid-thought short of the limit ("...the goals we have. Let's call it 'Elysium Prime'-a", "...you trust least,
    /// and why,", 2026-12-31 01:35): a long line keeps its whole sentences, and a trailing comma or dash becomes a full stop.
    /// </summary>
    private static string Finished(string line)
    {
        if (Regex.IsMatch(line, @"[.!?][""']?$"))
        {
            return line;
        }
        if (line.Length >= 100 && Regex.Matches(line, @"[.!?][""']?(?= )").LastOrDefault() is { } sentence && sentence.Index >= 20)
        {
            return line[..(sentence.Index + sentence.Length)];
        }
        return line[^1] is ',' or ';' or ':' or '-' ? line.TrimEnd(',', ';', ':', '-', ' ') + "." : line;
    }

    /// <summary>One line of plain printable ASCII within the game's limit, or null when nothing is left.</summary>
    private static string? Plain(string? said)
    {
        if (string.IsNullOrWhiteSpace(said) || StageDirection.IsMatch(said))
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
            line = Shorten(line);
        }
        line = Finished(line);
        return line;
    }
}
