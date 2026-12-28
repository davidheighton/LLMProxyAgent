using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Message silence during a flood (user, 2026-12-22): Computer, Personal Settings, 7 ("Silence ALL messages") stops every game
/// message, so a fighter-report flood - the rival corp paying tolls at our fighters reprinted corp-b's Command prompt about
/// 340 times a minute and stalled its CEO - goes quiet. It also hides player arrivals and hails, so it is only kept for
/// <see cref="MessageSilenceHold"/> and then turned off; a flood still running turns it on again at the next check.
/// The member knows its own setting from the game's lines (<see cref="CommsAwareness"/>, user, 2026-12-26) and opens any silence
/// that has no reason, whoever caused it. It may also choose half an hour of quiet itself; critical scripts run silenced.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan MessageSilenceHold = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MessageSilenceRetry = TimeSpan.FromMinutes(5);

    /// <summary>Fighter and toll reports: the lines a flood is made of.</summary>
    private static readonly Regex FloodReportLine = new(
        @"Fighters Report Sector|Report Sector \d+:|paid the toll of|of your fighters in sector|Received from Deployed Fighters",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly TimeSpan MessageQuietHold = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MessageQuietEvery = TimeSpan.FromHours(4);

    private CommsSettings _commsSettings = new();
    private DateTimeOffset _commsSettingsReadThrough = DateTimeOffset.MinValue;
    private DateTimeOffset _silenceSeenAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _messagesSilentUntil;
    private bool _wantsQuiet;
    private bool _ownQuiet; // the silence that is on now is the member's own wish
    private DateTimeOffset _nextQuietAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextMessageSilenceAttemptAt = DateTimeOffset.MinValue;

    /// <summary>
    /// A flood: of the recent lines kept (at most 32, under two minutes old), at least <paramref name="minimumReports"/> are
    /// fighter or toll reports, all within 90 seconds.
    /// </summary>
    public static bool IsMessageFlood(IReadOnlyList<ObservedGameText> recent, int minimumReports = 16)
    {
        ObservedGameText[] reports = recent.Where(line => FloodReportLine.IsMatch(line.Text)).ToArray();
        return reports.Length >= minimumReports &&
               reports[^1].ObservedAt - reports[0].ObservedAt <= TimeSpan.FromSeconds(90);
    }

    /// <summary>The server's lines still held, or the few of the situation report where the runner keeps none.</summary>
    private IReadOnlyList<(DateTimeOffset At, string Text)> RecentGameLines(string agentId, GameSituationReport situation) =>
        gameScriptRunner is IAutonomousCombatOperations combat && combat.ReadRecentServerLines(agentId) is { Count: > 0 } held
            ? held
            : situation.RecentServerText.Select(line => (line.ObservedAt, line.Text)).ToArray();

    /// <summary>
    /// Whether this member hears the corp's fighters out through a flood: a capture pilot between jobs. It waits for just those reports, and
    /// has no dialog that the flood could upset; three reports a second did not stop corp-b's CEO at its colonist runs (2026-12-27 02:20).
    /// </summary>
    public static bool ListensForTheCorp(string? role, bool travelling, bool striking, bool chasing) =>
        role is RoleCapturer && !travelling && !striking && !chasing;

    /// <summary>
    /// Reads this member's message settings from the game's own lines, every cycle and also while a script runs: scripts and
    /// failed dialogs change them too.
    /// </summary>
    private void ObserveCommsSettings(string agentId, GameSituationReport situation)
    {
        (DateTimeOffset At, string Text)[] fresh = RecentGameLines(agentId, situation).Where(line => line.At > _commsSettingsReadThrough).ToArray();
        if (fresh.Length == 0)
        {
            return;
        }
        _commsSettingsReadThrough = fresh.Max(line => line.At);
        // Read apart from what was known, so that a line that repeats the known state still counts as having seen it.
        CommsSettings seen = CommsAwareness.Observe(_commsSettings with { Silenced = null }, fresh.Select(line => line.Text));
        if (seen.Silenced is not null)
        {
            _silenceSeenAt = _commsSettingsReadThrough;
        }
        _commsSettings = seen with { Silenced = seen.Silenced ?? _commsSettings.Silenced };
    }

    private async Task<AutonomousTestActionResult?> TryManageMessageSilenceAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        // Travel does not stop it: corp-b's CEO went silent at 08:42 on its way to Terra and, still travelling, was never
        // restored (2026-12-22). The setting is changed at the Command prompt between hops, like any status request.
        if (!allowGameActions || gameScriptRunner is not IAutonomousPlanetOperations settings ||
            sessionState.WorldTradeModeStarted ||
            DateTimeOffset.UtcNow < _nextMessageSilenceAttemptAt || !IsCommandPromptEligible(situation))
        {
            return null;
        }
        // A line still waiting to be said goes out before the member turns its radio off.
        CommsSettings current = CommsAwareness.IsStale(_silenceSeenAt, DateTimeOffset.UtcNow) ? _commsSettings with { Silenced = null } : _commsSettings;
        bool listens = ListensForTheCorp(_myRole, sessionState.Travel is not null, _strikeStage != "None",
            _distressTarget is { } chased && DateTimeOffset.UtcNow < chased.Until);
        if (CommsAwareness.Decide(current, IsMessageFlood(situation.RecentServerText), _wantsQuiet && _fedPending is null,
                _messagesSilentUntil, DateTimeOffset.UtcNow, listens && !_ownQuiet) is not { } change)
        {
            return null;
        }

        bool? before = _commsSettings.Silenced;
        _nextMessageSilenceAttemptAt = DateTimeOffset.UtcNow.Add(change.Silence ? MessageSilenceRetry : TimeSpan.FromMinutes(1));
        bool? shown = null;
        try
        {
            shown = await settings.SetMessageSilenceAsync(agentId, change.Silence, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or InvalidDataException)
        {
            logger.LogInformation("Agent {AgentId}: could not {Action} messages: {Message}", agentId,
                change.Silence ? "silence" : "restore", exception.Message);
        }
        // The key can have worked although the dialog failed (five of six ships were left silenced that way, 2026-12-22 to 24):
        // the game's own lines say what the setting is now.
        ObserveCommsSettings(agentId, situation);
        if (shown is not null)
        {
            _commsSettings = _commsSettings with { Silenced = shown };
            _silenceSeenAt = DateTimeOffset.UtcNow;
        }
        if (_commsSettings.Silenced is not { } now)
        {
            return null;
        }
        if (now)
        {
            if (change.Silence)
            {
                _ownQuiet = _wantsQuiet;
                _messagesSilentUntil = DateTimeOffset.UtcNow.Add(_wantsQuiet ? MessageQuietHold : MessageSilenceHold);
            }
        }
        else
        {
            _messagesSilentUntil = null;
            _ownQuiet = false;
        }
        if (now == change.Silence)
        {
            _wantsQuiet = false;
        }
        if (now == before)
        {
            return null;
        }
        // A first look that finds messages on is no news; anything else the member should know about itself.
        string text = now
            ? $"Silenced all messages: {change.Reason}." + (_messagesSilentUntil is { } until ? $" On again at {until:HH:mm} UTC." : string.Empty)
            : before is null ? "Checked my message settings: messages are on." : $"Messages are on again: {change.Reason}.";
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "diagnostic", "message-silence", text, change.Reason));
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(agentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Comms", text), cancellationToken)
                .ConfigureAwait(false);
        }
        return RecordPlanetStep(agentId, situation, now ? "Silenced messages" : "Messages on", "SetMessageSilence", text);
    }
}
