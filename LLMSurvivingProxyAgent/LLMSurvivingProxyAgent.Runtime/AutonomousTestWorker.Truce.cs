using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The CEOs settle on the Federation comm-link whether their corporations are at peace (user, 2026-12-28: "have the CEO's duke out there
/// differences on fedcomm ... they also must maintain that truce or decide to go back on that truce in the event they want to go to war").
/// The CEO's strategist model decides and words each line; the line that went out, or was heard, is what counts.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan TruceTalkEvery = TimeSpan.FromMinutes(45);
    /// <summary>
    /// A line that starts with ">" is an old message shown again at the login: after the restart of 2026-12-28 22:13 they made 118 losses of "the
    /// last hour", aliens' among them, and would have counted as attacks under a truce.
    /// </summary>
    private static readonly Regex LostToTraderLine = new(
        @"^\s*(?!>)(?<who>\S.*?) destroyed (?<n>\d[\d,]*) of your fighters", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private Task<TruceAnswer?>? _truceTask;
    private (int Corp, bool Attacked, IReadOnlyList<string> Choices)? _truceAsked;
    private (int Corp, string Choice, string Line, string? Why, DateTimeOffset At)? _trucePending;
    private DateTimeOffset _truceHeardThrough = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
    private DateTimeOffset _nextTruceTalkAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(4, 11));
    private int _truceMisfits;
    private int? _truceReplyTo;
    private bool _truceNeedsOurWord;
    private DateTimeOffset _truceWarRaisedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _truceAttackRaisedAt = DateTimeOffset.MinValue;
    private readonly List<(DateTimeOffset At, string Who, int Fighters)> _lostToTraders = [];
    private string? _trucesTold;

    private CorpTruce TruceWith(int corp) => _team.Truces.GetValueOrDefault(corp) ??
        new CorpTruce(corp, _team.OtherCorps.GetValueOrDefault(corp) ?? $"Corp#{corp}", TruceStatus.None, DateTimeOffset.MinValue);

    private bool AtTruce(int? corp) => corp is { } number && _team.Truces.TryGetValue(number, out CorpTruce? truce) && truce.Status == TruceStatus.Agreed;

    /// <summary>Whether a site may belong to a corporation we have a truce with: a planet's name does not say whose it is.</summary>
    private bool AtTruce(RivalSite site) => _team.Truces.Values.Any(truce => truce.Status == TruceStatus.Agreed &&
        (site.GuardOwner is null || site.GuardOwner.Contains($"Corp#{truce.Corp},", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Tells the ship and its scripts whose tolls are paid, whenever that has changed.</summary>
    private async Task TellTrucesAsync(string agentId, CancellationToken cancellationToken)
    {
        // Before the saved truce posts are replayed the list is empty, and told as known it has fighter recovery attack a partner.
        if (!string.IsNullOrWhiteSpace(teamId) && !_team.CaughtUp)
        {
            return;
        }
        int[] corps = _team.Truces.Values.Where(truce => truce.Status == TruceStatus.Agreed).Select(truce => truce.Corp).Order().ToArray();
        string told = string.Join(',', corps);
        if (gameScriptRunner is not null && told != _trucesTold)
        {
            await gameScriptRunner.SetTruceCorpsAsync(agentId, corps, cancellationToken).ConfigureAwait(false);
            _trucesTold = told;
        }
    }

    /// <summary>Other corporations and what their traders do to our fighters, from the server's new lines.</summary>
    private async Task NoteOtherCorpsAsync(string agentId, IReadOnlyList<(DateTimeOffset At, string Text)> fresh, IReadOnlyCollection<string> mates,
        CancellationToken cancellationToken)
    {
        foreach ((int corp, string name) in FedBanter.CorporationNumbersSeen(fresh.Select(line => line.Text)).Distinct())
        {
            if (!_team.OtherCorps.TryGetValue(corp, out string? known) || known != name)
            {
                _team.OtherCorps[corp] = name;
                await PostTeamAsync(agentId, "corp-seen", $"{corp}|{name.Replace('|', '/')}", cancellationToken).ConfigureAwait(false);
            }
        }
        foreach ((DateTimeOffset at, string text) in fresh)
        {
            if (LostToTraderLine.Match(text) is { Success: true } match && match.Groups["who"].Value is var who &&
                !AlienNames.IsAlien(who) && !IsCorpMate(who, mates) && !CommsMemory.SamePerson(who, _team.OwnTraderName) &&
                int.TryParse(match.Groups["n"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int lost))
            {
                _lostToTraders.Add((at, who, lost));
            }
        }
        _lostToTraders.RemoveAll(loss => DateTimeOffset.UtcNow - loss.At > TimeSpan.FromHours(1));
    }

    /// <summary>Who destroyed fighters of ours by this line; null for other lines and for old messages shown again.</summary>
    public static string? DestroyedOurs(string line) => LostToTraderLine.Match(line) is { Success: true } match ? match.Groups["who"].Value : null;

    private bool LeadsTheTalks(string agentId) => !string.IsNullOrWhiteSpace(teamId) && _team.CaughtUp && IsCorpCeo(agentId);

    /// <summary>The CEO takes in what the other side has said about a truce, also while it was busy: its mates remember the lines for it.</summary>
    private async Task HearTruceTalkAsync(string agentId, CancellationToken cancellationToken)
    {
        if (!LeadsTheTalks(agentId))
        {
            return;
        }
        foreach (FedCommLine line in _fedHeard.Where(line => line.At > _truceHeardThrough && !line.FromSelf && !line.FromCorpMate &&
                     line.Channel == CommsChannels.Federation && TruceTalk.Mentions(line.Text)).ToArray())
        {
            _truceHeardThrough = line.At;
            if (CorpTruce.SpeaksFor(line.Text, _team.OtherCorps) is not { } corp || line.At < TruceWith(corp).Since ||
                !TruceWith(corp).Heeds(line.Sender, line.At))
            {
                continue;
            }
            _truceReplyTo = corp;
            _fedAnsweredThrough = line.At > _fedAnsweredThrough ? line.At : _fedAnsweredThrough; // the talks answer it, not the banter
            if (TruceTalk.Read(line.Text) is { } move)
            {
                _truceNeedsOurWord = TruceWith(corp).After(move, ours: false, line.At, line.Sender).NeedsOurWord(move);
                await SetTruceAsync(agentId, TruceWith(corp).After(move, ours: false, line.At, line.Sender), $"{line.Sender} said: {line.Text}", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task SetTruceAsync(string agentId, CorpTruce truce, string because, CancellationToken cancellationToken)
    {
        CorpTruce before = TruceWith(truce.Corp);
        if (truce == before)
        {
            return;
        }
        _team.Truces[truce.Corp] = truce;
        await PostTeamAsync(agentId, "truce", truce.Encode(), cancellationToken).ConfigureAwait(false);
        await JournalStrategyAsync(agentId, $"Truce talks: {truce.Describe(DateTimeOffset.UtcNow)}. {because}", cancellationToken).ConfigureAwait(false);
        if (truce.Status == TruceStatus.Agreed || before.Status == TruceStatus.Agreed)
        {
            _strategyTriggers.Note($"truce {truce.Corp} {truce.Status}", $"Now: {truce.Describe(DateTimeOffset.UtcNow)}.", DateTimeOffset.UtcNow);
        }
        await TellTrucesAsync(agentId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutonomousTestActionResult?> TryTalkTruceAsync(
        string agentId, AutonomousTestSessionState sessionState, GameSituationReport situation, CancellationToken cancellationToken)
    {
        if (!LeadsTheTalks(agentId) || fedBanterProvider is null || string.IsNullOrWhiteSpace(strategicModelName))
        {
            return null;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_truceTask is { IsCompleted: true } finished && _truceAsked is { } asked)
        {
            _truceTask = null;
            TruceAnswer? answer = null;
            try
            {
                answer = await finished.ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Truce line not written for agent {AgentId}: {Message}", agentId, exception.Message);
            }
            bool speaks = answer is not null && asked.Choices.Contains(answer.Choice, StringComparer.OrdinalIgnoreCase) && answer.Choice != "silent";
            if (speaks && answer!.Say is { } said && FedBanter.Safe(said, FedPrivateTerms()) is { } line && TruceTalk.Fits(answer.Choice, line))
            {
                _trucePending = (asked.Corp, answer.Choice, line, answer.Why, now);
                _truceMisfits = 0;
            }
            else if (speaks)
            {
                logger.LogInformation("Truce line withheld for agent {AgentId} (chose {Choice}, but does not say it, or tells too much): {Line}",
                    agentId, answer!.Choice, answer.Say);
                if (++_truceMisfits < 3)
                {
                    _nextTruceTalkAt = now + TimeSpan.FromMinutes(2);
                }
            }
        }

        bool canSpeak = allowGameActions && !sessionState.WorldTradeModeStarted && gameScriptRunner is IAutonomousPlanetOperations &&
                        _commsSettings.Silenced != true && IsCommandPromptEligible(situation);
        if (_trucePending is { } pending)
        {
            // What was decided on an older state is not said: the other side has spoken since.
            if (now - pending.At > FedPendingLasts || !pending.Choice.Equals("talk", StringComparison.OrdinalIgnoreCase) &&
                !(TruceWith(pending.Corp).Status == TruceStatus.Agreed && pending.Choice.Equals("accept", StringComparison.OrdinalIgnoreCase)) &&
                !TruceWith(pending.Corp).Choices(now, true, true).Contains(pending.Choice, StringComparer.OrdinalIgnoreCase))
            {
                _trucePending = null;
                return null;
            }
            if (!canSpeak || gameScriptRunner is not IAutonomousPlanetOperations radio)
            {
                return null;
            }
            _trucePending = null;
            try
            {
                await radio.SendFederationMessageAsync(agentId, pending.Line, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogInformation("Truce line not sent for agent {AgentId}: {Message}", agentId, exception.Message);
                return null;
            }
            DateTimeOffset saidAt = DateTimeOffset.UtcNow;
            _nextFedSpeechAt = saidAt + TimeSpan.FromMinutes(4);
            await RememberLineAsync(agentId, new CommsLine(0, saidAt, CommsChannels.Federation, _team.OwnTraderName ?? agentId, pending.Line, agentId),
                cancellationToken).ConfigureAwait(false);
            if (TruceTalk.Read(pending.Line) is { } move)
            {
                await SetTruceAsync(agentId, TruceWith(pending.Corp).After(move, ours: true, saidAt), $"We said: {pending.Line} (why: {pending.Why})",
                    cancellationToken).ConfigureAwait(false);
            }
            statusStore?.SetActivity(agentId, "Fed comm, truce talks: " + pending.Line, situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        if (_truceTask is not null || !canSpeak || _team.OtherCorps.Count == 0)
        {
            return null;
        }
        int corp = _truceReplyTo ?? _team.OtherCorps.Keys.OrderBy(number => TruceWith(number).Since).First();
        CorpTruce truce = TruceWith(corp);
        bool agreed = truce.At(now) == TruceStatus.Agreed;
        // Only a loss after the truce was agreed breaks it, once their ships have had time to hear of it: the first truce of Game X lasted seven
        // seconds, because a mate of the other CEO was at a toll post just then (2026-12-28 22:29). Whose trader it was is known only when there is one other corporation.
        var losses = _lostToTraders.Where(loss => loss.At > truce.Since + CorpTruce.SpreadsWithin && _team.OtherCorps.Count == 1).ToArray();
        bool attacked = agreed && losses.Length > 0;
        bool wantsWar = agreed && _team.RivalPosture == RivalPosture.War;
        string? occasion = null;
        bool confirms = _truceReplyTo is not null && _truceNeedsOurWord && agreed;
        if (confirms)
        {
            occasion = $"{truce.Name} offered a truce and so did you: it stands. Tell them that you agree to the truce.";
        }
        else if (_truceReplyTo is not null)
        {
            occasion = $"{truce.Name} just spoke to you about a truce. Answer.";
        }
        else if (wantsWar && now - _truceWarRaisedAt > TruceTalkEvery)
        {
            _truceWarRaisedAt = now;
            occasion = $"Your corporation has set itself on war, but the truce with {truce.Name} holds your ships back. Break it, or keep your word.";
        }
        else if (attacked && now - _truceAttackRaisedAt > TruceTalkEvery)
        {
            _truceAttackRaisedAt = now;
            occasion = $"{truce.Name} destroyed fighters of yours although you have a truce. Demand an answer, or break it.";
        }
        else if (now >= _nextTruceTalkAt)
        {
            occasion = agreed
                ? $"Look at the truce with {truce.Name} again: keep it (silent, or a word about it), or go back on it because you want war."
                : $"Settle your differences with {truce.Name}: threaten, bargain, complain about their fighters, or offer a truce.";
        }
        if (occasion is null)
        {
            return null;
        }
        _truceReplyTo = null;
        _truceNeedsOurWord = false;
        _nextTruceTalkAt = now + TruceTalkEvery;
        var facts = new List<string>
        {
            $"Your corporation's posture toward others: {_team.RivalPosture.ToString().ToLowerInvariant()}.",
            "Both corporations keep single toll fighters at many ports. Without a truce each side destroys the other's; with one, each pays the other a few credits a visit."
        };
        if (losses.Length > 0)
        {
            facts.Add($"In the last hour other traders destroyed {losses.Sum(loss => loss.Fighters)} of your corporation's fighters" +
                      $"{(agreed ? ", all well after the truce was agreed" : string.Empty)}: {string.Join(", ", losses.Select(loss => loss.Who).Distinct().Take(3))}.");
        }
        IReadOnlyList<string> choices = confirms ? ["accept"] : truce.Choices(now, attacked, wantsWar);
        AgentPersonality personality = await EnsurePersonalityAsync(agentId, _team.OwnTraderName, cancellationToken).ConfigureAwait(false);
        var context = new TruceContext(_team.OwnTraderName ?? agentId, personality.Manner(), _ownCorporation, truce.Name, truce.Describe(now), facts,
            _fedHeard.Where(line => line.Channel == CommsChannels.Federation).TakeLast(8).ToArray(), occasion, choices);
        _truceAsked = (corp, attacked, choices);
        ModelConfiguration model = StrategistModel(strategicModelName);
        IFedBanterProvider provider = fedBanterProvider;
        _truceTask = Task.Run(() => provider.TalkTruceAsync(model, context, CancellationToken.None), CancellationToken.None);
        return null;
    }
}
