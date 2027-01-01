using System.Net;
using System.Text;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpStrategistTests
{
    [Fact]
    public void TheStrategistIsToldOfTheHomePlanets()
    {
        var farm = new PlanetReport(24, 100, "Farm 1", 'L', "Mountainous", [new PlanetProductionRow(PlanetProduct.FuelOre, 20_149, 1, 5, 450_000, 20_149)])
            { UnderConstruction = "Quasar Cannon, 1 day(s) left" };
        Assert.Equal("Farm 1: citadel level 2, building Quasar Cannon, 1 day(s) left; makes 20,149 Fuel Ore a day.", CorpStrategist.HomePlanet("Farm 1", 2, farm));
        Assert.Equal("Halcyon: citadel level 6, the highest.", CorpStrategist.HomePlanet("Halcyon", 6, null));
        Assert.Null(CorpStrategist.HomeNeeds("Organics=5", false, anyCitadel: false));
        Assert.Null(CorpStrategist.HomeNeeds(null, false, true));
        Assert.StartsWith("Every home citadel is building", CorpStrategist.HomeNeeds("Organics=5", true, true));
        Assert.Equal("All home planets together lack 6,000 Fuel Ore, 18,000 Organics (the home planets make 13,600 a day) for their next citadel levels. One planet lacks less: the signals say what the next citadel waits for.",
            CorpStrategist.HomeNeeds("FuelOre=6000;Organics=18000;OrganicsDaily=13600", false, true));
        Assert.Equal("The next citadel levels lack no goods.", CorpStrategist.HomeNeeds("none", false, true));
    }

    [Theory]
    [InlineData("ops", true)]
    [InlineData("defender", true)]
    [InlineData("capturer", true)]
    [InlineData("colonizer", false)]
    [InlineData("earner", false)]
    [InlineData(null, false)]
    public void AHuntTripGoesOnForThoseWhoHunt(string? role, bool goesOn) => Assert.Equal(goesOn, AutonomousTestWorker.FliesHuntTrips(role));

    private static readonly CorpStrategySettings Current = CorpStrategist.Defaults(0.03, 2_000_000);

    [Fact]
    public void AGridReportIsAThreatOfUnknownStrengthNotAnUnarmedOne()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.Equal(new CorpStrategyThreat(1090, "Maquis Rospor (Galor) - grid report, strength unknown", null, at),
            CorpStrategist.Threat(1090, "1090|Maquis Rospor (Galor) - grid report", 0, at));
        Assert.Equal(0, CorpStrategist.Threat(16026, "16026|Klingon Koz'ket (B'rel, 0 fighters) - unarmed, seen next door", 0, at).Fighters);
        Assert.Equal(105_000, CorpStrategist.Threat(20813, "Romulen Vannak (Warbird, 105,000 fighters)", 105_000, at).Fighters);
    }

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
    public void ALessonThatBlamesAStallIsNotReadBack()
    {
        const string Kept = "Hunts under 20,000 fighters pay for themselves";
        Assert.Equal([Kept], CorpStrategist.DistinctLessons(
        [
            Kept,
            "The CEO's ship stalled for 15 cycles, suggesting a need to reduce the sell-off interval from 30 minutes to 10 minutes to prevent delays in planet sales (sell_off.interval_minutes = 30)"
        ]));
    }

    [Fact]
    public void ALessonInOtherWordsIsTheSameLesson()
    {
        // Corp-b's lessons on 2026-12-26.
        string[] lessons =
        [
            "CEO must return home to enable planet sell-offs (10x failures in last hour)",
            "Fuel Ore allocation requires priority for TransWarp (Flagship has 0 vs 130k needed)",
            "Fresh farm surveys critical for planet routines (Farm 5 x6 unsurveyed)",
            "Fuel Ore allocation must prioritize TransWarp (Flagship has 0 vs 130k needed)",
            "Fresh farm surveys are critical for 6 unsurveyed farms (Farm 5)",
            "Fuel Ore allocation must prioritize TransWarp readiness (Flagship has 0 vs 130,000 needed)",
            "CEO must return home to enable sell-offs (10x failures)"
        ];
        Assert.True(CorpStrategist.SameLesson(lessons[1], lessons[5]));
        // The fuel lesson mistakes the drive's price for a fuel need, so no copy of it is kept.
        // The others count what happened in one hour, which is no lesson for the next.
        Assert.Empty(CorpStrategist.DistinctLessons(lessons));
        string[] lasting =
        [
            "Raise treasuryReserve to 5,000,000 after losses",
            "Hunts under 20,000 fighters pay for themselves",
            "After losses raise the treasuryReserve to 6,000,000"
        ];
        Assert.Equal([lasting[1], lasting[2]], CorpStrategist.DistinctLessons(lasting));
        Assert.False(CorpStrategist.SameLesson("Hunts under 20,000 fighters pay for themselves", "Raise treasuryReserve to 5,000,000 after losses"));
    }

    [Theory]
    [InlineData("CEO presence in home sector (25959) critical for sell-offs (blocked x41)", true)]
    [InlineData("The capture pilot's 3% hunt budget share is too low for current threat levels, as strikes against pirate ships are failing", true)] // corp-a, 23:34
    [InlineData("RunPlanetTrade is blocked by no fresh survey of Farm 5, which requires a survey to proceed (signals).", true)] // corp-b, 00:30
    [InlineData("The home sector's farm surveys are outdated (Halcyon 03-1318-1), which blocks planet trade and sell-offs.", true)] // corp-b, 02:20
    [InlineData("The earner has 147,897 credits with no fighters, so the corp needs to generate fighters before hunting.", true)] // corp-c, 2026-12-27
    [InlineData("The corp's treasury is below 6M, so earner mode should activate (tunable: earner.on_below 6000000).", true)] // corp-d, 2026-12-27
    [InlineData("Raise the hunt budget once captures pay for their fighters", false)]
    [InlineData("Set the home sector to sector 8 to unlock planet trading and sell-offs", true)]
    [InlineData("Fuel Ore allocation must prioritize TransWarp (CEO's ship has 155)", true)]
    [InlineData("Hunts under 20,000 fighters pay for themselves", false)]
    [InlineData("Fuel Ore shortage prevents TransWarp use despite fitted drives (TransWarp refused 3x in last hour: NotEnoughFuel)", true)]
    [InlineData("Fuel Ore allocation rule blocks TransWarp readiness on defender's ship (defender has 0 Fuel Ore)", true)]
    [InlineData("Fresh farm surveys critical for 6 unsurveyed farms (Farm 5)", true)]
    [InlineData("CEO presence in home sector (25959) is critical for RunPlanetSellOff", true)] // corp-a, 19:06
    [InlineData("sell_off.interval_minutes (30) requires verification for farm alignment", true)]
    [InlineData("The farm sell-off interval (15 minutes) needs verification for farm alignment", true)]
    [InlineData("sell_off.interval_minutes (30) should be lowered to 15 for better farm cycle alignment", true)] // the knob it had set itself
    // Corp-b, 20:56: it set the reserve to 10M with the same answer, and the lesson would complain of 15M every hour after.
    [InlineData("The treasury reserve at 15M is excessive given the surplus treasury; lowering it to 10M would fund expansion without compromising safety.", true)]
    [InlineData("Fuel shortages for TransWarp routes prevent the capture pilot from completing strikes, as seen in the 4 failed TransWarp attempts due to NotEnoughFuel.", true)]
    [InlineData("After losses raise the treasuryReserve to 6,000,000", false)]
    [InlineData("A Galor of 75,000 fighters needs both ships", false)]
    [InlineData("The home planet Meridian 01-0948-3 requires 10,000 Fuel Ore for its citadel to be secured (from signals)", true)]
    [InlineData("A fitted TransWarp drive (130k credits) is needed for the CEO's ship to enable TransWarp, but the treasury can fund it", true)]
    [InlineData("The CEO's ship lacks Fuel Ore for TransWarp despite having a fitted drive, so it cannot use TransWarp routes (per member facts).", true)]
    [InlineData("A TransWarp jump burns 3 Fuel Ore a hop, so a ship carries 200 for the way to Terra", false)]
    [InlineData("The CEO's ship lacks a TransWarp drive (fuel ore = 0), so it cannot use TransWarp despite having the drive capacity.", true)]
    [InlineData("The CEO's ship has a TransWarp drive but lacks Fuel Ore (150 aboard), so it cannot execute TransWarp routes despite having the drive capacity.", true)]
    [InlineData("The home citadels are all building next levels (level 5, 3, 4), so no immediate expansion can start without completing one.", true)]
    [InlineData("The home citadels are building critical infrastructure (TransWarp, Interdictor, Quasar Cannon) with no immediate goods needed until the 1-day Quasar Cannon on Farm 1 completes", true)]
    [InlineData("The corp's home planets are building critical infrastructure: Meridian 01-0947-1 is finishing a TransWarp drive, which will enable faster interstellar travel and fuel production.", true)]
    [InlineData("The treasury (45,376,151) is above 6M, so earner mode remains off; no need for change.", true)]
    [InlineData("The citadel growth (level 5) shows the corp is expanding, but the treasury is stable at 38.8M, so no urgent changes are needed.", true)]
    [InlineData("planet.shield_refill at 1 kept home safe from the 90,000-fighter Negh'Var", false)]
    public void AnHoursCountIsNoLesson(string lesson, bool passing) => Assert.Equal(passing, CorpStrategist.IsPassingState(lesson));

    [Theory]
    [InlineData("ship-odds", "Romulen Science Vessel;1.565;488", "fought a Romulen Science Vessel: 488 of its fighters shot down, its defense counts 1.565 to 1.")]
    [InlineData("villain", "29761|Breen| Thohi Goekich|Breen Tradeship|5989", "fought the alien Thohi Goekich (Breen Tradeship, 5989 fighters) in sector 29761.")]
    [InlineData("alien-gone", "Pirate Soina", "beat the alien Pirate Soina: its ship is captured or destroyed.")]
    [InlineData("soyuz", "learner-5723ae-02", "took over the corp's Soyuz, the capture ship.")]
    [InlineData("villain", "something else", "something else")]
    public void AFightIsToldInWords(string kind, string post, string told) => Assert.Equal(told, CorpStrategist.EventText(kind, post));

    [Fact]
    public void ADepositIsToldWithItsBalance()
    {
        Assert.Equal("deposited 3,595,559 credits; the treasury then held 38,391,200.", CorpStrategist.EventText("treasury",
            "Left 0 fighters on Halcyon 01-1011-7 and deposited 3,595,559 credits: Transfer To or From the Treasury (T/F) [F]? T | You have 4,595,559 credits, and the Treasury has 34,795,641 | How much to transfer? 3595559 | You have 1,000,000 credits, and the Treasury has 38,391,200"));
        // Cut off before the new balance: the old one is not given for it.
        Assert.Equal("deposited 3,595,559 credits.", CorpStrategist.EventText("treasury",
            "Left 0 fighters on Halcyon 01-1011-7 and deposited 3,595,559 credits: You have 4,595,559 credits, and the Treasury has 34,795,641 | How much to tr"));
        const string withdrawn = "Halcyon 01-1011-7: after a withdrawal the Treasury has 34,785,759 credits.";
        Assert.Equal(withdrawn, CorpStrategist.EventText("treasury", withdrawn));
    }

    [Fact]
    public void AKnobAskedForAmongTheTunablesIsSet()
    {
        // Corp-b, 2026-12-26 17:20: treasuryReserve 15,000,000 in its field, 10,000,000 among the tunables, "excessive reserve".
        var raw = new CorpStrategyDirectives("ok", "capture", new CorpStrategySettings(0.03, true, 15_000_000), [], null, [])
        {
            TunableAdjustments = [new CorpTunableAdjustment("treasuryReserve", 10_000_000, "Excessive reserve")]
        };
        CorpStrategyDirectives safe = CorpStrategist.Sanitize(raw, Current, ["learner-01"]);
        Assert.Equal(10_000_000, safe.Settings.TreasuryReserve);
        Assert.Equal(0.03, safe.Settings.HuntBudgetShare);
        Assert.Empty(safe.TunableAdjustments);
    }

    [Fact]
    public void ARoutineThatIsTheCeosIsNoSignal()
    {
        string blocked = "Rule RunPlanetSellOff: ran 0, passed 1; blocked by 'routine belongs to the corp CEO' x1.";
        string real = "Rule RunPlanetTrade: ran 0, passed 9; blocked by 'waiting for the next trade interval' x9.";
        Assert.Equal([real], AutonomousTestWorker.WithoutOthersRoutines([blocked, real]));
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

    [Fact]
    public void ALessonThatTakesTheDrivesPriceForFuelIsNotSentBack() =>
        Assert.Equal(["Fit a drive: 130,000 credits, then fuel"], CorpStrategist.DistinctLessons(
        [
            "Fuel Ore allocation requires priority for TransWarp (Flagship has 0 vs 130,000 needed)",
            "Fit a drive: 130,000 credits, then fuel"
        ]));
}
