using System.Globalization;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Message silence during a flood (user, 2026-12-22): Computer, Personal Settings, 7 ("Silence ALL messages") stops every game
/// message, so a fighter-report flood - the rival corp paying tolls at our fighters reprinted corp-b's Command prompt about
/// 340 times a minute and stalled its CEO - goes quiet. It also hides player arrivals and hails, so it is only kept for
/// <see cref="MessageSilenceHold"/> and then turned off; a flood still running turns it on again at the next check. The time it
/// was turned on is saved, so a restart while silenced still turns it off.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private const string MessageSilenceKey = "Messages:SilencedAt";
    private static readonly TimeSpan MessageSilenceHold = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MessageSilenceRetry = TimeSpan.FromMinutes(5);

    /// <summary>Fighter and toll reports: the lines a flood is made of.</summary>
    private static readonly Regex FloodReportLine = new(
        @"Fighters Report Sector|Report Sector \d+:|paid the toll of|of your fighters in sector|Received from Deployed Fighters",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private DateTimeOffset? _messagesSilencedAt;
    private bool _messageSilenceLoaded;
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

    private async Task<AutonomousTestActionResult?> TryManageMessageSilenceAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        // Travel does not stop it: corp-b's CEO went silent at 08:42 on its way to Terra and, still travelling, was never
        // restored (2026-12-22). The settings menu is opened from the Command prompt between hops, like any status request.
        if (!allowGameActions || gameScriptRunner is not IAutonomousPlanetOperations settings ||
            sessionState.WorldTradeModeStarted ||
            DateTimeOffset.UtcNow < _nextMessageSilenceAttemptAt || !IsCommandPromptEligible(situation))
        {
            return null;
        }
        if (!_messageSilenceLoaded)
        {
            _messageSilenceLoaded = true;
            if (await GetAgentSettingAsync(agentId, MessageSilenceKey, cancellationToken).ConfigureAwait(false) is { Length: > 0 } saved &&
                DateTimeOffset.TryParse(saved, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset since))
            {
                _messagesSilencedAt = since;
            }
        }

        bool wanted;
        if (_messagesSilencedAt is { } silencedAt)
        {
            if (DateTimeOffset.UtcNow - silencedAt < MessageSilenceHold)
            {
                return null;
            }
            wanted = false;
        }
        else if (IsMessageFlood(situation.RecentServerText))
        {
            wanted = true;
        }
        else
        {
            return null;
        }

        _nextMessageSilenceAttemptAt = DateTimeOffset.UtcNow.Add(MessageSilenceRetry);
        bool? shown;
        try
        {
            shown = await settings.SetMessageSilenceAsync(agentId, wanted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or InvalidDataException)
        {
            logger.LogWarning(exception, "Agent {AgentId}: could not {Action} messages.", agentId, wanted ? "silence" : "restore");
            return null;
        }
        // Remember what the menu showed; unknown keeps the old belief, so an unconfirmed silence is still turned off later.
        if (shown == true || (shown is null && wanted))
        {
            _messagesSilencedAt ??= DateTimeOffset.UtcNow;
        }
        else if (shown == false)
        {
            _messagesSilencedAt = null;
        }
        await SetAgentSettingAsync(agentId, MessageSilenceKey, _messagesSilencedAt?.ToString("O") ?? string.Empty, cancellationToken)
            .ConfigureAwait(false);
        string text = wanted
            ? $"Fighter-report flood: silenced all messages (C N 7) for {MessageSilenceHold.TotalMinutes:0} minutes; menu shows {Describe(shown)}."
            : $"Restored messages after {MessageSilenceHold.TotalMinutes:0} minutes of silence; menu shows {Describe(shown)}.";
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "diagnostic", "message-silence", text,
            "fighter-report flood"));
        return RecordPlanetStep(agentId, situation, wanted ? "Silenced messages during a flood" : "Restored messages",
            "SetMessageSilence", text);

        static string Describe(bool? state) => state switch { true => "silenced", false => "not silenced", null => "unknown" };
    }
}
