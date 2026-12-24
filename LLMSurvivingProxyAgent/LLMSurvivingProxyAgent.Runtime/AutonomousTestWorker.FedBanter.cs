using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Federation comm-link banter (user, 2026-12-24): "Fed space needs some taunting and space banter, the models should talk
/// to each other and taunt other players, carry on conversations ... while not revealing any home locations or travel plans"
/// and "the models should choose what to say, there should be no canned messages". Every member listens to the channel;
/// when someone else speaks, or the channel has been quiet a while, the member's own model is asked (in the background)
/// what it says. The model sees no locations, credits or plans, and its answer is filtered before it is sent.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    // Members are rarely idle at a Command prompt (earners run World Trade, the CEO its routines): on the first day corp-a's
    // defender heard Halcyon's 07:12 taunt and only came free at 07:23 (2026-12-24), past a 4-minute window.
    private static readonly TimeSpan FedReplyWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FedPendingLasts = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FedHeardLasts = TimeSpan.FromHours(2);
    private const int FedHeardKept = 14;

    private readonly List<FedCommLine> _fedHeard = [];
    private readonly HashSet<string> _otherCorporations = new(StringComparer.OrdinalIgnoreCase);
    private string? _ownCorporation;
    private DateTimeOffset _fedReadThrough = DateTimeOffset.MinValue;
    private DateTimeOffset _fedAnsweredThrough = DateTimeOffset.UtcNow;
    private DateTimeOffset _nextFedSpeechAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(2, 8));
    private DateTimeOffset _nextFedOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(8, 40));
    private Task<string?>? _fedBanterTask;
    private (string Line, DateTimeOffset At)? _fedPending;

    private async Task<AutonomousTestActionResult?> TrySayFedBanterAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        ModelConfiguration? model = pilotModelTemplate ?? identityModelTemplate;
        if (fedBanterProvider is null || model is null)
        {
            return null;
        }
        ListenToFedComm(currentAgentId, situation);

        if (_fedBanterTask is { IsCompleted: true } finished)
        {
            _fedBanterTask = null;
            string? said = null;
            try
            {
                said = await finished.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogInformation("Fed comm banter not written for agent {AgentId}: {Message}", currentAgentId, exception.Message);
            }
            if (said is not null)
            {
                if (FedBanter.Safe(said, FedPrivateTerms()) is { } safe)
                {
                    _fedPending = (safe, DateTimeOffset.UtcNow);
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
                _nextFedSpeechAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Random.Shared.Next(240, 600));
                try
                {
                    await radio.SendFederationMessageAsync(currentAgentId, pending.Line, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogInformation("Fed comm line not sent for agent {AgentId}: {Message}", currentAgentId, exception.Message);
                    return null;
                }
                statusStore?.SetActivity(currentAgentId, "Fed comm: " + pending.Line, situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            return null;
        }

        if (_fedBanterTask is not null || !canSpeak || DateTimeOffset.UtcNow < _nextFedSpeechAt)
        {
            return null;
        }
        string? occasion = null;
        if (_fedHeard.LastOrDefault(line => !line.FromSelf) is { } latest &&
            latest.At > _fedAnsweredThrough &&
            DateTimeOffset.UtcNow - latest.At < FedReplyWindow)
        {
            _fedAnsweredThrough = latest.At;
            occasion = $"{latest.Sender}{(latest.FromCorpMate ? " (your corp mate)" : string.Empty)} just said something on the comm-link. " +
                       "Reply if you have something to say to it, or to anyone else in the conversation; stay quiet otherwise.";
        }
        else if (DateTimeOffset.UtcNow >= _nextFedOpenerAt)
        {
            _nextFedOpenerAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Random.Shared.Next(30, 76));
            occasion = _fedHeard.Count == 0
                ? "The comm-link has been quiet. Start something: a taunt at a rival, a boast, a jab at a corp mate, a question to the galaxy."
                : "The comm-link has gone quiet for a while. Pick the conversation back up or start a new one.";
        }
        if (occasion is null)
        {
            return null;
        }
        AgentPersonality personality = await EnsurePersonalityAsync(currentAgentId, _team.OwnTraderName, cancellationToken).ConfigureAwait(false);
        GameSnapshot? snapshot = situation.Snapshot;
        string speaker = _team.OwnTraderName ?? currentAgentId;
        var context = new FedBanterContext(
            speaker,
            personality.Describe(),
            _ownCorporation,
            snapshot?.Ship?.ShipType,
            snapshot?.Alignment switch { > 100 => "good", < -100 => "evil", null => null, _ => "neutral" },
            _team.TraderNames.Values.Where(name => !string.IsNullOrWhiteSpace(name) &&
                                                    !string.Equals(name, speaker, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            _otherCorporations.Where(name => !string.Equals(name, _ownCorporation, StringComparison.OrdinalIgnoreCase)).ToArray(),
            _fedHeard.ToArray(),
            occasion);
        IFedBanterProvider provider = fedBanterProvider;
        _fedBanterTask = Task.Run(() => provider.SpeakAsync(model, context, CancellationToken.None), CancellationToken.None);
        return null;
    }

    /// <summary>Reads new Fed comm lines, and the corporation names, from the server's lines since the last look.</summary>
    private void ListenToFedComm(string currentAgentId, GameSituationReport situation)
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
        foreach (FedCommLine heard in FedBanter.Read(fresh, _team.OwnTraderName, _team.TraderNames.Values))
        {
            if (_fedHeard.Any(known => known.Sender == heard.Sender && known.Text == heard.Text &&
                                       (heard.At - known.At).Duration() < TimeSpan.FromSeconds(30)))
            {
                continue;
            }
            _fedHeard.Add(heard);
        }
        _fedHeard.RemoveAll(line => DateTimeOffset.UtcNow - line.At > FedHeardLasts);
        if (_fedHeard.Count > FedHeardKept)
        {
            _fedHeard.RemoveRange(0, _fedHeard.Count - FedHeardKept);
        }
    }

    /// <summary>Names never said on the public channel: the corp's planets.</summary>
    private IEnumerable<string> FedPrivateTerms() =>
        CitadelPlanetNames.Concat(_planetFarm.Roles.Values).Distinct(StringComparer.OrdinalIgnoreCase);
}
