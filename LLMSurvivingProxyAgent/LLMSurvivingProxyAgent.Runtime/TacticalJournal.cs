using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

public sealed record TacticalEvent(
    string AgentId, string? EpisodeId, string Epoch, string OperationId, int Sequence,
    DateTimeOffset At, string Kind, string Phase, bool Terminal, object Evidence);

public interface ITacticalJournal
{
    void Record(TacticalEvent item);
}

// Observation must never hold up a game prompt. The single writer owns the SQLite connection.
public sealed class TacticalJournal(string connectionString, ILogger<TacticalJournal> logger,
    ILlmInteractionHistoryStore? history = null)
    : IHostedService, ITacticalJournal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly Channel<TacticalEvent> _events = Channel.CreateBounded<TacticalEvent>(
        new BoundedChannelOptions(2048) { SingleReader = true });
    private long _lost;
    public long LostEvents => Interlocked.Read(ref _lost);

    public void Record(TacticalEvent item)
    {
        if (!_events.Writer.TryWrite(item))
            ReportLoss(item, null);
    }

    private void ReportLoss(TacticalEvent item, Exception? exception)
    {
        long count = Interlocked.Increment(ref _lost);
        if (count == 1 || count % 100 == 0)
            logger.LogError(exception, "Tactical journal degraded: {Count} events lost; last operation {Id}",
                count, item.OperationId);
    }

    private Task _writer = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _writer = Task.Run(DrainAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _events.Writer.TryComplete();
        return _writer.WaitAsync(cancellationToken);
    }

    private async Task DrainAsync()
    {
        await using var db = new SqliteConnection(connectionString);
        bool initialized = false;
        await foreach (var item in _events.Reader.ReadAllAsync())
        {
            try
            {
                if (!initialized)
                {
                    if (db.State != System.Data.ConnectionState.Open)
                        await db.OpenAsync();
                    using var setup = db.CreateCommand();
                    setup.CommandText = """
                        CREATE TABLE IF NOT EXISTS tactical_events (
                          agent_id TEXT NOT NULL, episode_id TEXT, epoch TEXT NOT NULL,
                          operation_id TEXT NOT NULL, sequence INTEGER NOT NULL, at_utc TEXT NOT NULL,
                          kind TEXT NOT NULL, phase TEXT NOT NULL, terminal INTEGER NOT NULL, evidence TEXT NOT NULL,
                          PRIMARY KEY(operation_id, sequence));
                        CREATE INDEX IF NOT EXISTS ix_tactical_episode ON tactical_events(episode_id, at_utc);
                        CREATE UNIQUE INDEX IF NOT EXISTS ix_tactical_terminal
                          ON tactical_events(operation_id) WHERE terminal=1;
                        """;
                    await setup.ExecuteNonQueryAsync();
                    initialized = true;
                }
                using var insert = db.CreateCommand();
                insert.CommandText = """
                    INSERT INTO tactical_events(agent_id, episode_id, epoch, operation_id, sequence,
                      at_utc, kind, phase, terminal, evidence)
                    VALUES ($agent, $episode, $epoch, $op, $seq, $at, $kind, $phase, $terminal, $evidence)
                    ON CONFLICT(operation_id, sequence) DO NOTHING;
                    """;
                insert.Parameters.AddWithValue("$agent", item.AgentId);
                insert.Parameters.AddWithValue("$episode", (object?)item.EpisodeId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$epoch", item.Epoch);
                insert.Parameters.AddWithValue("$op", item.OperationId);
                insert.Parameters.AddWithValue("$seq", item.Sequence);
                insert.Parameters.AddWithValue("$at", item.At.UtcDateTime.ToString("O"));
                insert.Parameters.AddWithValue("$kind", item.Kind);
                insert.Parameters.AddWithValue("$phase", item.Phase);
                insert.Parameters.AddWithValue("$terminal", item.Terminal);
                insert.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(item.Evidence, Json));
                await insert.ExecuteNonQueryAsync();
                if (item.Terminal && item.Evidence is MovementEvidence { InteractionId: { Length: > 0 } id } move &&
                    history is not null)
                {
                    try
                    {
                        string submission = move.SubmittedTarget is { } target ? $"target attempted: {target}" : "no target submission recorded";
                        string observation = move.ObservedSector is { } sector ? $"; observed sector: {sector}" : "";
                        string detail = move.Reason is null ? "" : $" ({move.Reason})";
                        string options = move.ExplorationOptions is { Count: > 0 } exits
                            ? $" Exploration exits: {exits.Count}; policy default: {exits[0]}." : "";
                        history.RecordAppliedOutcome(id,
                            $"{move.Source}: proposed {move.Proposed} ({move.ProposedTarget}); selected move to {move.SelectedTarget}; " +
                            $"{submission}{observation}. Movement: {item.Phase}{detail}.{options}");
                    }
                    catch (Exception ex) when (ex is SqliteException or KeyNotFoundException)
                    {
                        logger.LogWarning(ex, "Movement receipt saved but model history unavailable for {Id}", id);
                    }
                }
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or NotSupportedException or InvalidOperationException)
            {
                ReportLoss(item, ex);
                initialized = false;
            }
        }
    }
}
