using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// A member's awareness of its own message settings (user, 2026-12-26: "some corp members might be silenced and not know they
/// are silenced"). Five of six ships had been silenced since the 22nd to 24th: the settings dialog pressed 7, failed before it
/// closed, and the worker never learned that the key had worked. Now the game's own lines decide, whoever pressed the key.
/// </summary>
public static class CommsAwareness
{
    private static readonly Regex Toggled = new(@"^\s*(?<state>Silencing|Displaying) all messages\.\s*$", RegexOptions.Compiled);
    private static readonly Regex Setting = new(
        @"^\s*\((?<key>[4-7])\) (?:Sub-space radio channel|Federation comm-link|Receive private hails|Silence ALL messages)\s*-\s*(?<value>\w+)\s*$",
        RegexOptions.Compiled);

    /// <summary>What was seen this long ago is looked at again: a change can scroll past while a long script runs.</summary>
    public static bool IsStale(DateTimeOffset seenAt, DateTimeOffset now) => now - seenAt > TimeSpan.FromHours(1);

    /// <summary>The settings after these server lines, oldest first.</summary>
    public static CommsSettings Observe(CommsSettings settings, IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            if (Toggled.Match(line) is { Success: true } toggled)
            {
                settings = settings with { Silenced = toggled.Groups["state"].Value == "Silencing" };
            }
            else if (Setting.Match(line) is { Success: true } setting)
            {
                string value = setting.Groups["value"].Value;
                bool on = value is "Yes" or "On";
                settings = setting.Groups["key"].Value switch
                {
                    "4" => settings with { Channel = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int channel) ? channel : settings.Channel },
                    "5" => settings with { FederationOn = on },
                    "6" => settings with { HailsOn = on },
                    _ => settings with { Silenced = on }
                };
            }
        }
        return settings;
    }

    /// <summary>
    /// Whether to change the silence setting now, and why; null leaves it. Silence needs a reason with an end: a flood, or the
    /// member's own wish for quiet. Any other silence (left by a script, a failed dialog or an earlier session), and a setting
    /// not seen since login, is opened again.
    /// </summary>
    public static (bool Silence, string Reason)? Decide(
        CommsSettings settings, bool flood, bool wantsQuiet, DateTimeOffset? silentUntil, DateTimeOffset now)
    {
        if (settings.Silenced != true && (flood || wantsQuiet))
        {
            return (true, flood ? "a fighter-report flood" : "wants some quiet");
        }
        if (silentUntil > now || settings.Silenced == false)
        {
            return null;
        }
        return (false, settings.Silenced is null ? "the setting had not been seen for a while"
            : silentUntil is not null ? "the quiet time is over"
            : "messages were silenced with no reason to be");
    }
}

/// <summary>The corp's remembered conversation, as one member sees it (user, 2026-12-26).</summary>
public sealed class CommsMemory
{
    public const int Kept = 2000;
    public const int PeopleShown = 6;
    public const int EarlierShown = 4;
    public const int MaximumNote = 200;

    private readonly List<CommsLine> _lines = [];
    private readonly Dictionary<string, CommsNote> _notes = new(StringComparer.OrdinalIgnoreCase);

    public long LastId { get; private set; }
    public IReadOnlyList<CommsLine> Lines => _lines;

    public void Add(IEnumerable<CommsLine> lines)
    {
        foreach (CommsLine line in lines)
        {
            LastId = Math.Max(LastId, line.Id);
            _lines.Add(line);
        }
        _lines.Sort((left, right) => left.At.CompareTo(right.At));
        if (_lines.Count > Kept)
        {
            _lines.RemoveRange(0, _lines.Count - Kept);
        }
    }

    public void Add(CommsNote note) => _notes[note.About] = note;

    /// <summary>The conversation still going on: lines since the given time that this member may know of, newest last.</summary>
    public IReadOnlyList<FedCommLine> Recent(
        string agentId, string? ownTrader, IReadOnlyCollection<string> mates, DateTimeOffset since, int limit) =>
        _lines.Where(line => line.At >= since && Known(line, agentId)).TakeLast(limit)
            .Select(line => new FedCommLine(line.At, line.Speaker, line.Text,
                SamePerson(line.Speaker, ownTrader), mates.Any(mate => SamePerson(line.Speaker, mate)), line.Channel))
            .ToArray();

