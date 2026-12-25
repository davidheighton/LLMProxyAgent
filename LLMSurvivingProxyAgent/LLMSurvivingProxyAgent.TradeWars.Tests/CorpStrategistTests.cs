using System.Net;
using System.Text;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpStrategistTests
{
    private static readonly CorpStrategySettings Current = CorpStrategist.Defaults(0.03, 2_000_000);

    [Fact]
    public void AnOutOfBoundsAnswerIsClampedAndCleaned()
    {
        var raw = new CorpStrategyDirectives(
            "Treasury fell 9M on refills.",
            "WAR NOW",
            new CorpStrategySettings(0.5, false, 900_000_000),
            ["Refill 2 warships from home surplus before drawing treasury.", "short", "Improve fuel management for TransWarp.",
             "Refill 2 warships from home surplus before drawing treasury."],
            "All hands: hold the treasury\nreserve | no new hulls.",
            [new CorpRoleRecommendation("learner-02", "defender", "biggest hull"), new CorpRoleRecommendation("stranger", "earner", "x"),
             new CorpRoleRecommendation("learner-03", "pirate", "evil play")]);

        CorpStrategyDirectives safe = CorpStrategist.Sanitize(raw, Current, ["learner-01", "learner-02", "learner-03"]);

        Assert.Equal(CorpStrategist.MaximumHuntBudgetShare, safe.Settings.HuntBudgetShare);
        Assert.Equal(CorpStrategist.MaximumTreasuryReserve, safe.Settings.TreasuryReserve);
        Assert.False(safe.Settings.Colonizing);
        Assert.Equal("economy", safe.Priority); // unknown priority
        Assert.Single(safe.Lessons); // too short, no fact and duplicate dropped
        Assert.DoesNotContain('\n', safe.CorpMessage);
        Assert.Equal("learner-02", Assert.Single(safe.RoleRecommendations).Member); // unknown member and role dropped
    }

    [Fact]
    public void AMissingOrInvalidKnobKeepsTheCurrentSetting()
    {
        var raw = new CorpStrategyDirectives("ok", "defense", new CorpStrategySettings(double.NaN, true, -1), [], null, []);
        CorpStrategyDirectives safe = CorpStrategist.Sanitize(raw, Current, ["learner-01"]);
        Assert.Equal(Current.HuntBudgetShare, safe.Settings.HuntBudgetShare);
        Assert.Equal(Current.TreasuryReserve, safe.Settings.TreasuryReserve);
    }

    [Fact]
    public void SettingsRoundTripOnTheCorpBus()
    {
        var settings = new CorpStrategySettings(0.015, false, 5_000_000);
        string body = CorpStrategist.Encode(settings, "defense", "Hold the line | no hunts");
        var decoded = CorpStrategist.Decode(body);
        Assert.NotNull(decoded);
        Assert.Equal(settings, decoded!.Value.Settings);
        Assert.Equal("defense", decoded.Value.Priority);
        Assert.Equal("Hold the line / no hunts", decoded.Value.Message);
        Assert.Null(CorpStrategist.Decode("garbage"));
        Assert.Equal("Hold the line / no hunts", CorpChat.Line("strategy", body, id => id));
    }

    [Fact]
    public void TheTreasuryReserveSettingGovernsHunterDraws()
    {
        long lowReserve = AutonomousTestWorker.HunterTreasuryDraw(20_000, 100_000, 12_000_000, reserve: 2_000_000);
        long highReserve = AutonomousTestWorker.HunterTreasuryDraw(20_000, 100_000, 12_000_000, reserve: 9_000_000);
        Assert.True(highReserve < lowReserve); // a strategist raising the reserve leaves more in the treasury
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(20_000, 100_000, 12_000_000, reserve: 12_000_000));
    }

    [Fact]
    public void AWithdrawalNeverDipsUnderTheReserveAtTheLiveBalance()
    {
        // 2026-12-01 09:26: the Soyuz asked for 1,434,436 with 5,223,665 in the treasury and a 4M reserve.
        long? live = CitadelTreasury.LastBalance(["You have 147,035 credits, and the Treasury has 5,223,665"]);
        Assert.Equal(5_223_665, live);
        Assert.Equal(1_223_665, CitadelTreasury.CappedWithdrawal(1_434_436, live, 4_000_000));
        Assert.Equal(0, CitadelTreasury.CappedWithdrawal(1_434_436, 3_000_000, 4_000_000));
        Assert.Equal(1_434_436, CitadelTreasury.CappedWithdrawal(1_434_436, null, 4_000_000)); // balance unseen: as asked
    }

    [Fact]
    public void OnlyTheTargetWarpingOutEndsACapture()
    {
        string[] round =
        [
            "VORTEXCLIMB warps out of the sector.", // our own Galaxy leaving (2026-12-01 12:13)
            "You lost 1,084 fighter(s), 34,536 remain.",
            "You destroyed 854 enemy fighters, 1,554 remain."
        ];
        Assert.False(CombatText.TargetWarpedOut(round, "Ensign Sewick"));
        Assert.True(CombatText.TargetWarpedOut([.. round, "Sewick warps out of the sector!"], "Ensign Sewick"));
        Assert.True(CombatText.TargetWarpedOut(["Borum Pollus warps out of the sector!"], null)); // target unknown: as before
    }

    [Fact]
    public void NoTreasuryIsDrawnOnDefaultsBeforeTheCorpReplay()
    {
        CorpStrategySettings defaults = CorpStrategist.Defaults(0.03, 2_000_000);
        var strategist = new CorpStrategySettings(0.02, true, 8_000_000);
        Assert.Equal(CorpStrategist.MaximumTreasuryReserve,
            AutonomousTestWorker.SettingsInForce(null, corpPlay: true, replayed: false, defaults).TreasuryReserve);
        Assert.Equal(8_000_000, AutonomousTestWorker.SettingsInForce(strategist, corpPlay: true, replayed: true, defaults).TreasuryReserve);
        Assert.Equal(2_000_000, AutonomousTestWorker.SettingsInForce(null, corpPlay: true, replayed: true, defaults).TreasuryReserve);
        Assert.Equal(2_000_000, AutonomousTestWorker.SettingsInForce(null, corpPlay: false, replayed: false, defaults).TreasuryReserve); // solo
        // 16:28: the 11,655,010 treasury pays nothing until the 8M reserve is known.
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(31_633, 146_123, 11_655_010, CorpStrategist.MaximumTreasuryReserve));
    }

    [Fact]
    public void OurShipsLossIsNotAnEnemyKill()
    {
        string[] lost =
        [
            "You lost 9,713 fighter(s), 12,830 remain.",
            "Shipboard Computers Ferengi Sereb destroyed 12830 fighters.",
            "For getting blown up, you lost 8354 experience points.",
            "Ferengi Sereb destroyed your Soyuz Destroyer!!!",
            "You fled in your Escape Pod to sector 18298",
        ];
        Assert.False(CombatText.EnemyDestroyed(lost));
        Assert.True(CombatText.OurShipDestroyed(lost));
        Assert.True(CombatText.EnemyDestroyed(["For defeating this slimeball you receive 500 experience point(s)."]));
    }

    [Fact]
    public void AnAbandonedShipIsACapture()
    {
        string[] taken =
        [
            "You lost 15,000 fighter(s), 69,939 remain.",
            "For defeating this villain you receive 5239 experience point(s).",
            "The ship is abandoned! Its all yours!",
        ];
        Assert.True(CombatText.Captured(taken));
        Assert.False(CombatText.EnemyDestroyed(taken));
    }

    [Fact]
    public void TheModelsJsonBecomesDirectives()
    {
        CorpStrategyDirectives parsed = OllamaCorpStrategyProvider.Parse("""
            {"assessment":"Earners bank well.","priority":"capture","huntBudgetShare":0.04,"colonizing":true,
             "treasuryReserve":3000000,"lessons":["Strikes fail without defender fuel."],"corpMessage":"Hunt on.",
             "roleRecommendations":[{"member":"learner-05","role":"capturer","why":"Soyuz pilot"}]}
            """);
        Assert.Equal("capture", parsed.Priority);
        Assert.Equal(new CorpStrategySettings(0.04, true, 3_000_000), parsed.Settings);
        Assert.Equal("learner-05", Assert.Single(parsed.RoleRecommendations).Member);
        Assert.Throws<InvalidDataException>(() => OllamaCorpStrategyProvider.Parse("not json"));
    }

    [Fact]
    public async Task TheProviderSendsTheDigestWithAStrictSchemaAndLogsTheCall()
    {
        var handler = new FakeOllama("""{"assessment":"Solo trader doing fine.","priority":"economy","huntBudgetShare":0.03,"colonizing":true,"treasuryReserve":2000000,"lessons":[],"corpMessage":"","roleRecommendations":[]}""");
        var history = new LlmInteractionHistoryStore();
        var provider = new OllamaCorpStrategyProvider(new HttpClient(handler), history);
        // Solo play: one member, no treasury.
        var digest = new CorpStrategyDigest(DateTimeOffset.UtcNow, Solo: true, null, null, null,
            [new CorpStrategyMember("solo-01", "Trader Joe", null, CorpDuties.Format(CorpDuties.All), "Merchant Cruiser", 2_000, 400_000, 3_000, 1_234, null)],
            [], [], [], Current, ["Pirate", "Miner"]);

        CorpStrategyDirectives advice = await provider.AdviseAsync(
            new ModelConfiguration("Ollama", "qwen3:8b", new Uri("http://localhost:11434/")), digest);

        Assert.Equal("economy", advice.Priority);
        using var request = JsonDocument.Parse(handler.Body);
        Assert.Equal("qwen3:8b", request.RootElement.GetProperty("model").GetString());
        string?[] required = request.RootElement.GetProperty("format").GetProperty("required").EnumerateArray()
            .Select(value => value.GetString()).ToArray();
        Assert.Contains("treasuryReserve", required);
        Assert.False(request.RootElement.GetProperty("format").TryGetProperty("anyOf", out _));
        Assert.Equal(0, request.RootElement.GetProperty("format").GetProperty("properties")
            .GetProperty("roleRecommendations").GetProperty("maxItems").GetInt32());
        Assert.Contains("\"solo\":true", request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        LlmInteractionRecord logged = Assert.Single(history.GetRecentByRole("solo-01", "Corp Strategist"));
        Assert.True(logged.Succeeded);
        Assert.Equal(advice.InteractionId, logged.InteractionId);
        Assert.Contains("treasuryReserve", logged.RequestSchema);
        await provider.AdviseAsync(new ModelConfiguration("Ollama", "qwen3:4b", new Uri("http://localhost:11434/")),
            digest with
            {
                Solo = false, RequestingAgentId = "ceo-02",
                RoleOptions = CorpDirectives.RoleOptions("ceo-02", "capture-03", ["solo-01", "ceo-02", "capture-03"])
            });
        using var team = JsonDocument.Parse(handler.Body);
        var choices = team.RootElement.GetProperty("format").GetProperty("properties")
            .GetProperty("roleRecommendations").GetProperty("items").GetProperty("anyOf")
            .EnumerateArray().Select(item => item.GetProperty("properties")).ToDictionary(
                item => item.GetProperty("member").GetProperty("enum")[0].GetString()!,
                item => item.GetProperty("role").GetProperty("enum").EnumerateArray()
                    .Select(role => Assert.IsType<string>(role.GetString())).ToArray());
        Assert.DoesNotContain("ceo-02", choices.Keys);
        Assert.Equal(["keep", "colonizer", "earner"], choices["solo-01"]);
        Assert.Equal(["earner", "capturer"], choices["capture-03"]);
        Assert.Single(history.GetRecentByRole("ceo-02", "Corp Strategist"));
        Assert.Single(history.GetRecentByRole("solo-01", "Corp Strategist"));
    }

    private sealed class FakeOllama(string content) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            string payload = JsonSerializer.Serialize(new { message = new { role = "assistant", content } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }
}
