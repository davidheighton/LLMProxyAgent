using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The defender World Trades while no defence is due (user, 2026-12-12). A running script skips the routines and the corp
/// channel, so a strike call or a mate's distress post stops it at once, and it also stops every few minutes to let the
/// defence routines look; with nothing due it starts again.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static readonly TimeSpan DefenderDutyCheckEvery = TimeSpan.FromMinutes(20);
    private DateTimeOffset _defenderTradeSince = DateTimeOffset.MinValue;
    private DateTimeOffset _nextDefenderCallPeekAt = DateTimeOffset.MinValue;

    private bool IdleDefenderMayTrade =>
        !string.IsNullOrWhiteSpace(teamId) &&
        string.Equals(_myRole, RoleDefender, StringComparison.OrdinalIgnoreCase) &&
        _inventoryStage == "None" &&
        (_strike is null || !string.Equals(_strike.Defender, agentId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The corp post since <paramref name="since"/> that needs the defender: a strike naming it, or a mate's distress.</summary>
    public static string? DefenderCall(IEnumerable<AgentTeamMessage> posts, string defender, DateTimeOffset since) =>
        posts.Where(post => post.SentAt >= since && !string.Equals(post.FromAgentId, defender, StringComparison.OrdinalIgnoreCase))
            .Select(post => post.Kind switch
            {
                "strike" when post.Body.Split('|') is [_, _, _, _, _, _, var named, _] &&
                              string.Equals(named, defender, StringComparison.OrdinalIgnoreCase) => "a strike call",
                "distress" => "a corp mate's distress call",
                "prize" => "an emptied alien ship held for us",
                _ => null
            })
            .FirstOrDefault(call => call is not null);

    private async Task<AutonomousTestActionResult?> TryRecallDefenderFromTradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!IdleDefenderMayTrade || teamStore is null || gameScriptRunner is null)
        {
            return null;
        }
        string? reason = now - _defenderTradeSince >= DefenderDutyCheckEvery ? "a check of the defence routines" : null;
        if (reason is null && now >= _nextDefenderCallPeekAt)
        {
            _nextDefenderCallPeekAt = now.AddSeconds(20);
            reason = DefenderCall(
                await teamStore.GetMessagesAsync(teamId!, _team.LastMessageId, cancellationToken).ConfigureAwait(false),
                currentAgentId,
                _defenderTradeSince);
        }
        if (reason is null)
        {
            return null;
        }
        try
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The script holds the game off the Command prompt: ask again next cycle.
            _nextDefenderCallPeekAt = DateTimeOffset.MinValue;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        sessionState.WorldTradeModeStarted = false;
        sessionState.ActiveScriptObjective = null;
        sessionState.LastWorldTradeAttemptSector = null;
        statusStore?.SetActivity(currentAgentId, $"Stopped World Trade for {reason}", situation);
        return AutonomousTestActionResult.StatusRefreshPending;
    }
}
