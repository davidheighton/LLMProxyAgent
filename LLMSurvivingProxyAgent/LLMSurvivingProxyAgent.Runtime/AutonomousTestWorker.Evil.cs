using System.Globalization;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The evil playstyle (user, 2026-12-28). Once the corp is joined, a member loses alignment by dumping Terra colonists outside FedSpace and
/// by attacking ports with one fighter, then sells and steals Equipment. What each act costs, and what a corp of mixed sides suffers, is
/// not known for this game: every result is journaled under "EvilPlay" with the alignment before and after.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private const int EvilMinimumColonistHolds = 10;

    private long? _evilAlignmentBefore;
    private long? _evilExperienceBefore;
    private DateTimeOffset _evilActedAt;
    private string _evilAct = string.Empty;
    private bool _evilColonistsAboard;
    private int _evilDumps;
    private long _evilDumpLoss;
    private bool _evilWasInCorp;
    private bool _evilTurnedReported;
    private DateTimeOffset _evilTripBlockedUntil;
    private DateTimeOffset _evilRejoinAt;

    /// <summary>World Trade waits while the ship can lose alignment: at most 45 minutes in a row, so the income never stops for good.</summary>
    private bool _evilTurning;
    private DateTimeOffset _evilTurningSince;
    private DateTimeOffset _evilPausedUntil;
    private static readonly TimeSpan EvilTurningSpell = TimeSpan.FromMinutes(45);

    private long? _alignmentPosted;
    private readonly Dictionary<string, long> _corpAlignments = new(StringComparer.OrdinalIgnoreCase);

    private void UpdateEvilTurning(bool canTurnNow, DateTimeOffset now)
    {
        if (!canTurnNow || now < _evilPausedUntil)
        {
            _evilTurning = false;
            return;
        }
        if (!_evilTurning)
        {
            _evilTurning = true;
            _evilTurningSince = now;
        }
        else if (now - _evilTurningSince >= EvilTurningSpell)
        {
            _evilTurning = false;
            _evilPausedUntil = now + EvilTurningSpell;
        }
    }

    private Task JournalEvilAsync(string agentId, string text, CancellationToken cancellationToken) => agentStore is null
        ? Task.CompletedTask
        : agentStore.AppendJournalEntryAsync(agentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "EvilPlay", text), cancellationToken);

    /// <summary>Compares the first status read after an evil act with the one before it.</summary>
    private async Task MeasureEvilActAsync(string agentId, GameSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_evilAlignmentBefore is not { } before || snapshot.Alignment is not { } alignment || snapshot.ObservedAt <= _evilActedAt)
        {
            return;
        }
        if (_evilAct == "dump")
        {
            _evilDumps++;
            _evilDumpLoss += Math.Max(0, before - alignment);
        }
        _evilAlignmentBefore = null;
        await JournalEvilAsync(agentId,
            $"Result of {_evilAct}: alignment {before} -> {alignment} ({alignment - before:+0;-0;0}), experience " +
            $"{_evilExperienceBefore?.ToString(CultureInfo.InvariantCulture) ?? "?"} -> {snapshot.Experience?.ToString(CultureInfo.InvariantCulture) ?? "?"}.",
            cancellationToken).ConfigureAwait(false);
    }

    private void RememberEvilAct(string act, GameSnapshot snapshot)
    {
        _evilAct = act;
        _evilAlignmentBefore = snapshot.Alignment;
        _evilExperienceBefore = snapshot.Experience;
        _evilActedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Notes the moment the game puts a member out of the corporation, and lets it ask again once its side is evil.</summary>
    private async Task WatchCorpMembershipAsync(string agentId, GameSnapshot snapshot, CancellationToken cancellationToken)
    {
        bool inCorp = snapshot.CorporationId is > 0;
        if (_evilWasInCorp && !inCorp)
        {
            string text = $"No longer in the corporation at alignment {snapshot.Alignment}: the likely cause is a side opposite the CEO's.";
            await JournalEvilAsync(agentId, text, cancellationToken).ConfigureAwait(false);
            await PostTeamAsync(agentId, "evil", text, cancellationToken).ConfigureAwait(false);
            _evilRejoinAt = DateTimeOffset.UtcNow;
        }
        _evilWasInCorp = inCorp;
        if (!inCorp && snapshot.Alignment is < 0 && _team.CorpNumber is not null && _evilRejoinAt != default && DateTimeOffset.UtcNow >= _evilRejoinAt)
        {
            // The join routine gives up after a few tries; the CEO may turn later than this member.
            _evilRejoinAt = DateTimeOffset.UtcNow.AddMinutes(5);
            _team.CorpAttempts = 0;
        }
    }

    private async Task<AutonomousTestActionResult?> TryPlayEvilAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        bool? currentSectorIsFederationSpace,
        bool movementEnabled,
        CancellationToken cancellationToken)
    {
        if (!CorpPlaystyle.Evil ||
            !allowGameActions ||
            !movementEnabled ||
            currentSector is not { } sector ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            situation.Snapshot is not { SynchronizedCredits: { } credits, Alignment: { } alignment } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        await MeasureEvilActAsync(currentAgentId, snapshot, cancellationToken).ConfigureAwait(false);
        bool hasTeam = !string.IsNullOrWhiteSpace(teamId);
        if (hasTeam)
        {
            await WatchCorpMembershipAsync(currentAgentId, snapshot, cancellationToken).ConfigureAwait(false);
        }
        if (_evilAlignmentBefore is not null && DateTimeOffset.UtcNow - _evilActedAt < TimeSpan.FromMinutes(1))
        {
            return null; // the act's price is not read yet
        }

        bool mustTurn = CorpPlaystyle.MustTurn(true, alignment);
        _corpAlignments[currentAgentId] = alignment;
        if (hasTeam && _alignmentPosted != alignment && (_alignmentPosted is null || Math.Abs(alignment - _alignmentPosted.Value) >= 5))
        {
            _alignmentPosted = alignment;
            await PostTeamAsync(currentAgentId, "alignment", alignment.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }
        UpdateEvilTurning(
            mustTurn && CorpPlaystyle.MayTurn(hasTeam, snapshot.CorporationId is > 0, DateTimeOffset.UtcNow - _workerStartedAt) &&
            (CorpPlaystyle.ColonistsWorthDumping(_evilDumps, _evilDumpLoss) || snapshot.Shields is >= NewPlayerEvilShields || credits >= NewPlayerEvilShieldBudget),
            DateTimeOffset.UtcNow);
        if (!mustTurn && !_evilTurnedReported)
        {
            _evilTurnedReported = true;
            string turned = $"{(snapshot.Ship?.Owner is { Length: > 0 } owner ? owner : currentAgentId)} is evil now: alignment {alignment}.";
            await JournalEvilAsync(currentAgentId, turned, cancellationToken).ConfigureAwait(false);
            if (hasTeam)
            {
                await PostTeamAsync(currentAgentId, "evil", turned, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            // Colonists taken on for this go overboard in the first sector outside FedSpace, also in the middle of a trip.
            if (_evilColonistsAboard && sector > 10 && sector != starDockSector && currentSectorIsFederationSpace is false)
            {
                _evilColonistsAboard = false;
                RememberEvilAct("dump", snapshot);
                IReadOnlyList<string> dumped = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken).ConfigureAwait(false);
                string text = $"Dumped the colonists in sector {sector} at alignment {alignment}: {string.Join(" | ", dumped.TakeLast(5))}";
                await JournalEvilAsync(currentAgentId, text, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Dumped colonists in space to turn evil", "JettisonColonists", text);
            }

            if (sessionState.Travel is { } arriving && arriving.Destination.Sector == sector)
            {
                sessionState.Travel = null;
            }
            if (sessionState.Travel is not null)
            {
                return null;
            }
            if (mustTurn && !CorpPlaystyle.MayTurn(hasTeam, snapshot.CorporationId is > 0, DateTimeOffset.UtcNow - _workerStartedAt))
            {
                return null;
            }
            if (sessionState.WorldTradeModeStarted)
            {
                if (!_evilTurning)
                {
                    return null; // income goes on; stealing waits until the ship is free
                }
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                statusStore?.SetActivity(currentAgentId, "World Trade stopped to turn evil", situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            if (mustTurn && CorpPlaystyle.ColonistsWorthDumping(_evilDumps, _evilDumpLoss) && DateTimeOffset.UtcNow >= _evilTripBlockedUntil &&
                (_evilColonistsAboard || snapshot.HoldsEmpty is >= EvilMinimumColonistHolds))
            {
                if (!_evilColonistsAboard && sector == TerraSectorNumber)
                {
                    int groups = await planets.TakeColonistsAtTerraAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    _evilColonistsAboard = groups > 0;
                    if (groups <= 0)
                    {
                        _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Took colonists at Terra to dump in space", "TakeColonists",
                        $"Took {groups} groups of colonists at Terra; they go overboard outside FedSpace to lower the alignment ({alignment}).");
                }
                int? target = !_evilColonistsAboard ? TerraSectorNumber : starDockSector;
                if (target is null && moveTargetProvider is not null)
                {
                    target = (await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(sector, cancellationToken).ConfigureAwait(false))
                        .Where(next => next > 10).Cast<int?>().FirstOrDefault();
                }
                if (target is { } goTo && goTo != sector &&
                    await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, goTo,
                        _evilColonistsAboard ? "open space" : "Terra",
                        _evilColonistsAboard ? "Carry colonists out of FedSpace and dump them to turn evil." : "Fetch colonists to dump in space, to turn evil.",
                        cancellationToken).ConfigureAwait(false) is { } trip)
                {
                    return trip;
                }
                _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
            }

            if (DateTimeOffset.UtcNow < _newPlayer.BlockedUntil || _evilColonistsAboard)
            {
                return null;
            }
            await LoadNewPlayerGoalAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            int attackedBefore = _newPlayer.LastAttackSector ?? 0;
            AutonomousTestActionResult? step = await TryRunNewPlayerSsmAsync(currentAgentId, sessionState, situation, planets, sector, starDockSector,
                currentSectorIsFederationSpace, snapshot, credits, cancellationToken).ConfigureAwait(false);
            if (mustTurn && (_newPlayer.LastAttackSector ?? 0) != attackedBefore)
            {
                RememberEvilAct("one-fighter port attack", snapshot);
            }
            return step;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _newPlayer.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            await JournalEvilAsync(currentAgentId, $"Evil step failed in sector {sector}: {exception.Message}", cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, $"Evil step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }
}