    /// <summary>
    /// The people that matter now: whoever just spoke, then the corp mates, then those this member has talked with most. Each
    /// comes with older lines: theirs, and the member's own that named them. Corp radio lines are left out on the public
    /// channel, so the model cannot repeat them there.
    /// </summary>
    public IReadOnlyList<CommsAcquaintance> People(
        string agentId, string? ownTrader, IReadOnlyCollection<string> mates, string channel, DateTimeOffset recentSince, DateTimeOffset now)
    {
        CommsLine[] known = _lines.Where(line => Known(line, agentId) &&
                                                 (channel == CommsChannels.Corp || line.Channel != CommsChannels.Corp)).ToArray();
        IEnumerable<string> speakers = known.Where(line => line.At >= recentSince).Reverse().Select(line => line.Speaker)
            .Concat(mates)
            .Concat(channel == CommsChannels.Corp ? [] : known.GroupBy(line => line.Speaker, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count()).Select(group => group.Key));
        var names = new List<string>();
        foreach (string speaker in speakers)
        {
            string name = mates.FirstOrDefault(mate => SamePerson(speaker, mate)) ?? speaker;
            if (names.Count < PeopleShown && !SamePerson(name, ownTrader) && !names.Any(listed => SamePerson(listed, name)))
            {
                names.Add(name);
            }
        }
        return names.Select(name =>
        {
            CommsLine[] theirs = known.Where(line => SamePerson(line.Speaker, name)).ToArray();
            string called = name.Length > 5 ? name[..5] : name;
            string[] earlier = known
                .Where(line => line.At < recentSince &&
                               (SamePerson(line.Speaker, name) ||
                                SamePerson(line.Speaker, ownTrader) && line.Text.Contains(called, StringComparison.OrdinalIgnoreCase)))
                .TakeLast(EarlierShown)
                .Select(line => $"{Ago(now - line.At)}, {(SamePerson(line.Speaker, ownTrader) ? "you" : name)}: {line.Text}")
                .ToArray();
            return new CommsAcquaintance(name,
                mates.Any(mate => SamePerson(name, mate)) ? "corp mate" : "not in your corp",
                theirs.Length == 0 ? null : Ago(now - theirs[0].At),
                theirs.Length,
                earlier,
                NoteOn(name)?.Note);
        }).ToArray();
    }

    public CommsNote? NoteOn(string name) => _notes.Values.FirstOrDefault(note => SamePerson(note.About, name));

    /// <summary>The model's note as one to keep: about someone it was shown, plain text, short. Null when there is nothing to keep.</summary>
    public CommsNote? NoteFrom(FedBanterAnswer answer, IReadOnlyList<CommsAcquaintance> people, DateTimeOffset now)
    {
        if (answer.About is not { Length: > 0 } about || answer.Remember is not { Length: > 0 } remember ||
            people.FirstOrDefault(person => SamePerson(person.Name, about.Trim())) is not { } person)
        {
            return null;
        }
        string text = Regex.Replace(Regex.Replace(remember, @"[^ -~]", " "), @"\s+", " ").Trim();
        if (text.Length > MaximumNote)
        {
            text = text[..MaximumNote].TrimEnd();
        }
        CommsNote? old = NoteOn(person.Name);
        return text.Length < 3 || string.Equals(old?.Note, text, StringComparison.Ordinal)
            ? null
            : new CommsNote(old?.About ?? person.Name, text, now);
    }

    /// <summary>The game's short name and the full name are the same trader.</summary>
    public static bool SamePerson(string? one, string? other) =>
        !string.IsNullOrWhiteSpace(one) && !string.IsNullOrWhiteSpace(other) &&
        (string.Equals(one, other, StringComparison.OrdinalIgnoreCase) || FedBanter.IsShortNameOf(one, other) || FedBanter.IsShortNameOf(other, one));

    /// <summary>In words, without figures past one digit where it can be helped: a small model repeats what it reads.</summary>
    public static string Ago(TimeSpan age) => age switch
    {
        { TotalMinutes: < 10 } => "just now",
        { TotalMinutes: < 90 } => "within the hour",
        { TotalHours: < 20 } => "earlier today",
        { TotalHours: < 44 } => "yesterday",
        { TotalDays: < 7 } => $"{Math.Round(age.TotalDays):0} days ago",
        { TotalDays: < 14 } => "last week",
        _ => "weeks ago"
    };

    private static bool Known(CommsLine line, string agentId) =>
        line.Channel != CommsChannels.Hail || string.Equals(line.HeardBy, agentId, StringComparison.OrdinalIgnoreCase);
}
