using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PilotMenuTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
    private static readonly PilotMenuEntry CarryOn = new(PilotMenu.CarryOn, "Go on as you are.");
    private static readonly PilotMenuEntry Gather = new(PilotMenu.Gather, "Buy goods the home citadels lack. You have 4,900,000 credits for it.");
    private static readonly PilotMenuEntry Bank = new(PilotMenu.Bank, "Deposit 11,100,000 of the 12,100,000 credits you carry in the corp treasury.");
    private static readonly Dictionary<string, RuleLevel> NoLevels = [];

    [Fact]
    public void ThePilotIsNotAskedWhenThereIsNothingToChoose() =>
        Assert.Empty(PilotMenu.Offer([], CarryOn, new Dictionary<string, DateTimeOffset>(), NoLevels, Now));

    [Fact]
    public void WorkChosenLatelyIsNotOfferedAgainAtOnce()
    {
        var chosen = new Dictionary<string, DateTimeOffset> { [PilotMenu.Gather] = Now.AddMinutes(-19) };
        Assert.Equal([PilotMenu.Bank, PilotMenu.CarryOn], PilotMenu.Offer([Gather, Bank], CarryOn, chosen, NoLevels, Now).Select(entry => entry.Id));
        Assert.Equal([PilotMenu.Gather, PilotMenu.Bank, PilotMenu.CarryOn],
            PilotMenu.Offer([Gather, Bank], CarryOn, chosen, NoLevels, Now.AddMinutes(1)).Select(entry => entry.Id));
    }

    [Fact]
    public void TheColonizersPilotPicksTheFarmWhileItGrows()
    {
        PlanetProduct[] farms = [PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment];
        var colonists = new Dictionary<PlanetProduct, long>
        {
            [PlanetProduct.FuelOre] = 4_928, [PlanetProduct.Organics] = 1_277, [PlanetProduct.Equipment] = 8_801
        };
        PlanetProduct Load(PlanetProduct? chosen, params PlanetProduct[] peaked) => PilotMenu.FarmForLoad(farms, peaked.ToHashSet(), colonists, chosen);

        Assert.Equal(PlanetProduct.Organics, Load(null));
        Assert.Equal(PlanetProduct.Equipment, Load(PlanetProduct.Equipment));
        Assert.Equal(PlanetProduct.Organics, Load(PlanetProduct.Equipment, PlanetProduct.Equipment));
        Assert.Equal(PlanetProduct.FuelOre, PilotMenu.FarmForLoad([PlanetProduct.FuelOre], new HashSet<PlanetProduct>(), colonists, PlanetProduct.Equipment));
        foreach (PlanetProduct farm in farms)
        {
            Assert.Equal(farm, PilotMenu.FarmOf(PilotMenu.Farm(farm)));
            Assert.Equal("RunPlanetRoutine", PilotMenu.Rule(PilotMenu.Farm(farm)));
        }
        Assert.Null(PilotMenu.FarmOf(PilotMenu.Gather));
        Assert.Equal("Farm 1 makes Equipment.", PilotMenu.FarmStands("Farm 1", PlanetProduct.Equipment, 0));
        Assert.Equal("Farm 1 makes Equipment with 8,801 thousand.", PilotMenu.FarmStands("Farm 1", PlanetProduct.Equipment, 8_801));

        PlanetProduct Needed(PlanetProduct? chosen, PlanetProduct[] asked, params PlanetProduct[] peaked) =>
            PilotMenu.FarmForLoad(farms, peaked.ToHashSet(), colonists, chosen, asked.ToHashSet());
        Assert.Equal(PlanetProduct.Equipment, Needed(null, [PlanetProduct.Equipment]));
        Assert.Equal(PlanetProduct.Organics, Needed(PlanetProduct.FuelOre, [PlanetProduct.Organics, PlanetProduct.Equipment])); // corp-c 03, 23:05
        Assert.Equal(PlanetProduct.Equipment, Needed(PlanetProduct.Equipment, [PlanetProduct.Organics, PlanetProduct.Equipment]));
        Assert.Equal(PlanetProduct.FuelOre, Needed(PlanetProduct.FuelOre, []));
        Assert.Equal(PlanetProduct.FuelOre, Needed(PlanetProduct.FuelOre, [PlanetProduct.Organics], PlanetProduct.Organics)); // it can take no more
    }

    [Theory]
    [InlineData("Express move requires a verified Command prompt.", 1, true)]
    [InlineData("Express move requires a verified Command prompt.", 11, false)]
    [InlineData("The express stopped at an unknown prompt.", 1, false)]
    public void AnExpressThatWasNeverSentIsAskedForAgain(string refusal, int inARow, bool again) =>
        Assert.Equal(again, AutonomousTestWorker.TriesExpressAgain(refusal, inARow));

    [Fact]
    public void ColonistsGoWhereTheyShortenTheWait()
    {
        // Corp-c, 23:25:28: Fuel Ore takes three hours, Organics five, Equipment a thousand days.
        Assert.Equal([PlanetProduct.Equipment], PilotMenu.FarmsWorthLoads(
            [(PlanetProduct.FuelOre, 2_849, 20_505), (PlanetProduct.Organics, 3_300, 14_800), (PlanetProduct.Equipment, 26_000, 25)]));
        // Corp-d, 23:25:46: 1.3 days, 63 and 1.3.
        Assert.Equal([PlanetProduct.Organics, PlanetProduct.FuelOre, PlanetProduct.Equipment], PilotMenu.FarmsWorthLoads(
            [(PlanetProduct.FuelOre, 6_000, 4_600), (PlanetProduct.Organics, 4_000, 63), (PlanetProduct.Equipment, 11_950, 9_302)]));
        Assert.Equal([PlanetProduct.Organics], PilotMenu.FarmsWorthLoads([(PlanetProduct.FuelOre, 0, 0), (PlanetProduct.Organics, 3_300, 0)])); // output not known
        Assert.Equal("Organics for the home citadels: far too slow alone, it needs these colonists. 4,000 short, made in 63 days. Farm 3: 226 thousand colonists, 63 Organics a day.",
            PilotMenu.FarmFacts(PlanetProduct.Organics, "Farm 3", 226, 63, 4_000));
    }

    [Fact]
    public void WorkThatIsDueIsWeighedAgainstWorkThatWaits()
    {
        IEnumerable<string> Ids(params string[] due) =>
            PilotMenu.Offer([Gather, Bank], CarryOn, new Dictionary<string, DateTimeOffset>(), NoLevels, Now, due.ToHashSet()).Select(entry => entry.Id);
        Assert.Equal([PilotMenu.Gather, PilotMenu.Bank, PilotMenu.CarryOn], Ids(PilotMenu.Gather));
        Assert.Empty(Ids(PilotMenu.Gather, PilotMenu.Bank)); // it all goes ahead by itself
    }

    [Theory]
    [InlineData(90, false)] // just been there
    [InlineData(45, true)]
    [InlineData(10, false)]
    public void ACitadelVisitIsNotOfferedRightAfterOne(int minutesToTheNext, bool offered) =>
        Assert.Equal(offered, PilotMenu.VisitWorthOffering(Now.AddMinutes(minutesToTheNext), Now));

    [Fact]
    public void TheDaysCountWhatEveryHomePlanetMakes()
    {
        PlanetReport Planet(int number, long daily) => new(number, 100, $"P{number}", 'O', "Oceanic",
            [new PlanetProductionRow(PlanetProduct.Organics, 1, 1, 0, 1, daily)]);
        string post = AutonomousTestWorker.WithDailyOutput("Organics=18000;Equipment=500", [Planet(19, 213), Planet(20, 13_401), Planet(20, 13_401)]);
        Assert.Equal("Organics=18000;OrganicsDaily=13600;Equipment=500", post);
        Assert.Equal("none", AutonomousTestWorker.WithDailyOutput("none", [Planet(19, 213)]));
        Assert.Equal(18_000, AutonomousTestWorker.AskedOf(post, PlanetProduct.Organics));
        Assert.Equal(13_600, AutonomousTestWorker.HomeDailyOf(post, PlanetProduct.Organics));
        Assert.Equal(0, AutonomousTestWorker.HomeDailyOf(post, PlanetProduct.Equipment));
        string facts = PilotMenu.FarmFacts(PlanetProduct.Organics, "Farm 3", 427, 213, 18_000, 13_600);
        Assert.DoesNotContain("far too slow", facts);
        Assert.Contains("made in 1 days", facts);
        Assert.Contains("213 Organics a day", facts);
    }

    [Fact]
    public void AVisitIsNoJobWhileEveryCitadelBuilds()
    {
        Assert.False(PilotMenu.VisitWorthOffering(Now.AddMinutes(45), Now, allBuilding: true));
        Assert.Equal("Planetary Defense Shielding, 1 day(s) left", PlanetReport.ReadConstruction(["Planet has a level 4 Citadel, treasury contains 0 credits.", "Planetary Defense Shielding under construction, 1 day(s) till complete."]));
        Assert.Null(PlanetReport.ReadConstruction(["Planet has a level 4 Citadel, treasury contains 0 credits."]));
    }

    [Fact]
    public void GatheringWaitsForTheRestOrTheNextVisit()
    {
        // Corp-d's CEO, 23:17:37: the script's rest was over, the next visit due at 23:22:02.
        Assert.True(PilotMenu.Waits(PilotMenu.GatherWaitsUntil(Now.AddMinutes(-1), Now.AddMinutes(4.4)), Now));
        Assert.True(PilotMenu.Waits(PilotMenu.GatherWaitsUntil(Now.AddMinutes(30), Now.AddMinutes(1)), Now));
        Assert.False(PilotMenu.Waits(PilotMenu.GatherWaitsUntil(Now.AddMinutes(-1), Now.AddMinutes(1)), Now));
    }

    [Fact]
    public void AFarmIsNamedByItsProduct()
    {
        Assert.Null(PilotMenu.FarmOf("farm-gold"));
    }

    [Fact]
    public void TheCeoTellsWhatTheHomeCitadelsAskFor()
    {
        string post = AutonomousTestWorker.GoodsAsked(
        [
            "You need 10,000 units of Fuel Ore to build a citadel. | You need 40,000 units of Equipment to build a citadel.",
            "You need 5,000 units of Fuel Ore to upgrade."
        ]);
        Assert.Equal("FuelOre=15000;Equipment=40000", post);
        Assert.Equal(40_000, AutonomousTestWorker.AskedOf(post, PlanetProduct.Equipment));
        Assert.Equal(0, AutonomousTestWorker.AskedOf(post, PlanetProduct.Organics));
        Assert.Equal("none", AutonomousTestWorker.GoodsAsked(["You need 2,000,000 colonists."]));
        Assert.Equal(0, AutonomousTestWorker.AskedOf("none", PlanetProduct.FuelOre));
        Assert.Equal(0, AutonomousTestWorker.AskedOf(null, PlanetProduct.FuelOre));
    }

    [Fact]
    public void APlanetIsOfferedForTradeOnlyWithPowerAndGoods()
    {
        Assert.Null(PilotMenu.PlanetToTrade([]));
        Assert.Null(PilotMenu.PlanetToTrade([("Drained", 0, 40_000), ("Unread", null, 40_000), ("Empty", 19, 4_999)]));
        Assert.Equal(("Full", 22_000), PilotMenu.PlanetToTrade([("Drained", 0, 40_000), ("Half", 19, 9_000), ("Full", 4, 22_000)]));
    }

    [Fact]
    public void AColonizerThatFliesAndDeliversNothingIsNoticed()
    {
        Assert.False(AutonomousTestWorker.GoesNowhere(6)); // out and back in three stages each
        Assert.True(AutonomousTestWorker.GoesNowhere(12));
    }

    [Theory]
    [InlineData(RuleLevel.Hold, false)]
    [InlineData(RuleLevel.Low, false)]
    [InlineData(RuleLevel.High, true)]
    public void TheStrategistOutranksThePilot(RuleLevel level, bool offered) =>
        Assert.Equal(offered, PilotMenu.Offer([Bank], CarryOn, new Dictionary<string, DateTimeOffset>(),
            new Dictionary<string, RuleLevel> { ["BankInCitadel"] = level }, Now).Count > 0);

    [Fact]
    public void EveryChoiceNamesARealWorkRuleAndFocus()
    {
        foreach (string id in new[] { PilotMenu.Gather, PilotMenu.Citadels, PilotMenu.Sell, PilotMenu.Bank, PilotMenu.Defend, PilotMenu.PlanetTrade, PilotMenu.Colonists })
        {
            RuleDefinition rule = PolicyRegistry.Rule(PilotMenu.Rule(id))!;
            Assert.Equal(RuleClass.Work, rule.Class);
            Assert.Contains(rule.Group, PilotFocus.Focuses[PilotMenu.Focus(id)!]);
        }
    }

    private sealed class FakeOllama(string answer) : HttpMessageHandler
    {
        public string Body = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = new { role = "assistant", content = answer } }), Encoding.UTF8, "application/json")
            };
        }
    }

    private static PilotChoiceContext Asked(params PilotMenuEntry[] menu) =>
        new("MirisBrenix, earner", "Intrepid GunStar, 5,000 fighters, 2,000 shields", 12_100_000, [], menu) { AgentId = "corp-03" };

    [Fact]
    public async Task TheModelMayAnswerOnlyFromTheMenuAndTheCallIsLogged()
    {
        var ollama = new FakeOllama("""{"reason":"12,100,000 aboard","choice":"bank"}""");
        var history = new LlmInteractionHistoryStore();
        PilotChoice choice = await new OllamaPilotChoiceProvider(new HttpClient(ollama), history)
            .ChooseAsync(new ModelConfiguration("Ollama", "qwen3:1.7b", new Uri("http://localhost:11434/")), Asked(Bank, CarryOn));

        Assert.Equal(PilotMenu.Bank, choice.Choice);
        using JsonDocument request = JsonDocument.Parse(ollama.Body);
        Assert.Equal(["bank", "carry-on"], request.RootElement.GetProperty("format").GetProperty("properties").GetProperty("choice")
            .GetProperty("enum").EnumerateArray().Select(item => item.GetString()!));
        Assert.False(request.RootElement.GetProperty("think").GetBoolean());
        Assert.Equal(choice.InteractionId, Assert.Single(history.GetRecentByRole("corp-03", OllamaPilotChoiceProvider.Role)).InteractionId);
        Assert.Throws<InvalidDataException>(() => OllamaPilotChoiceProvider.Parse("""{"reason":"x","choice":"hunt"}""", ["bank", "carry-on"]));
        Assert.Throws<InvalidDataException>(() => OllamaPilotChoiceProvider.Parse("", ["bank"]));
    }

    /// <summary>Optional: the real model through the real provider. Run with LIVE_OLLAMA_PILOT=qwen3:1.7b.</summary>
    [Fact]
    public async Task ALiveModelBanksTwelveMillion()
    {
        if (Environment.GetEnvironmentVariable("LIVE_OLLAMA_PILOT") is not { Length: > 0 } model)
        {
            return;
        }
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        PilotChoice choice = await new OllamaPilotChoiceProvider(client)
            .ChooseAsync(new ModelConfiguration("Ollama", model, new Uri("http://127.0.0.1:11434/")), Asked(Bank, CarryOn));
        Assert.Equal(PilotMenu.Bank, choice.Choice);
    }

    /// <summary>Optional, as above: the answer must be on the colonizer's menu, whichever farm it is.</summary>
    [Fact]
    public async Task ALiveModelPicksAFarm()
    {
        PilotMenuEntry[] menu =
        [
            new(PilotMenu.Farm(PlanetProduct.Organics), PilotMenu.FarmFacts(PlanetProduct.Organics, "Farm 3", 226, 63, 4_000)),
            new(PilotMenu.Farm(PlanetProduct.FuelOre), PilotMenu.FarmFacts(PlanetProduct.FuelOre, "Farm 1", 4_700, 4_600, 6_000)),
            new(PilotMenu.Farm(PlanetProduct.Equipment), PilotMenu.FarmFacts(PlanetProduct.Equipment, "Halcyon", 18_705, 9_302, 11_950))
        ];
        Assert.Equal(menu, PilotMenu.Offer(menu, CarryOn, new Dictionary<string, DateTimeOffset>(), NoLevels, Now));
        if (Environment.GetEnvironmentVariable("LIVE_OLLAMA_PILOT") is not { Length: > 0 } model)
        {
            return;
        }
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        PilotChoice choice = await new OllamaPilotChoiceProvider(client).ChooseAsync(new ModelConfiguration("Ollama", model, new Uri("http://127.0.0.1:11434/")),
            new("XenonKdx, colonizer", "Saber BattleShip, 60,000 fighters, 3,000 shields", 348_628, [], menu) { AgentId = "corp-03" });
        Console.WriteLine($"farm choice: {choice.Choice} - {choice.Reason}");
        Assert.Contains(choice.Choice, menu.Select(entry => entry.Id));
    }

    private static PilotMenuEntry[] Aliens(bool coldFirst) =>
    [
        new(PilotMenu.Hunt(415), PilotMenu.HuntFacts("Klingon N'pok (Vor'Cha Attack Cruiser)", TimeSpan.FromMinutes(coldFirst ? 9 : 1),
            "Unknown hull: capture to learn and inventory it", 0, 0)),
        new(PilotMenu.Hunt(6740), PilotMenu.HuntFacts("Ferengi Zaruus (Assault Trader)", TimeSpan.FromMinutes(coldFirst ? 1 : 9),
            "Unknown hull: capture to learn and inventory it", 0, 0))
    ];

    /// <summary>Optional, as above.</summary>
    [Fact]
    public async Task ALiveModelFollowsTheFreshTrail()
    {
        if (Environment.GetEnvironmentVariable("LIVE_OLLAMA_PILOT") is not { Length: > 0 } model)
        {
            return;
        }
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        PilotChoice choice = await new OllamaPilotChoiceProvider(client).ChooseAsync(new ModelConfiguration("Ollama", model, new Uri("http://127.0.0.1:11434/")),
            new("OryonQuoeth, capturer", "Soyuz Destroyer, 109,842 fighters, 5,600 shields", 1_000_000, [], Aliens(coldFirst: true)) { AgentId = "corp-03" });
        Console.WriteLine($"hunt choice: {choice.Choice} - {choice.Reason}");
        Assert.Contains(choice.Choice, new[] { PilotMenu.Hunt(415), PilotMenu.Hunt(6740) });
    }

    [Fact]
    public void AHuntersFactsSayHowOldTheTrailIsAndNeverCallAnUncountedAlienWeak()
    {
        Assert.Equal("Hunt Klingon N'rak (B'rel Bird of Prey). Fresh trail, seen 1 minutes ago. New to us. 5,997 fighters, about 1,372,349 credits of ours to take it.",
            PilotMenu.HuntFacts("Klingon N'rak (B'rel Bird of Prey)", TimeSpan.FromSeconds(20), "New to us", 5_997, 1_372_349));
        string cold = PilotMenu.HuntFacts("Ferengi Darog (Marauder)", TimeSpan.FromMinutes(9), "New to us", 0, 0);
        Assert.Contains("Trail going cold, seen 9 minutes ago", cold);
        Assert.Contains("Its fighters are not counted", cold);
        Assert.DoesNotContain("credits", cold);
        Assert.Equal(25_662, PilotMenu.HuntOf(PilotMenu.Hunt(25_662)));
        Assert.Null(PilotMenu.HuntOf("hunt-x"));
        Assert.Null(PilotMenu.HuntOf(PilotMenu.Bank));
    }

    private sealed class Chooses(Func<PilotChoiceContext, CancellationToken, Task<PilotChoice>> answer) : IPilotChoiceProvider
    {
        public PilotChoiceContext? Asked { get; private set; }

        public Task<PilotChoice> ChooseAsync(ModelConfiguration configuration, PilotChoiceContext context, CancellationToken cancellationToken = default)
        {
            Asked = context;
            return answer(context, cancellationToken);
        }
    }

    private static async Task<int> Prey(IPilotChoiceProvider pilot, params (int Sector, int Fighters, DateTimeOffset At, string Text)[] prey)
    {
        var worker = new AutonomousTestWorker("corp-03", "qwen3:0.6b", new Uri("http://127.0.0.1:1"), null!, null!, null!, null!,
            NullLogger<AutonomousTestWorker>.Instance, allowGameActions: true, identityModelName: "qwen3:1.7b", pilotChoiceProvider: pilot);
        var pick = (Task<(int Sector, int Fighters, string Text)>)typeof(AutonomousTestWorker).GetMethod("PilotPicksPreyAsync", Private)!
            .Invoke(worker, ["corp-03", new GameSnapshot(100, 25, 1_000_000, null, DateTimeOffset.UtcNow), prey, CancellationToken.None])!;
        return (await pick).Sector;
    }

    private static (int, int, DateTimeOffset, string) Seen(int sector, string who) => (sector, 0, DateTimeOffset.UtcNow.AddMinutes(-2), $"{sector}|{who} - grid report");

    [Fact]
    public async Task ThePilotChoosesWhichAlienItHunts()
    {
        var pilot = new Chooses((_, _) => Task.FromResult(new PilotChoice(PilotMenu.Hunt(6740), "a fresh trail")));
        Assert.Equal(6740, await Prey(pilot, Seen(415, "Klingon N'pok (Vor'Cha Attack Cruiser)"), Seen(6740, "Ferengi Zaruus (Assault Trader)")));
        Assert.Equal([PilotMenu.Hunt(415), PilotMenu.Hunt(6740)], pilot.Asked!.Menu.Select(entry => entry.Id));
        Assert.StartsWith("Hunt Klingon N'pok (Vor'Cha Attack Cruiser). Fresh trail", pilot.Asked.Menu[0].Facts);
    }

    [Fact]
    public async Task AHuntDoesNotWaitForAPilotThatIsSilentOrHasNoChoice()
    {
        var silent = new Chooses(async (_, stop) => { await Task.Delay(Timeout.Infinite, stop); return null!; });
        Assert.Equal(415, await Prey(silent, Seen(415, "Klingon N'pok (Vor'Cha)"), Seen(6740, "Ferengi Zaruus (Assault Trader)")).WaitAsync(TimeSpan.FromSeconds(20)));
        var unasked = new Chooses((_, _) => throw new InvalidOperationException());
        Assert.Equal(415, await Prey(unasked, Seen(415, "Klingon N'pok (Vor'Cha)")));
        Assert.Null(unasked.Asked);
        Assert.Equal(0, await Prey(unasked));
    }

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private static AutonomousTestWorker Worker(string? small, string? strategic = "qwen3:4b") =>
        new("corp-01", "qwen3:0.6b", new Uri("http://127.0.0.1:1"), null!, null!, null!, null!, NullLogger<AutonomousTestWorker>.Instance,
            allowGameActions: true, identityModelName: small, strategicModelName: strategic);

    [Theory]
    [InlineData("qwen3:1.7b", "qwen3:1.7b")]
    [InlineData(null, "qwen3:4b")]
    public void BanterIsWrittenByTheSmallModelWhenThereIsOne(string? small, string expected)
    {
        var model = (ModelConfiguration)typeof(AutonomousTestWorker).GetMethod("ConversationModel", Private)!.Invoke(Worker(small), [])!;
        Assert.Equal(expected, model.Model);
    }

    private static async Task<(DateTimeOffset Before, DateTimeOffset After)> Choose(string choice, PilotMenuEntry[] menuNow, string timer)
    {
        AutonomousTestWorker worker = Worker("qwen3:1.7b");
        FieldInfo field = typeof(AutonomousTestWorker).GetField(timer, Private)!;
        DateTimeOffset before = DateTimeOffset.UtcNow.AddMinutes(30);
        field.SetValue(worker, before);
        var situation = new GameSituationReport(DateTimeOffset.UtcNow, GamePresenceState.Connected, GameAuthenticationState.Authenticated,
            default(GameSynchronizationState), "Command", DateTimeOffset.UtcNow, null, []);
        await (Task)typeof(AutonomousTestWorker).GetMethod("ApplyPilotChoiceAsync", Private)!
            .Invoke(worker, ["corp-01", new PilotChoice(choice, "why"), menuNow, situation, CancellationToken.None])!;
        return (before, (DateTimeOffset)field.GetValue(worker)!);
    }

    [Theory]
    [InlineData(PilotMenu.Gather, "_massUpgradeBlockedUntil")]
    [InlineData(PilotMenu.Gather, "_nextCitadelWorkAt")]
    [InlineData(PilotMenu.Citadels, "_nextCitadelWorkAt")]
    [InlineData(PilotMenu.Sell, "_nextSellOffAt")]
    [InlineData(PilotMenu.PlanetTrade, "_nextPlanetTradeAt")]
    [InlineData(PilotMenu.Defend, "_nextDefenseRunAt")]
    public async Task AChoiceEndsItsRoutinesWait(string choice, string timer) =>
        Assert.True((await Choose(choice, [new(choice, "facts"), CarryOn], timer)).After <= DateTimeOffset.UtcNow);

    [Fact]
    public async Task AChoiceThatIsNoLongerPossibleChangesNothing()
    {
        (DateTimeOffset before, DateTimeOffset after) = await Choose(PilotMenu.Gather, [], "_massUpgradeBlockedUntil");
        Assert.Equal(before, after);
        (before, after) = await Choose(PilotMenu.CarryOn, [Gather, CarryOn], "_massUpgradeBlockedUntil");
        Assert.Equal(before, after);
    }
}
