using LLMSurvivingProxyAgent.Agent;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class AgentJournalAppendOnlyTests
{
    [Fact]
    public async Task SavingAStaleAgentCopyKeepsEntriesAppendedSinceItWasLoaded()
    {
        // Observed 2026-11-26: every save deleted and rewrote the whole journal (7,000-18,000 rows per agent), which
        // locked the shared database for the other agents and dropped entries appended after the copy was loaded.
        var databasePath = Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        try
        {
            var store = new SqliteAgentStore(connectionString);
            await store.InitializeAsync();
            var created = new AgentContainer { AgentId = "meridian", DisplayName = "Meridian", Description = "Player" };
            created.Journal.Add(new AgentJournalEntry(DateTimeOffset.UtcNow.AddMinutes(-2), "System", "Agent identity created."));
            await store.SaveAgentAsync(created);

            AgentContainer staleCopy = (await store.GetAgentAsync("meridian"))!;
            await store.AppendJournalEntryAsync("meridian",
                new AgentJournalEntry(DateTimeOffset.UtcNow.AddMinutes(-1), "Combat", "Fled a stronger alien."));
            staleCopy.Configuration["Ship:UpgradeStage"] = "None";
            await store.SaveAgentAsync(staleCopy);
            await store.SaveAgentAsync(staleCopy);

            AgentContainer reloaded = (await store.GetAgentAsync("meridian"))!;
            Assert.Equal(["Agent identity created.", "Fled a stronger alien."], reloaded.Journal.Select(entry => entry.Message));
            Assert.Equal("None", reloaded.Configuration["Ship:UpgradeStage"]);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task OutOfOrderAndSameTimeEntriesAreNeitherDuplicatedNorDropped()
    {
        // A strategic review that finishes late appends an older time after newer entries; two entries can share a time.
        var databasePath = Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        try
        {
            var store = new SqliteAgentStore(connectionString);
            await store.InitializeAsync();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var agent = new AgentContainer { AgentId = "meridian", DisplayName = "Meridian", Description = "Player" };
            agent.Journal.Add(new AgentJournalEntry(now.AddMinutes(-3), "System", "Created."));
            agent.Journal.Add(new AgentJournalEntry(now.AddMinutes(-1), "Combat", "Fled."));
            await store.SaveAgentAsync(agent);

            // The late review, dated before "Fled.", then a distinct entry at the same time as "Fled.".
            await store.AppendJournalEntryAsync("meridian", new AgentJournalEntry(now.AddMinutes(-2), "StrategicAssessment", "Late review."));
            agent.Journal.Add(new AgentJournalEntry(now.AddMinutes(-1), "Treasury", "Deposited."));
            await store.SaveAgentAsync(agent);
            await store.SaveAgentAsync(agent);

            AgentContainer reloaded = (await store.GetAgentAsync("meridian"))!;
            Assert.Equal(
                ["Created.", "Late review.", "Fled.", "Deposited."],
                reloaded.Journal.OrderBy(entry => entry.OccurredAt).ThenBy(entry => entry.Message == "Deposited.").Select(entry => entry.Message));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task AnAgentIsLoadedWithItsNewestEntriesAndSavingItDropsNone()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        try
        {
            var store = new SqliteAgentStore(connectionString);
            await store.InitializeAsync();
            int written = SqliteAgentStore.JournalEntriesLoaded + 50;
            DateTimeOffset start = DateTimeOffset.UtcNow.AddDays(-1);
            var agent = new AgentContainer { AgentId = "meridian", DisplayName = "Meridian", Description = "Player" };
            agent.Journal.AddRange(Enumerable.Range(0, written).Select(index => new AgentJournalEntry(start.AddSeconds(index), "Test", $"entry {index}")));
            await store.SaveAgentAsync(agent);

            AgentContainer loaded = (await store.GetAgentAsync("meridian"))!;
            Assert.Equal(Enumerable.Range(50, SqliteAgentStore.JournalEntriesLoaded).Select(index => $"entry {index}"),
                loaded.Journal.Select(entry => entry.Message));
            Assert.Empty(Assert.Single(await store.GetAgentsAsync()).Journal); // the list is asked for every few seconds

            loaded.Journal.Add(new AgentJournalEntry(start.AddSeconds(written), "Test", "one more"));
            await store.SaveAgentAsync(loaded);
            IReadOnlyList<AgentJournalEntry> whole = await store.GetWholeJournalAsync("meridian");
            Assert.Equal(written + 1, whole.Count);
            Assert.Equal("entry 0", whole[0].Message);
            Assert.Equal("one more", whole[^1].Message);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-shm", "-wal", "-journal" })
        {
            try
            {
                if (File.Exists(databasePath + suffix))
                {
                    File.Delete(databasePath + suffix);
                }
            }
            catch (IOException)
            {
                // A pooled connection from a parallel test can still hold the temp file; leaving it does not affect the result.
            }
        }
    }
}
