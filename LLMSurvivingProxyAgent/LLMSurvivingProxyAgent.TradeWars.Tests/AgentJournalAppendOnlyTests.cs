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
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal", "-journal" })
            {
                if (File.Exists(databasePath + suffix))
                {
                    File.Delete(databasePath + suffix);
                }
            }
        }
    }
}
