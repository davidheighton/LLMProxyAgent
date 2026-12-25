using System.Net;
using System.Net.Http.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Harness;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class TacticalReportTests
{
    [Fact]
    public void ControlSeparatesRealPilotChoiceFromForcedMovesAndPostSelectionSubstitution()
    {
        TacticalTimeline Move(string source, int proposed, int sent, int[]? options) =>
            new(Guid.NewGuid().ToString(), "session", "movement", "Confirmed", true,
            [
                new("Selected", DateTimeOffset.UnixEpoch, System.Text.Json.JsonSerializer.SerializeToElement(
                    new { source, proposedTarget = proposed, explorationOptions = options })),
                new("Confirmed", DateTimeOffset.UnixEpoch.AddSeconds(1), System.Text.Json.JsonSerializer.SerializeToElement(
                    new { submittedTarget = sent, observedSector = sent }))
            ]);
        var control = MovementControl.Summarize([
            Move("Pilot", 7, 7, [5, 7]), Move("Pilot", 7, 5, [5, 7]),
            Move("Policy", 8, 8, [8]), Move("PilotFallbackToPolicy", 0, 8, null),
            Move("PilotOverriddenByPolicy", 9, 8, null)]);
        Assert.Equal(2, control.PilotSelected);
        Assert.Equal(1, control.PilotConfirmedAsProposed);
        Assert.Equal(1, control.ConfirmedNonDefault);
        Assert.Equal(1, control.SingleExit);
        Assert.Equal(2, control.WithoutExplorationOptions);
        Assert.Equal(1, control.PolicyFallback);
        Assert.Equal(1, control.PolicyOverride);
    }

    [Theory]
    [InlineData("travel:55", "travel:55:proof", "ValidDisagreement")]
    [InlineData("sell", "sell:proof", "Agreement")]
    [InlineData("travel:55", "sell:proof", "Invalid")]
    [InlineData("travel:77", "travel:77:proof", "Invalid")]
    [InlineData("query:buyer", "query:buyer", "Agreement")]
    public async Task ShadowSeesOnlyFrozenIssueFactsAndCannotChangeRecordedChoice(string choice, string proof, string judgment)
    {
        var directory = Directory.CreateTempSubdirectory();
        var file = Path.Combine(directory.FullName, "trajectories.db");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false };
            var journal = new TacticalJournal(connection.ToString(), NullLogger<TacticalJournal>.Instance);
            await journal.StartAsync(default);
            var start = DateTimeOffset.UtcNow;
            journal.Record(new("agent", "episode", "epoch", "op", 1, start, "economic", "Multiple", false,
                new
                {
                    EconomicFork.Version, Objective = "funded-upgrade", Sector = 5, SynchronizedCredits = 1500000, Turns = 99,
                    BuyerDemand = 177, BuyerObservedAt = start.AddSeconds(-3),
                    Options = new EconomicOption[] { new("sell", EconomicOptionKind.Sell, 0, TradeProduct.Equipment, 10),
                        new("travel:55", EconomicOptionKind.Travel, 55) }
                }));
            journal.Record(new("agent", "episode", "epoch", "op", 2, start, "economic", "PolicyPreferred", false,
                new { Action = AutonomousTestAction.TradeAtCurrentPort, TargetSector = 0, Secret = "baseline-private" }));
            journal.Record(new("agent", "episode", "epoch", "op", 3, start, "economic", "SaleObserved", true,
                new { Result = "outcome-private" }));
            await journal.StopAsync(default);
            var original = File.ReadAllBytes(file);
            var handler = new FakeHandler(choice, proof);
            using var http = new HttpClient(handler);
            var report = await TacticalReport.ReadAsync(directory.FullName, "episode", null, 1, http, default);
            Assert.Empty(report.Shadow);
            Assert.Null(handler.Body);
            var model = new ModelConfiguration("Ollama", "qwen3:0.6b", new Uri("http://localhost:11434/"));
            var compared = await TacticalReport.ReadAsync(directory.FullName, "episode", model, 1, http, default);
            Assert.Equal(judgment, Assert.Single(compared.Shadow).Judgment);
            Assert.Equal(choice == "query:buyer", compared.Shadow[0].QueriedBuyer);
            Assert.Equal(choice == "query:buyer" ? 2 : 1, handler.Calls);
            if (choice == "query:buyer")
                Assert.Contains("recorded-twx-port", handler.Body);
            Assert.Equal("SaleObserved", Assert.Single(compared.Timeline).Disposition);
            Assert.DoesNotContain("baseline-private", handler.Body);
            Assert.DoesNotContain("outcome-private", handler.Body);
            Assert.Equal(original, File.ReadAllBytes(file));
        }
        finally
        {
            File.Delete(file);
            directory.Delete();
        }
    }

    private sealed class FakeHandler(string choice, string proof) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Calls++;
            var content = System.Text.Json.JsonSerializer.Serialize(new
            {
                optionId = Calls == 1 ? choice : "sell",
                proof = Calls == 1 ? proof : "sell:proof",
                reason = "Use the funded option."
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new { content } }) };
        }
    }
}
