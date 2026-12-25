using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Harness;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public class TacticalBaselineTests
{
    [Fact]
    public void WorkedScorecardCountsUniqueBoundariesAndKeepsUnknownEffects()
    {
        var labels = new List<BoundaryLabelRow>
        {
            new("m1", BoundaryLabel.Mandatory), new("m2", BoundaryLabel.Mandatory),
            new("s1", BoundaryLabel.Single), new("s2", BoundaryLabel.Single),
            new("blocked", BoundaryLabel.Blocked), new("stale", BoundaryLabel.Indeterminate)
        };
        for (int i = 0; i < 10; i++)
            labels.Add(new($"fork{i}", BoundaryLabel.Multiple, Delegated: true, Available: i < 9,
                Presented: i < 8, Preempted: i >= 8, Valid: i < 7, FreshAndUnblocked: i < 6,
                Result: i < 6 ? Arbitration.Unchanged : i == 6 ? Arbitration.Replaced : Arbitration.Unknown,
                SafetyReplacement: i == 6));
        labels.Add(labels[6]); // Same boundary observed on a heartbeat.
        var score = BaselineMetrics.Calculate(labels, new Dictionary<string, EffectLabel>
        {
            ["1"] = EffectLabel.Confirmed, ["2"] = EffectLabel.Confirmed,
            ["3"] = EffectLabel.Confirmed, ["4"] = EffectLabel.Confirmed,
            ["5"] = EffectLabel.Refused, ["6"] = EffectLabel.Unknown, ["7"] = EffectLabel.Pending
        });
        Assert.Equal(new BaselineRate(1, 16), score.Indeterminate);
        Assert.Equal(new BaselineRate(8, 10), score.Coverage);
        Assert.Equal(score.Coverage, score.DelegatedCoverage);
        Assert.Equal(new BaselineRate(9, 10), score.Availability);
        Assert.Equal(new BaselineRate(8, 9), score.AvailableCoverage);
        Assert.True(score.AvailableCoverage.Value < .90);
        Assert.Equal(new BaselineRate(2, 10), score.Preemption);
        Assert.Equal(new BaselineRate(2, 11), score.PreemptionLower);
        Assert.Equal(new BaselineRate(3, 11), score.PreemptionUpper);
        Assert.Equal(new BaselineRate(6, 7), score.Acceptance);
        Assert.Equal(new BaselineRate(6, 6), score.ConditionalAcceptance);
        Assert.Equal(new BaselineRate(1, 7), score.SafetyOverride);
        Assert.Equal(score.SafetyOverride, score.Override);
        Assert.Equal(new BaselineRate(4, 6, 1), score.Confirmation);
        Assert.Equal(new BaselineRate(1, 6, 1), score.Refusal);
        Assert.Equal(1, score.Pending);
    }

    [Fact]
    public void EmptyDenominatorsAndMissingDelaysAreNotZeros()
    {
        var score = BaselineMetrics.Calculate([new("a", BoundaryLabel.Multiple, Delegated: true)],
            new Dictionary<string, EffectLabel>());
        Assert.Equal(1, score.Availability.Unknown);
        Assert.Null(score.AvailableCoverage.Value);
        Assert.Null(score.Acceptance.Value);
        Assert.Null(score.Confirmation.Value);
        Assert.Equal(new BaselineTiming(4, 2, 2, 9), BaselineTiming.Measure([9, null, 1, 2, -1, 3]));
        Assert.Null(BaselineTiming.Measure([null]).P95Ms);
    }

    [Fact]
    public async Task ReadOnlyCohortSeparatesAttemptsFromSelectionsAndResumedSegments()
    {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string db = Path.Combine(directory, "trajectories.db");
            await Assert.ThrowsAsync<SqliteException>(() => TacticalBaseline.ReadAsync(directory, "b", null));
            Assert.False(File.Exists(db));
            string source = new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString();
            var registry = new HarnessStore(source);
            var store = new SqliteTrajectoryStore(source);
            await registry.InitializeAsync();
            await store.InitializeAsync();
            var now = DateTimeOffset.UnixEpoch;
            await registry.InsertBatchAsync(new("b", now, "private", "private", 1, "None", 60));
            await registry.UpsertEpisodeAsync(new("e", "b", 1, "private", "private", HarnessEpisodeState.Paused,
                2, null, null, null, now, now));
            await store.UpsertEpisodeAsync(new("e", "private", "private", now) { Segment = 2 });
            var step = new TrajectoryStep("s", "e", "private", 0, now, TrajectoryDecisionSource.Pilot,
                "None", 0, "private", "second", "private", null);
            await store.UpsertStepAsync(step);
            await store.UpsertStepAsync(step with { StepId = "r", Segment = 2, StepIndex = 2,
                Source = TrajectoryDecisionSource.Policy, InteractionId = null });
            await store.UpsertStepAsync(step with { StepId = "future", StepIndex = 3, DecidedAt = now.AddHours(1) });
            using (var connection = new SqliteConnection(source))
            {
                await connection.OpenAsync();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE llm_interactions(interaction_id, agent_id, role, provider, model, attempt,
                        started_at, completed_at, succeeded, in_progress, request_schema);
                    INSERT INTO llm_interactions VALUES
                        ('first','private','Pilot','private','private',1,$time,$time,0,0,NULL),
                        ('second','private','Pilot','private','private',2,$time,$time,1,0,NULL),
                        ('review','private','Strategic Review','private','private',1,$time,$time,1,0,NULL),
                        ('foreign','other','Pilot','private','private',1,$time,$time,1,0,NULL);
                    """;
                cmd.Parameters.AddWithValue("$time", now.ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }
            var bytes = File.ReadAllBytes(db);
            string json = await TacticalBaseline.ReadAsync(directory, "b", now);
            Assert.Equal(json, await TacticalBaseline.ReadAsync(directory, "b", now));
            Assert.Equal(bytes, File.ReadAllBytes(db));
            Assert.DoesNotContain("private", json);
            using var report = JsonDocument.Parse(json);
            var root = report.RootElement;
            var episode = Assert.Single(root.GetProperty("Manifest").GetProperty("Episodes").EnumerateArray());
            Assert.Equal(2, episode.GetProperty("Segments").GetArrayLength());
            Assert.Equal(1, episode.GetProperty("MissingIndices").GetInt32());
            Assert.Equal(2, root.GetProperty("VerifiedHistoricalIntervals").GetProperty("Unknown").GetInt32());
            var pilot = root.GetProperty("Pilot");
            Assert.Equal(2, pilot.GetProperty("Attempts").GetInt32());
            Assert.Equal(1, pilot.GetProperty("RetryRows").GetInt32());
            Assert.Equal(1, pilot.GetProperty("LinkedSteps").GetInt32());
            Assert.Equal(1, pilot.GetProperty("UnlinkedAttempts").GetInt32());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
