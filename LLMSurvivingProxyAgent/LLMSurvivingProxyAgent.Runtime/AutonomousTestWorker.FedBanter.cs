using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Federation comm-link banter (user, 2026-12-24): "Fed space needs some taunting and space banter, the models should talk
/// to each other and taunt other players, carry on conversations ... while not revealing any home locations or travel plans"
/// and "the models should choose what to say, there should be no canned messages". Every member listens to the channel;
/// when someone else speaks, or the channel has been quiet a while, the member's own model is asked (in the background)
/// what it says. The model sees no locations, credits or plans, and its answer is filtered before it is sent.
/// Since 2026-12-26 (user: conversations must be able to happen and be remembered, "so agents can truly build a rapport")
/// the members also talk on the corp's own radio, and every line is remembered for the whole corp: a member that was silenced
/// or running a script reads what it missed, and each keeps its own notes on the people it talks with.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    // Members are rarely idle at a Command prompt (earners run World Trade, the CEO its routines): on the first day corp-a's
    // defender heard Halcyon's 07:12 taunt and only came free at 07:23 (2026-12-24), past a 4-minute window.
    private static readonly TimeSpan FedReplyWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FedPendingLasts = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FedHeardLasts = TimeSpan.FromHours(2);
    private const int FedHeardKept = 14;

    /// <summary>What the corp did lately, for something new to say: with only its own old lines before it, the model repeated them.</summary>
    private readonly List<(DateTimeOffset At, string Text)> _corpNews = [];

    internal static string[] FreshNews(IEnumerable<(DateTimeOffset At, string Text)> news, DateTimeOffset now) =>
        news.Where(item => now - item.At < TimeSpan.FromHours(6)).OrderBy(item => item.At)
            .Select(item => $"{CommsMemory.Ago(now - item.At)}: {item.Text}").Distinct().TakeLast(3).ToArray();

    private static readonly TimeSpan CommsReadInterval = TimeSpan.FromSeconds(20);

    private IReadOnlyList<FedCommLine> _fedHeard = [];
    private readonly CommsMemory _commsMemory = new();
    private bool _commsNotesLoaded;
    private DateTimeOffset _nextCommsReadAt = DateTimeOffset.MinValue;
    private DateTimeOffset _corpAnsweredThrough = DateTimeOffset.UtcNow;
    private DateTimeOffset _nextCorpSpeechAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(1, 6));
    private DateTimeOffset _nextCorpOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(5, 30));
    private readonly HashSet<string> _otherCorporations = new(StringComparer.OrdinalIgnoreCase);
    private string? _ownCorporation;
    private DateTimeOffset _fedReadThrough = DateTimeOffset.MinValue;
    private DateTimeOffset _fedAnsweredThrough = DateTimeOffset.UtcNow;
    private DateTimeOffset _nextFedSpeechAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(2, 8));
    private DateTimeOffset _nextFedOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(8, 40));
    private Task<FedBanterAnswer?>? _fedBanterTask;
    private FedBanterContext? _fedBanterAsked;
    private (string Line, DateTimeOffset At, string Channel)? _fedPending;
    private readonly Queue<string> _usedSubjects = new();

    /// <summary>
    /// The model that talks: the small brain (user, 2026-12-27: banter is not for the heavy model; qwen3:1.7b answers in under a second and to the
    /// point), else the strategist's. The pilot's smallest model parroted its instructions on the
    /// public channel ("[keep a light tone and add a joke or something]", 2026-12-26 09:53) and learned nothing about anyone.
    /// </summary>
    private ModelConfiguration? ConversationModel() =>
        SmallBrain() is { } small ? small
        : !string.IsNullOrWhiteSpace(strategicModelName)
            ? StrategistModel(strategicModelName)
            : pilotModelTemplate ?? identityModelTemplate;

    private async Task<AutonomousTestActionResult?> TrySayFedBanterAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        ModelConfiguration? model = ConversationModel();
        if (fedBanterProvider is null || model is null)
        {
            return null;
        }
        if (_fedBanterTask is { IsCompleted: true } finished)
        {
            _fedBanterTask = null;
            FedBanterAnswer? answer = null;
            string channel = _fedBanterAsked?.Channel ?? CommsChannels.Federation;
            try
            {
                answer = await finished.ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Also a model call that timed out: it arrives as a cancellation, and let through it failed the ship's next action
                // (three ships, 2026-12-26 13:13-13:17).
                logger.LogInformation("Fed comm banter not written for agent {AgentId}: {Message}", currentAgentId, exception.Message);
            }
            if (answer is not null && _commsMemory.NoteFrom(answer, _fedBanterAsked?.People ?? [], DateTimeOffset.UtcNow) is { } note)
            {
                await SaveCommsNoteAsync(currentAgentId, note, cancellationToken).ConfigureAwait(false);
            }
            if (answer is { Quiet: true } && _fedBanterAsked?.MayAskForQuiet == true)
            {
                _wantsQuiet = true;
                _nextQuietAt = DateTimeOffset.UtcNow + MessageQuietEvery;
            }
            if (answer?.Say is { } written &&
                FedBanter.WithoutIntroduction(written, _fedBanterAsked?.Speaker ?? currentAgentId, _fedBanterAsked?.Personality ?? string.Empty) is { } said)
            {
                if (FedBanter.Echoes(said, _fedHeard.Where(line => line.Channel == channel).Select(line => line.Text)) ||
                    FedBanter.BorrowsPhrase(said, _fedHeard.Select(line => line.Text)))
                {
                    logger.LogInformation("Comm line withheld for agent {AgentId} (says again what was just said): {Line}", currentAgentId, said);
                }
                else if (FedBanter.IsWorn(said, WornCommsWords(currentAgentId)))
                {
                    // Leaving worn lines out of what the model reads was not enough: "Meridians? We check. No guts, no glory" and its
                    // like went round for five hours (2026-12-26). Saying nothing is better.
                    logger.LogInformation("Comm line withheld for agent {AgentId} (made of worn words): {Line}", currentAgentId, said);
                }
                else if (channel != CommsChannels.Corp && TruceTalk.Mentions(said))
                {
                    logger.LogInformation("Comm line withheld for agent {AgentId} (a truce is the CEO's to talk about, apart from the banter): {Line}", currentAgentId, said);
                }
                else if ((channel == CommsChannels.Corp ? FedBanter.SafeForCorp(said) : FedBanter.Safe(said, FedPrivateTerms())) is { } safe)
                {
                    _fedPending = (safe, DateTimeOffset.UtcNow, channel);
                }
                else
                {
                    logger.LogInformation("Fed comm line withheld for agent {AgentId} (could reveal a place, a plan or an automated player): {Line}",
                        currentAgentId, said);
                }
            }
        }

        bool canSpeak = allowGameActions &&
                        !sessionState.WorldTradeModeStarted &&
                        gameScriptRunner is IAutonomousPlanetOperations &&
                        // Nobody holds a conversation it cannot hear.
                        _commsSettings.Silenced != true &&
                        IsCommandPromptEligible(situation);

        if (_fedPending is { } pending)
        {
            if (DateTimeOffset.UtcNow - pending.At > FedPendingLasts)
            {
                _fedPending = null;
            }
            else if (canSpeak && gameScriptRunner is IAutonomousPlanetOperations radio)
            {
                _fedPending = null;
                bool onCorpRadio = pending.Channel == CommsChannels.Corp;
                DateTimeOffset nextSpeechAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Random.Shared.Next(240, 600));
                if (onCorpRadio)
                {
                    _nextCorpSpeechAt = nextSpeechAt;
                }
                else
                {
                    _nextFedSpeechAt = nextSpeechAt;
                }
                try
                {
                    await (onCorpRadio
                        ? radio.SendSubspaceMessageAsync(currentAgentId, pending.Line, cancellationToken)
                        : radio.SendFederationMessageAsync(currentAgentId, pending.Line, cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogInformation("Fed comm line not sent for agent {AgentId}: {Message}", currentAgentId, exception.Message);
                    return null;
                }
                // The game does not echo a member's own line: remember it, or it would not know what it said.
                await RememberLineAsync(currentAgentId, new CommsLine(0, DateTimeOffset.UtcNow, pending.Channel,
                    _team.OwnTraderName ?? currentAgentId, pending.Line, currentAgentId), cancellationToken).ConfigureAwait(false);
                statusStore?.SetActivity(currentAgentId, (onCorpRadio ? "Corp radio: " : "Fed comm: ") + pending.Line, situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            return null;
        }

        bool corpTurn = CorpRadioReady() && DateTimeOffset.UtcNow >= _nextCorpSpeechAt;
        bool fedTurn = DateTimeOffset.UtcNow >= _nextFedSpeechAt;
        if (_fedBanterTask is not null || !canSpeak || !(corpTurn || fedTurn))
        {
            return null;
        }
        string? occasion = null;
        string? subject = null;
        FedCommLine? replyTo = null;
        string speakOn = CommsChannels.Federation;
        if (corpTurn &&
            _fedHeard.LastOrDefault(line => !line.FromSelf && line.Channel == CommsChannels.Corp) is { } mateLine &&
            mateLine.At > _corpAnsweredThrough &&
            DateTimeOffset.UtcNow - mateLine.At < FedReplyWindow)
        {
            _corpAnsweredThrough = mateLine.At;
            replyTo = mateLine;
            speakOn = CommsChannels.Corp;
            occasion = $"{mateLine.Sender} just said something on the corp radio. Reply if you have something to say to it; stay quiet otherwise.";
        }
        else if (fedTurn && _fedHeard.LastOrDefault(line => !line.FromSelf && line.Channel == CommsChannels.Federation) is { } latest &&
            latest.At > _fedAnsweredThrough &&
            DateTimeOffset.UtcNow - latest.At < FedReplyWindow)
        {
            _fedAnsweredThrough = latest.At;
            replyTo = latest;
            occasion = $"{latest.Sender}{(latest.FromCorpMate ? " (your corp mate)" : string.Empty)} just said something on the comm-link. " +
                       "Reply if you have something to say to it, or to anyone else in the conversation; stay quiet otherwise.";
        }
        else if (corpTurn && DateTimeOffset.UtcNow >= _nextCorpOpenerAt)
        {
            _nextCorpOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(30, 76));
            speakOn = CommsChannels.Corp;
            subject = FedBanter.NextSubject(_usedSubjects, Random.Shared);
            occasion = "The corp radio is quiet. Talk with a corp mate about the subject, and get to know them better.";
        }
        else if (fedTurn && DateTimeOffset.UtcNow >= _nextFedOpenerAt)
        {
            _nextFedOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(30, 76));
            subject = FedBanter.NextSubject(_usedSubjects, Random.Shared);
            occasion = "The comm-link has been quiet. Start something about the subject: a taunt at a rival, a boast, a jab at a corp mate, a question to the galaxy.";
        }
        if (occasion is null)
        {
            return null;
        }
        IReadOnlySet<string> worn = WornCommsWords(currentAgentId);
        if (replyTo is not null && FedBanter.CarriesOldJoke(replyTo.Text, worn))
        {
            // Said instead of an answer: the line itself is not shown, or its joke would go round once more.
            replyTo = null;
            subject = FedBanter.NextSubject(_usedSubjects, Random.Shared);
            // Told "The talk has gone stale", qwen3:1.7b said so on the air in 8 answers of 19 (2026-12-27): the occasion names only what to say.
            occasion = "Tell a short story or make a boast about the subject.";
        }
        string speaker = _team.OwnTraderName ?? currentAgentId;
        string[] mates = CorpMateTraders();
        // What the corp says among itself is not put before a model that is about to speak in public.
        IReadOnlyList<FedCommLine> heard = FedBanter.WithoutWorn(
            _fedHeard.Where(line => speakOn == CommsChannels.Corp || line.Channel != CommsChannels.Corp).ToArray(),
            [.. mates, speaker, .. _fedHeard.Select(line => line.Sender)],
            worn, replyTo, keepLast: subject is null);
        AgentPersonality personality = await EnsurePersonalityAsync(currentAgentId, _team.OwnTraderName, cancellationToken).ConfigureAwait(false);
        GameSnapshot? snapshot = situation.Snapshot;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var context = new FedBanterContext(
            speaker,
            // Told of its catchphrase every time, the model opened every line with it, whatever the prompt said (2026-12-26).
            Random.Shared.Next(4) == 0 ? personality.Describe() : personality.Manner(),
            _ownCorporation,
            snapshot?.Ship?.ShipType,
            snapshot?.Alignment switch { > 100 => "good", < -100 => "evil", null => null, _ => "neutral" },
            mates,
            _otherCorporations.Where(name => !string.Equals(name, _ownCorporation, StringComparison.OrdinalIgnoreCase)).ToArray(),
            heard,
            occasion,
            speakOn,
            _commsSettings.Describe(),
            _commsMemory.People(currentAgentId, speaker, mates, speakOn, now - FedHeardLasts, now),
            now >= _nextQuietAt,
            FreshNews(_corpNews, now),
            subject);
        _fedBanterAsked = context;
        IFedBanterProvider provider = fedBanterProvider;
        _fedBanterTask = Task.Run(() => provider.SpeakAsync(model, context, CancellationToken.None), CancellationToken.None);
        return null;
    }

    /// <summary>Reads new Fed comm lines, and the corporation names, from the server's lines since the last look.</summary>
    private async Task ListenToFedCommAsync(string currentAgentId, GameSituationReport situation, CancellationToken cancellationToken)
    {
        await HearNewLinesAsync(currentAgentId, situation, cancellationToken).ConfigureAwait(false);
        if (DateTimeOffset.UtcNow >= _nextCommsReadAt)
        {
            _nextCommsReadAt = DateTimeOffset.UtcNow + CommsReadInterval;
            await ReadCommsMemoryAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        _fedHeard = _commsMemory.Recent(currentAgentId, _team.OwnTraderName, CorpMateTraders(), DateTimeOffset.UtcNow - FedHeardLasts, FedHeardKept);
        await HearTruceTalkAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The words this member's conversations of the last twelve hours keep coming back to, on either channel.</summary>
    private IReadOnlySet<string> WornCommsWords(string currentAgentId)
    {
        string[] mates = CorpMateTraders();
        IReadOnlyList<FedCommLine> lines = _commsMemory.Recent(currentAgentId, _team.OwnTraderName, mates, DateTimeOffset.UtcNow.AddHours(-12), 40);
        return FedBanter.WornWords(lines.Select(line => line.Text), [.. mates, _team.OwnTraderName ?? currentAgentId, .. lines.Select(line => line.Sender)]);
    }

    private string[] CorpMateTraders() =>
        _team.TraderNames.Values.Where(name => !string.IsNullOrWhiteSpace(name) && !CommsMemory.SamePerson(name, _team.OwnTraderName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The conversation so far, from the corp's shared memory: also what this member missed, and what earlier sessions said.</summary>
    private async Task ReadCommsMemoryAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (teamStore is null || string.IsNullOrWhiteSpace(teamId))
        {
            return;
        }
        try
        {
            if (!_commsNotesLoaded)
            {
                foreach (CommsNote note in await teamStore.GetCommsNotesAsync(teamId, currentAgentId, cancellationToken).ConfigureAwait(false))
                {
                    _commsMemory.Add(note);
                }
                _commsNotesLoaded = true;
            }
            _commsMemory.Add(await teamStore.GetCommsLinesAsync(teamId, _commsMemory.LastId, CommsMemory.Kept, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogInformation("Comms memory not read for agent {AgentId}: {Message}", currentAgentId, exception.Message);
        }
    }

    private async Task RememberLineAsync(string currentAgentId, CommsLine line, CancellationToken cancellationToken)
    {
        if (teamStore is null || string.IsNullOrWhiteSpace(teamId))
        {
            _commsMemory.Add([line]);
            return;
        }
        try
        {
            await teamStore.RecordCommsLineAsync(teamId, line, cancellationToken).ConfigureAwait(false);
            _nextCommsReadAt = DateTimeOffset.MinValue;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogInformation("Comms line not remembered for agent {AgentId}: {Message}", currentAgentId, exception.Message);
        }
    }

    private async Task SaveCommsNoteAsync(string currentAgentId, CommsNote note, CancellationToken cancellationToken)
    {
        _commsMemory.Add(note);
        if (teamStore is null || string.IsNullOrWhiteSpace(teamId))
        {
            return;
        }
        try
        {
            await teamStore.SaveCommsNoteAsync(teamId, currentAgentId, note, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogInformation("Comms note not saved for agent {AgentId}: {Message}", currentAgentId, exception.Message);
        }
    }

    private async Task HearNewLinesAsync(string currentAgentId, GameSituationReport situation, CancellationToken cancellationToken)
    {
        IReadOnlyList<(DateTimeOffset At, string Text)> lines =
            gameScriptRunner is IAutonomousCombatOperations combat && combat.ReadRecentServerLines(currentAgentId) is { Count: > 0 } held
                ? held
                : situation.RecentServerText.Select(line => (line.ObservedAt, line.Text)).ToArray();
        (DateTimeOffset At, string Text)[] fresh = lines.Where(line => line.At > _fedReadThrough).ToArray();
        if (fresh.Length == 0)
        {
            return;
        }
        _fedReadThrough = fresh.Max(line => line.At);
        string[] texts = fresh.Select(line => line.Text).ToArray();
        if (FedBanter.OwnCorporation(texts) is { } own)
        {
            _ownCorporation = own;
        }
        foreach (string corporation in FedBanter.CorporationsSeen(texts))
        {
            if (_otherCorporations.Count < 12)
            {
                _otherCorporations.Add(corporation);
            }
        }
        string[] mates = CorpMateTraders();
        await NoteOtherCorpsAsync(currentAgentId, fresh, mates, cancellationToken).ConfigureAwait(false);
        foreach (FedCommLine heard in FedBanter.Read(fresh, _team.OwnTraderName, mates))
        {
            // Members remember what they say themselves, once sent. The rest of their corp radio is routine news from the bus,
            // not conversation; anyone else on the channel (a human corp mate) is worth remembering.
            if (heard.FromSelf || heard.FromCorpMate && heard.Channel == CommsChannels.Corp)
            {
                continue;
            }
            await RememberLineAsync(currentAgentId, new CommsLine(0, heard.At, heard.Channel,
                mates.FirstOrDefault(mate => FedBanter.IsShortNameOf(heard.Sender, mate)) ?? heard.Sender,
                heard.Text, currentAgentId), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Names never said on the public channel: the corp's planets.</summary>
    private IEnumerable<string> FedPrivateTerms() =>
        CitadelPlanetNames.Concat(_planetFarm.Roles.Values).Distinct(StringComparer.OrdinalIgnoreCase);
}
