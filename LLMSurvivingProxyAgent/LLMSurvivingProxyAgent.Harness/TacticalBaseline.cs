using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.Harness;

public static class TacticalBaseline
{
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string? Id(string? value) => string.IsNullOrWhiteSpace(value) ? null : Hash(value)[..24];
    private static string? Model(string? value) => value switch
    {
        null or "" => null,
        "qwen3:0.6b" or "qwen3:1.7b" or "qwen3:4b" or "qwen3:8b" => value,
        _ => Id(value)
    };

    private sealed record Attempt(string Agent, string Key, string Role, string? Backend, string? Model,
        int Number, DateTimeOffset Start, DateTimeOffset? Finish, bool? Success, string? Schema);

    private sealed record Selection(string Episode, int Segment, int Index, string Agent, string? Interaction,
        string Source, string Action, int Target, string? Objective, DateTimeOffset Decision,
        DateTimeOffset? Before, DateTimeOffset? After, double? HistoricalReward);

    public static async Task<string> ReadAsync(string directory, string batchId, DateTimeOffset? through,
        CancellationToken token = default)
    {
        string source = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "trajectories.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        var registry = new HarnessStore(source);
        ITrajectoryStore store = new SqliteTrajectoryStore(source);
        var batch = await registry.GetBatchAsync(batchId, token) ?? throw new ArgumentException("Unknown batch.");
        var cutoff = through ?? DateTimeOffset.MaxValue;
        if (cutoff < batch.CreatedAt) throw new ArgumentException("Cutoff precedes batch creation.");
        var all = (await registry.GetEpisodesAsync(null, token)).Where(x => x.CreatedAt <= cutoff).ToArray();
        var assignments = all.Where(x => x.BatchId == batchId).ToArray();
        var uniqueAgents = all.GroupBy(x => x.AgentId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selections = new List<Selection>();
        var episodes = new List<object>();
        foreach (var assignment in assignments)
        {
            var episode = await store.GetEpisodeAsync(assignment.EpisodeId, token);
            var recorded = await store.GetStepsAsync(assignment.EpisodeId, token);
            var steps = recorded.Where(s => s.DecidedAt <= cutoff).OrderBy(s => s.StepIndex)
                .ThenBy(s => s.StepId, StringComparer.Ordinal).ToArray();
            if (episode is not null && episode.AgentId != assignment.AgentId ||
                steps.Any(s => s.AgentId != assignment.AgentId || s.EpisodeId != assignment.EpisodeId))
                throw new InvalidOperationException("Inconsistent episode identity.");

            string agent = Id(assignment.AgentId)!;
            string key = Id(assignment.EpisodeId)!;
            var first = steps.FirstOrDefault()?.Before;
            episodes.Add(new
            {
                Episode = key, Agent = agent, Profile = Id(assignment.ProfileFileName), assignment.Ordinal,
                assignment.CreatedAt, AttemptCensusEligible = uniqueAgents.Contains(assignment.AgentId),
                Started = episode?.StartedAt <= cutoff ? episode.StartedAt : (DateTimeOffset?)null,
                FinalStatus = episode?.EndedAt <= cutoff && episode.IsTerminal ? episode.Status.ToString() : null,
                FirstObservation = first is null ? null : new
                {
                    first.ObservedAt, first.SynchronizedCredits, first.Turns, first.HoldsTotal, first.Shields,
                    first.FuelOre, first.Organics, first.Equipment, Fighters = first.Ship?.Fighters,
                    first.DensityScannerInstalled, first.HoloScannerInstalled
                },
                Steps = steps.Length,
                MissingIndices = steps.Length == 0 ? 0 : steps[^1].StepIndex + 1 - steps.Select(s => s.StepIndex).Distinct().Count(),
                Segments = steps.GroupBy(s => s.Segment).OrderBy(g => g.Key).Select(g => new
                {
                    Segment = g.Key, Steps = g.Count(), First = g.Min(s => s.DecidedAt), Last = g.Max(s => s.DecidedAt)
                }).ToArray()
            });
            foreach (var s in steps)
            {
                var after = s.CompletedAt <= cutoff && s.After?.ObservedAt <= cutoff ? s.After : null;
                bool verified = s.Reward?.Verified == true && s.Before is not null && after?.ObservedAt > s.Before.ObservedAt;
                selections.Add(new(key, s.Segment, s.StepIndex, agent, Id(s.InteractionId), s.Source.ToString(),
                    Enum.TryParse<AutonomousTestAction>(s.Action, out var action) && Enum.IsDefined(action)
                        ? action.ToString() : "Unknown",
                    s.TargetSector, Id(s.Objective), s.DecidedAt, s.Before?.ObservedAt, after?.ObservedAt,
                    verified ? s.Reward!.Total : null));
            }
        }

        var attempts = await ReadAttemptsAsync(source, batch, cutoff, uniqueAgents, token);
        var pilots = attempts.Where(a => a.Role == "Pilot").ToArray();
        var ids = pilots.Select(a => (a.Agent, a.Key)).ToHashSet();
        var references = selections.Where(s => s.Interaction != null).ToArray();
        var links = references.Where(s => ids.Contains((s.Agent, s.Interaction!))).ToArray();
        int unique = links.Select(s => s.Interaction).Distinct().Count();
        int ambiguous = links.GroupBy(s => s.Interaction)
            .Count(g => g.Select(s => (s.Episode, s.Segment)).Distinct().Skip(1).Any());
        var assembly = typeof(TacticalBaseline).Assembly;
        using var binary = File.OpenRead(assembly.Location);
        var manifest = new
        {
            Version = "tactical-m0/v1", Arm = "legacy", Batch = Id(batchId), batch.CreatedAt,
            ThroughUtc = through?.ToUniversalTime(), batch.Parallel, batch.WallClockMinutes,
            Goal = Enum.TryParse<EpisodeGoal>(batch.Goal, out var goal) && Enum.IsDefined(goal) ? goal.ToString() : null,
            ConfiguredPilot = Model(batch.PilotModel), BaseProfile = Id(batch.BaseProfilePath),
            AnalyzerBuild = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            AnalyzerBinarySha256 = Convert.ToHexString(SHA256.HashData(binary)),
            SelectionsSha256 = Hash(JsonSerializer.Serialize(selections)),
            AttemptsSha256 = Hash(JsonSerializer.Serialize(attempts)),
            Inclusion = "All assigned episodes through cutoff; agent attempts only for uniquely assigned agents since batch creation",
            Unavailable = new[] { "historicalCommit", "historicalPatch", "effectiveOverrides", "promptVersion",
                "schemaVersion", "gameRules", "mapSeedOrHash", "knownMap", "duties", "phase", "teamCommitments",
                "objectiveRevision", "reviewObjectiveLink", "sessionEpoch", "policyVersion", "load", "promptBand",
                "opportunities", "receipts", "tactics", "queue", "TTFT", "connectedTime", "transfers", "verifiedTurns" },
            Episodes = episodes
        };
        int verifiedCount = selections.Count(s => s.HistoricalReward.HasValue);
        return JsonSerializer.Serialize(new
        {
            Manifest = manifest,
            Selected = selections.Count,
            Sources = selections.GroupBy(s => s.Source).OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count()),
            Targets = selections.GroupBy(s => s.Action).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new { Action = g.Key, Steps = g.Count(), DistinctPositiveTargets = g.Where(s => s.Target > 0)
                    .Select(s => s.Target).Distinct().Count() }),
            VerifiedHistoricalIntervals = new BaselineRate(verifiedCount, selections.Count, selections.Count - verifiedCount),
            HistoricalStepReward = verifiedCount == 0 ? (decimal?)null : selections.Sum(s => (decimal?)s.HistoricalReward),
            ObservationInterval = BaselineTiming.Measure(selections.Select(s => (s.After - s.Before)?.TotalMilliseconds)),
            Pilot = new
            {
                Attempts = pilots.Length, RetryRows = pilots.Count(a => a.Number > 1),
                LinkedSteps = links.Length, DistinctLinkedAttempts = unique, UnlinkedAttempts = pilots.Length - unique,
                RepeatedReferences = links.Length - unique, CrossSegmentReferences = ambiguous,
                UnmatchedReferences = references.Length - links.Length,
                NoInteractionId = selections.Count - references.Length
            },
            ByRole = attempts.GroupBy(a => (a.Role, a.Backend, a.Model)).Select(g => new
            {
                g.Key.Role, g.Key.Backend, g.Key.Model, Attempts = g.Count(), RetryRows = g.Count(a => a.Number > 1),
                DistinctSchemas = g.Select(a => a.Schema).OfType<string>().Distinct().Count(),
                MissingSchema = g.Count(a => a.Schema is null),
                ProviderSuccess = new BaselineRate(g.Count(a => a.Success == true), g.Count(), g.Count(a => a.Success is null)),
                SuccessfulElapsed = BaselineTiming.Measure(g.Where(a => a.Success == true).Select(a => (a.Finish - a.Start)?.TotalMilliseconds)),
                FailedElapsed = BaselineTiming.Measure(g.Where(a => a.Success == false).Select(a => (a.Finish - a.Start)?.TotalMilliseconds))
            })
        });
    }

    private static async Task<List<Attempt>> ReadAttemptsAsync(string source, HarnessBatch batch,
        DateTimeOffset cutoff, HashSet<string> uniqueAgents, CancellationToken token)
    {
        using var connection = new SqliteConnection(source);
        await connection.OpenAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT agent_id, interaction_id, role, provider, model, attempt, started_at, completed_at,
                   succeeded, in_progress, request_schema
            FROM llm_interactions
            WHERE agent_id IN (SELECT agent_id FROM harness_episodes WHERE batch_id = $batch)
            ORDER BY interaction_id;
            """;
        command.Parameters.AddWithValue("$batch", batch.BatchId);
        using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<Attempt>();
        while (await reader.ReadAsync(token))
        {
            if (!uniqueAgents.Contains(reader.GetString(0))) continue;
            var start = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture);
            if (start < batch.CreatedAt || start > cutoff) continue;
            var end = DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture);
            bool closed = !reader.GetBoolean(9) && end <= cutoff;
            string role = reader.GetString(2);
            string backend = reader.GetString(3);
            result.Add(new(Id(reader.GetString(0))!, Id(reader.GetString(1))!,
                role is "Pilot" or "Strategic Review" or "Corp Strategist" or "Reactive" ? role : "Other",
                backend is "Ollama" or "LlamaCpp" or "llama.cpp" or LlmBackends.LmStudio ? backend : Id(backend),
                Model(reader.GetString(4)), reader.GetInt32(5), start, closed ? end : null,
                closed ? reader.GetBoolean(8) : null, !closed || reader.IsDBNull(10) ? null : Hash(reader.GetString(10))));
        }
        return result;
    }
}
