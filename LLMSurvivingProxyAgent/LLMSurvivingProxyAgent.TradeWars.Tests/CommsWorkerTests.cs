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

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IAutonomousCombatOperations.ReadRecentServerLines):
                    return Lines.ToArray();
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
        IShip runner = DispatchProxy.Create<IShip, Ship>();
        var worker = new AutonomousTestWorker(agentId, "test", new Uri("http://127.0.0.1:1"), null!, null!, null!, null!,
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
}
