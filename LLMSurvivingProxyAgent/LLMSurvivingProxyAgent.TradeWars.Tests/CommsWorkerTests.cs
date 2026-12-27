using System.Reflection;
using LLMSurvivingProxyAgent.Agent;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>The worker's own message settings and conversations, run against a pretend ship (user, 2026-12-26).</summary>
public sealed class CommsWorkerTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public interface IShip : IAutonomousGameScriptRunner, IAutonomousPlanetOperations, IAutonomousCombatOperations;

    /// <summary>Answers only what these tests use; anything else fails the test.</summary>
    public class Ship : DispatchProxy
    {
        public List<(DateTimeOffset At, string Text)> Lines { get; } = [];
        public List<string> Sent { get; } = [];
        public List<bool> SilenceAsked { get; } = [];
        public bool Silenced { get; set; }
        public bool DialogFails { get; set; }
        public int AskedToWarpTo { get; set; }
        public List<int> Warped { get; } = [];
        public List<int> Probed { get; } = [];
        public string[] ProbeLines { get; set; } = [];
        public int FuelBought { get; private set; }
        public Func<int, TransWarpOutcome>? Jump { get; set; }
        public List<int> Jumped { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IAutonomousCombatOperations.ReadRecentServerLines):
                    return Lines.ToArray();
                case nameof(IAutonomousPlanetOperations.BuyFuelOreAsync):
                    FuelBought += (int)args![1]!;
                    return Task.FromResult((int)args[1]!);
                case nameof(IAutonomousPlanetOperations.TransWarpAsync) when Jump is not null:
                    Jumped.Add((int)args![1]!);
                    return Task.FromResult(Jump((int)args[1]!));
                case nameof(IAutonomousPlanetOperations.LaunchEtherProbeAsync):
                    Probed.Add((int)args![1]!);
                    return Task.FromResult<IReadOnlyList<string>>(ProbeLines);
                case nameof(IAutonomousCombatOperations.AcceptAvoidedWarpAsync):
                    if ((int)args![1]! != AskedToWarpTo)
                    {
                        return Task.FromResult(false);
                    }
                    Warped.Add(AskedToWarpTo);
                    return Task.FromResult(true);
                case nameof(IAutonomousPlanetOperations.SetMessageSilenceAsync):
                    bool wanted = (bool)args![1]!;
                    SilenceAsked.Add(wanted);
                    Silenced = wanted;
                    Lines.Add((DateTimeOffset.UtcNow, wanted ? "Silencing all messages." : "Displaying all messages."));
                    return DialogFails
                        ? Task.FromException<bool?>(new TimeoutException("The settings menu did not close."))
                        : Task.FromResult<bool?>(wanted);
                case nameof(IAutonomousPlanetOperations.SendFederationMessageAsync):
                    Sent.Add("fed: " + args![1]);
                    return Task.CompletedTask;
                case nameof(IAutonomousPlanetOperations.SendSubspaceMessageAsync):
                    Sent.Add("corp: " + args![1]);
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException(method.Name);
            }
        }
    }

    /// <summary>A corp bus that takes every post and gives nothing back.</summary>
    public class SilentStore : DispatchProxy
    {
        public List<string> Posted { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Type returned = method!.ReturnType;
            if (!returned.IsGenericType)
            {
                return returned == typeof(Task) ? Task.CompletedTask : null;
            }
            Type value = returned.GetGenericArguments()[0];
            if (method.Name == nameof(IAgentTeamStore.PostMessageAsync))
            {
                Posted.Add($"{args![3]}: {args[4]}");
            }
            if (value == typeof(IReadOnlyList<AgentTeamMessage>))
            {
                return Task.FromResult<IReadOnlyList<AgentTeamMessage>>([]);
            }
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(value)
                .Invoke(null, [value.IsValueType ? Activator.CreateInstance(value) : null]);
        }
    }

    private sealed class Speaker(FedBanterAnswer answer) : IFedBanterProvider
    {
        public FedBanterContext? Asked { get; private set; }

        public Task<FedBanterAnswer?> SpeakAsync(ModelConfiguration configuration, FedBanterContext context, CancellationToken cancellationToken = default)
        {
            Asked = context;
            return Task.FromResult<FedBanterAnswer?>(answer);
        }
    }

    private static (AutonomousTestWorker Worker, Ship Ship) Member(string agentId, string trader, IAgentTeamStore? store = null, IFedBanterProvider? provider = null)
    {
        IGameCommandSender commands = DispatchProxy.Create<IGameCommandSender, SilentStore>();
        IShip runner = DispatchProxy.Create<IShip, Ship>();
        var worker = new AutonomousTestWorker(agentId, "test", new Uri("http://127.0.0.1:1"), null!, null!, null!, commands,
            NullLogger<AutonomousTestWorker>.Instance, allowGameActions: true, gameScriptRunner: runner, teamStore: store,
            teamId: store is null ? null : "corp-a", fedBanterProvider: provider,
            pilotModelTemplate: new ModelConfiguration("Ollama", "test", new Uri("http://127.0.0.1:1")));
        object team = Field(worker, "_team").GetValue(worker)!;
        team.GetType().GetProperty("OwnTraderName")!.SetValue(team, trader);
        return (worker, (Ship)(object)runner);
    }

    private static FieldInfo Field(AutonomousTestWorker worker, string name) => worker.GetType().GetField(name, Private)!;

    private static GameSituationReport AtCommand() =>
        new(DateTimeOffset.UtcNow, GamePresenceState.Connected, GameAuthenticationState.Authenticated, default(GameSynchronizationState),
            "Command", DateTimeOffset.UtcNow, null, []);

    private static async Task<object?> Run(AutonomousTestWorker worker, string method, string agentId, GameSituationReport situation, bool withSession = true)
    {
        MethodInfo target = worker.GetType().GetMethod(method, Private)!;
        object[] args = withSession
            ? [agentId, Activator.CreateInstance(target.GetParameters()[1].ParameterType, true)!, situation, CancellationToken.None]
            : [agentId, situation, CancellationToken.None];
        var task = (Task)target.Invoke(worker, args)!;
        await task;
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }

    private static bool? Silenced(AutonomousTestWorker worker) => ((CommsSettings)Field(worker, "_commsSettings").GetValue(worker)!).Silenced;

    [Fact]
    public async Task AFailedDialogDoesNotLeaveTheMemberSilencedWithoutKnowing()
    {
        (AutonomousTestWorker worker, Ship ship) = Member("01", "VarkenShiver");
        DateTimeOffset start = DateTimeOffset.UtcNow.AddSeconds(-40);
        ship.Lines.Add((start, "(7) Silence ALL messages     - No "));
        worker.GetType().GetMethod("ObserveCommsSettings", Private)!.Invoke(worker, ["01", AtCommand()]);
        ship.DialogFails = true;
        GameSituationReport flood = AtCommand() with
        {
            RecentServerText = Enumerable.Range(0, 20)
                .Select(i => new ObservedGameText(start.AddSeconds(i), $"XenonVark paid the toll of 5 credits to your fighters in sector {i}")).ToArray()
        };

        Assert.NotNull(await Run(worker, "TryManageMessageSilenceAsync", "01", flood));
        Assert.True(Silenced(worker));

        // The hold runs out: the member turns its messages on again, by itself.
        ship.DialogFails = false;
        Field(worker, "_messagesSilentUntil").SetValue(worker, (DateTimeOffset?)DateTimeOffset.UtcNow.AddSeconds(-1));
        Field(worker, "_nextMessageSilenceAttemptAt").SetValue(worker, DateTimeOffset.MinValue);
        await Run(worker, "TryManageMessageSilenceAsync", "01", AtCommand());
        Assert.Equal([true, false], ship.SilenceAsked);
        Assert.False(ship.Silenced);
        Assert.False(Silenced(worker));
    }

    [Theory]
    [InlineData("Romulen : Notorious Pirate Vannak, w/ 91,639 ftrs,", 91_639)] // too strong: remembered, not flown at
    [InlineData("Ports   : Janvier, Class 4 (SSB)", null)]                     // moved on: the sighting goes
    public async Task AProbeLooksBeforeTheCapturePilotFliesAtAnAlienOfUnknownStrength(string seen, int? strength)
    {
        // Corp-b 03, 2026-12-26 15:19: flew at Vannak, met 91,640 fighters and fled.
        (AutonomousTestWorker worker, Ship ship) = Member("03", "OryorSoleth", DispatchProxy.Create<IAgentTeamStore, SilentStore>());
        Field(worker, "_myRole").SetValue(worker, AutonomousTestWorker.RoleCapturer);
        object team = Field(worker, "_team").GetValue(worker)!;
        team.GetType().GetProperty("HuntBudget")!.SetValue(team, 30_000_000L);
        var threats = (Dictionary<int, (int Fighters, DateTimeOffset At, string Text)>)team.GetType().GetProperty("Threats")!.GetValue(team)!;
        threats[12799] = (0, DateTimeOffset.UtcNow, "12799|Romulen Vannak (D'deridex Warbird) - grid report");
        ship.ProbeLines =
        [
            "SubSpace Ether Probe loaded in launch tube, 3 remaining.", "Probe entering sector : 12799",
            "Sector  : 12799 in uncharted space.", seen, "           in Tomalak (Romulen D'deridex Warbird)", "Probe Self Destructs"
        ];
        var snapshot = new GameSnapshot(22872, 1_295_975, 1_000_000, null, DateTimeOffset.UtcNow) { Shields = 8_000 };
        MethodInfo hunt = worker.GetType().GetMethod("TryHuntReportedThreatAsync", Private)!;
        object session = Activator.CreateInstance(hunt.GetParameters()[1].ParameterType, true)!;

        var hunting = (Task)hunt.Invoke(worker,
            ["03", session, AtCommand() with { Snapshot = snapshot }, 22872, snapshot, 108_000, CancellationToken.None])!;
        await hunting;

        Assert.NotNull(hunting.GetType().GetProperty("Result")!.GetValue(hunting));
        Assert.Equal([12799], ship.Probed);
        Assert.Null(session.GetType().GetProperty("Travel")!.GetValue(session));
        Assert.Equal(strength, threats.TryGetValue(12799, out var kept) ? kept.Fighters : null);
    }

    [Theory]
    [InlineData(20, true)]   // time to spare: buy fuel, then jump
    [InlineData(200, false)] // too late for the capture pilot's four minutes: call it off, as before
    public async Task ADefenderWithoutFuelBuysSomeBeforeItAnswersAStrikeCall(int secondsSinceCall, bool fetches)
    {
        // Corp-b's defender, 2026-12-26 15:32 and 16:11: 0 Fuel Ore, a seller at hand, "TransWarp failed (NotEnoughFuel)".
        IAgentTeamStore store = DispatchProxy.Create<IAgentTeamStore, SilentStore>();
        (AutonomousTestWorker worker, Ship ship) = Member("02", "Vexalax", store);
        object team = Field(worker, "_team").GetValue(worker)!;
        ((List<ShipSpec>)team.GetType().GetProperty("ShipSpecs")!.GetValue(team)!).Add(new("Galaxy StarShip", 0, 240, 130_000, 10_000, 4, true, 2, 2));
        ((Dictionary<int, string>)Field(worker, "_fuelPorts").GetValue(worker)!)[11154] = "port 11154";
        Type strike = worker.GetType().GetNestedType("StrikeState", BindingFlags.NonPublic)!;
        Field(worker, "_strike").SetValue(worker, Activator.CreateInstance(strike, "03", 4197, 7882, "Gul'Nehad", "Cardassian Galor", 74_963, "02", 36_969,
            DateTimeOffset.UtcNow.AddSeconds(-secondsSinceCall)));
        int fuelAboard = 0;
        ship.Jump = _ => fuelAboard >= 30 ? TransWarpOutcome.Arrived : TransWarpOutcome.NotEnoughFuel;
        GameSituationReport Docked() => AtCommand() with
        {
            Snapshot = new GameSnapshot(11154, 1_800_000, 1_000_000,
                new LLMSurvivingProxyAgent.Core.Ship("HS Galaxy", "Vexalax", "Galaxy StarShip", 11154, 119_958, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow)
                { FuelOre = fuelAboard, HoldsTotal = 240, HoldsEmpty = 240 - fuelAboard, Shields = 5_000 }
        };

        await Run(worker, "TryRunStrikeAsync", "02", Docked());
        fuelAboard = ship.FuelBought;
        List<string> posted = ((SilentStore)(object)store).Posted;
        Assert.Equal(fetches, fuelAboard >= 120);
        Assert.Equal(fetches ? 0 : 1, posted.Count(post => post.StartsWith("strike-cancel", StringComparison.Ordinal)));
        if (fetches)
        {
            Assert.Empty(ship.Jumped);
            await Run(worker, "TryRunStrikeAsync", "02", Docked());
            Assert.Equal([4197], ship.Jumped);
            Assert.Contains("strike-ready: 03|02", posted);
        }
    }

    [Fact]
    public async Task HomeIsEnteredEvenWhenTheGameListsItAsAvoided()
    {
        // Corp-a's defender, in an Escape Pod next to home, 2026-12-26 15:18-15:50.
        (AutonomousTestWorker worker, Ship ship) = Member("03", "VorixEonVark");
        object team = Field(worker, "_team").GetValue(worker)!;
        team.GetType().GetProperty("HomeSector")!.SetValue(team, 25959);
        ship.Lines.Add((DateTimeOffset.UtcNow, "<Scanning for Hazardous Sectors you have marked to Avoid>"));
        ship.Lines.Add((DateTimeOffset.UtcNow, " 25959  4741"));
        worker.GetType().GetMethod("CaptureLoginAvoids", Private)!.Invoke(worker, ["03", AtCommand()]);

        MethodInfo avoided = worker.GetType().GetMethod("IsAvoidedSector", Private)!;
        Assert.False((bool)avoided.Invoke(worker, [25959])!);
        Assert.True((bool)avoided.Invoke(worker, [4741])!);

        MethodInfo enter = worker.GetType().GetMethod("TryWarpHomeThroughAvoidAsync", Private)!;
        ship.AskedToWarpTo = 4741; // the question is about another sector: not answered here
        Assert.False(await (Task<bool>)enter.Invoke(worker, ["03", CancellationToken.None])!);
        ship.AskedToWarpTo = 25959;
        Assert.True(await (Task<bool>)enter.Invoke(worker, ["03", CancellationToken.None])!);
        Assert.Equal([25959], ship.Warped);
    }

    [Theory]
    [InlineData("qwen3:4b", "qwen3:4b")]
    [InlineData(null, "test")]
    public void TheStrategistsModelTalksWhenThereIsOne(string? strategic, string expected)
    {
        // 2026-12-26 09:53: the pilot's smallest model read its instructions out on the public channel.
        var worker = new AutonomousTestWorker("01", "test", new Uri("http://127.0.0.1:1"), null!, null!, null!, null!,
            NullLogger<AutonomousTestWorker>.Instance, strategicModelName: strategic,
            pilotModelTemplate: new ModelConfiguration("Ollama", "test", new Uri("http://127.0.0.1:1")));
        var model = (ModelConfiguration)worker.GetType().GetMethod("ConversationModel", Private)!.Invoke(worker, null)!;
        Assert.Equal(expected, model.Model);
    }

    [Fact]
    public async Task ASilenceFromAnEarlierSessionIsFoundAndOpened()
    {
        (AutonomousTestWorker worker, Ship ship) = Member("01", "VarkenShiver");
        ship.Silenced = true;
        await Run(worker, "TryManageMessageSilenceAsync", "01", AtCommand());
        Assert.False(ship.Silenced);
        Assert.False(Silenced(worker));

        // Known to be on: nothing more is pressed.
        Field(worker, "_nextMessageSilenceAttemptAt").SetValue(worker, DateTimeOffset.MinValue);
        Assert.Null(await Run(worker, "TryManageMessageSilenceAsync", "01", AtCommand()));
        Assert.Single(ship.SilenceAsked);
    }

    [Fact]
    public async Task AConversationIsSharedWithTheCorpAndSurvivesARestart()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteAgentTeamStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "agents.db"), Pooling = false
            }.ToString());
            await store.InitializeAsync();
            var speaker = new Speaker(new FedBanterAnswer("Nyrael flies like a garbage scow.", "Nyrael", "Easy to rile up."));
            (AutonomousTestWorker worker, Ship ship) = Member("01", "VarkenShiver", store, speaker);
            ship.Lines.Add((DateTimeOffset.UtcNow, "F Nyrael Anyone awake out there?"));
            await Run(worker, "ListenToFedCommAsync", "01", AtCommand(), withSession: false);
            Field(worker, "_nextFedSpeechAt").SetValue(worker, DateTimeOffset.MinValue);
            Field(worker, "_fedAnsweredThrough").SetValue(worker, DateTimeOffset.MinValue);

            await Run(worker, "TrySayFedBanterAsync", "01", AtCommand());
            await (Task)Field(worker, "_fedBanterTask").GetValue(worker)!;
            await Run(worker, "TrySayFedBanterAsync", "01", AtCommand());
            Assert.Equal(["fed: Nyrael flies like a garbage scow."], ship.Sent);
            Assert.Contains("Nyrael just said something", speaker.Asked!.Occasion);

            // A mate that was silenced heard neither line in the game, and still knows the conversation.
            (AutonomousTestWorker mate, _) = Member("02", "XenonVark", store, speaker);
            await Run(mate, "ListenToFedCommAsync", "02", AtCommand(), withSession: false);
            var known = (IReadOnlyList<FedCommLine>)Field(mate, "_fedHeard").GetValue(mate)!;
            Assert.Equal(["Nyrael", "VarkenShiver"], known.Select(line => line.Sender));

            // The first member after a restart: its own words and its note are still there.
            (AutonomousTestWorker again, _) = Member("01", "VarkenShiver", store, speaker);
            await Run(again, "ListenToFedCommAsync", "01", AtCommand(), withSession: false);
            var remembered = (IReadOnlyList<FedCommLine>)Field(again, "_fedHeard").GetValue(again)!;
            Assert.True(remembered[^1].FromSelf);
            Assert.Equal("Easy to rile up.", ((CommsMemory)Field(again, "_commsMemory").GetValue(again)!).NoteOn("Nyrael")?.Note);
        }
        finally
        {
            TestDirectoryCleanup.Delete(directory);
        }
    }

    [Fact]
    public async Task ATimedOutModelCallDoesNotFailTheShipsAction()
    {
        // An HTTP timeout arrives as a TaskCanceledException though nobody cancelled anything.
        (AutonomousTestWorker worker, Ship ship) = Member("01", "VarkenShiver", provider: new Speaker(new FedBanterAnswer("Hi.")));
        Field(worker, "_fedBanterTask").SetValue(worker,
            Task.FromException<FedBanterAnswer?>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")));

        await Run(worker, "TrySayFedBanterAsync", "01", AtCommand());

        Assert.Empty(ship.Sent);
        Assert.Null(Field(worker, "_fedBanterTask").GetValue(worker));
    }
}
