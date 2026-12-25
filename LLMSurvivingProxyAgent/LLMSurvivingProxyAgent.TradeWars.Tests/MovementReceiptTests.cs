using System.Collections.Concurrent;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

internal sealed class RecordingTacticalJournal : ITacticalJournal
{
    public ConcurrentQueue<TacticalEvent> Events { get; } = new();
    public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Record(TacticalEvent item)
    {
        Events.Enqueue(item);
        if (item.Terminal)
            Finished.TrySetResult();
    }
}

public sealed class MovementReceiptTests
{
    private static MovementTrace Start(ITacticalJournal journal)
    {
        var trace = new MovementTrace(journal, "agent", "episode", "epoch",
            new MovementEvidence("step", "interaction", TrajectoryDecisionSource.PilotOverriddenByPolicy,
                10, AutonomousTestAction.MoveToAdjacentSector, 20, 30));
        trace.Record("Selected");
        return trace;
    }

    [Theory]
    [InlineData(40, false, "Confirmed")]
    [InlineData(30, false, "Contradicted")]
    [InlineData(10, true, "Refused")]
    [InlineData(null, false, "Unknown")]
    public void OnlySubmittedTargetAndNewObservationCanConfirm(int? observed, bool retreat, string phase)
    {
        var journal = new RecordingTacticalJournal();
        var trace = Start(journal);
        trace.Record("DeferredForRefresh");
        trace.Resume("step2");
        trace.Authorize(40, "approval");
        trace.Dispatch();
        trace.Observe(MovementPhase.MoveKeyAttempted);
        trace.Observe(MovementPhase.MoveKeyAccepted);
        trace.Observe(MovementPhase.SectorPromptObserved);
        trace.Observe(MovementPhase.TargetAttempted);
        trace.Observe(MovementPhase.TargetAccepted);
        var sent = DateTimeOffset.UtcNow.AddSeconds(-5);
        trace.AwaitEvidence(sent);
        var result = new GameSnapshot(observed, 500, 10, null, sent.AddSeconds(1));
        trace.Resolve(40, sent, result with { ObservedAt = sent });
        Assert.False(trace.Terminal);
        trace.Resolve(40, sent, result, retreat);
        trace.Resolve(40, sent, result, retreat);
        trace.Interrupt("SessionReset");
        var terminal = Assert.Single(journal.Events, item => item.Terminal);
        Assert.Single(journal.Events.Select(item => item.OperationId).Distinct());
        Assert.Equal(phase, terminal.Phase);
        var evidence = Assert.IsType<MovementEvidence>(terminal.Evidence);
        Assert.Equal(20, evidence.ProposedTarget);
        Assert.Equal(30, evidence.SelectedTarget);
        Assert.Equal(40, evidence.SubmittedTarget);
        Assert.Equal("step2", evidence.StepId);
    }

    [Theory]
    [InlineData(false, "OperatorDenied", "NotSent")]
    [InlineData(false, "LateHazard", "NotSent")]
    [InlineData(true, "Cancelled", "Unknown")]
    [InlineData(true, "SessionReset", "Unknown")]
    public void InterruptionPreservesUncertainty(bool started, string reason, string expected)
    {
        var journal = new RecordingTacticalJournal();
        var trace = Start(journal);
        if (started)
        {
            trace.Dispatch();
            trace.Observe(MovementPhase.MoveKeyAccepted);
        }
        trace.Interrupt(reason);
        Assert.Equal(expected, Assert.Single(journal.Events, item => item.Terminal).Phase);
    }

    [Fact]
    public void ArrivalWithoutSenderEvidenceIsUnknownEvenIfCreditsIncreased()
    {
        var journal = new RecordingTacticalJournal();
        var trace = Start(journal);
        var sent = DateTimeOffset.UtcNow.AddSeconds(-5);
        trace.Authorize(30, null);
        trace.Dispatch();
        trace.AwaitEvidence(sent);
        trace.Resolve(30, sent, new GameSnapshot(30, 999999, 9, null, sent.AddSeconds(1)));
        Assert.Equal("Unknown", Assert.Single(journal.Events, item => item.Terminal).Phase);
    }

    [Fact]
    public async Task JournalDrainsOnStopAndDeduplicatesEvents()
    {
        string path = Path.Combine(Path.GetTempPath(), $"tactical-{Guid.NewGuid():N}.db");
        string connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        try
        {
            var history = new SqliteLlmInteractionHistoryStore(connection);
            var now = DateTimeOffset.UtcNow;
            history.Record(new LlmInteractionRecord("interaction", "agent", "Pilot", "Ollama", "pilot", 1,
                now, now, "choose", "move", true, null));
            var journal = new TacticalJournal(connection, NullLogger<TacticalJournal>.Instance, history);
            await journal.StartAsync(default);
            var captured = new RecordingTacticalJournal();
            var trace = Start(captured);
            trace.Dispatch();
            trace.Observe(MovementPhase.MoveKeyRejected);
            foreach (var item in captured.Events)
            {
                journal.Record(item);
                journal.Record(item);
            }
            await journal.StopAsync(default);
            Assert.Equal(0, journal.LostEvents);
            var outcome = Assert.Single(new SqliteLlmInteractionHistoryStore(connection).GetRecent("agent")).AppliedOutcome;
            Assert.Contains("PilotOverriddenByPolicy", outcome);
            Assert.Contains("MoveKeyRejected", outcome);
            using var db = new SqliteConnection(connection);
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM tactical_events WHERE terminal=1 AND phase='MoveKeyRejected'";
            Assert.Equal(1L, cmd.ExecuteScalar());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
