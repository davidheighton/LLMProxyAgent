using LLMSurvivingProxyAgent.Agent;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class SqliteAgentTeamStoreTests
{
    [Fact]
    public async Task PersistsRecentStatusesByTeamAndUpsertsAgentIdsCaseInsensitively()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "agents.db"),
                ForeignKeys = true,
                Pooling = false
            }.ToString();
            var store = new SqliteAgentTeamStore(connectionString);
            await store.InitializeAsync();

            DateTimeOffset now = DateTimeOffset.UtcNow;
            await store.UpsertStatusAsync(new(
                "trade-team",
                "Scout",
                "Game E",
                now.AddMinutes(-2),
                true,
                551,
                100,
                35927,
                "Acquire a Density Scanner"));
            await store.UpsertStatusAsync(new(
                "TRADE-TEAM",
                "scout",
                "Game E",
                now,
                true,
                552,
                99,
                40000,
                "Start World Trade"));
            await store.UpsertStatusAsync(new(
                "trade-team",
                "Hauler",
                "Game D",
                now.AddMinutes(-30),
                true,
                100,
                50,
                12000,
                "Trade"));
            await store.UpsertStatusAsync(new(
                "other-team",
                "Other",
                "Game E",
                now,
                true,
                1,
                1,
                1,
                null));

            IReadOnlyList<AgentTeamStatus> members =
                await store.GetRecentTeamMembersAsync(
                    "trade-team",
                    "current-agent",
                    now.AddMinutes(-15));

            var member = Assert.Single(members);
            Assert.Equal("Scout", member.AgentId);
            Assert.Equal("Game E", member.SessionName);
            Assert.True(member.HasFreshSnapshot);
            Assert.Equal(552, member.CurrentSector);
            Assert.Equal("Start World Trade", member.ActiveGoal);
        }
        finally
        {
            TestDirectoryCleanup.Delete(directory);
        }
    }

    [Fact]
    public async Task TeamChannelReturnsMessagesAfterACursorScopedToTheTeam()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "agents.db"),
                Pooling = false
            }.ToString();
            var store = new SqliteAgentTeamStore(connectionString);
            await store.InitializeAsync();
            await store.InitializeAsync(); // Idempotent: the channel table is created once.

            long first = await store.PostMessageAsync("corp-x", "learner-01", null, "avoid", "26991|alien territory");
            long second = await store.PostMessageAsync("CORP-X", "learner-02", "learner-01", "villain", "6434|Breen|Robber Pova");
            await store.PostMessageAsync("other-team", "learner-09", null, "avoid", "1|elsewhere");

            IReadOnlyList<AgentTeamMessage> all = await store.GetMessagesAsync("corp-x", 0);
            Assert.Equal([first, second], all.Select(message => message.Id));
            Assert.Null(all[0].ToAgentId);
            Assert.Equal("learner-01", all[1].ToAgentId);
            Assert.Equal("villain", all[1].Kind);
            Assert.Equal("6434|Breen|Robber Pova", all[1].Body);

            AgentTeamMessage unread = Assert.Single(await store.GetMessagesAsync("corp-x", first));
            Assert.Equal(second, unread.Id);
            Assert.Empty(await store.GetMessagesAsync("corp-x", second));
            Assert.Equal("1|elsewhere", Assert.Single(await store.GetOtherTeamsMessagesAsync("corp-x", "avoid")).Body);
            Assert.Empty(await store.GetOtherTeamsMessagesAsync("corp-x", "ship-odds"));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.PostMessageAsync("corp-x", "learner-01", null, "note", new string('x', 4001)));
        }
        finally
        {
            TestDirectoryCleanup.Delete(directory);
        }
    }
}
