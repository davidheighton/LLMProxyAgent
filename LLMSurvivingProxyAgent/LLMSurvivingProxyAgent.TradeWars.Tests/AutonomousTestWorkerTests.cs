using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class AutonomousTestWorkerTests
{
    [Fact]
    public void DensityScannerFundingTargetIncludesPostPurchaseTradeReserve()
    {
        Assert.Equal(2_000, AutonomousTradePolicy.DensityScannerPurchaseCost);
        Assert.Equal(500, AutonomousTradePolicy.MinimumPostDensityScannerTradeReserveCredits);
        Assert.Equal(
            2_500,
            AutonomousTradePolicy.GetMinimumScannerUpgradeCredits(ScannerPurchaseTarget.Density));
    }

    [Fact]
    public async Task SuppliesRecentTeamStatusToActionProvider()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var teammate = new AgentTeamStatus(
            "trade-team",
            "game-e",
            "Game E",
            observedAt.AddSeconds(-1),
            true,
            552,
            100,
            35_000,
            "Trade");
        var teamStore = new RecordingAgentTeamStore([teammate]);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation() with
            {
                CurrentPromptObservedAt = observedAt
            }),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            teamStore: teamStore,
            teamId: "trade-team",
            sessionName: "Game D");

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActionCallCountAsync(actionProvider, 1);

            AgentTeamStatus publishedStatus = Assert.IsType<AgentTeamStatus>(teamStore.PublishedStatus);
            Assert.Equal("trade-team", publishedStatus.TeamId);
            Assert.Equal("meridian", publishedStatus.AgentId);
            Assert.Equal("Game D", publishedStatus.SessionName);
            Assert.True(publishedStatus.HasFreshSnapshot);
            Assert.Equal(1, publishedStatus.CurrentSector);
            Assert.Equal("trade-team", actionProvider.ActionContext!.TeamId);
            Assert.Equal("game-e", Assert.Single(actionProvider.ActionContext.TeamMembers).AgentId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADockedMemberAnswersASecondCallHomeAndLeavesOnResume()
    {
        var eventHub = new ProxyGameEventHub();
        var bus = new BusTeamStore();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateCalledHomeWorker(eventHub, bus, statusStore, new RecordingGameScriptRunner());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            bus.Post("operator", "callhome");
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            await PumpPromptsUntilAsync(eventHub, () => bus.Count("docked") == 1, () => Activity(statusStore));

            // A "shutdown" after a call home posts a second call and waits for a newer "docked" from every member.
            bus.Post("operator", "callhome");
            await PumpPromptsUntilAsync(eventHub, () => bus.Count("docked") == 2, () => Activity(statusStore));

            bus.Post("operator", "resume");
            await PumpPromptsUntilAsync(eventHub, () => !Activity(statusStore).StartsWith("Docked at home", StringComparison.Ordinal),
                () => Activity(statusStore));
            Assert.Equal(2, bus.Count("docked"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true, false)] // corp-c 03 at 5566, 2026-12-27 10:07: the move had paid the toll, and its trip home ended all the same
    [InlineData(false, false)]
    [InlineData(false, true)] // corp-d 03, 2026-12-27 14:44: a 5-credit toll closed 22727, the only way home, for twelve minutes
    public async Task AStalledEncounterTheMoveAlreadyAnsweredDoesNotEndTheTrip(bool alreadyAnswered, bool smallToll)
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                   System.Reflection.BindingFlags.NonPublic;
        using var worker = CreateWorker(
            new ProxyGameEventHub(),
            new FreshSnapshotSituationProvider(new GameSnapshot(5566, 6_403, 300, null, DateTimeOffset.UtcNow)),
            new RecordingActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "No action.")),
            new RecordingCommandSender { EncountersAlreadyAnswered = alreadyAnswered },
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new GraphGameWorldProvider(new Dictionary<int, IReadOnlyList<int>>(), starDockSector: 13) { SmallTolls = smallToll ? [5566] : [] });
        System.Reflection.MethodInfo recover = typeof(AutonomousTestWorker).GetMethod("TryRecoverStalledPromptAsync", Any)!;
        using var session = (IDisposable)Activator.CreateInstance(recover.GetParameters()[1].ParameterType, true)!;
        DateTimeOffset tripStartedAt = DateTimeOffset.UtcNow.AddSeconds(-5);

        await (Task)recover.Invoke(worker, ["meridian", session, 5566, "FighterEncounter", TimeSpan.FromMinutes(1), CancellationToken.None])!;

        DateTimeOffset? At(string name) => (DateTimeOffset?)session.GetType().GetProperty(name, Any)!.GetValue(session);
        Assert.Equal(!alreadyAnswered,
            AutonomousTestWorker.EncounterStopsTrip(At("LastFighterEncounterAt"), At("AnsweredFighterEncounterAt"), tripStartedAt));
        var shunned = (System.Collections.IDictionary)typeof(AutonomousTestWorker).GetField("_combatSectors", Any)!.GetValue(worker)!;
        Assert.Equal(!alreadyAnswered && !smallToll, shunned.Contains(5566));
    }

    [Theory]
    [InlineData(40, true)] // corp-d, 2026-12-27 09:58: 40 of 125 holds and 400,000 credits, and World Trade never let go
    [InlineData(125, false)]
    public async Task ARunningWorldTradeStopsForCargoHolds(int holds, bool stops)
    {
        var eventHub = new ProxyGameEventHub();
        var bus = new BusTeamStore();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var scriptRunner = new RecordingGameScriptRunner();
        await scriptRunner.StartWorldTradeModeAsync("meridian");
        using var worker = CreateCalledHomeWorker(eventHub, bus, statusStore, scriptRunner, new GameSnapshot(551, 400_000, 300,
            new Ship("HS Courier", "OryonQuoeth", "Peregrine Courier", 551, 596, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow)
        {
            HoloScannerInstalled = true,
            DensityScannerInstalled = true,
            HoldsTotal = holds,
            Shields = 676
        });
        SetPrivate(worker, "_myRole", AutonomousTestWorker.RoleEarner);
        object team = typeof(AutonomousTestWorker).GetField("_team", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(worker)!;
        ((List<ShipSpec>)team.GetType().GetProperty("ShipSpecs")!.GetValue(team)!)
            .Add(new("Peregrine Courier", 0, 125, 5_000, 1_000, 3, false, 1, 1));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            DateTimeOffset until = DateTimeOffset.UtcNow.AddSeconds(3);
            await PumpPromptsUntilAsync(eventHub,
                () => stops ? scriptRunner.Stopped.Task.IsCompleted : scriptRunner.StatusChecked.Task.IsCompleted && DateTimeOffset.UtcNow > until,
                () => Activity(statusStore));
            Assert.Equal(stops, scriptRunner.Stopped.Task.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(100_000, true, true, false, false, false, "buy a ship")]
    [InlineData(80_000, true, true, false, false, false, null)]
    [InlineData(900_000, false, true, true, true, true, "buy the ordered ship")]
    [InlineData(300_000, false, true, false, true, true, null)] // saving for the ordered hull: nothing is bought for the old one
    [InlineData(300_000, false, false, false, true, true, "arm the ship")]
    [InlineData(100_000, false, false, false, true, false, null)]
    [InlineData(300_000, false, false, false, false, true, "buy cargo holds")]
    [InlineData(300_000, false, false, false, false, false, null)]
    public void WorldTradeStopsOnlyForAPurchaseItCanPay(long credits, bool pod, bool ordered, bool affordable, bool unarmed, bool holds, string? purchase) =>
        Assert.Equal(purchase, AutonomousTestWorker.PurchaseWorthStopping(credits, pod, ordered, affordable, unarmed, holds));

    [Theory]
    [InlineData("Fuel")]
    [InlineData("Out")]
    [InlineData("Beam")]
    public async Task ACallHomeStopsWorldTradeAndDropsAShipFetchWithNothingInTow(string yardStage)
    {
        var eventHub = new ProxyGameEventHub();
        var bus = new BusTeamStore();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateCalledHomeWorker(eventHub, bus, statusStore, scriptRunner);
        SetPrivate(worker, "_myRole", AutonomousTestWorker.RoleEarner);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            await PumpPromptsUntilAsync(eventHub, () => scriptRunner.StatusChecked.Task.IsCompleted, () => Activity(statusStore));

            // corp-a 02, 2026-12-25: World Trade started with a fetch pending, and each waited for the other.
            SetPrivate(worker, "_yardStage", yardStage);
            SetPrivate(worker, "_nextCallHomePeekAt", DateTimeOffset.MinValue);
            bus.Post("operator", "callhome");
            await PumpPromptsUntilAsync(eventHub, () => bus.Count("docked") == 1, () => Activity(statusStore));

            Assert.True(scriptRunner.Stopped.Task.IsCompleted);
            Assert.False(await scriptRunner.IsWorldTradeModeRunningAsync("meridian"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(23, 22240, true)]
    [InlineData(23, 12106, false)] // still there
    [InlineData(2, 22240, false)] // just asked: on its way there
    [InlineData(23, null, false)] // nobody knows
    public void AnAskIsForgottenWhenTheAskerHasLeft(int minutesAgo, int? askerNow, bool left)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(left, AutonomousTestWorker.AskerHasLeft(now.AddMinutes(-minutesAgo), 12106, askerNow, now));
    }

    [Fact]
    public void AMemberCalledHomeFliesToNobodyWithCredits()
    {
        Assert.True(AutonomousTestWorker.GoesToFundAMate(DateTimeOffset.MinValue, "earner", ["ceo"]));
        Assert.False(AutonomousTestWorker.GoesToFundAMate(DateTimeOffset.UtcNow, "earner", ["ceo"]));
        Assert.False(AutonomousTestWorker.GoesToFundAMate(DateTimeOffset.MinValue, "earner", ["Earner"]));
        Assert.False(AutonomousTestWorker.GoesToFundAMate(DateTimeOffset.MinValue, "earner", []));
    }

    [Fact]
    public async Task ACallHomeDropsAFuelRunWithNothingBought()
    {
        var eventHub = new ProxyGameEventHub();
        var bus = new BusTeamStore();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateCalledHomeWorker(eventHub, bus, statusStore, new RecordingGameScriptRunner());
        SetPrivate(worker, "_fuelDepotStage", "Buy");
        await worker.StartAsync(CancellationToken.None);
        try
        {
            bus.Post("operator", "callhome");
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            await PumpPromptsUntilAsync(eventHub, () => bus.Count("docked") == 1, () => Activity(statusStore));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("None", false)]
    [InlineData("Buy", true)]
    [InlineData("Deliver", false)] // a load is aboard: take it home
    public void ACallHomeDropsOnlyAFuelRunWithNothingBought(string stage, bool dropped) =>
        Assert.Equal(dropped, AutonomousTestWorker.CallHomeDropsFuelRun(stage));

    [Theory]
    [InlineData("None", false)]
    [InlineData("Fuel", true)]
    [InlineData("Out", true)]
    [InlineData("Beam", true)]
    [InlineData("Home", false)] // in tow: finish it
    public void ACallHomeDropsOnlyAShipFetchWithNothingInTow(string yardStage, bool dropped) =>
        Assert.Equal(dropped, AutonomousTestWorker.CallHomeDropsYardFetch(yardStage));

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(1, false, true)] // Sol, after the call: corp-b 03, 2026-12-26
    [InlineData(22872, false, false)] // already flying home
    [InlineData(1, true, false)] // a leg of the flight home itself
    public void ACallHomeDropsTheTripInHandOnce(int? destination, bool cleared, bool dropped)
    {
        DateTimeOffset called = DateTimeOffset.UtcNow;
        Assert.Equal(dropped, AutonomousTestWorker.CallHomeDropsTrip(destination, 22872, cleared ? called : DateTimeOffset.MinValue, called));
    }

    [Fact]
    public async Task ACallHomeIsFoundBehindMoreThanOnePageOfPosts()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddSeconds(-1);
        var bus = new BusTeamStore();
        for (int index = 0; index < 1_000; index++)
        {
            bus.Post("mate", "threat");
        }
        bus.Post("operator", "callhome");

        (DateTimeOffset since, long readThrough) = await AutonomousTestWorker.ReadCallHomePostsAsync(
            bus, "trade-team", DateTimeOffset.MinValue, 0, started);
        Assert.True(since >= started);
        Assert.Equal(1_001, readThrough);
        Assert.Equal((since, readThrough), await AutonomousTestWorker.ReadCallHomePostsAsync(bus, "trade-team", since, readThrough, started));
    }

    private static string Activity(AutonomousTestWorkerStatusStore statusStore) => statusStore.GetStatus("meridian").Activity ?? string.Empty;

    private static void SetPrivate(AutonomousTestWorker worker, string field, object value) =>
        typeof(AutonomousTestWorker).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(worker, value);

    /// <summary>A corp member at StarDock (551), which is also its home, able to start World Trade.</summary>
    private static AutonomousTestWorker CreateCalledHomeWorker(
        ProxyGameEventHub eventHub, BusTeamStore bus, AutonomousTestWorkerStatusStore statusStore, RecordingGameScriptRunner scriptRunner,
        GameSnapshot? snapshot = null) =>
        CreateWorker(
            eventHub,
            new FreshSnapshotSituationProvider(snapshot ?? new GameSnapshot(551, 6_403, 300, null, DateTimeOffset.UtcNow)
            {
                HoloScannerInstalled = true,
                DensityScannerInstalled = true
            }),
            new RecordingActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "No action.")),
            new RecordingCommandSender(),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(551),
            gameScriptRunner: scriptRunner,
            agentStore: new RecordingAgentStore(new AgentContainer
            {
                AgentId = "meridian",
                DisplayName = "Meridian",
                Configuration = new Dictionary<string, string>(StringComparer.Ordinal) { ["Home:Sector"] = "551" }
            }),
            teamStore: bus,
            teamId: "trade-team");

    private static async Task PumpPromptsUntilAsync(ProxyGameEventHub eventHub, Func<bool> done, Func<string> describe)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (!done())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"Timed out; last activity: {describe()}");
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
            await Task.Delay(50);
        }
    }

    /// <summary>A corp channel in memory, with the SQLite store's page size.</summary>
    private sealed class BusTeamStore : IAgentTeamStore
    {
        private readonly List<AgentTeamMessage> _posts = [];

        public void Post(string from, string kind, string body = "")
        {
            lock (_posts)
            {
                _posts.Add(new AgentTeamMessage(_posts.Count + 1, "trade-team", from, null, kind, body, DateTimeOffset.UtcNow));
            }
        }

        public int Count(string kind)
        {
            lock (_posts)
            {
                return _posts.Count(post => post.Kind == kind);
            }
        }

        public Task<long> PostMessageAsync(
            string teamId, string fromAgentId, string? toAgentId, string kind, string body, CancellationToken cancellationToken = default)
        {
            Post(fromAgentId, kind, body);
            lock (_posts)
            {
                return Task.FromResult((long)_posts.Count);
            }
        }

        public Task<IReadOnlyList<AgentTeamMessage>> GetMessagesAsync(
            string teamId, long afterId, CancellationToken cancellationToken = default)
        {
            lock (_posts)
            {
                return Task.FromResult<IReadOnlyList<AgentTeamMessage>>(_posts.Where(post => post.Id > afterId).Take(500).ToList());
            }
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertStatusAsync(AgentTeamStatus status, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentTeamStatus>> GetRecentTeamMembersAsync(
            string teamId, string excludingAgentId, DateTimeOffset updatedSince, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentTeamStatus>>([]);
    }

    [Fact]
    public async Task ExitsFreshNavPointSelectionWithoutCallingTheActionModel()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation() with
            {
                CurrentPrompt = "NavPointSelection",
                CurrentPromptObservedAt = observedAt
            }),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "NavPointSelection")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                GameCommand.ExitNavPointSelection,
                Assert.Single(commandSender.Commands).Command);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PassesRecentReactiveAssessmentsToPilotContext()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var reactiveEvent = new ReactiveEvent(
            "reactive-1",
            "meridian",
            ReactiveEventType.TraderEnteredSector,
            ReactiveEventSource.Cim,
            observedAt,
            observedAt,
            552,
            "Nearby trader",
            null,
            null,
            null,
            null);
        var reactiveDecision = new ReactiveDecision(
            ReactiveMode.Informational,
            "test-opportunity",
            "A nearby trade opportunity was classified.",
            false,
            [new ReactiveActionIntent(ReactiveActionKind.RaiseAlert, "Check only against verified port data.")],
            "Audit signal only.")
        {
            Category = ReactiveClassificationCategory.Opportunity,
            Urgency = ReactiveUrgency.Routine,
            Confidence = 0.9m
        };
        var reactiveStore = new RecordingReactiveEventStore(
        [
            new ReactiveEventRecord(reactiveEvent, reactiveDecision, observedAt)
        ]);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation() with
            {
                CurrentPromptObservedAt = observedAt
            }),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            reactiveEventStore: reactiveStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActionCallCountAsync(actionProvider, 1);

            ReactivePilotSignal signal = Assert.Single(actionProvider.ActionContext!.RecentReactiveSignals);
            Assert.Equal(ReactiveEventType.TraderEnteredSector, signal.Type);
            Assert.Equal(ReactiveClassificationCategory.Opportunity, signal.Category);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DoesNotRecoverStalePromptFromHeartbeatWithoutPromptObservation()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMinutes(-1), "ServerPrompt", PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now, "PresenceHeartbeat", PromptSurface: "Command")));

            await Task.Delay(100);

            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoversFromStalePromptWhenHeartbeatConfirmsItIsStillCurrent()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMinutes(-1), "ServerPrompt", PromptSurface: "Command")));
            var heartbeatMetadata = new Dictionary<string, string>
            {
                ["promptObservedAt"] = now.AddMinutes(-1).ToString("O"),
                ["promptIsCurrent"] = "true"
            };
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    now,
                    "PresenceHeartbeat",
                    PromptSurface: "Command",
                    Metadata: heartbeatMetadata)));

            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.Equal(1, actionProvider.CallCount);
            Assert.Equal("Command", actionProvider.ActionContext!.Situation.CurrentPrompt);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DoesNotOfferPreviouslyExploredHighRiskSectorToScannerlessPilot()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(551, 64, 1, null, observedAt)
                {
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Return to StarDock.",
                99));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [99],
                [new AdjacentSectorKnowledge(99, ExplorationStatus.Explored, true, false)]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Return to StarDock", "Use the known route.")),
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                nextSector: null,
                isFederationSpace: false),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.DoesNotContain(99, actionProvider.ActionContext!.AvailableAdjacentSectors);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefreshesStaleSnapshotFromConfirmedCurrentPromptHeartbeat()
    {
        DateTimeOffset promptAt = DateTimeOffset.UtcNow.AddSeconds(-2);
        GameSituationReport baseSituation = CreateMovementEligibleSituation();
        GameSituationReport freshSituation = baseSituation with
        {
            CapturedAt = promptAt,
            CurrentPromptObservedAt = promptAt,
            Snapshot = baseSituation.Snapshot! with { ObservedAt = promptAt }
        };
        DateTimeOffset heartbeatAt = DateTimeOffset.UtcNow;
        DateTimeOffset staleSnapshotAt = heartbeatAt.AddSeconds(-61);
        GameSituationReport staleSituation = freshSituation with
        {
            CapturedAt = heartbeatAt,
            CurrentPromptObservedAt = heartbeatAt,
            Snapshot = freshSituation.Snapshot! with
            {
                ObservedAt = staleSnapshotAt,
                Ship = freshSituation.Snapshot.Ship is { } ship
                    ? ship with { ObservedAt = staleSnapshotAt }
                    : null
            }
        };
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SequenceSituationProvider(freshSituation, staleSituation);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next game update."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(-1), "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "ServerPrompt", PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);
            statusStore.SetActivity("meridian", "Snapshot aged", staleSituation);

            var heartbeatMetadata = new Dictionary<string, string>
            {
                ["promptObservedAt"] = promptAt.ToString("O"),
                ["promptIsCurrent"] = "true"
            };
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    heartbeatAt,
                    "PresenceHeartbeat",
                    PromptSurface: "Command",
                    Metadata: heartbeatMetadata)));

            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains(
                commandSender.Commands,
                request => request.Command == GameCommand.RequestShipInformation);
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ProcessesFreshCommandPromptFromHeartbeatWhenWorkerAttachesMidSession()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(-1), "Connected")));
            var promptMetadata = new Dictionary<string, string>
            {
                ["promptObservedAt"] = promptAt.ToString("O")
            };
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt,
                    "PresenceHeartbeat",
                    PromptSurface: "Command",
                    Metadata: promptMetadata)));

            await WaitForActionCallCountAsync(actionProvider, 1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddSeconds(1),
                    "PresenceHeartbeat",
                    PromptSurface: "Command",
                    Metadata: promptMetadata)));
            await Task.Delay(100);

            Assert.Equal(1, actionProvider.CallCount);
            Assert.Equal("Command", actionProvider.ActionContext!.Situation.CurrentPrompt);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DoesNotRecoverStalePromptFromFreshHeartbeatTimestamp()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            new RecordingCommandSender(),
            allowGameActions: false,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset stalePromptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            DateTimeOffset heartbeatAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(stalePromptAt.AddMilliseconds(-1), "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(stalePromptAt, "ServerPrompt", PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    heartbeatAt,
                    "PresenceHeartbeat",
                    PromptSurface: "Command",
                    Metadata: new Dictionary<string, string>
                    {
                        ["promptObservedAt"] = stalePromptAt.ToString("O")
                    })));

            await Task.Delay(100);

            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WatchdogRequestsStrategicRecoveryAfterRepeatedStagnantCommandCycles()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        GameSituationReport[] situations = Enumerable.Range(0, AutonomousActionWatchdog.RequiredUnchangedCycles + 1)
            .Select(index =>
            {
                DateTimeOffset observedAt = startedAt.AddSeconds(index);
                return new GameSituationReport(
                    observedAt,
                    GamePresenceState.Connected,
                    GameAuthenticationState.Authenticated,
                    GameSynchronizationState.Healthy,
                    "Command",
                    observedAt,
                    new GameSnapshot(551, 25_000, 100, null, observedAt),
                    []);
            })
            .ToArray();
        var actionProvider = new SequenceActionProvider(
            Enumerable.Repeat(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."),
                situations.Length).ToArray());
        var objectiveProvider = new RecordingActionObjectiveProvider(
            new AutonomousActionObjective(
                "Learn verified trading behavior.",
                "Use observed game state to make progress toward the active objective."));
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            new SequenceSituationProvider(situations),
            actionProvider,
            new RecordingCommandSender(),
            moveTargetProvider: new RecordingMoveTargetProvider([550, 552]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: objectiveProvider,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(startedAt, "Connected")));

            for (int promptIndex = 0; promptIndex < situations.Length; promptIndex++)
            {
                DateTimeOffset promptAt = situations[promptIndex].CurrentPromptObservedAt!.Value;
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(promptAt, "ServerPrompt", PromptSurface: "Command")));
                await WaitForActionCallCountAsync(actionProvider, promptIndex + 1);
            }

            Assert.Contains(
                objectiveProvider.RequestedReasons,
                reason => reason.Contains("identify the blocking precondition", StringComparison.Ordinal));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void PrefersEquipmentWhenTheAdjacentPortBuysIt()
    {
        Assert.Equal(
            TradeProduct.Equipment,
            PortTradeCompatibility.FindTradeProduct(
                sellerClass: 5,
                buyerClass: 4,
                preferredProduct: TradeProduct.Equipment));
    }

    [Fact]
    public void FallsBackToFuelOreWhenEquipmentIsNotCompatible()
    {
        Assert.Equal(
            TradeProduct.FuelOre,
            PortTradeCompatibility.FindTradeProduct(
                sellerClass: 5,
                buyerClass: 6,
                preferredProduct: TradeProduct.Equipment));
    }

    [Fact]
    public async Task RequestsFreshSnapshotAfterRecoveringAnUntrackedTrade()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "Command",
            connectedAt,
            new GameSnapshot(369, 300, 20, null, connectedAt),
            []);
        var commandSender = new RecordingCommandSender();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action."));
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 206,
            Product: TradeProduct.FuelOre,
            SellingExistingCargo: false)
        {
            TradeSector = 369
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            var quantityPromptAt = connectedAt.AddMilliseconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    quantityPromptAt,
                    "ServerPrompt",
                    PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    quantityPromptAt.AddSeconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains(
                commandSender.Commands,
                request => request.Command == GameCommand.RequestShipInformation);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoversAnUntrackedPortTradeOfferPrompt()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "PortTradeOffer",
            connectedAt,
            new GameSnapshot(369, 300, 20, null, connectedAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            var offerPromptAt = connectedAt.AddMilliseconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    offerPromptAt,
                    "ServerPrompt",
                    PromptSurface: "PortTradeOffer")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal([offerPromptAt], commandSender.UntrackedPortTradePrompts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnswersAFighterEncounterWithTheBoundedResolution()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "FighterEncounter",
            connectedAt,
            new GameSnapshot(2627, 3_000, 20, null, connectedAt),
            []);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "FighterEncounter")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(new GameCommandRequest(GameCommand.ResolveFighterEncounter), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DeclinesAWarpConfirmationWhenNoScriptOwnsIt()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "WarpConfirmation",
            connectedAt,
            new GameSnapshot(450, 3_000, 20, null, connectedAt),
            []);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    connectedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Do you really want to warp there? (Y/N) ")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(new GameCommandRequest(GameCommand.DeclineWarpConfirmation), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FleesAlienCombatInsteadOfAttacking()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "CombatAction",
            connectedAt,
            new GameSnapshot(450, 3_000, 20, null, connectedAt),
            []);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    connectedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    CurrentSector: 732,
                    PromptSurface: "Choose your action, Captain : (F)lee, (A)ttack, (S)urrender, (I)nfo ? ")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(new GameCommandRequest(GameCommand.FleeCombat), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LeavesPortAndMovementPromptsToARunningWorldTradeScript()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "PortTradeOffer",
            connectedAt,
            new GameSnapshot(369, 3_000, 20, null, connectedAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        await scriptRunner.StartWorldTradeModeAsync("meridian");
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(connectedAt, "Connected")));
            foreach ((string surface, int offsetMs) in new[] { ("PortTradeOffer", 1), ("StopInSector", 2), ("AutopilotConfirmation", 3) })
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(connectedAt.AddMilliseconds(offsetMs), "ServerPrompt", PromptSurface: surface)));
            }
            await Task.Delay(300);

            Assert.Empty(commandSender.UntrackedPortTradePrompts);
            Assert.Empty(commandSender.Commands);

            // Once the script has stopped, the worker recovers an untracked port prompt as before.
            await scriptRunner.StopWorldTradeModeAsync("meridian");
            DateTimeOffset afterScriptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(afterScriptAt, "ServerPrompt", PromptSurface: "PortTradeOffer")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([afterScriptAt], commandSender.UntrackedPortTradePrompts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetriesUntrackedPortTradeRecoveryWhenQuantityPromptAdvancesToOffer()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "PortTradeQuantity",
            connectedAt,
            new GameSnapshot(369, 300, 20, null, connectedAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            var quantityPromptAt = connectedAt.AddMilliseconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    quantityPromptAt,
                    "ServerPrompt",
                    PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var offerPromptAt = quantityPromptAt.AddSeconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    offerPromptAt,
                    "ServerPrompt",
                    PromptSurface: "PortTradeOffer")));
            await commandSender.SecondPortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [quantityPromptAt, offerPromptAt],
                commandSender.UntrackedPortTradePrompts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoversAnUntrackedPortTradePromptOnlyOnceUntilCommandReturns()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            connectedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "Command",
            connectedAt,
            new GameSnapshot(369, 300, 20, null, connectedAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            var firstPromptAt = connectedAt.AddMilliseconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(firstPromptAt, "ServerPrompt", PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(300, commandSender.UntrackedAvailableCredits.Single());
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    firstPromptAt.AddSeconds(5),
                    "ServerPrompt",
                    PromptSurface: "PortTradeQuantity")));
            await Task.Delay(100);
            Assert.Equal([firstPromptAt], commandSender.UntrackedPortTradePrompts);

            var commandAt = firstPromptAt.AddSeconds(10);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(commandAt, "ServerPrompt", PromptSurface: "Command")));

            var nextPromptAt = commandAt.AddSeconds(1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(nextPromptAt, "ServerPrompt", PromptSurface: "PortTradeQuantity")));
            await commandSender.SecondPortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal([firstPromptAt, nextPromptAt], commandSender.UntrackedPortTradePrompts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopsAtCurrentSectorOnFreshAuthenticatedStopPrompt()
    {
        var eventHub = new ProxyGameEventHub();
        var promptAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            promptAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "StopInSector",
            promptAt,
            new GameSnapshot(261, 300, 20, null, promptAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ?")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [new GameCommandRequest(GameCommand.StopAtCurrentSector)],
                commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DeclinesFreshAuthenticatedAutopilotPrompt()
    {
        var eventHub = new ProxyGameEventHub();
        var promptAt = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(
            promptAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "AutopilotConfirmation",
            promptAt,
            new GameSnapshot(1000, 300, 20, null, promptAt),
            ["Synchronization health"]);
        var commandSender = new RecordingCommandSender();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Engage the Autopilot? (Y/N/Single step/Express) [Y]")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [new GameCommandRequest(GameCommand.DeclineAutopilotEngagement)],
                commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DeclinesAutopilotPromptFromHeartbeatWhenPromptEventWasMissed()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset heartbeatAt = DateTimeOffset.UtcNow;
        DateTimeOffset commandAt = heartbeatAt.AddMilliseconds(-100);
        DateTimeOffset autopilotAt = heartbeatAt;
        var situationProvider = new SequenceSituationProvider(
            CreateMovementEligibleSituation() with
            {
                Authentication = GameAuthenticationState.Unverified
            },
            new GameSituationReport(
                autopilotAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Stale,
                "AutopilotConfirmation",
                autopilotAt,
                new GameSnapshot(1000, 300, 20, null, autopilotAt),
                ["Synchronization health"]));
        var commandSender = new RecordingCommandSender();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action."));
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(commandAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(commandAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Waiting for a fresh authenticated Command prompt");
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    heartbeatAt,
                    "PresenceHeartbeat",
                    PromptSurface: "AutopilotConfirmation")));

            Task completed = await Task.WhenAny(
                commandSender.Sent.Task,
                Task.Delay(TimeSpan.FromSeconds(5)));
            AutonomousTestWorkerStatus status = statusStore.GetStatus("meridian");
            Assert.True(
                completed == commandSender.Sent.Task,
                $"No command was sent after {situationProvider.CallCount} situation captures. Activity: {status.Activity}; prompt: {status.Situation?.CurrentPrompt}; authentication: {status.Situation?.Authentication}.");

            Assert.Equal(
                [new GameCommandRequest(GameCommand.DeclineAutopilotEngagement)],
                commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ControllerStartsAndStopsTheWorkerOnDemand()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.RequestShipInformation,
                "Read the current ship status."));
        var commandSender = new RecordingCommandSender();
        await using var controller = new AutonomousTestWorkerController(
            modelName => CreateWorker(
                eventHub,
                new RecordingSituationProvider(CreateEligibleSituation()),
                actionProvider,
                commandSender,
                modelName: modelName));

        Assert.False(controller.IsRunning);
        await controller.StartAsync("qwen3:4b");
        Assert.True(controller.IsRunning);

        eventHub.TryPublish(new ProxySessionEvent(
            "meridian",
            new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
        eventHub.TryPublish(new ProxySessionEvent(
            "meridian",
            new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
        await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await controller.StopAsync();
        Assert.False(controller.IsRunning);
        Assert.Equal(0, actionProvider.CallCount);
    }

    [Fact]
    public async Task StartupPromptReplayDoesNotResetOrRepeatLoginInput()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(
                    AutonomousTestAction.None,
                    "Wait for a command prompt.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "D", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "ServerPrompt", PromptSurface: "BBSName")));
            await loginInputSender.InputSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(10), "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(20), "ServerPrompt", PromptSurface: "BBSName")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(30), "Disconnected")));

            await WaitForActivityAsync(statusStore, "Disconnected");

            Assert.Equal(["Meridian8\r"], loginInputSender.Inputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReconnectedSessionResumesExistingAccountLogin()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(
                    AutonomousTestAction.None,
                    "Wait for a command prompt.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "D", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(10),
                    "ServerPrompt",
                    PromptSurface: "BBSName")));
            await WaitForLoginInputCountAsync(loginInputSender, 1);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(20),
                    "Disconnected")));
            await WaitForActivityAsync(statusStore, "Disconnected");
            // The new connection prompts after the first name went out, as in play: an older prompt counts as answered.
            observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(30),
                    "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(40),
                    "ServerPrompt",
                    PromptSurface: "BBSName")));

            await WaitForLoginInputCountAsync(loginInputSender, 2);

            Assert.Equal(["Meridian8\r", "Meridian8\r"], loginInputSender.Inputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LoginWaitStatusReportsClassifiedPromptWithoutRawTerminalText()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(
                    AutonomousTestAction.None,
                    "Wait for a command prompt.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "D", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(10),
                    "ServerPrompt",
                    PromptSurface: "DailyLog")));

            await WaitForActivityAsync(
                statusStore,
                "Waiting for a recognized login prompt; observed surface: DailyLog");

            const string unrecognizedPrompt = "Unrecognized prompt text";
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddSeconds(2),
                    "ServerPrompt",
                    PromptSurface: unrecognizedPrompt)));
            await WaitForActivityAsync(
                statusStore,
                $"Waiting for a recognized login prompt; observed surface: unclassified (raw text omitted; length={unrecognizedPrompt.Length})");
            Assert.DoesNotContain(unrecognizedPrompt, statusStore.GetStatus("meridian").Activity);
            Assert.Empty(loginInputSender.Inputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NewCharacterIdentityIsPersistedToTheSelectedGameProfile()
    {
        string profileDirectory = Path.Combine(
            Path.GetTempPath(),
            $"tw-generated-login-{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDirectory);
        string profilePath = Path.Combine(profileDirectory, "game-login.json");
        await File.WriteAllTextAsync(
            profilePath,
            """
            {
              "AutonomousLogin": {
                "Enabled": true,
                "AgentId": "meridian",
                "LoginName": "",
                "SelectedGame": "default",
                "Games": {
                  "default": { "GameLetter": "E", "TraderAlias": "", "Password": "NovaPass42" },
                  "enhanced": { "GameLetter": "H", "TraderAlias": "OtherTrader", "Password": "OtherPass42" }
                }
              }
            }
            """);
        string sharedProfilePath = Path.Combine(profileDirectory, "shared-game-login.json");
        File.Copy(profilePath, sharedProfilePath);

        var eventHub = new ProxyGameEventHub();
        var identityProvider = new RecordingLoginIdentityProvider();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for a command prompt.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials(
                    string.Empty,
                    "E",
                    "NovaPass42",
                    AllowNewCharacterCreation: true,
                    GameProfileKey: "default",
                    CredentialProfilePath: profilePath)),
            loginInputSender: new RecordingLoginInputSender(),
            loginIdentityProvider: identityProvider,
            loginCredentialStore: new AutonomousLoginCredentialStore(sharedProfilePath));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            // The loop returns as soon as the profile is written; the limit only has to outlast a loaded test run.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            JsonDocument? profile = null;
            while (profile is null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                await Task.Delay(10, timeout.Token);
                try
                {
                    var candidate = JsonDocument.Parse(await File.ReadAllTextAsync(profilePath, timeout.Token));
                    var login = candidate.RootElement.GetProperty("AutonomousLogin");
                    if (login.GetProperty("LoginName").GetString() == AutonomousTestWorker.MakeUniqueLoginName("Meridian", "meridian") &&
                        login.GetProperty("Games").GetProperty("default")
                            .GetProperty("HomePlanetName").GetString() == "New Terra")
                    {
                        profile = candidate;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }
                catch (Exception exception) when (exception is KeyNotFoundException or IOException or JsonException)
                {
                }
            }

            using (profile)
            {
                var login = profile.RootElement.GetProperty("AutonomousLogin");
                var games = login.GetProperty("Games");
                var selectedGame = games.GetProperty("default");
                Assert.Equal(AutonomousTestWorker.MakeUniqueLoginName("Meridian", "meridian"), login.GetProperty("LoginName").GetString());
                Assert.Equal("StarMap", selectedGame.GetProperty("TraderAlias").GetString());
                Assert.Equal("NovaPass42", selectedGame.GetProperty("Password").GetString());
                Assert.Equal("Starward Crown", selectedGame.GetProperty("ShipName").GetString());
                Assert.Equal("New Terra", selectedGame.GetProperty("HomePlanetName").GetString());
                Assert.Equal("OtherTrader", games.GetProperty("enhanced").GetProperty("TraderAlias").GetString());
                Assert.False(games.TryGetProperty("E", out _));
                Assert.Equal(
                    ["login-name", "trader-alias", "ship-name", "home-planet-name"],
                    identityProvider.Calls);
            }

            using var sharedProfile = JsonDocument.Parse(await File.ReadAllTextAsync(sharedProfilePath));
            var sharedLogin = sharedProfile.RootElement.GetProperty("AutonomousLogin");
            Assert.Equal(string.Empty, sharedLogin.GetProperty("LoginName").GetString());
            Assert.Equal(
                string.Empty,
                sharedLogin.GetProperty("Games").GetProperty("default")
                    .GetProperty("TraderAlias").GetString());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            TestDirectoryCleanup.Delete(profileDirectory);
        }
    }

    [Fact]
    public async Task DeclinesNewCharacterPromptAndStopsBeforeGameplay()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No action."));
        var commandSender = new RecordingCommandSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            actionProvider,
            commandSender,
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "D", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            foreach (var (offset, prompt) in new[]
                     {
                         (1, "BBSName"),
                         (2, "ServerRegistration"),
                         (3, "Pause"),
                         (4, "Menu"),
                         (5, "NewCharacter")
                     })
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        observedAt.AddMilliseconds(offset),
                        "ServerPrompt",
                        PromptSurface: prompt)));
            }

            await WaitForActivityAsync(
                statusStore,
                "Login blocked: existing character not recognized; declined new-character creation");

            Assert.Equal(["Meridian8\r", "D", "\r", "T\r", "N"], loginInputSender.Inputs);
            Assert.Equal(0, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("Password? ********", true)]
    [InlineData("Password? ", false)]
    [InlineData("Password?", false)]
    [InlineData("Password? secret", false)]
    public void RecognizesTheMaskedPasswordEcho(string rawPrompt, bool echo) =>
        Assert.Equal(echo, AutonomousTestWorker.IsMaskedPasswordEcho(rawPrompt));

    [Theory]
    [InlineData("Please enter your name (ENTER for none): ", false)]
    [InlineData("Please enter your name (ENTER for none): S", false)]
    [InlineData("Please enter your name (ENTER for none): SolisSolionKqacab", false)]
    [InlineData("Please enter your name (ENTER for none): solissolion", false)]
    // Observed 2026-11-26: a stray "X" ahead of the name logged in a different TWGS user.
    [InlineData("Please enter your name (ENTER for none): XSolisSolionKqacab", true)]
    [InlineData("Please enter your name (ENTER for none): X", true)]
    public void DetectsACorruptedLoginNameEcho(string rawPrompt, bool corrupted) =>
        Assert.Equal(corrupted, AutonomousTestWorker.IsCorruptedLoginNameEcho(rawPrompt, "SolisSolionKqacab"));

    [Fact]
    public async Task StopsTheLoginWhenTheServerEchoesADifferentName()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "No action.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "X", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(observedAt, "Connected")));
            foreach (var (offset, prompt) in new[]
                     {
                         (1, "BBSName"),
                         (2, "BBSName"),
                         (3, "ServerRegistration"),
                         (4, "Menu"),
                         (5, "Password")
                     })
            {
                // MTC sends the classified surface and the prompt line itself in "promptText" metadata.
                IReadOnlyDictionary<string, string>? metadata = offset == 2
                    ? new Dictionary<string, string> { ["promptText"] = "Please enter your name (ENTER for none): XMeridian8" }
                    : null;
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(observedAt.AddMilliseconds(offset), "ServerPrompt", PromptSurface: prompt, Metadata: metadata)));
            }

            await WaitForActivityAsync(
                statusStore,
                "Login name echo did not match the saved login name; waiting for the server to drop this connection");
            await Task.Delay(200);

            Assert.Equal(["Meridian8\r"], loginInputSender.Inputs);

            // TWGS took the mangled name as a new user and waits at its game menu (observed 2026-11-26): quit TWGS
            // once, so the reconnect logs in cleanly; never select a game.
            for (int repeat = 0; repeat < 2; repeat++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(observedAt.AddMilliseconds(10 + repeat), "ServerPrompt", PromptSurface: "GameSelection")));
            }
            await WaitForActivityAsync(statusStore, "Quit the TWGS menu after a mangled login name; reconnecting cleanly");
            await Task.Delay(200);

            Assert.Equal(["Meridian8\r", "Q"], loginInputSender.Inputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnswersBackToBackLoginPausesWithinOneSecond()
    {
        // Game X: "Who's Playing ... [Pause]" and "[Pause] - Delete messages? (Y/N) [N]" arrive in the same second.
        // Dropping the second as a duplicate left members idle at login until the inactivity warning (2026-11-26).
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var loginInputSender = new RecordingLoginInputSender();
        using var worker = new AutonomousTestWorker(
            "meridian",
            "qwen3:8b",
            new Uri("http://localhost:11434/"),
            eventHub,
            new RecordingSituationProvider(CreateEligibleSituation()),
            new RecordingActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "No action.")),
            new RecordingCommandSender(),
            NullLogger<AutonomousTestWorker>.Instance,
            statusStore: statusStore,
            loginCredentialProvider: new FixedLoginCredentialProvider(
                new AutonomousGameLoginCredentials("Meridian8", "X", "Secret42")),
            loginInputSender: loginInputSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(observedAt, "Connected")));
            foreach (var (offset, prompt) in new[]
                     {
                         (1, "BBSName"),
                         (2, "ServerRegistration"),
                         (3, "Menu"),
                         (4, "Password"),
                         (5, "Pause"),
                         (6, "Pause")
                     })
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(observedAt.AddMilliseconds(offset), "ServerPrompt", PromptSurface: prompt)));
            }

            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (loginInputSender.Inputs.Count < 6 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(["Meridian8\r", "X", "T\r", "Secret42\r", "\r", "\r"], loginInputSender.Inputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefreshesStaleShipStatusWithoutSpendingGameplayActionBudget()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SequenceSituationProvider(
            CreateEligibleSituation(),
            CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Hold after checking the current state."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var agentStore = new RecordingAgentStore(new AgentContainer
        {
            AgentId = "meridian",
            DisplayName = "Meridian",
            Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Brains:Pilot:Model"] = "qwen3:30b"
            }
        });
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            maximumActionsPerSession: 1,
            statusStore: statusStore,
            agentStore: agentStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, actionProvider.CallCount);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "SynchronizedShipStatus")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActivityAsync(statusStore, "Holding");

            Assert.Equal(
                [new GameCommandRequest(GameCommand.RequestShipInformation)],
                commandSender.Commands);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Equal(2, situationProvider.CallCount);
            Assert.Equal("qwen3:30b", actionProvider.ModelConfiguration?.Model);
            var workerStatus = statusStore.GetStatus("meridian");
            Assert.True(workerStatus.IsConnected);
            Assert.Equal("Holding", workerStatus.Activity);
            Assert.Equal("None", workerStatus.LastAction);
            Assert.Equal("Hold after checking the current state.", workerStatus.LastRationale);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DoesNotAskTheModelOrSendWhenAuthenticationIsUnverified()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(
            CreateEligibleSituation() with { Authentication = GameAuthenticationState.Unverified });
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.RequestShipInformation, "test"));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(eventHub, situationProvider, actionProvider, commandSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await situationProvider.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetriesCommandPromptWhenPresenceHeartbeatArrives()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SequenceSituationProvider(
            CreateEligibleSituation() with { Authentication = GameAuthenticationState.Unverified },
            CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for verified game state."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Waiting for a fresh authenticated Command prompt");
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "PresenceHeartbeat")));
            await WaitForActivityAsync(statusStore, "Holding");

            Assert.Equal(2, situationProvider.CallCount);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StaleCommandPromptDoesNotConsumeTheActionBudget()
    {
        var eventHub = new ProxyGameEventHub();
        var now = DateTimeOffset.UtcNow;
        var situationProvider = new SequenceSituationProvider(
            CreateEligibleSituation() with { CurrentPromptObservedAt = now.AddMinutes(-1) },
            CreateMovementEligibleSituation() with { CurrentPromptObservedAt = now });
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Wait after checking the current ship status."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await Task.Delay(50);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Holding");

            Assert.Equal(1, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task IgnoresStaleQueuedCommandEventBeforeCapturingSituation()
    {
        var eventHub = new ProxyGameEventHub();
        var now = DateTimeOffset.UtcNow;
        var situationProvider = new SequenceSituationProvider(
            CreateMovementEligibleSituation(),
            CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Hold after refreshing the current ship status."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMinutes(-1), "ServerPrompt", PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Holding");
            await Task.Delay(50);

            Assert.Equal(1, situationProvider.CallCount);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BlocksShipInformationRefreshWhenSnapshotIsAlreadyFresh()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.RequestShipInformation,
                "Refresh the ship snapshot."));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(eventHub, situationProvider, actionProvider, commandSender);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await situationProvider.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            Assert.Equal(1, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendsMovementOnlyToAStillAdjacentSectorFromAHealthySnapshot(bool approved)
    {
        var journal = new RecordingTacticalJournal();
        var eventHub = new ProxyGameEventHub();
        var situation = CreateMovementEligibleSituation();
        var situationProvider = new RecordingSituationProvider(situation);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move to the verified adjacent sector.",
                3));
        var commandSender = new RecordingCommandSender();
        var moveTargetProvider = new RecordingMoveTargetProvider(
            [2, 3],
            [
                new AdjacentSectorKnowledge(2, ExplorationStatus.WarpOnly, true, false),
                new AdjacentSectorKnowledge(3, ExplorationStatus.Unknown, false, false)
            ]);
        var moveApprovalGate = new PendingMoveApprovalGate();
        var objectiveProvider = new RecordingActionObjectiveProvider(
            new AutonomousActionObjective(
                "Explore and map an adjacent sector safely.",
                "Expand verified local knowledge before trading."));
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: objectiveProvider,
            moveApprovalGate: moveApprovalGate,
            tacticalJournal: approved ? null : journal);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));
            var approvalRequest = await moveApprovalGate.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, approvalRequest.CurrentSector);
            Assert.Equal(3, approvalRequest.TargetSector);
            Assert.Equal(1, approvalRequest.TurnCost);
            Assert.Empty(commandSender.Commands);

            moveApprovalGate.Resolve(approved);
            if (!approved)
            {
                await journal.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var denied = Assert.IsType<MovementEvidence>(Assert.Single(journal.Events, e => e.Terminal).Evidence);
                Assert.Equal("OperatorDenied", denied.Reason);
                Assert.Equal(approvalRequest.ApprovalId, denied.ApprovalId);
                Assert.Null(denied.SubmittedTarget);
                Assert.Empty(commandSender.Commands);
                return;
            }
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                [new GameCommandRequest(GameCommand.MoveToSector, 3)],
                commandSender.Commands);
            Assert.Equal([2, 3], actionProvider.ActionContext?.AvailableAdjacentSectors);
            Assert.Equal(
                [
                    new AdjacentSectorKnowledge(2, ExplorationStatus.WarpOnly, true, false),
                    new AdjacentSectorKnowledge(3, ExplorationStatus.Unknown, false, false)
                ],
                actionProvider.ActionContext?.AdjacentSectorKnowledge);
            Assert.Equal(
                "Explore and map an adjacent sector safely.",
                actionProvider.ActionContext?.ActiveObjective?.Goal);
            Assert.Contains(
                objectiveProvider.RequestedReasons,
                reason => reason.Contains("new or reconnected gameplay session", StringComparison.Ordinal));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FedSpaceFastStartMovesThroughItsDeterministicSweepRoute()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "The model should not select the sweep route."));
        var commandSender = new RecordingCommandSender();
        var moveApprovalGate = new PendingMoveApprovalGate();
        var fastStartProvider = new RecordingFedSpaceFastStartProvider(nextSweepSector: 2);
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            moveApprovalGate: moveApprovalGate,
            fedSpaceFastStartProvider: fastStartProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            var approvalRequest = await moveApprovalGate.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, approvalRequest.CurrentSector);
            Assert.Equal(2, approvalRequest.TargetSector);
            Assert.Equal(new HashSet<int> { 1 }, fastStartProvider.LastVisitedSectors);
            Assert.Equal(0, actionProvider.CallCount);

            moveApprovalGate.Resolve(approved: true);
            await WaitForCommandCountAsync(commandSender, 1);
            Assert.Equal(
                [new GameCommandRequest(GameCommand.MoveToSector, 2)],
                commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AMoveHeldByAnInterdictorIsReportedAndLeavesNoMovePending()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "The model should not select the sweep route."));
        var commandSender = new RecordingCommandSender { FailCommand = GameCommand.MoveToSector, FailMessage = InterdictorText.HeldMessage };
        var statusStore = new AutonomousTestWorkerStatusStore();
        var moveApprovalGate = new PendingMoveApprovalGate();
        var fastStartProvider = new RecordingFedSpaceFastStartProvider(nextSweepSector: 2);
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            moveApprovalGate: moveApprovalGate,
            fedSpaceFastStartProvider: fastStartProvider,
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            var approvalRequest = await moveApprovalGate.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, approvalRequest.CurrentSector);
            Assert.Equal(2, approvalRequest.TargetSector);
            Assert.Equal(new HashSet<int> { 1 }, fastStartProvider.LastVisitedSectors);
            Assert.Equal(0, actionProvider.CallCount);

            moveApprovalGate.Resolve(approved: true);
            await WaitForCommandCountAsync(commandSender, 1);
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (statusStore.GetStatus("meridian").Activity.Contains("Held in sector 1 by an interdictor", StringComparison.Ordinal) is false &&
                   DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
            Assert.Contains("Held in sector 1 by an interdictor", statusStore.GetStatus("meridian").Activity);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FedSpaceFastStartIsSkippedWhenTheFirstLocationPromptIsAPlanet()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No fast-start action."));
        var fastStartProvider = new RecordingFedSpaceFastStartProvider(nextSweepSector: 2);
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(CreateMovementEligibleSituation()),
            actionProvider,
            new RecordingCommandSender(),
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            fedSpaceFastStartProvider: fastStartProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Citadel")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(now.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActionCallCountAsync(actionProvider, 1);
            Assert.Equal(0, fastStartProvider.SweepCallCount);
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UnlimitedSessionBudgetAllowsMultipleVerifiedAdjacentMoves()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SectorSequenceSituationProvider(1, 1, 2, 2);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move to the first verified adjacent sector.",
                2),
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Continue to the next verified adjacent sector.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3, 4]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Explore adjacent sectors.",
                    "Expand verified local knowledge.")),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var firstPromptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(firstPromptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(firstPromptAt, "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    firstPromptAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.MoveToSector, 2),
                    new GameCommandRequest(GameCommand.MoveToSector, 3)
                ],
                commandSender.Commands);
            Assert.Equal(2, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AvoidsImmediateBacktrackingWhenAnotherFreshRouteExists()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SectorSequenceSituationProvider(1, 1, 2, 2);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move to the verified adjacent sector.",
                2),
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Continue away from the sector we just left.",
                3));
        var commandSender = new RecordingCommandSender();
        var moveTargetProvider = new SectorMoveTargetProvider(
            new Dictionary<int, IReadOnlyList<int>>
            {
                [1] = [2],
                [2] = [1, 3]
            });
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock using adjacent sectors.",
                    "Make verified forward progress.")),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));

            for (var promptIndex = 0; promptIndex < 2; promptIndex++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        promptAt.AddMilliseconds(promptIndex + 1),
                        "ServerPrompt",
                        PromptSurface: "Command")));
                await WaitForCommandCountAsync(commandSender, promptIndex + 1);
            }

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.MoveToSector, 2),
                    new GameCommandRequest(GameCommand.MoveToSector, 3)
                ],
                commandSender.Commands);
            Assert.Equal([3], actionProvider.ActionContexts[1].AvailableAdjacentSectors);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RestrictsMovementToKnownShortestHopTowardStarDock()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Follow the verified route toward StarDock.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock sector 551 by verified adjacent routes.",
                    "Follow the shortest known route toward StarDock.")),
            gameWorldProvider: new FixedGameWorldProvider(551, 3),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal([3], actionProvider.ActionContext?.AvailableAdjacentSectors);
            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 3),
                commandSender.Commands.Last());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void RecognizesACommandPromptThatOnlyAgedWhileDeciding()
    {
        GameSituationReport fresh = CreateMovementEligibleSituation() with
        {
            CurrentPrompt = "Command",
            CurrentPromptObservedAt = DateTimeOffset.UtcNow
        };
        Assert.False(AutonomousTestWorker.IsAgedCommandPrompt(fresh));
        Assert.True(AutonomousTestWorker.IsAgedCommandPrompt(fresh with
        {
            CurrentPromptObservedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
        }));
        Assert.False(AutonomousTestWorker.IsAgedCommandPrompt(fresh with
        {
            CurrentPrompt = "PortTradeQuantity",
            CurrentPromptObservedAt = DateTimeOffset.UtcNow.AddMinutes(-3)
        }));
    }

    [Fact]
    public void LearnsAHullThatCarriesOnlyTheDensityScanner()
    {
        // 03's Holo purchase in its Sydney Shuttle (2026-11-29 14:23).
        string[] reply =
        [
            "Which would you like? (H/D/Quit) H",
            "Sorry, your ship can only carry a Density Scanner.",
            "You have 201,895 credits."
        ];
        Assert.True(AutonomousTestWorker.HoloRefusedForDensity(reply));
        Assert.False(AutonomousTestWorker.HoloRefusedForDensity(["You now have a Holographic Scanner."]));
        Assert.False(AutonomousTestWorker.IsDensityOnlyHull("Test Density Barge"));
        AutonomousTestWorker.LearnDensityOnlyHull("Density Barge");
        Assert.True(AutonomousTestWorker.IsDensityOnlyHull("Test Density Barge"));
        Assert.False(AutonomousTestWorker.IsDensityOnlyHull("Colonial HoloShip"));
    }

    [Theory]
    [InlineData(102_773)] // the six first-day balances of the third Game X
    [InlineData(106_691)]
    [InlineData(124_037)]
    public void ANewShipArmsAndStillPaysForItsHoloScanner(long credits)
    {
        long budget = AutonomousTestWorker.OpeningOutfitBudget(credits, credits - 25_000, needsHoloScanner: true);
        Assert.True(budget / 2 / 190 >= 100, "half the budget must reach the 100 shields that count as armed");
        long left = credits - budget;
        Assert.Equal('R', AutonomousTestWorker.StarDockScannerToBuy(left, armed: true, densityOnlyHull: false, holo: false, density: false));
        Assert.True(left - 25_000 >= AutonomousTradePolicy.MinimumWorldTradeStartCredits);
    }

    [Fact]
    public void ACorpShipEarnsWithWorldTradeOnADensityScannerAndByHandWhenBroke()
    {
        Assert.True(AutonomousTestWorker.EarnsWithWorldTrade(holoScanner: false, densityScanner: true, corpMember: true));
        Assert.True(AutonomousTestWorker.EarnsWithWorldTrade(holoScanner: true, densityScanner: null, corpMember: false));
        Assert.False(AutonomousTestWorker.EarnsWithWorldTrade(holoScanner: false, densityScanner: true, corpMember: false));
        Assert.False(AutonomousTestWorker.EarnsWithWorldTrade(holoScanner: null, densityScanner: false, corpMember: true));

        Assert.True(AutonomousTestWorker.MustTradeByHand(94, idleForDuties: false));
        Assert.False(AutonomousTestWorker.MustTradeByHand(1_500, idleForDuties: false));
        Assert.False(AutonomousTestWorker.MustTradeByHand(null, idleForDuties: false));
        Assert.False(AutonomousTestWorker.MustTradeByHand(94, idleForDuties: true));
    }

    [Fact]
    public void AShipTooPoorForTheHoloScannerTakesTheDensityScanner()
    {
        Assert.Equal(35_000, AutonomousTestWorker.OpeningOutfitBudget(60_000, 35_000, needsHoloScanner: true));
        Assert.Equal('D', AutonomousTestWorker.StarDockScannerToBuy(25_000, armed: true, densityOnlyHull: false, holo: false, density: false));
        Assert.Equal('D', AutonomousTestWorker.StarDockScannerToBuy(20_000, armed: false, densityOnlyHull: false, holo: false, density: null));
        // It arms first while it can, keeps cash to trade with, and never buys a second Density scanner.
        Assert.Null(AutonomousTestWorker.StarDockScannerToBuy(90_000, armed: false, densityOnlyHull: false, holo: false, density: false));
        Assert.Null(AutonomousTestWorker.StarDockScannerToBuy(3_000, armed: true, densityOnlyHull: false, holo: false, density: false));
        Assert.Null(AutonomousTestWorker.StarDockScannerToBuy(25_000, armed: true, densityOnlyHull: false, holo: false, density: true));
        // Richer later, it adds the Holo scanner; a ship that has one buys nothing.
        Assert.Equal('R', AutonomousTestWorker.StarDockScannerToBuy(80_000, armed: true, densityOnlyHull: false, holo: false, density: true));
        Assert.Null(AutonomousTestWorker.StarDockScannerToBuy(80_000, armed: true, densityOnlyHull: false, holo: true, density: false));
        Assert.Equal(150_000, AutonomousTestWorker.OpeningOutfitBudget(300_000, 150_000, needsHoloScanner: false));
    }

    [Fact]
    public void HandsAnEscortTheProfitsAboveTheWorkingCash()
    {
        // 04 at StarDock after its escort (2026-11-29 14:57).
        Assert.Equal(1_478_389, AutonomousTestWorker.EscortHandoverAmount(1_778_389));
        Assert.Equal(0, AutonomousTestWorker.EscortHandoverAmount(700_000)); // not worth a transfer
        Assert.Equal(0, AutonomousTestWorker.EscortHandoverAmount(0));
        Assert.False(AutonomousTestWorker.EscortHandoverReady(20688, 23005)); // snapshot still at the beacon
        Assert.True(AutonomousTestWorker.EscortHandoverReady(23005, 23005));
    }

    [Fact]
    public void ADistressShelterEndsOnlyWhenHelpComesOrTheAlienLeaves()
    {
        string[] release = AutonomousTestWorker.DistressShelterRelease("VORTEXCLIMB", "Grand Merchant Rospor");
        // 04's port shelter in 17221 (2026-11-29 16:16:32): far-off fighter reports must not end it.
        Assert.False(AutonomousTestWorker.DistressShelterReleased(
            [
                "Species 8472 Iinn'Sss'K Ssss'Sss destroyed 1 of your fighters in sector 18642",
                "Borg 10 of SubJunction  18 destroyed 1 of your fighters in sector 15536",
                "Vorathion warps out of the sector."
            ],
            release));
        Assert.True(AutonomousTestWorker.DistressShelterReleased(["Grand Merchant Rospor warps out of the sector."], release));
        Assert.True(AutonomousTestWorker.DistressShelterReleased(["VORTEXCLIMB warps into the sector."], release));
    }

    [Fact]
    public void TheHunterDrawsOnlyItsRefillFromTheTreasury()
    {
        // 02's errand at 16:54 (2026-11-29): 122,835 of 128,000 fighters, 146,386 credits aboard.
        Assert.Equal(1_186_614, AutonomousTestWorker.HunterTreasuryDraw(122_835, 146_386));
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(128_000, 200_000)); // full, with working cash
        Assert.Equal(15_000_000, AutonomousTestWorker.HunterTreasuryDraw(0, 0)); // one errand's cap
    }

    [Fact]
    public void WorldTradeIsTriedAgainInTheSameSectorAfterAWhile()
    {
        DateTimeOffset started = new(2026, 12, 27, 8, 33, 35, TimeSpan.Zero);
        Assert.False(AutonomousTestWorker.WorldTradeMayRetryHere(false, started, started.AddMinutes(2)));
        Assert.True(AutonomousTestWorker.WorldTradeMayRetryHere(false, started, started.AddMinutes(3)));
        Assert.False(AutonomousTestWorker.WorldTradeMayRetryHere(true, started, started.AddHours(1)));
    }

    [Fact]
    public void ACorpEarnerStartsWorldTradeWhereverItIs()
    {
        Assert.True(AutonomousTestWorker.WorldTradeStartsHere(23005, 23005, corpEarner: false)); // StarDock, solo
        Assert.False(AutonomousTestWorker.WorldTradeStartsHere(8205, 23005, corpEarner: false));
        Assert.True(AutonomousTestWorker.WorldTradeStartsHere(8205, 23005, corpEarner: true)); // 03 after the restart
        Assert.True(AutonomousTestWorker.WorldTradeStartsHere(8205, null, corpEarner: true));
        Assert.False(AutonomousTestWorker.WorldTradeStartsHere(3, 23005, corpEarner: true)); // not in sectors 1-10
    }

    [Fact]
    public void AnArmedShipTravelsWithoutStrippingForAnEscort()
    {
        Assert.False(AutonomousTestWorker.EscortWorthStripping(502)); // 03's fresh spare, 2026-11-29 19:43
        Assert.True(AutonomousTestWorker.EscortWorthStripping(0));
        Assert.True(AutonomousTestWorker.EscortWorthStripping(null));
    }

    [Fact]
    public void AScannerlessShipTakesAnUnexploredHopAfterRepeatedRefusals()
    {
        (int Sector, int Refusals) block = default;
        for (int refusal = 1; refusal < AutonomousTestWorker.ScannerlessRefusalsBeforeHop; refusal++)
        {
            Assert.False(AutonomousTestWorker.ScannerlessBlockGivesWay(ref block, 20290));
        }
        Assert.True(AutonomousTestWorker.ScannerlessBlockGivesWay(ref block, 20290));
        Assert.False(AutonomousTestWorker.ScannerlessBlockGivesWay(ref block, 20290)); // counting starts over
        Assert.False(AutonomousTestWorker.ScannerlessBlockGivesWay(ref block, 3200));
    }

    [Fact]
    public void AMemberRebornInAShuttleTradesItInAndRefillsItsBank()
    {
        Assert.True(AutonomousTestWorker.TradesInForOrder("Bofors Sydney Shuttle"));
        Assert.True(AutonomousTestWorker.TradesInForOrder("Markham Space Tech *** Escape Pod ***")); // traded in at StarDock
        Assert.False(AutonomousTestWorker.TradesInForOrder("Talos Nova StarShip")); // a real hull is kept as a corp ship
        Assert.False(AutonomousTestWorker.TradesInForOrder(null));
        // Savings spent on the new ship: a trip to StarDock once there is enough to refill the 500,000 account.
        Assert.True(AutonomousTestWorker.BankRefillDue(0, 900_000, 500_000));
        Assert.False(AutonomousTestWorker.BankRefillDue(0, 600_000, 500_000)); // not enough yet
        Assert.False(AutonomousTestWorker.BankRefillDue(500_000, 3_000_000, 500_000)); // already full
        Assert.False(AutonomousTestWorker.BankRefillDue(null, 3_000_000, 500_000)); // balance unknown
    }

    [Fact]
    public void AFreshSwapWaitsForTheSnapshotToShowTheNewShip()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        GameSnapshot lagging = new(3356, 300_000, 0, new Ship("XenonVark", string.Empty, "Sverdlov Sydney Shuttle", 0, 10, now), now);
        (string, DateTimeOffset) swap = ("MC Spare 4", now.AddSeconds(-10));
        Assert.True(AutonomousTestWorker.SwapSnapshotLagging(lagging, swap, now));
        Assert.False(AutonomousTestWorker.SwapSnapshotLagging(lagging with { Ship = lagging.Ship! with { Name = "MC Spare 4" } }, swap, now));
        Assert.False(AutonomousTestWorker.SwapSnapshotLagging(lagging, swap, now.AddMinutes(3))); // never longer than two minutes
        Assert.False(AutonomousTestWorker.SwapSnapshotLagging(lagging, null, now));
    }

    [Fact]
    public void AWorldTradingEarnerStopsToSendProfitsHomeWhenASpareIsReady()
    {
        Assert.True(AutonomousTestWorker.WorldTradeSendsProfitsHome(9_284_027, AutonomousTestWorker.RoleEarner, spareReadyAtHome: true));
        Assert.False(AutonomousTestWorker.WorldTradeSendsProfitsHome(9_284_027, AutonomousTestWorker.RoleEarner, spareReadyAtHome: false));
        Assert.False(AutonomousTestWorker.WorldTradeSendsProfitsHome(2_000_000, AutonomousTestWorker.RoleEarner, spareReadyAtHome: true));
        Assert.False(AutonomousTestWorker.WorldTradeSendsProfitsHome(9_284_027, AutonomousTestWorker.RoleOps, spareReadyAtHome: true));
    }

    [Fact]
    public void ADockedAlienLiftingOffOrOutgunningHalfOurFleetIsLeft()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ObservedGameText[] lines = [new(now.AddSeconds(-5), "a Klingon ship lifts off from Drea-Orth Alpha.")];
        Assert.True(AutonomousTestWorker.AlienLiftedOffSince(lines, now.AddSeconds(-30), now));
        Assert.False(AutonomousTestWorker.AlienLiftedOffSince(lines, now.AddSeconds(-1), now)); // already redisplayed
        Assert.False(AutonomousTestWorker.AlienLiftedOffSince([new(now, "VORTEXCLIMB lifts off from Terra.")], now.AddSeconds(-30), now));
        // The Soyuz beside Tan'lok's Vor'Cha (2026-11-30 00:14): not a hunt at 1.3x, more than half our fleet.
        Assert.True(AutonomousTestWorker.ShouldLeaveBeforeItFires(125_167, 93_320, huntable: false));
        Assert.False(AutonomousTestWorker.ShouldLeaveBeforeItFires(125_167, 93_320, huntable: true));
        // Corp-a's pilot, 2026-12-26 20:45: 51,393 fighters destroyed 127,322 of its 130,000 while it stood by.
        Assert.True(AutonomousTestWorker.ShouldLeaveBeforeItFires(130_000, 51_393, huntable: false));
        Assert.False(AutonomousTestWorker.ShouldLeaveBeforeItFires(130_000, 51_393, huntable: false, guarded: true));
        Assert.False(AutonomousTestWorker.ShouldLeaveBeforeItFires(130_000, 20_000, huntable: false));
    }

    [Fact]
    public void TheCeoHuntsOnlySmallUndiscoveredPrey()
    {
        // The CEO's Nova with 75,000 fighters.
        Assert.True(AutonomousTestWorker.CeoHuntsSmallPrey(5_000, 75_000, 1.1, undiscoveredHull: true));
        Assert.False(AutonomousTestWorker.CeoHuntsSmallPrey(5_000, 75_000, 1.1, undiscoveredHull: false)); // stats already known
        Assert.False(AutonomousTestWorker.CeoHuntsSmallPrey(14_094, 75_000, 2.19, undiscoveredHull: true)); // the 2026-11-28 Defiant Escort
        Assert.False(AutonomousTestWorker.CeoHuntsSmallPrey(0, 75_000, 1.1, undiscoveredHull: true)); // strength unknown
    }

    [Fact]
    public void AHandOffStopsWhenTheCeoOrdersTheOldShipBack()
    {
        Assert.True(AutonomousTestWorker.HandOffOrderReversed("Boarded", "Colonial HoloShip", "Galaxy StarShip", "Galaxy StarShip"));
        Assert.False(AutonomousTestWorker.HandOffOrderReversed("Boarded", "Colonial HoloShip", "Galaxy StarShip", "Colonial HoloShip"));
        Assert.False(AutonomousTestWorker.HandOffOrderReversed("Done", "Colonial HoloShip", "Galaxy StarShip", "Galaxy StarShip"));
    }

    [Fact]
    public void TenMinutesWithoutARouteRelaxesTheAvoidList()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.NoRouteRelaxes(now.AddMinutes(-90), now)); // the Soyuz in 2072
        Assert.False(AutonomousTestWorker.NoRouteRelaxes(now.AddMinutes(-3), now));
    }

    [Fact]
    public void AnIdleTradeSpareDonatesItsFightersOnlyOnceNoEarnerNeedsSwaps()
    {
        (string, int, int, string, int)[] yard = [("MC Lander 2", 20_784, 0, "Enterprise StarShip", 54_997)];
        Assert.Null(AutonomousTestWorker.ParkedFighterDonor(yard, 20_784)); // kept armed for a swap
        Assert.Equal("MC Lander 2", AutonomousTestWorker.ParkedFighterDonor(yard, 20_784, sparesIdle: true)?.Name); // 2026-12-01
        Assert.True(AutonomousTestWorker.TraderWantsSpareFighters(16_389, 75_000)); // 04's Nova at 07:58
        Assert.False(AutonomousTestWorker.TraderWantsSpareFighters(55_000, 75_000));
    }

    [Fact]
    public void AnOrderedHullParkedElsewhereIsReachedInPersonWhenFightersAreAboard()
    {
        Assert.True(AutonomousTestWorker.HandOffCarriesFighters(parkedElsewhere: true, carriedFighters: 54_997)); // 04, 07:01
        Assert.False(AutonomousTestWorker.HandOffCarriesFighters(parkedElsewhere: true, carriedFighters: 300)); // a pod beams
        Assert.False(AutonomousTestWorker.HandOffCarriesFighters(parkedElsewhere: false, carriedFighters: 54_997)); // same sector
    }

    [Fact]
    public void AMemberHoldingOnDutyHoldsAtHome()
    {
        Assert.True(AutonomousTestWorker.DutyHoldGoesHome(23_005, 20_784, movementEnabled: true, travelling: false)); // Galaxy at StarDock
        Assert.False(AutonomousTestWorker.DutyHoldGoesHome(20_784, 20_784, movementEnabled: true, travelling: false)); // home
        Assert.False(AutonomousTestWorker.DutyHoldGoesHome(23_005, 20_784, movementEnabled: true, travelling: true));
    }

    [Fact]
    public void ACommandPromptLeftForMinutesGetsALivenessKick()
    {
        Assert.True(AutonomousTestWorker.NeedsLivenessKick(TimeSpan.FromMinutes(8), TimeSpan.MaxValue)); // the Soyuz, 08:16-08:24
        Assert.False(AutonomousTestWorker.NeedsLivenessKick(TimeSpan.FromSeconds(40), TimeSpan.MaxValue)); // a busy cycle
        Assert.False(AutonomousTestWorker.NeedsLivenessKick(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30))); // just kicked
        Assert.False(AutonomousTestWorker.NeedsLivenessKick(TimeSpan.MaxValue, TimeSpan.MaxValue)); // no prompt time known
    }

    [Fact]
    public void FighterReportsDoNotRestartAStalledPromptsClock()
    {
        DateTimeOffset since = DateTimeOffset.Parse("2026-12-01T07:02:36Z");
        (DateTimeOffset, string)[] reportsOnly =
        [
            (since.AddSeconds(30), "Computer command [TL=00:00:00]:[23035] (?=Help)? "),
            (since.AddSeconds(30), "Deployed Fighters Report Sector 28969: Dominion Koret'klan's Cargo Vessel entered sector."),
            (since.AddSeconds(31), "Dominion Koret'klan destroyed 1 of your fighters in sector 28969"),
        ];
        Assert.True(AutonomousTestWorker.OnlyBroadcastsSince(reportsOnly, since)); // 03, 07:03: still stalled
        (DateTimeOffset, string)[] scriptActed = [.. reportsOnly, (since.AddSeconds(40), "Commerce report for Opaka II: 12:03:14 AM")];
        Assert.False(AutonomousTestWorker.OnlyBroadcastsSince(scriptActed, since)); // World Trade did something: restart
        (DateTimeOffset, string)[] tollsOnly =
        [
            (since.AddSeconds(30), "VorixEonVark paid the toll of 5 credits to your fighters in sector 23260"),
            (since.AddSeconds(30), "Computer command [TL=00:00:00]:[14751] (?=Help)? "),
            (since.AddSeconds(31), "Received from Deployed Fighters at 09:38:42 AM S.D. 12/23/54:"),
            (since.AddSeconds(31), "> Report Sector 20750: XenonVark's Nebula StarShip entered sector."),
        ];
        Assert.True(AutonomousTestWorker.OnlyBroadcastsSince(tollsOnly, since)); // corp-b 03, 2026-12-23 19:38: still stalled
    }

    [Theory]
    [InlineData(null, false)]       // solo play keeps its Pilot
    [InlineData("earner", false)]   // earners keep theirs
    [InlineData("ops", true)]       // the CEO's routines run its work
    [InlineData("colonizer", true)]
    [InlineData("defender", true)]
    [InlineData("capturer", true)]
    public void OnlyRoutineDrivenCorpRolesHoldWithoutAskingThePilot(string? role, bool holds) =>
        Assert.Equal(holds, AutonomousTestWorker.PilotIdleForCorpRole(role));

    [Fact]
    public void StrikeShipsKeepTheirHoldsForFuel()
    {
        Assert.False(AutonomousTestWorker.PortTradesAllowed("capturer", fliesSoyuz: true, strikeDefender: false)); // 05, 05:27
        Assert.False(AutonomousTestWorker.PortTradesAllowed("colonizer", fliesSoyuz: false, strikeDefender: true)); // the Galaxy
        Assert.True(AutonomousTestWorker.PortTradesAllowed("colonizer", fliesSoyuz: false, strikeDefender: false));
        Assert.True(AutonomousTestWorker.PortTradesAllowed("earner", fliesSoyuz: false, strikeDefender: false));
    }

    [Fact]
    public void AnUnshieldedShipReArmsBeforeFetchingStrikeFuel()
    {
        Assert.True(AutonomousTestWorker.ReArmsBeforeStrikeFuel(0, 5_219_388)); // the Soyuz at StarDock, 05:19
        Assert.False(AutonomousTestWorker.ReArmsBeforeStrikeFuel(8_000, 5_219_388)); // shielded: fetch the fuel
        Assert.False(AutonomousTestWorker.ReArmsBeforeStrikeFuel(0, 10_000)); // nothing to re-arm with
    }

    [Fact]
    public void AnEarnerWithATransWarpHullFliesItsProfitsHomeItself()
    {
        Assert.False(AutonomousTestWorker.SpareSwapApplies(spareReady: true, hullTransWarps: true)); // 03 Enterprise, 17:08
        Assert.True(AutonomousTestWorker.SpareSwapApplies(spareReady: true, hullTransWarps: false)); // a HoloShip swaps
        Assert.False(AutonomousTestWorker.SpareSwapApplies(spareReady: false, hullTransWarps: false));
    }

    [Fact]
    public void AReplayedFuelFailureDoesNotPauseStrikesAgain()
    {
        DateTimeOffset posted = DateTimeOffset.Parse("2026-11-30T14:13:55Z");
        DateTimeOffset ends = AutonomousTestWorker.StrikeFuelPauseEnds(default, posted);
        Assert.Equal(posted.AddMinutes(15), ends);
        Assert.True(ends < DateTimeOffset.Parse("2026-11-30T16:31:18Z")); // replayed at the 16:31 restart: no pause
        Assert.Equal(ends, AutonomousTestWorker.StrikeFuelPauseEnds(ends, posted.AddMinutes(-60))); // an older post never shortens it
    }

    [Fact]
    public void AFullBankAccountTeachesItsMaximum()
    {
        Assert.Equal(500_000, AutonomousTestWorker.LearnedBankMaximum(null, 0, 500_000)); // 03 at 16:34
        Assert.Null(AutonomousTestWorker.LearnedBankMaximum(null, 250_000, 500_000)); // it took the money
        Assert.Equal(900_000, AutonomousTestWorker.LearnedBankMaximum(900_000, 0, null)); // balance unread
    }

    [Theory]
    [InlineData(4225, 7963, true)] // colonists on their way to 4225, 2026-12-26 19:13
    [InlineData(7963, 7963, false)]
    [InlineData(null, 7963, false)]
    public void AShipUnderWayElsewhereIsNotInADeadEnd(int? travellingTo, int target, bool elsewhere) =>
        Assert.Equal(elsewhere, AutonomousTestWorker.OnAnotherTrip(travellingTo, target));

    [Theory]
    [InlineData(1_024, 2_337, 1_024)] // the shot corp-a's pilot did not take, 2026-12-26 20:46
    [InlineData(4_096, 1_313, 813)]
    [InlineData(4_096, 500, 0)]
    public void AShipWithNoFightersLeftIsWornDownWithAllButAFew(int planned, int ours, int send) =>
        Assert.Equal(send, AutonomousTestWorker.EmptyShipWave(planned, ours));

    [Theory]
    [InlineData(130_000, 2_678, true)] // corp-a's pilot, 2026-12-26 20:46
    [InlineData(2_678, 2_678, false)] // the errand has looked at it since
    [InlineData(12_719, 2_934, false)]
    [InlineData(130_000, 100_000, false)] // can still hunt
    public void ALostFightMakesTheTreasuryErrandDue(int atErrand, int now, bool due) =>
        Assert.Equal(due, AutonomousTestWorker.ErrandWakesOnLoss(atErrand, now));

    [Fact]
    public void AProbeRefusedAtABusyPromptIsTriedAgainInSeconds()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan busy = AutonomousTestWorker.ProbeRetryDelay(new InvalidOperationException("An ether probe launch requires a verified Command prompt."));
        Assert.True(busy <= TimeSpan.FromSeconds(10));
        Assert.True(AutonomousTestWorker.ProbeRetriesSoon(12, now + busy, now));
        Assert.False(AutonomousTestWorker.ProbeRetriesSoon(0, now + busy, now));
        Assert.False(AutonomousTestWorker.ProbeRetriesSoon(12, now + AutonomousTestWorker.ProbeRetryDelay(new TimeoutException()), now));
        Assert.False(AutonomousTestWorker.ProbeRetriesSoon(12, DateTimeOffset.MinValue, now));
    }

    [Fact]
    public void StrikeFuelIsBoughtWhereThereIsSome()
    {
        // Corp-b's capture pilot, 2026-12-26 20:48: port 11456 (SBB) had 2 Fuel Ore left.
        AutonomousNearbyPort drained = new(11456, 3, 2, 2);
        AutonomousNearbyPort stocked = new(8173, 5, 6, 1300);
        AutonomousNearbyPort unseen = new(4400, 4, 4);
        AutonomousNearbyPort buyer = new(16026, 2, 1, 1790); // BSB: buys Fuel Ore
        AutonomousNearbyPort[] all = [drained, stocked, unseen, buyer];
        Assert.Equal(8173, AutonomousTestWorker.StrikeFuelSeller(all, 110, _ => false)?.Sector);
        Assert.Equal(4400, AutonomousTestWorker.StrikeFuelSeller(all, 110, sector => sector == 8173)?.Sector);
        Assert.Equal(11456, AutonomousTestWorker.StrikeFuelSeller([drained, buyer], 110, _ => false)?.Sector);
        Assert.Null(AutonomousTestWorker.StrikeFuelSeller([new(10779, 0, 1), buyer], 110, _ => false));
    }

    [Theory]
    [InlineData(15_943, 57_728, true)] // corp-a's defender, 2026-12-26 20:38
    [InlineData(57_728, 57_700, false)]
    [InlineData(130_000, 32_000, true)]
    [InlineData(null, 500, true)]
    [InlineData(57_728, null, false)]
    public void TheCorpIsToldWhenTheFightersAboardChangeALot(int? reported, int? now, bool tell) =>
        Assert.Equal(tell, AutonomousTestWorker.FightersChanged(reported, now));

    [Fact]
    public void AHandOffWaitingForItsRetryLetsWorldTradeRun()
    {
        var now = new DateTimeOffset(2026, 12, 26, 20, 25, 0, TimeSpan.Zero);
        Assert.False(AutonomousTestWorker.HandOffStopsTrade("TakeFighters", now.AddMinutes(10), now));
        Assert.True(AutonomousTestWorker.HandOffStopsTrade("TakeFighters", now.AddMinutes(-1), now));
        Assert.False(AutonomousTestWorker.HandOffStopsTrade("Done", DateTimeOffset.MinValue, now));
        Assert.False(AutonomousTestWorker.HandOffStopsTrade("None", DateTimeOffset.MinValue, now));
    }

    [Fact]
    public void AClosedDestinationIsNotADeadEnd()
    {
        var now = new DateTimeOffset(2026, 12, 26, 19, 46, 0, TimeSpan.Zero);
        // Port 7963, closed because a rival's fighter was recorded there: no step out of the sector.
        Assert.False(AutonomousTestWorker.StoppedForWantOfARoute("next hop 7963 has recorded hostile fighters or mines"));
        Assert.True(AutonomousTestWorker.ClosedForAnotherReason(now.AddMinutes(9), forWantOfARoute: false, now));
        // Terra, closed for want of a route: the step stays open, and a plot opens Terra again.
        Assert.True(AutonomousTestWorker.StoppedForWantOfARoute("no known route remains from sector 12960"));
        Assert.False(AutonomousTestWorker.ClosedForAnotherReason(now.AddMinutes(9), forWantOfARoute: true, now));
        Assert.False(AutonomousTestWorker.ClosedForAnotherReason(now.AddMinutes(-1), forWantOfARoute: false, now));
        Assert.False(AutonomousTestWorker.ClosedForAnotherReason(null, forWantOfARoute: false, now));
    }

    [Theory]
    [InlineData(true, 13_117, true)] // corp-a's defender at Sol, 2026-12-26 19:39:57
    [InlineData(true, 200, false)]
    [InlineData(false, 13_117, false)]
    public void MoneyDrawnForAnOrderedHullBuysNoFighters(bool orderPending, int fighters, bool kept) =>
        Assert.Equal(kept, AutonomousTestWorker.HullMoneyKept(orderPending, fighters));

    [Fact]
    public void ADeadEndsOnlyExitStaysOpenForItsWindow()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.DeadEndExitAllowed(29_592, now.AddMinutes(5), 29_592, now)); // 2072's only exit
        Assert.False(AutonomousTestWorker.DeadEndExitAllowed(29_592, now.AddMinutes(5), 14_743, now)); // any other hop
        Assert.False(AutonomousTestWorker.DeadEndExitAllowed(29_592, now.AddMinutes(-1), 29_592, now)); // window over
    }

    [Fact]
    public void TheHunterSpendsWhatItCarriesBeforeDrawingMore()
    {
        Assert.False(AutonomousTestWorker.HunterNeedsTreasuryFunds(1_533_835)); // the Soyuz at 14:14, still carrying a draw
        Assert.True(AutonomousTestWorker.HunterNeedsTreasuryFunds(147_878)); // spent down: fetch more
    }

    [Fact]
    public void AnEarnerCarryingWellPastItsLineBanksBeforeTheCooldownEnds()
    {
        Assert.True(AutonomousTestWorker.TreasuryDepositDue(5_960_804, 3_000_000, cooldownOver: false)); // 03 at 10:50
        Assert.False(AutonomousTestWorker.TreasuryDepositDue(4_000_000, 3_000_000, cooldownOver: false));
        Assert.True(AutonomousTestWorker.TreasuryDepositDue(4_000_000, 3_000_000, cooldownOver: true));
        Assert.False(AutonomousTestWorker.TreasuryDepositDue(2_000_000, 3_000_000, cooldownOver: true));
    }

    [Fact]
    public void OnlyScannedWeakCapturedHullsNobodyFliesAreSurplus()
    {
        ShipSpec[] specs =
        [
            new("Cargo Vessel", 0, 200, 8_000, 500, 3, false, 0.8, 0, 1.0, ShipSpec.CapturedSource),
            new("Merced Fighter", 0, 58, 0, 100, 2, false, 1.0, 0, 1.0, ShipSpec.CapturedSource),
            new("Cardassian Keldon", 0, 70, 105_948, 2_000, 9, true, 3.2, 0, 3.2, ShipSpec.CapturedSource),
            new("Colonial HoloShip", 200_000, 100, 4_000, 400, 2, false, 1.0, 0, 1.0, ShipSpec.CatalogSource),
        ];
        var scanned = new HashSet<string>(["Cargo Vessel", "Merced Fighter", "Cardassian Keldon", "Colonial HoloShip"],
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["Cargo Vessel", "Merced Fighter"], AutonomousTestWorker.SurplusHullTypes(specs, scanned, ["Galaxy StarShip"]));
        // Flown or ordered: kept. Not scanned this session (an estimate): kept.
        Assert.Equal(["Cargo Vessel"], AutonomousTestWorker.SurplusHullTypes(specs, scanned, ["Merced Fighter", ""]));
        Assert.Empty(AutonomousTestWorker.SurplusHullTypes(specs, new HashSet<string>(), []));
    }

    [Fact]
    public void ACapturedHullIsInventoriedAndUsed()
    {
        var nova = new ShipSpec("Nova StarShip", 1_326_000, 180, 75_000, 6_000, 4, true, 2.6, 32_768, 1.8);
        var nebula = new ShipSpec("Nebula StarShip", 1_000_000, 200, 25_000, 8_000, 3, false, 1.5, 0);
        // 2026-12-02 01:04: Gold Hammer, a captured D'Kora Marauder, parked at home with no spec yet.
        var parked = ("Gold Hammer", 20784, 0, "D'Kora Marauder", 2_086);
        Assert.True(AutonomousTestWorker.NeedsInventory(parked, 20784, [nova, nebula]));
        Assert.False(AutonomousTestWorker.NeedsInventory(("Kvertoo", 20784, 0, "Soyuz Destroyer", 15_000), 20784, [nova]));

        ShipSpec marauder = AutonomousTestWorker.CapturedSpec("D'Kora Marauder", 250, 2_086, 0, 90_000, true, 3, 3.067);
        Assert.Equal(90_000, marauder.MaxFighters);
        Assert.Equal(ShipSpec.CapturedSource, marauder.Source);
        Assert.False(AutonomousTestWorker.NeedsInventory(parked, 20784, [nova, nebula, marauder]));
        // An estimated captured spec is read again from the computer scan once a session, then left alone.
        Assert.True(AutonomousTestWorker.NeedsInventory(parked, 20784, [nova, nebula, marauder], new HashSet<string>()));
        Assert.False(AutonomousTestWorker.NeedsInventory(parked, 20784, [nova, nebula, marauder],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "D'Kora Marauder" }));
        Assert.False(AutonomousTestWorker.NeedsInventory(("MC Nova 04", 20784, 0, "Nova StarShip", 0), 20784, [nova, nebula],
            new HashSet<string>())); // catalog hulls are never re-read

        // Parked and owned: a free trade hull for any experience; not owned: never ordered.
        Assert.Same(marauder, CorpFleetPlanner.BestTradeHull(0, [nova, nebula, marauder], ownedParked: ["D'Kora Marauder"]));
        Assert.NotSame(marauder, CorpFleetPlanner.BestTradeHull(0, [nova, nebula, marauder]));
        Assert.Same(marauder, CorpFleetPlanner.BestWarship(0, [nova, nebula, marauder], 0, ownedParked: ["D'Kora Marauder"]));
    }

    [Fact]
    public void AFighterReportFloodIsToldFromOrdinaryTraffic()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow.AddSeconds(-60);
        ObservedGameText Line(int second, string text) => new(start.AddSeconds(second), text);
        // Corp-b's CEO, 2026-12-22 07:40: toll and arrival reports several a second, the Command prompt between them.
        var flood = Enumerable.Range(0, 20).SelectMany(i => new[]
        {
            Line(i * 2, $"Deployed Fighters Report Sector {7000 + i}: VorixEonVark's Nova StarShip entered sector."),
            Line(i * 2 + 1, $"VorixEonVark paid the toll of 5 credits to your fighters in sector {7000 + i}")
        }).TakeLast(32).ToArray();
        Assert.True(AutonomousTestWorker.IsMessageFlood(flood));

        // A handful of reports among a sector display is not a flood.
        ObservedGameText[] quiet =
        [
            Line(0, "Sector  : 22872 in uncharted space."),
            Line(1, "Deployed Fighters Report Sector 7759: XenonVark's Nova StarShip entered sector."),
            Line(2, "Warps to Sector(s) :  8585 - 12013"),
            Line(3, "XenonVark paid the toll of 5 credits to your fighters in sector 12901")
        ];
        Assert.False(AutonomousTestWorker.IsMessageFlood(quiet));

        // Sixteen reports spread over five minutes are not a flood either.
        var slow = Enumerable.Range(0, 16)
            .Select(i => new ObservedGameText(start.AddSeconds(i * 20), $"XenonVark paid the toll of 5 credits to your fighters in sector {i}"))
            .ToArray();
        Assert.False(AutonomousTestWorker.IsMessageFlood(slow));
    }

    [Fact]
    public void AShieldlessHullIsNotWorn()
    {
        Assert.False(AutonomousTestWorker.WornShip(32_000, 0, 0)); // Gold Hammer: the Marauder carries no shields
        Assert.True(AutonomousTestWorker.WornShip(32_000, 50, 8_000)); // a Nebula down to 50 shields
        Assert.True(AutonomousTestWorker.WornShip(40, 0, 0)); // no fighters is worn whatever the hull
        Assert.True(AutonomousTestWorker.WornShip(5_000, 100, null)); // hull unknown: as before
    }

    [Fact]
    public void ACapturedHullOrderIsBoardedNeverBought()
    {
        var marauder = new ShipSpec("D'Kora Marauder", 0, 235, 89_999, 0, 3, false, 1.0, 0, 1.0, ShipSpec.CapturedSource);
        var nebula = new ShipSpec("Nebula StarShip", 1_000_000, 200, 25_000, 8_000, 3, false, 1.5, 0);
        Assert.True(AutonomousTestWorker.CapturedOrder("D'Kora Marauder", [marauder, nebula]));
        Assert.False(AutonomousTestWorker.CapturedOrder("Nebula StarShip", [marauder, nebula]));
    }

    [Fact]
    public void OneParkedCapturedHullGoesToOnePilot()
    {
        var specs = new List<ShipSpec>();
        for (int i = 0; i < 18; i++)
        {
            specs.Add(new ShipSpec($"Hull {i}", 100_000 + i, 50 + i, 1_000, 100, 4, false, 1.0, 0));
        }
        specs.Add(new ShipSpec("D'Kora Marauder", 0, 400, 90_000, 0, 3, false, 3.0, 0, 3.0, ShipSpec.CapturedSource));
        FleetMember[] members = [new("ceo", "Hull 1", 1_000), new("e1", "Hull 2", 1_000), new("e2", "Hull 3", 1_000)];
        var plan = CorpFleetPlanner.PlanCorpFleet("ceo", members, specs, false, null, 1_000_000, ["D'Kora Marauder"]);
        Assert.Equal(1, plan.Values.Count(order => order.Ship == "D'Kora Marauder"));
    }

    [Fact]
    public void AnOwnersPersonalShuttlesAreFoundInTheSectorDisplay()
    {
        // The home sector display, 2026-12-02 04:35.
        string[] display =
        [
            "Ships   : MC Lander 2 [Owned by] Meridian Collective [1], w/ 0 ftrs,",
            "(4 Dragons Ltd Enterprise StarShip)",
            "XenonVark [Owned by] XenonVark, w/ 0 ftrs,",
            "(AldenShrike Sydney Shuttle)",
            "MC Sydney 03 [Owned by] TRADERX, w/ 250 ftrs,",
            "(Bofors Sydney Shuttle)",
            "MC Sydney 03 [Owned by] TRADERX, w/ 250 ftrs,",
            "(Mainstay Ltd Sydney Shuttle)",
            "MC Nebula 04 [Owned by] Meridian Collective [1], w/ 0 ftrs,",
            "(Dzerhinsky Nebula StarShip)",
        ];
        var mine = AutonomousTestWorker.PersonalShuttlesHere(display, "TRADERX");
        Assert.Equal(2, mine.Count);
        Assert.Equal("MC Sydney 03", mine[0].Name);
        Assert.Single(AutonomousTestWorker.PersonalShuttlesHere(display, "XenonVark"));
        Assert.Empty(AutonomousTestWorker.PersonalShuttlesHere(display, "Meridian Collective")); // corp ships are the CEO's
    }

    [Fact]
    public void ACapturedHullTakesATransWarpDrive()
    {
        var marauder = new ShipSpec("D'Kora Marauder", 0, 235, 89_999, 0, 3, false, 1.0, 0, 1.0, ShipSpec.CapturedSource);
        Assert.True(AutonomousTestWorker.CapturedHullTakesDrive(marauder)); // Gold Hammer, 2026-12-02
        Assert.False(AutonomousTestWorker.CapturedHullTakesDrive(marauder with { TransWarp = true })); // already fitted
        Assert.False(AutonomousTestWorker.CapturedHullTakesDrive(new ShipSpec("Nebula StarShip", 1_770_000, 200, 100_000, 8_000, 5, true, 2.9, 0)));
    }

    [Fact]
    public void APersonalShuttleIsPickedByItsTransporterNumber()
    {
        string[] scan =
        [
            "    3 20784 MC Cargo 01     Corp       8T     500    0  Cargo Vessel",
            "   21 20784 MC Sydney 03    Corp      250     500    0  Sydney Shuttle", // already made corporate
            "   22 20784 MC Sydney 03              250     500    0  Sydney Shuttle",
            "   10  3356 XenonVark                 248       0   16  Sydney Shuttle",
        ];
        Assert.Equal("22", AutonomousTestWorker.PersonalRowNumber(scan, 20784, "MC Sydney 03"));
        Assert.Null(AutonomousTestWorker.PersonalRowNumber(scan, 20784, "XenonVark")); // not at home
        Assert.Null(AutonomousTestWorker.PersonalRowNumber(scan, 20784, "MC Cargo 01")); // a corp ship
    }

    [Fact]
    public void TheDefenderNeedsAFreshScanBeforeCallingOffAStrike()
    {
        DateTimeOffset arrived = DateTimeOffset.Parse("2026-12-02T05:09:08Z");
        DateTimeOffset now = arrived.AddSeconds(11);
        Assert.True(AutonomousTestWorker.StrikeArrivalUnconfirmed(18543, arrived.AddSeconds(-20), 24732, arrived, now)); // stale scan
        Assert.False(AutonomousTestWorker.StrikeArrivalUnconfirmed(24732, arrived.AddSeconds(2), 24732, arrived, now)); // fresh, empty
        Assert.False(AutonomousTestWorker.StrikeArrivalUnconfirmed(18543, arrived, 24732, arrived, arrived.AddSeconds(31))); // gave up
    }

    [Fact]
    public void TheCapturePilotMovesIntoTheStrongerSoyuz()
    {
        var parked = new[]
        {
            ("Meridian Interd", 4477, 2, "Soyuz Destroyer", 103_000),
            ("MC Lander 2", 20784, 0, "Enterprise StarShip", 0),
        };
        Assert.Equal(4477, AutonomousTestWorker.StrongerParkedSoyuz(parked, 29_646, 20)?.Sector); // 04:42
        Assert.Null(AutonomousTestWorker.StrongerParkedSoyuz(parked, 90_000, 20)); // ours is about as strong
        Assert.Null(AutonomousTestWorker.StrongerParkedSoyuz(parked, 29_646, 1)); // out of transporter range
    }

    [Fact]
    public void ASpareSoyuzGivesItsFightersToTheFlownOne()
    {
        var parked = new[] { ("MC Soyuz R1", 20784, 0, "Soyuz Destroyer", 29_000) };
        Assert.Null(AutonomousTestWorker.ParkedFighterDonor(parked, 20784)); // the corp's only Soyuz is never stripped
        Assert.Equal("MC Soyuz R1", AutonomousTestWorker.ParkedFighterDonor(parked, 20784, flyingSoyuz: true)?.Name);
    }

    [Fact]
    public void ASoloSizedStrikeTargetIsHuntedNotAbandoned()
    {
        // 01:15: Fenpor's Dreadnaught, 27,245 fighters, beside the Soyuz's 57,256: no two-ship plan, but a solo hunt.
        Assert.Null(CorpStrike.Plan(27_245, 57_256, 120_000, (1.2, true), 2_000));
        Assert.True(AutonomousTestWorker.HuntOddsAcceptable(57_256, 27_245, (1.2, true)));
        Assert.False(AutonomousTestWorker.HuntOddsAcceptable(57_256, 90_000, (1.2, true))); // a big one stays a call-off
    }

    [Fact]
    public void AKilledStrikeTargetEndsTheStrike()
    {
        Assert.True(AutonomousTestWorker.StrikeTargetFinished("the enemy ship was destroyed", "Pirate Gul'Traqul", "Infamous Pirate Gul'Traqul"));
        Assert.True(AutonomousTestWorker.StrikeTargetFinished("the ship was captured: ...", "Pirate Gul'Traqul", "Gul'Traqul"));
        Assert.False(AutonomousTestWorker.StrikeTargetFinished("the enemy warped out", "Pirate Gul'Traqul", "Gul'Traqul"));
        Assert.False(AutonomousTestWorker.StrikeTargetFinished("the enemy ship was destroyed", "Pirate Gul'Traqul", "Executive Merchant Lareb"));
    }

    [Fact]
    public void TheErrandReturnsToTheSoyuzItLeft()
    {
        string[] scan =
        [
            "    2 20784 MC Lander 2     Corp        0      3T    0  Enterprise StarShip",
            "    5  4477 Meridian Interd Corp      90T      8T    2  Soyuz Destroyer",
            "    9 20784 Meridian Interd Corp      15T      8T    0  Soyuz Destroyer",
        ];
        Assert.Equal("5", AutonomousTestWorker.SoyuzRowNumberIn(scan, 4477));
        Assert.Equal("9", AutonomousTestWorker.SoyuzRowNumberIn(scan, 20784));
        Assert.Null(AutonomousTestWorker.SoyuzRowNumberIn(scan, 1));
    }

    [Theory]
    [InlineData("Bajoran Basso Kag", true)]
    [InlineData("Klingon Ru'los", true)]
    [InlineData("Species 8472 Bioship", true)]
    [InlineData("Vexalax", false)]
    [InlineData("STELLARNAV", false)]
    [InlineData("Borgia", false)]
    [InlineData("", false)]
    public void AFighterReportTellsAlienFromPlayer(string who, bool alien) => Assert.Equal(alien, AlienNames.IsAlien(who));

    [Fact]
    public void APlayerApproachingHomeIsNoQuarry()
    {
        // Corp-a, 2026-12-26 09:35: the CEO's own warning about a rival player was a hunt target for the capture pilot.
        string[] players = ["Vexalax"];
        Assert.True(AutonomousTestWorker.IsAboutPlayer("25248|Vexalax (Galaxy StarShip) approaching home, 6 hops", players));
        Assert.False(AutonomousTestWorker.IsAboutPlayer("25248|Klingon Ru'los (Vor'Cha Attack Cruiser) approaching home, 6 hops", players));
    }

    [Fact]
    public void AnUncommissionedPilotTakesAnotherParkedShipThatCanLand()
    {
        // Corp-b's home, 2026-12-26 09:57: the Enterprise answered "Access denied!" and nothing else was tried.
        string[] scan =
        [
            "Ship  Sect Name                  Fighters Shields Hops Type",
            "    5 22872 HS Intrepid 03  Corp        0      4T    0  Intrepid GunStar       ",
            "   14 22872 HS Nova R1      Corp        0      6T    0  Nova StarShip          ",
            "   15 22872 HS Spare 1      Corp       2T      2T    0  Enterprise StarShip    ",
            "   16  4225 HS Nova 02      Corp        0       0    1  Nova StarShip          ",
            "   18 22872 Halcyon Interdi Corp      92T      2T    0  Soyuz Destroyer        ",
            "   19 22872 Pod             Corp        0       0    0  Escape Pod             ",
        ];
        Assert.Equal(["#14", "#5"], AutonomousTestWorker.LandersParkedIn([.. scan, .. scan], 22872, []));
        Assert.Empty(AutonomousTestWorker.LandersParkedIn(scan, 1, []));
    }

    [Fact]
    public void AParkedSoyuzIsBoardedNotBoughtAgain()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.ParkedSoyuzKnown(now.AddSeconds(-5), now)); // 22:42: trip to it under way
        Assert.False(AutonomousTestWorker.ParkedSoyuzKnown(now.AddMinutes(-31), now));
        Assert.False(AutonomousTestWorker.ParkedSoyuzKnown(null, now)); // none parked: buy
    }

    [Fact]
    public void AFightsRemainingFightersBeatAStaleSnapshot()
    {
        DateTimeOffset at = DateTimeOffset.Parse("2026-12-01T21:48:50Z");
        var snapshot = new GameSnapshot(20849, 0, 0, new Ship("Meridian Interdictor", "", "Soyuz Destroyer", 20849, 44_349, at), at);
        ObservedGameText[] text =
        [
            new(at.AddSeconds(-30), "You lost 1,000 fighter(s), 50,000 remain."), // before the snapshot: ignored
            new(at.AddSeconds(19), "You lost 21,806 fighter(s), 22,543 remain."),
        ];
        Assert.Equal(22_543, AutonomousTestWorker.FightersNow(snapshot, text));
        Assert.Equal(44_349, AutonomousTestWorker.FightersNow(snapshot, [text[0]]));
        // Waves fired at us count too, before and after a "remain" line (corp-a 03, 2026-12-26 20:45).
        ObservedGameText wave = text[^1] with
        {
            Text = "Shipboard Computers Klingon Kro'dirak destroyed 3414 shield points and 1489 fighters.",
            ObservedAt = text[^1].ObservedAt.AddSeconds(1)
        };
        Assert.Equal(22_543 - 1_489, AutonomousTestWorker.FightersNow(snapshot, [.. text, wave]));
        Assert.Equal(44_349 - 1_489, AutonomousTestWorker.FightersNow(snapshot, [wave]));
        // 21:49:57: Sereb's 21,584 at the hull's 1.2 rate was not a fight for 22,543.
        Assert.False(AutonomousTestWorker.HuntOddsAcceptable(22_543, 21_584, (1.2, true)));
    }

    [Fact]
    public void PooledFightersAreTakenBackWhenBoardingIsRefused()
    {
        string[] refused = ["Choose which ship to beam to (Q=Quit) 12",
            "You are not commissioned by the Federation to captain this ship. Access denied!"];
        Assert.True(AutonomousTestWorker.HandOffFightersStranded(true, refused));
        Assert.False(AutonomousTestWorker.HandOffFightersStranded(true, ["Security code accepted, engaging transporter control."]));
        Assert.False(AutonomousTestWorker.HandOffFightersStranded(false, refused));
    }

    [Fact]
    public void ATooBigCallOffSizesTheNextGridStrike()
    {
        var sizing = AutonomousTestWorker.StrikeSizing(
            "learner-e109e0-05|Breen Pova Xiimuch has 89,998 fighters: not a two-ship strike for us", "Interdictor Warship");
        Assert.NotNull(sizing);
        Assert.Equal(89_998, sizing!.Value.Fighters);
        Assert.Equal(89_998, AutonomousTestWorker.GridTargetEstimate("Breen Pova Xiimuch", "Interdictor Warship",
            [(sizing.Value.Text, sizing.Value.Fighters, DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow));
        Assert.Null(AutonomousTestWorker.StrikeSizing("learner-e109e0-05|Romulen T'Ltak is no longer next to 4725", "Battle Cruiser"));
    }

    [Fact]
    public void AnOldCallOffDoesNotEndTheNextStrike()
    {
        DateTimeOffset second = DateTimeOffset.Parse("2026-12-01T21:38:42Z");
        Assert.False(AutonomousTestWorker.CancelEndsStrike(DateTimeOffset.Parse("2026-12-01T21:38:33Z"), second));
        Assert.True(AutonomousTestWorker.CancelEndsStrike(DateTimeOffset.Parse("2026-12-01T21:46:45Z"), second));
    }

    [Fact]
    public void AnUnreadShipTypeKeepsTheLastKnownHull()
    {
        Assert.Equal("Talos Nova StarShip", AutonomousTestWorker.RememberedShipType(null, "Talos Nova StarShip"));
        Assert.Equal("Escape Pod", AutonomousTestWorker.RememberedShipType("Escape Pod", "Talos Nova StarShip"));
        Assert.Null(AutonomousTestWorker.RememberedShipType(" ", null));
        // A known TransWarp hull with a spare ready banks from 3M (4.5M before the cooldown), not 6M.
        Assert.False(AutonomousTestWorker.SpareSwapApplies(spareReady: true, hullTransWarps: true));
        Assert.True(AutonomousTestWorker.TreasuryDepositDue(7_983_356, 3_000_000, cooldownOver: false));
    }

    [Fact]
    public void AWellArmedShipCrossesASmallRaceGuardButNotMinesOrRaceSpace()
    {
        Assert.True(AutonomousTestWorker.CrossesRaceGuard(new HostileTerritoryEvidence(28721, AvoidKind.RaceFighters, 1), 74_010));
        Assert.False(AutonomousTestWorker.CrossesRaceGuard(new HostileTerritoryEvidence(17468, AvoidKind.RaceFighters, 50_000), 74_010));
        Assert.False(AutonomousTestWorker.CrossesRaceGuard(new HostileTerritoryEvidence(17468, AvoidKind.Mines, 1), 74_010));
        Assert.False(AutonomousTestWorker.CrossesRaceGuard(new HostileTerritoryEvidence(24989, AvoidKind.RaceSpace, 0), 74_010));
        Assert.False(AutonomousTestWorker.CrossesRaceGuard(new HostileTerritoryEvidence(28721, AvoidKind.RaceFighters, 1), 500));
    }

    [Fact]
    public void AMovementPauseDoesNotBlockTheDestination()
    {
        Assert.False(AutonomousTestWorker.StopBlocksDestination("movement is disabled"));
        Assert.True(AutonomousTestWorker.StopBlocksDestination("next hop 22937 has recorded hostile fighters or mines"));
        Assert.False(AutonomousTestWorker.StopBlocksDestination("a fighter encounter interrupted the route"));
    }

    [Fact]
    public void TheDefenderGoesHomeAfterACalledOffStrike()
    {
        Assert.True(AutonomousTestWorker.DefenderGoesHome(6741, 6741, 20784)); // 20:19: left at the staging sector
        Assert.False(AutonomousTestWorker.DefenderGoesHome(1, 6741, 20784)); // already moved on (to Sol to re-arm)
        Assert.False(AutonomousTestWorker.DefenderGoesHome(20784, 20784, 20784)); // staged at home
        Assert.False(AutonomousTestWorker.DefenderGoesHome(6741, 6741, null)); // no home known
    }

    [Fact]
    public void AGridTargetIsSizedFromTheCorpsSightings()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var seen = new List<(string Text, int Fighters, DateTimeOffset At)>
        {
            ("Breen Pova Xiimuch (Breen Interdictor Warship, 89,998 fighters)", 89_998, now.AddMinutes(-20)),
            ("Breen Loho Faoguj (Breen Interdictor Warship, 76,181 fighters)", 76_181, now.AddMinutes(-40)),
            ("Klingon Pirate Bo'ket (Klingon K'Vort Bird of Prey, 74,990 fighters)", 74_990, now.AddHours(-5)), // too old
        };
        Assert.Equal(89_998, AutonomousTestWorker.GridTargetEstimate("Breen Xiimuch", "Interdictor Warship", seen, now)); // by name
        Assert.Equal(76_181, AutonomousTestWorker.GridTargetEstimate("Breen Daijuz", "Interdictor Warship", seen, now)); // smallest of the hull
        Assert.Null(AutonomousTestWorker.GridTargetEstimate("Klingon Bo'ket", "K'Vort Bird of Prey", seen, now));
        Assert.Null(AutonomousTestWorker.GridTargetEstimate("Ferengi Neezus", "Marauder", seen, now)); // never seen: fly and look

        // A call-off sized with the hull its strike post named rules out the next of that hull (observed 2026-12-02 09:09 and
        // 09:55: Lotak's 104,993-fighter Warbird, then Vannak's 105,965).
        (string Text, int Fighters)? lotak = AutonomousTestWorker.StrikeSizing(
            "learner-e109e0-05|Romulen Lotak has 104,993 fighters: not a two-ship strike for us", "D'deridex Warbird");
        Assert.NotNull(lotak);
        Assert.Equal(104_993, AutonomousTestWorker.GridTargetEstimate("Romulen Vannak", "D'deridex Warbird",
            [(lotak.Value.Text, lotak.Value.Fighters, now.AddMinutes(-46))], now));
    }

    [Fact]
    public void OnlyAKnownNonTransWarpHullStopsWorldTradeForASwap()
    {
        Assert.False(AutonomousTestWorker.SwapHull(null, hullCanTransWarp: false)); // 19:16: hull unread
        Assert.False(AutonomousTestWorker.SwapHull("Talos Nova StarShip", hullCanTransWarp: true));
        Assert.True(AutonomousTestWorker.SwapHull("Merchant Cruiser", hullCanTransWarp: false));
    }

    [Fact]
    public void AMisreadClassZeroPortIsRejected()
    {
        var known = new Dictionary<int, string> { [1] = "Sol", [22937] = "Rylos" };
        Assert.False(AutonomousTestWorker.ClassZeroPortPlausible(known, 22367, "Sol")); // posted 11-28
        Assert.False(AutonomousTestWorker.ClassZeroPortPlausible(known, 23035, "Sol")); // posted 11-29
        Assert.False(AutonomousTestWorker.ClassZeroPortPlausible(known, 5000, "Rylos"));
        Assert.True(AutonomousTestWorker.ClassZeroPortPlausible(known, 4167, "Alpha Centauri"));
        Assert.True(AutonomousTestWorker.ClassZeroPortPlausible(known, 22937, "Rylos")); // the same port again
        Assert.False(AutonomousTestWorker.ClassZeroPortPlausible(new Dictionary<int, string>(), 23035, "Sol")); // Sol is sector 1
    }

    [Fact]
    public void ASoyuzPilotOnItsErrandIsNotSavingForASoyuz()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.OnSoyuzErrand("Work", DateTimeOffset.MinValue, now)); // in the lander
        Assert.True(AutonomousTestWorker.OnSoyuzErrand("None", now.AddSeconds(-10), now)); // 18:11: back aboard, snapshot lagging
        Assert.False(AutonomousTestWorker.OnSoyuzErrand("None", now.AddMinutes(-10), now)); // a real Enterprise pilot
        Assert.True(AutonomousTestWorker.HandOffUnderway("Retow")); // 22:24: towing the old hull home after buying the Soyuz
        Assert.False(AutonomousTestWorker.HandOffUnderway("None"));
        Assert.False(AutonomousTestWorker.RetowGivesUp(2));
        Assert.True(AutonomousTestWorker.RetowGivesUp(3));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)] // just restarted: which planet holds the treasury is not known yet
    [InlineData(true, true, false)]
    public void TheTreasuryErrandWaitsForTheCorpsPosts(bool corpPostsRead, bool calledHome, bool starts) =>
        Assert.Equal(starts, AutonomousTestWorker.ErrandMayStart(corpPostsRead, calledHome));

    [Theory]
    [InlineData("the ship was captured: Its all yours!", 1609, 48_119, null, true)]
    [InlineData("the ship was captured: Its all yours!", 1609, 48_119, 1, true)] // the map still counts the one the alien shot
    [InlineData("the ship was captured: Its all yours!", 22240, 48_119, 10_000, false)]
    [InlineData("the ship was captured: Its all yours!", 7, 48_119, null, false)]
    [InlineData("the ship was captured: Its all yours!", 1609, 1, null, false)]
    [InlineData("the enemy ship was destroyed", 1609, 48_119, null, false)]
    public void ACapturedShipIsLeftWithABeacon(string ending, int sector, int? left, int? ours, bool leaves) =>
        Assert.Equal(leaves, AutonomousTestWorker.LeavesBeaconWithCapture(ending, sector, left, ours));

    [Theory]
    [InlineData(true, true, 0, 2, true)]
    [InlineData(false, true, 0, 2, false)] // everything is bought
    [InlineData(true, false, 0, 2, false)] // already away from StarDock: arm first
    [InlineData(true, true, 5, 2, false)]  // the hand-off itself is held up
    [InlineData(true, true, 0, 11, false)] // it does not get on
    public void NothingComesBetweenTheNewSoyuzsPurchases(bool fitting, bool atDock, int blockedForMinutes, int minutes, bool holds)
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(1);
        Assert.Equal(holds, AutonomousTestWorker.HoldsForFittingOut(fitting, atDock, now.AddMinutes(blockedForMinutes), now.AddMinutes(-minutes), now));
        Assert.False(AutonomousTestWorker.HoldsForFittingOut(fitting, atDock, now, null, now));
    }

    [Fact]
    public void AnAlienIsHuntedOnlyWhereItWasSeenLast()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(1);
        var sightings = new Dictionary<int, (int Fighters, DateTimeOffset At, string Text)>
        {
            [10382] = (0, now.AddMinutes(-9), "10382|Ferengi Larilet (Marauder) - grid report"),
            [9970] = (0, now.AddMinutes(-5), "9970|Ferengi Larilet (Marauder) - grid report"),
            [10269] = (0, now.AddMinutes(-8), "10269|Ferengi Larilet (Marauder) - grid report"),
            [14313] = (0, now.AddMinutes(-7), "14313|Breen Thohi Goekich (Tradeship) - grid report"),
            [500] = (900, now.AddMinutes(-3), "fighters there"),
            [501] = (900, now.AddMinutes(-4), "fighters there")
        };

        Assert.Equal([500, 501, 9970, 14313], AutonomousTestWorker.NewestPerAlien(sightings).Select(seen => seen.Key).Order());
    }

    [Fact]
    public void AnEmptyVaultElsewhereIsNotTheCorpTreasury()
    {
        const string treasury = "Meridian 01-0947-1";
        long? Read(params string[] lines) => AutonomousTestWorker.CorpTreasuryReading(lines, treasury);

        Assert.Null(Read(AutonomousTestWorker.TreasuryAfterDraw("Farm 1", 0)));
        Assert.Equal(0, Read(AutonomousTestWorker.TreasuryAfterDraw(treasury, 0)));
        Assert.Equal(5_000, Read(AutonomousTestWorker.TreasuryAfterDraw(treasury, 5_000)));
        Assert.Null(Read("Planet #24 in sector 22240: Farm 1", "You have 595,435 credits, and the Treasury has 0"));
        Assert.Equal(62_847_848, Read("Planet #9 in sector 22240: " + treasury, "Planet has a level 3 Citadel, treasury contains 62,847,848 credits.",
            "Planet #24 in sector 22240: Farm 1", "Planet has a level 5 Citadel, treasury contains 0 credits.", "You have 5 credits, and the Treasury has 0"));

        Assert.False(AutonomousTestWorker.TellsFarmNames(ceo: false, ownFarms: 1, sharedFarms: 3));
        Assert.True(AutonomousTestWorker.TellsFarmNames(ceo: false, ownFarms: 3, sharedFarms: 3));
        Assert.True(AutonomousTestWorker.TellsFarmNames(ceo: false, ownFarms: 1, sharedFarms: 0));
        Assert.True(AutonomousTestWorker.TellsFarmNames(ceo: true, ownFarms: 1, sharedFarms: 3));
    }

    [Fact]
    public void ANewSoyuzTakesWhatStarDockHasBeforeItLeavesToArm()
    {
        HashSet<char> all = ['R', 'W', 'F', 'Y'];
        Assert.False(AutonomousTestWorker.LeavesToArm(true, atDock: true, new HashSet<char> { 'R' }, armedAtDock: false)); // corp-c 02, 03:24
        Assert.False(AutonomousTestWorker.LeavesToArm(true, atDock: true, all, armedAtDock: false));
        Assert.True(AutonomousTestWorker.LeavesToArm(true, atDock: true, all, armedAtDock: true));
        Assert.True(AutonomousTestWorker.LeavesToArm(true, atDock: false, new HashSet<char>(), armedAtDock: false)); // a camped StarDock
        Assert.False(AutonomousTestWorker.LeavesToArm(false, atDock: false, new HashSet<char>(), armedAtDock: false));
    }

    [Fact]
    public void ANewRoleThatDoesNotTradeEndsWorldTrade()
    {
        AgentTeamMessage Post(string from, string kind, string body) => new(1, "corp", from, null, kind, body, DateTimeOffset.UtcNow);
        string? Ends(string? role, params AgentTeamMessage[] unread) => AutonomousTestWorker.RoleThatEndsTrading(unread, "02", "01", role);

        Assert.Equal("capturer", Ends("earner", Post("01", "role", "02|capturer")));
        Assert.Null(Ends("earner", Post("01", "role", "02|earner")));
        Assert.Null(Ends("earner", Post("01", "role", "03|capturer")));
        Assert.Null(Ends("earner", Post("03", "role", "02|capturer"))); // only the CEO gives roles
        Assert.Null(Ends("earner", Post("01", "role", "02|capturer"), Post("01", "role", "02|earner"))); // taken back meanwhile
        Assert.Null(Ends("defender", Post("01", "role", "02|defender"))); // an idle defender may trade
        Assert.Null(Ends("earner", Post("01", "fleet", "02|Soyuz Destroyer|capture pilot")));
    }

    [Fact]
    public void HoldsSeenEmptyEndTheFuelAssumption()
    {
        DateTimeOffset assumed = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.FuelAssumptionDisproved(assumed.AddSeconds(5), assumed, 165, 90));
        Assert.False(AutonomousTestWorker.FuelAssumptionDisproved(assumed.AddSeconds(5), assumed, 0, 90));
        Assert.False(AutonomousTestWorker.FuelAssumptionDisproved(assumed.AddSeconds(-5), assumed, 165, 90));
        Assert.False(AutonomousTestWorker.FuelAssumptionDisproved(assumed, DateTimeOffset.MinValue, 165, 90));
    }

    [Fact]
    public void AStatusFromBeforeTheColonistsLandedIsNotJudgedForFuel()
    {
        DateTimeOffset left = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.StatusPredatesUnloading(left.AddSeconds(-3), left, left.AddSeconds(2)));
        Assert.False(AutonomousTestWorker.StatusPredatesUnloading(left.AddSeconds(1), left, left.AddSeconds(2)));
        Assert.False(AutonomousTestWorker.StatusPredatesUnloading(left.AddSeconds(-3), left, left.AddSeconds(61))); // never a wait without end
        Assert.False(AutonomousTestWorker.StatusPredatesUnloading(left, DateTimeOffset.MinValue, left));
    }

    [Fact]
    public void TheFuelCheckRefreshesStatusAtMostOnceAMinute()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.FuelCheckRefreshes(now.AddSeconds(-30), DateTimeOffset.MinValue, now));
        // 16:50: refreshed 30 s ago, the cycle sees a 25 s old status again: judge from it.
        Assert.False(AutonomousTestWorker.FuelCheckRefreshes(now.AddSeconds(-25), now.AddSeconds(-30), now));
        Assert.True(AutonomousTestWorker.FuelCheckRefreshes(now.AddSeconds(-25), now.AddSeconds(-61), now));
        Assert.False(AutonomousTestWorker.FuelCheckRefreshes(now.AddSeconds(-5), DateTimeOffset.MinValue, now)); // fresh
    }

    [Fact]
    public void TransWarpFuelIsToppedUpToARealLoad()
    {
        Assert.Equal(180, AutonomousTestWorker.TransWarpFuelToBuy(0, 180)); // was 100; 01 ran out on a long jump (2026-12-09)
        Assert.Equal(150, AutonomousTestWorker.TransWarpFuelToBuy(30, 150));
        Assert.Equal(40, AutonomousTestWorker.TransWarpFuelToBuy(null, 40)); // only the holds there are
        Assert.Equal(0, AutonomousTestWorker.TransWarpFuelToBuy(220, 60));
    }

    [Fact]
    public void WorldTradeThatStopsTradingIsCaught()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        (long, DateTimeOffset, DateTimeOffset)? state = null;
        bool stalled = false;
        // 2026-12-01 15:21-16:18: 03 held 4,252,005 for an hour while bouncing between 14880 and 21956.
        for (int minute = 0; minute <= 16; minute++)
        {
            (state, stalled) = AutonomousTestWorker.WorldTradeProgress(state, 4_252_005, start.AddMinutes(minute));
            if (minute < 15) Assert.False(stalled);
        }
        Assert.True(stalled);
        // Trading credits move: never stalled.
        (state, stalled) = AutonomousTestWorker.WorldTradeProgress(state, 4_300_000, start.AddMinutes(17));
        Assert.False(stalled);
        // A sighting after a long gap is a new run, not a stall.
        (state, stalled) = AutonomousTestWorker.WorldTradeProgress(state, 4_300_000, start.AddMinutes(40));
        Assert.False(stalled);
        // No credits line seen (the run is not docking) counts as no trade.
        for (int minute = 41; minute <= 56; minute++)
        {
            (state, stalled) = AutonomousTestWorker.WorldTradeProgress(state, null, start.AddMinutes(minute));
        }
        Assert.True(stalled);
    }

    [Fact]
    public void AClassZeroPortWithHostileFightersIsNotChosen()
    {
        // 2026-12-01: Rylos 22937 records hostile fighters; the Soyuz stopped one hop short of it six times.
        var visited = new Dictionary<int, DateTimeOffset> { [1] = DateTimeOffset.UtcNow.AddMinutes(-10) };
        Assert.Null(AutonomousTestWorker.ChooseClassZeroPort([1, 22937], 25718, new HashSet<int> { 22937 }, visited,
            DateTimeOffset.UtcNow, _ => false));
        Assert.Equal(4477, AutonomousTestWorker.ChooseClassZeroPort([1, 22937, 4477], 25718, new HashSet<int> { 22937 }, visited,
            DateTimeOffset.UtcNow, _ => false));
        Assert.Equal(22937, AutonomousTestWorker.ChooseClassZeroPort([1, 22937], 22937, new HashSet<int> { 22937 }, visited,
            DateTimeOffset.UtcNow, _ => false)); // already there: buy
    }

    [Fact]
    public void AStrikeBeaconThatIsShotIsPutBack()
    {
        var down = new DateTimeOffset(2026, 12, 27, 0, 23, 51, TimeSpan.Zero);
        (DateTimeOffset, string) Line(int seconds, string text) => (down.AddSeconds(seconds), text);
        Assert.True(AutonomousTestWorker.StrikeBeaconShot([Line(11, "Romulen Vannak destroyed 1 of your fighters in sector 10137")], 10137, down));
        // Another sector, a longer number, or a shot from before the beacon stood.
        Assert.False(AutonomousTestWorker.StrikeBeaconShot([Line(25, "Breen Ruxo Shiazap destroyed 1 of your fighters in sector 17231")], 10137, down));
        Assert.False(AutonomousTestWorker.StrikeBeaconShot([Line(5, "Ferengi Monad destroyed 1 of your fighters in sector 10137")], 1013, down));
        Assert.False(AutonomousTestWorker.StrikeBeaconShot([Line(-5, "Romulen Vannak destroyed 1 of your fighters in sector 10137")], 10137, down));
    }

    [Fact]
    public void APortTheShipSetsOutForStaysOpen()
    {
        Assert.False(AutonomousTestWorker.NoWayThere(stepMade: false, travellingTo: 5132, target: 5132)); // walking there
        Assert.False(AutonomousTestWorker.NoWayThere(stepMade: true, travellingTo: null, target: 5132)); // jumped, or plotting the course
        Assert.True(AutonomousTestWorker.NoWayThere(stepMade: false, travellingTo: null, target: 5132));
        Assert.True(AutonomousTestWorker.NoWayThere(stepMade: false, travellingTo: 25959, target: 5132));
    }

    [Fact]
    public void TheCaptureShipIsBoughtBeforeTheReserveIsRebuilt()
    {
        // 2026-12-02 17:11: 3.05M for a new Soyuz refused, the treasury at 18.0M under a 20M reserve.
        Assert.Equal(2_000_000, AutonomousTestWorker.FleetOrderReserve("Soyuz Destroyer", false, 20_000_000));
        Assert.Equal(20_000_000, AutonomousTestWorker.FleetOrderReserve("fighter refill", false, 20_000_000));
        Assert.Equal(0, AutonomousTestWorker.FleetOrderReserve("Nebula StarShip", true, 20_000_000));
    }

    [Fact]
    public void AGameForcedRetreatFromAnAlienIsFollowedThrough()
    {
        // 2026-12-02 15:48:05: "You fled from Romulen Lotak to sector 923"; Lotak followed 27 seconds later.
        var at = new DateTimeOffset(2026, 12, 2, 15, 48, 10, TimeSpan.Zero);
        var recent = new[]
        {
            new ObservedGameText(at.AddSeconds(-8), "Shipboard Computers Romulen Lotak destroyed 1396 shield points and 1575 fighters."),
            new ObservedGameText(at.AddSeconds(-5), "You fled from Romulen Lotak to sector 923"),
        };
        Assert.Equal("Romulen Lotak", AutonomousTestWorker.ForcedRetreatFrom(recent, at));
        Assert.Null(AutonomousTestWorker.ForcedRetreatFrom(recent, at.AddMinutes(3))); // long past
        Assert.Null(AutonomousTestWorker.ForcedRetreatFrom([new ObservedGameText(at, "Warps to Sector(s) :  923")], at));

        // No jump (16 Fuel Ore aboard, 2026-12-03 04:28): step out of race space 14771, not back to 4167 where Neezus was.
        Assert.Equal(12640, AutonomousTestWorker.PursuitStep([3578, 4167, 12640, 14433], 14771, 4167, new HashSet<int> { 3578 }));
        Assert.Equal(3578, AutonomousTestWorker.PursuitStep([3578, 4167], 14771, 4167, new HashSet<int> { 3578 })); // only an avoided one left
        Assert.Null(AutonomousTestWorker.PursuitStep([4167], 14771, 4167, new HashSet<int>()));
    }

    [Fact]
    public void AnUpgradeOfTheFlownShipSendsThePilotBackToIt()
    {
        // 2026-12-02 14:11: the Soyuz's holds were ordered; the pilot stayed in the lander and flew it to StarDock.
        Assert.True(AutonomousTestWorker.FleetDrawKeepsShip("Animoso Soyuz Destroyer Ported=13 Kills=1's holds", "Animoso Soyuz Destroyer"));
        Assert.True(AutonomousTestWorker.FleetDrawKeepsShip("fighter refill", "Animoso Soyuz Destroyer"));
        Assert.False(AutonomousTestWorker.FleetDrawKeepsShip("Imperial StarShip", "Animoso Soyuz Destroyer")); // a new hull
        // Out of its Soyuz, the capture pilot does not arm the lander it is in (observed 2026-12-02 14:31-14:45).
        Assert.True(AutonomousTestWorker.CapturePilotOutOfSoyuz("Soyuz Destroyer", "Enterprise StarShip"));
        Assert.False(AutonomousTestWorker.CapturePilotOutOfSoyuz("Soyuz Destroyer", "Animoso Soyuz Destroyer"));
        Assert.False(AutonomousTestWorker.CapturePilotOutOfSoyuz("Galaxy StarShip", "Enterprise StarShip"));
        // A Class 0 port with a stronger alien seen in the last two hours is skipped (observed 2026-12-02 13:11 at Rylos).
        var at = new DateTimeOffset(2026, 12, 2, 13, 11, 0, TimeSpan.Zero);
        Assert.True(AutonomousTestWorker.ClassZeroPortThreatened(90_000, at.AddMinutes(-26), 26_332, at));
        Assert.False(AutonomousTestWorker.ClassZeroPortThreatened(90_000, at.AddHours(-3), 26_332, at)); // long gone
        Assert.False(AutonomousTestWorker.ClassZeroPortThreatened(14_066, at.AddMinutes(-5), 26_332, at)); // we outgun it
    }

    [Fact]
    public void APilotsOwnStrikePostDoesNotReopenItsStrike()
    {
        // 2026-12-02 12:55: captured, ended, then reopened from its own post until 13:03.
        Assert.False(AutonomousTestWorker.StrikePostOpensStrike("learner-e109e0-05", "learner-e109e0-05"));
        Assert.True(AutonomousTestWorker.StrikePostOpensStrike("learner-e109e0-05", "learner-e109e0-02"));
    }

    [Fact]
    public void AStrikeIsNotStagedBesideAnAlien()
    {
        // 2026-12-02 11:34: a Borg Probe sat in Rylos (22937) as the Soyuz staged there; the beacon did not hold.
        var holo = new Dictionary<int, IReadOnlyList<SectorAlien>>
        {
            [22937] = [new SectorAlien("Borg", "", "1 of SubJunction 12", 1_750, "Borg Probe")],
            [11334] = [new SectorAlien("Vulcan", "Ensign", "Spylick", 31_566, "Vulcan Defender")],
            [16669] = [],
        };
        Assert.Equal("1 of SubJunction 12", AutonomousTestWorker.StagingSectorOccupied(holo, 22937));
        Assert.Null(AutonomousTestWorker.StagingSectorOccupied(holo, 16669));
        Assert.Null(AutonomousTestWorker.StagingSectorOccupied(holo, 25558)); // not in the scan
    }

    [Fact]
    public void TheCaptureShotLeavesAQuarterOfTheFighters()
    {
        // The last few thousand get less than half as many, whatever the odds (Sewick's Vulcan Defender, 2026-12-01 12:13).
        Assert.Equal(1_084, AutonomousTestWorker.VeteranCaptureShot(2_408, 0, 1.904));
        Assert.Equal(1_274, AutonomousTestWorker.VeteranCaptureShot(2_408, 100, 1.904)); // and what its shields take
        // Vannak, 2026-12-27 01:05: sized for 13,467 at 1.39 a kill, 1,881 left at the prompt; 1,966 left debris.
        int sized = AutonomousTestWorker.VeteranCaptureShot(13_467, 0, 1.39);
        Assert.Equal(847, CombatWaveSizing.ScaleToShownFighters(sized, 13_467, 1_881));
        // 2026-12-02 11:11: Rail'mos's Bird of Prey showed 8,483; 9,626 obliterated it. Three quarters at 1.08 leaves ~2,100.
        Assert.Equal(6_872, AutonomousTestWorker.VeteranCaptureShot(8_483, 0, 1.08));
        Assert.Equal(1, AutonomousTestWorker.VeteranCaptureShot(0, 0, 1.904));
        Assert.Equal(1, AutonomousTestWorker.EmptyShipShot(null)); // nothing known yet: one fighter
        Assert.Equal(4, AutonomousTestWorker.EmptyShipShot(1)); // it showed nothing
        Assert.Equal(2_500, AutonomousTestWorker.EmptyShipShot(1_024)); // never past the old probe
    }

    [Fact]
    public void AWaveWithExactCountsCalibratesTheCaptureOdds()
    {
        // The probe wave lost 1,084 and killed 854: the next wave uses 1.27, not the guess.
        (double rate, bool known) = AutonomousTestWorker.CalibrateCaptureOdds(0.6, false, 1_084, 854);
        Assert.True(known);
        Assert.Equal(1_084 / 854.0, rate, 3);
        Assert.Equal((0.6, false), AutonomousTestWorker.CalibrateCaptureOdds(0.6, false, 9_000, 10)); // implausible: keep the guess
    }

    [Fact]
    public void StuckShieldsGetTwoMoreFightersEachShot()
    {
        Assert.Equal(2, AutonomousTestWorker.NextShieldStuckBonus(0, 40, 40)); // nothing moved
        Assert.Equal(4, AutonomousTestWorker.NextShieldStuckBonus(2, 40, 40));
        Assert.Equal(0, AutonomousTestWorker.NextShieldStuckBonus(4, 40, 31)); // it moved: reset
        Assert.Equal(4, AutonomousTestWorker.NextShieldStuckBonus(4, null, 31)); // fighters phase: unchanged
    }

    [Fact]
    public void ARetreatFromABeaconStepsToAClearNeighbour()
    {
        SectorAlien kruket = new("Cardassian", "Lieutenant Commander", "Gul'Kruket", 105_948, "Keldon");
        var seen = new Dictionary<int, IReadOnlyList<SectorAlien>> { [24_732] = [kruket], [5_100] = [] };
        // 2026-12-01 10:20: arrived by TransWarp, so the previous sector (13,000 hops away) is no neighbour.
        Assert.Equal(5_100, AutonomousTestWorker.RetreatStep([24_732, 5_100], cameFrom: 20_795, seen, _ => false));
        Assert.Equal(20_795, AutonomousTestWorker.RetreatStep([24_732, 20_795, 5_100], cameFrom: 20_795, seen, _ => false));
        Assert.Null(AutonomousTestWorker.RetreatStep([24_732], cameFrom: 20_795, seen, _ => false)); // only the alien's sector
        Assert.Null(AutonomousTestWorker.RetreatStep([5_100], cameFrom: null, seen, sector => sector == 5_100)); // avoided
    }

    [Fact]
    public void TheCapturePilotLeavesACalledOffStrikesBeacon()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.LeavesStrikeBeacon(29_592, 29_592, now.AddSeconds(-14), now)); // 14:13:55 -> 14:14:07
        Assert.False(AutonomousTestWorker.LeavesStrikeBeacon(2_072, 29_592, now.AddSeconds(-14), now)); // already gone
        Assert.False(AutonomousTestWorker.LeavesStrikeBeacon(29_592, 29_592, now.AddMinutes(-5), now)); // long since
    }

    [Fact]
    public void ANearlySoldOutFuelPortIsSkipped()
    {
        Assert.True(AutonomousTestWorker.StrikeFuelPortSoldOut(2, 120)); // the Galaxy at 12936, 2026-11-30 12:13
        Assert.False(AutonomousTestWorker.StrikeFuelPortSoldOut(118, 120));
        Assert.False(AutonomousTestWorker.StrikeFuelPortSoldOut(0, 0));
    }

    [Fact]
    public void AnEscapePodsRebuildMayTakeMostOfTheTreasury()
    {
        Assert.True(AutonomousTestWorker.TreasuryCanSpare(1_116_113, 751_000, escapePodRebuild: true)); // 03's Constellation
        Assert.False(AutonomousTestWorker.TreasuryCanSpare(1_116_113, 751_000, escapePodRebuild: false));
        Assert.False(AutonomousTestWorker.TreasuryCanSpare(800_000, 751_000, escapePodRebuild: true));
    }

    [Fact]
    public void HeavyLossesToAnUnseenAttackerMeanLeaving()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ObservedGameText[] lines =
        [
            new(now.AddSeconds(-6), "Shipboard Computers Klingon Tan'ton destroyed 8000 shield points and 17541 fighters."),
            new(now.AddSeconds(-3), "Shipboard Computers Klingon Tan'ton destroyed 28310 fighters."),
            new(now.AddSeconds(-90), "Shipboard Computers Klingon Tan'ton destroyed 50913 fighters.") // too old to count
        ];
        Assert.Equal(45_851, AutonomousTestWorker.UnseenAttackLosses(lines, now));
        // Beaten since: that was the fight just won, and leaving would abandon the prize (Vannak, 2026-12-27 01:05).
        Assert.Equal(0, AutonomousTestWorker.UnseenAttackLosses(lines, now,
            new Dictionary<string, DateTimeOffset> { ["Commander Tan'ton"] = now.AddSeconds(-2) }));
        // Beaten before these volleys, or another alien: it still counts.
        Assert.Equal(45_851, AutonomousTestWorker.UnseenAttackLosses(lines, now, new Dictionary<string, DateTimeOffset>
        {
            ["Commander Tan'ton"] = now.AddSeconds(-20), ["Dread Pirate Vannak"] = now
        }));
        Assert.True(AutonomousTestWorker.LeavesUnseenAttacker(45_851, 130_000));
        Assert.False(AutonomousTestWorker.LeavesUnseenAttacker(200, 130_000));
        Assert.True(AutonomousTestWorker.LeavesUnseenAttacker(300, 2_000)); // a tenth of a small fleet
    }

    [Fact]
    public void AFreshScanCallsOffAFleeFromAWornDownStrikeTarget()
    {
        SectorAlien worn = new("Bajoran", "Lieutenant", "Bolka Opren", 15_590, "Bajoran StarShip");
        Assert.True(AutonomousTestWorker.FleeCalledOff("Bolka Opren", [worn], 129_999, huntableNow: true)); // 09:00:10
        Assert.True(AutonomousTestWorker.FleeCalledOff("Bolka Opren", [], 129_999, huntableNow: false)); // it is gone
        SectorAlien full = worn with { Fighters = 105_000 };
        Assert.False(AutonomousTestWorker.FleeCalledOff("Bolka Opren", [full], 129_999, huntableNow: false));
    }

    [Fact]
    public void HomeDefenseNeverPoursFightersIntoAFullHomeSector()
    {
        Assert.Null(AutonomousTestWorker.HomeDefenseLeave(101_042, 51_000, 10_000)); // 04, 2026-11-30 08:30
        Assert.Equal(10_000, AutonomousTestWorker.HomeDefenseLeave(4_000, 51_000, 10_000)); // tops it up to the target only
        Assert.Equal(6_000, AutonomousTestWorker.HomeDefenseLeave(4_000, 2_000, 10_000));
        Assert.Null(AutonomousTestWorker.HomeDefenseLeave(4_000, 0, 10_000));
    }

    [Fact]
    public void AGridHuntJumpsAheadOfThePreysTrail()
    {
        // The Cargo Vessel came from 2634 into 9777; of our fighters beside 9777, 2634 is behind it.
        Assert.Equal([5120, 2634], AutonomousTestWorker.GridPreyBeacons([2634, 5120], cameFrom: 2634));
        Assert.Equal([2634, 5120], AutonomousTestWorker.GridPreyBeacons([2634, 5120], cameFrom: null));
    }

    [Fact]
    public void AFleeJumpsClearOfAnInterdictorOrAFarStrongerAlien()
    {
        Assert.True(AutonomousTestWorker.FleesByTransWarp(94_459, 73_965, 1.13, "Breen Interdictor Warship")); // 05:31
        Assert.True(AutonomousTestWorker.FleesByTransWarp(100_354, 94_753, 1.98, "Ferengi D'Kora Marauder"));
        Assert.False(AutonomousTestWorker.FleesByTransWarp(100_000, 40_000, 1.1, "Vor'Cha Attack Cruiser"));
        Assert.True(AutonomousTestWorker.FleesByTransWarp(72_349, 61_415, 1.0, "Ferengi D'Kora Marauder")); // 2026-12-02 15:58, the CEO
        Assert.False(AutonomousTestWorker.FleesByTransWarp(130_000, 3_000, 1.0, "Interdictor Warship")); // a small one
    }

    [Fact]
    public void TheSoyuzBanksCashItDoesNotNeed()
    {
        // 05 at 05:19: 130,000 fighters (full) and 8,480,574 credits aboard.
        Assert.Equal(8_480_574 - 300_000 - 1_000_000, AutonomousTestWorker.HunterSurplusDeposit(130_000, 8_480_574));
        Assert.Equal(0, AutonomousTestWorker.HunterSurplusDeposit(100_000, 6_000_000)); // its refill (5.6M) still needs it
        Assert.Equal(0, AutonomousTestWorker.HunterSurplusDeposit(130_000, 1_400_000));
    }

    [Fact]
    public void ASoyuzRefillDrawsAtMostAThirdOfTheTreasury()
    {
        // 05 with 22,475 fighters and 24,710 credits; Farm 2 held 16,704,428 (2026-11-30 04:22).
        Assert.Equal(15_000_000, AutonomousTestWorker.HunterTreasuryDraw(22_475, 24_710));
        Assert.Equal((16_704_428 - AutonomousTestWorker.TreasuryRebuildReserve) / 3, AutonomousTestWorker.HunterTreasuryDraw(22_475, 24_710, 16_704_428));
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(22_475, 24_710, 600_000)); // a third is under the minimum draw
        Assert.Equal(0, AutonomousTestWorker.HunterTreasuryDraw(22_475, 24_710, 2_500_000)); // the rebuild reserve stays
    }

    [Fact]
    public void TheLookAheadKeepsOutOfAMarauderAtItsOwnLossRate()
    {
        Assert.True(AutonomousTestWorker.LookAheadDanger(100_354, 94_753, 1.98)); // 05's Soyuz, 2026-11-30 04:04
        Assert.False(AutonomousTestWorker.LookAheadDanger(55_000, 20_000, 1.1)); // a target, not a danger
        Assert.False(AutonomousTestWorker.LookAheadDanger(100_000, 40_000, 3.0)); // under half our fleet
    }

    [Fact]
    public void AnEarnerWithNoSpareBanksItsOwnProfitsSooner()
    {
        Assert.Equal((3_000_000L, 1_000_000L), AutonomousTestWorker.TreasuryDepositLine(AutonomousTestWorker.RoleEarner, spareReadyAtHome: false));
        Assert.Equal((6_000_000L, 1_000_000L), AutonomousTestWorker.TreasuryDepositLine(AutonomousTestWorker.RoleEarner, spareReadyAtHome: true));
        Assert.Equal((20_000_000L, 10_000_000L), AutonomousTestWorker.TreasuryDepositLine(AutonomousTestWorker.RoleOps, spareReadyAtHome: false));
    }

    [Fact]
    public void TheColonizerStopsOnceEveryFarmHasPeaked()
    {
        PlanetProduct[] roles = [PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment];
        Assert.True(AutonomousTestWorker.FarmStillGrows(roles, new HashSet<PlanetProduct> { PlanetProduct.FuelOre }));
        Assert.False(AutonomousTestWorker.FarmStillGrows(roles, new HashSet<PlanetProduct>(roles))); // 22367, 2026-11-30 03:58
        Assert.True(AutonomousTestWorker.FarmStillGrows([], new HashSet<PlanetProduct>())); // no farm yet
    }

    [Fact]
    public void AParkedWarshipAtHomeGivesItsFightersBeforeTheTreasuryPays()
    {
        (string, int, int, string, int)[] yard =
        [
            ("Meridian Nova", 20784, 0, "Nova StarShip", 64_613),
            ("Meridian Nebula", 22199, 1, "Nebula StarShip", 0),
            ("MC Colonial 03", 20784, 0, "Colonial HoloShip", 500),
            ("Meridian Interd", 20784, 0, "Soyuz Destroyer", 130_000)
        ];
        Assert.Equal("Meridian Nova", AutonomousTestWorker.ParkedFighterDonor(yard, 20784)?.Name);
        Assert.Null(AutonomousTestWorker.ParkedFighterDonor(yard, 22199)); // the Nebula there is empty
        Assert.Null(AutonomousTestWorker.ParkedFighterDonor(yard[2..], 20784)); // spares and the Soyuz keep theirs
    }

    [Fact]
    public void ATradeInIsNotRepeatedWhileTheSnapshotStillShowsTheOldHull()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        GameSnapshot shuttle = new(20784, 500_000, 0, new Ship("TRADERX", "Mammongam", "Sydney Shuttle", 0, 10, now), now);
        GameSnapshot holo = shuttle with { Ship = shuttle.Ship! with { ShipType = "Colonial HoloShip" } };
        Assert.True(AutonomousTestWorker.RebuildSnapshotLagging(shuttle, ("Colonial HoloShip", now.AddSeconds(-8)), now));
        Assert.False(AutonomousTestWorker.RebuildSnapshotLagging(holo, ("Colonial HoloShip", now.AddSeconds(-8)), now));
        Assert.False(AutonomousTestWorker.RebuildSnapshotLagging(shuttle, ("Colonial HoloShip", now.AddMinutes(-5)), now));
        Assert.False(AutonomousTestWorker.RebuildSnapshotLagging(shuttle, null, now));
    }

    [Fact]
    public void FleesAFarStrongerAlienStraightBackTheWayItCame()
    {
        // 04's HoloShip (500) beside two Vor'Chas in 13909, having come from 23005 (2026-11-30 00:35).
        Assert.Equal(23005, AutonomousTestWorker.FastFleeBack(500, 93_320, 23005, [1639, 18187, 22803, 23005, 26455, 28808], 13909));
        Assert.Null(AutonomousTestWorker.FastFleeBack(75_000, 93_320, 23005, [23005], 13909)); // not twice ours: scan and choose
        Assert.Null(AutonomousTestWorker.FastFleeBack(500, 93_320, null, [23005], 13909));
        Assert.Null(AutonomousTestWorker.FastFleeBack(500, 93_320, 4444, [23005], 13909)); // not an exit here
    }

    [Theory]
    [InlineData(1, 24_744L, true)] // corp-a's CEO, Terra
    [InlineData(6423, 24_744L, true)] // StarDock
    [InlineData(1, 900L, false)]
    [InlineData(1, -5_000L, false)]
    [InlineData(1, null, false)]
    [InlineData(7201, 24_744L, false)]
    public void TheFederationBeamsAGoodTraderStraightIn(int target, long? alignment, bool beams) =>
        Assert.Equal(beams, AutonomousTestWorker.FederationBeams(target, starDock: 6423, alignment));

    [Fact]
    public void AJumpGoesToTheNearestFighterThatIsStillThere()
    {
        int[] walk = [25959, 4305, 500, 7201, 600, 1]; // from home to Terra
        int Jump(bool atTarget, params int[] beams) => AutonomousTestWorker.JumpTarget(1, atTarget, walk, beams.Contains);

        Assert.Equal(7201, Jump(false, 500, 7201));
        Assert.Equal(500, Jump(false, 500)); // 7201's fighter was found gone
        Assert.Equal(1, Jump(false, 4305)); // one hop is walked
        Assert.Equal(1, Jump(true, 7201));
    }

    [Theory]
    [InlineData(0, 60)] // not yet timed in this session
    [InlineData(74, 60)] // corp-a: 2,000 ports
    [InlineData(377, 126)] // corp-b: 8,500 ports
    [InlineData(1200, 180)]
    public void ALongPortListIsReadLessOften(int tookSeconds, int minutes) =>
        Assert.Equal(minutes, AutonomousTestWorker.CimInterval(TimeSpan.FromSeconds(tookSeconds)).TotalMinutes, 0);

    [Fact]
    public void APlanetThatDoesNotExistIsNotAHomeFarm()
    {
        // Corp-b, 2026-12-26: the treasury stands on the Fuel Ore farm and no planet has the Organics role.
        Assert.Equal(["Halcyon 03-1318-1"], AutonomousTestWorker.HomeCitadelNames("Halcyon 03-1318-1", "Halcyon 03-1318-1", null, false));
        Assert.Equal(["Farm 2", "Farm 3", "Farm 5"], AutonomousTestWorker.HomeCitadelNames("Farm 2", null, null, false)); // no name known yet
        Assert.Equal(["A", "B", "C"], AutonomousTestWorker.HomeCitadelNames("A", "B", "C", true));
        // Its CEO's records still named the lost planet; the landing list at home did not show it.
        Assert.Equal(["Halcyon 03-1318-1"], AutonomousTestWorker.HomeCitadelNames("Halcyon 03-1318-1", "Halcyon 03-1318-1", "Farm 5", true,
            name => name == "Farm 5"));
        Assert.Equal(["A", "C"], AutonomousTestWorker.HomeCitadelNames("A", "B", "C", true, name => name is "A" or "B")); // never the treasury
        Assert.Equal(3, AutonomousTestWorker.DefenceShares(1)); // a planet's share of the defence does not triple with it
    }

    [Fact]
    public async Task APortTradePromptThePurchaseAnsweredIsNoFailedRecovery()
    {
        var eventHub = new ProxyGameEventHub();
        var connectedAt = DateTimeOffset.UtcNow;
        var commandSender = new RecordingCommandSender { PortTradesAlreadyAnswered = true };
        var logger = new RecordingLogger();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(new GameSituationReport(connectedAt, GamePresenceState.Connected, GameAuthenticationState.Authenticated, GameSynchronizationState.Healthy, "Command", connectedAt,
                new GameSnapshot(369, 300, 20, null, connectedAt), [])),
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            logger: logger);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent("meridian",
                new ProxyGameEvent(connectedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));
            eventHub.TryPublish(new ProxySessionEvent("meridian",
                new ProxyGameEvent(connectedAt.AddSeconds(1), "ServerPrompt", PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent("meridian",
                new ProxyGameEvent(connectedAt.AddSeconds(2), "ServerPrompt", PromptSurface: "PortTradeQuantity")));
            await commandSender.SecondPortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the worker goes on

            Assert.DoesNotContain(logger.Lines, line => line.Contains("Could not safely recover an untracked port trade"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void AStrikeFollowsATargetThatComesToUs()
    {
        // Corp-a, 2026-12-26 22:48:32: called in 3530, Ru'los flew into the staging sector 8388 as the go was given.
        DateTimeOffset now = new(2026, 12, 26, 22, 48, 33, TimeSpan.Zero);
        SectorAlien rulos = new("Klingon", "Dread", "Pirate Ru'los", 103_288, "Klingon Vor'Cha Attack Cruiser");
        var here = new SectorAlienScan(8388, false, now.AddSeconds(-1), [rulos]);
        bool Came(string stage, bool go, SectorAlienScan scan, int sector, int target = 3530) =>
            AutonomousTestWorker.StrikeTargetCameHere("Pirate Ru'los", target, go, stage, scan, sector, now);

        Assert.True(Came("Ready", true, here, 8388)); // the defender, still staged
        Assert.True(Came("Go", true, here, 8388));
        Assert.False(Came("Ready", false, here, 8388)); // no go yet: the flee reflex decides
        Assert.False(Came("Go", true, here, 8388, target: 8388)); // already the target
        Assert.False(Came("Go", true, here with { Sector = 3530 }, 8388)); // seen elsewhere
        Assert.False(Came("Go", true, here with { SeenAt = now.AddMinutes(-2) }, 8388));
        Assert.False(Came("Go", true, here with { Aliens = [rulos with { Name = "Gul'Poklok" }] }, 8388));

        Assert.Equal(GameCommand.DisplayCurrentSector, AutonomousTestWorker.StrikeStepOut(8388, 8388).Command); // no move to where we are
        Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 3530), AutonomousTestWorker.StrikeStepOut(8388, 3530));
    }

    [Fact]
    public void AFailedFuelSearchHoldsOnlyWhereItWasMade()
    {
        DateTimeOffset now = new(2026, 12, 26, 21, 54, 0, TimeSpan.Zero);
        Assert.True(AutonomousTestWorker.FuelSearchBlocked(now.AddMinutes(9), 21742, 21742, now));
        Assert.False(AutonomousTestWorker.FuelSearchBlocked(now.AddMinutes(9), 21742, 25959, now)); // home again
        Assert.False(AutonomousTestWorker.FuelSearchBlocked(now.AddMinutes(-1), 21742, 21742, now));
    }

    [Fact]
    public void APatrolGoesAfterRecentSightingsAndEmptiedShips()
    {
        const string emptied = "5654|Klingon Dread Pirate Kro'dirak (Klingon Vor'Cha Attack Cruiser, 0 fighters)";
        Assert.True(AutonomousTestWorker.EmptiedSighting(emptied));
        Assert.False(AutonomousTestWorker.EmptiedSighting("5654|Klingon Kro'dirak (Vor'Cha Attack Cruiser) - grid report"));
        Assert.False(AutonomousTestWorker.EmptiedSighting("5654|Klingon Kro'dirak (Vor'Cha Attack Cruiser, 50,000 fighters)"));
        Assert.True(AutonomousTestWorker.WorthPatrolling(TimeSpan.FromMinutes(70), emptied: true));
        Assert.False(AutonomousTestWorker.WorthPatrolling(TimeSpan.FromMinutes(70), emptied: false));
        Assert.True(AutonomousTestWorker.WorthPatrolling(TimeSpan.FromMinutes(12), emptied: false));
        // The count from before the fight does not come back.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(0, AutonomousTestWorker.KnownStrength(0, emptied,
            [(51_393, now.AddMinutes(-20), "5654|Klingon Kro'dirak (Vor'Cha Attack Cruiser, 51,393 fighters)")], now));
    }

    [Fact]
    public void TheStrategistSeesNoEventFromTheDayBefore() =>
        Assert.Equal(["2026-12-26 12:21 01 yard: Jade Claw"], AutonomousTestWorker.EventsOfTheLastHours(
            ["2026-12-25 20:47 03 treasury: Left 0 fighters", "2026-12-26 12:21 01 yard: Jade Claw"],
            new DateTimeOffset(2026, 12, 26, 15, 13, 0, TimeSpan.Zero)));

    [Theory]
    [InlineData(true, 0, 1_295_975, true)]   // corp-b's pilot, 2026-12-26
    [InlineData(true, 0, 399_999, false)]    // cannot pay
    [InlineData(true, 4_428, 1_295_975, false)]
    [InlineData(false, 0, 1_295_975, false)]
    public void ACaptureShipWithoutShieldsReArmsEvenWithFullFighters(bool captureShip, int shields, long credits, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.CaptureShipNeedsShields(captureShip, shields, credits));

    [Fact]
    public void ANewHullIsReportedAtOnceButItsCountersAreNot()
    {
        const string pod = "Markham Space Tech *** Escape Pod *** Ported=0 Kills=0";
        Assert.False(AutonomousTestWorker.SameHull(null, pod));
        Assert.False(AutonomousTestWorker.SameHull(pod, "High Velocity Ltd Enterprise StarShip Ported=0 Kills=0"));
        Assert.True(AutonomousTestWorker.SameHull("High Velocity Ltd Enterprise StarShip Ported=0 Kills=0", "High Velocity Ltd Enterprise StarShip Ported=10 Kills=1"));
    }

    [Theory]
    [InlineData(true, null, true, 10, true)]
    [InlineData(true, null, true, 200, false)]  // nobody hands out roles: review as before
    [InlineData(true, null, false, 10, false)]  // the early game is what the reviews are for
    [InlineData(true, "defender", true, 10, false)]
    [InlineData(false, null, true, 10, false)]
    public void ACorpMemberWaitsForItsRoleBeforeAReview(bool corpMember, string? role, bool holo, int waitedSeconds, bool waits) =>
        Assert.Equal(waits, AutonomousTestWorker.AwaitsCorpRole(corpMember, role, holo, TimeSpan.FromSeconds(waitedSeconds)));

    [Fact]
    public void AGridReportTakesTheStrengthTheCorpSawElsewhere()
    {
        var now = new DateTimeOffset(2026, 12, 26, 15, 18, 0, TimeSpan.Zero);
        (int, DateTimeOffset, string)[] seen =
        [
            (103_345, now.AddMinutes(-10), "10779|Romulen Notorious Pirate Vannak (Romulen D'deridex Warbird, 103,345 fighters)"),
            (120_000, now.AddMinutes(-90), "77|Romulen Notorious Pirate Vannak (Romulen D'deridex Warbird, 120,000 fighters)"),
            (112_486, now.AddHours(-4), "3879|Klingon Dread Pirate Ru'los (Klingon Vor'Cha Attack Cruiser, 112,486 fighters)")
        ];
        Assert.Equal(103_345, AutonomousTestWorker.KnownStrength(0, "12799|Romulen Vannak (D'deridex Warbird) - grid report", seen, now));
        Assert.Equal(0, AutonomousTestWorker.KnownStrength(0, "20567|Klingon Ru'los (Vor'Cha) - grid report", seen, now)); // too old to tell
        Assert.Equal(0, AutonomousTestWorker.KnownStrength(0, "1978|Klingon Koz'ket (B'rel Bird of Prey) - grid report", seen, now));
        Assert.Equal(500, AutonomousTestWorker.KnownStrength(500, "5|Romulen Vannak (Scout)", seen, now));
        // What the pilot flew at with 108,000 fighters is no longer worth the trip.
        Assert.False(AutonomousTestWorker.HuntsSighting(103_345, 106_884, "capturer", 1.2));
    }

    [Fact]
    public void TheStrikeDefenderKeepsItsTransWarpFuel()
    {
        Assert.True(AutonomousTestWorker.StrikeFuelHeldBack(true, 60));
        Assert.True(AutonomousTestWorker.StrikeFuelHeldBack(true, null));
        Assert.False(AutonomousTestWorker.StrikeFuelHeldBack(true, 60, calledHome: true)); // no strike to keep it for
        // A jump refused for fuel doubles the next top-up (observed 2026-12-02 07:51: two strikes lost to NotEnoughFuel).
        Assert.Equal(AutonomousTestWorker.StrikeFuelReserve, AutonomousTestWorker.StrikeFuelTarget(false));
        Assert.Equal(AutonomousTestWorker.StrikeFuelReserve * 2, AutonomousTestWorker.StrikeFuelTarget(true));
        // 12 Fuel Ore on the way to a fuel port: no strike call (observed 2026-12-02 09:16).
        Assert.True(AutonomousTestWorker.CapturerTooLowOnFuelToCall(12));
        Assert.False(AutonomousTestWorker.CapturerTooLowOnFuelToCall(84));
        Assert.False(AutonomousTestWorker.CapturerTooLowOnFuelToCall(null));
        Assert.False(AutonomousTestWorker.CapturerTooLowOnFuelToCall(40, 40)); // all it can carry
        Assert.True(AutonomousTestWorker.CapturerTooLowOnFuelToCall(40, 120));
        Assert.True(AutonomousTestWorker.CapturerTooLowOnFuelToCall(10, 40));

        // An operator "maintenance" post holds new hunts and strikes for its minutes (observed 2026-12-02 10:24: a restart
        // two seconds into a TransWarp cost the Soyuz).
        var posted = new DateTimeOffset(2026, 12, 2, 10, 50, 0, TimeSpan.Zero);
        Assert.Equal(posted.AddMinutes(3), AutonomousTestWorker.MaintenanceHoldEnds(DateTimeOffset.MinValue, "3", posted));
        Assert.Equal(posted.AddMinutes(5), AutonomousTestWorker.MaintenanceHoldEnds(posted.AddMinutes(5), "3", posted)); // keeps the later end
        Assert.Equal(DateTimeOffset.MinValue, AutonomousTestWorker.MaintenanceHoldEnds(DateTimeOffset.MinValue, "soon", posted));
        Assert.Equal(DateTimeOffset.MinValue, AutonomousTestWorker.MaintenanceHoldEnds(DateTimeOffset.MinValue, "600", posted)); // capped

        // A deposit wakes the Soyuz errand that found the treasury at its reserve (observed 2026-12-02 09:26-09:28).
        var errandStarted = new DateTimeOffset(2026, 12, 2, 9, 26, 0, TimeSpan.Zero);
        DateTimeOffset nextErrand = errandStarted.AddMinutes(45);
        DateTimeOffset deposit = errandStarted.AddMinutes(3);
        Assert.Equal(errandStarted.AddMinutes(10),
            AutonomousTestWorker.ErrandWakeOnTreasury(nextErrand, deposit, true, 52_510, 31_473_468, 20_000_000));
        Assert.Equal(deposit.AddMinutes(20),
            AutonomousTestWorker.ErrandWakeOnTreasury(nextErrand, deposit.AddMinutes(20), true, 52_510, 31_473_468, 20_000_000));
        Assert.Equal(nextErrand, // nothing above the reserve to draw
            AutonomousTestWorker.ErrandWakeOnTreasury(nextErrand, deposit, true, 52_510, 20_005_486, 20_000_000));
        Assert.Equal(nextErrand, // a full Soyuz, or not the Soyuz
            AutonomousTestWorker.ErrandWakeOnTreasury(nextErrand, deposit, true, 128_000, 31_473_468, 20_000_000));
        Assert.Equal(nextErrand,
            AutonomousTestWorker.ErrandWakeOnTreasury(nextErrand, deposit, false, 52_510, 31_473_468, 20_000_000));
        Assert.False(AutonomousTestWorker.StrikeFuelHeldBack(true, AutonomousTestWorker.StrikeFuelReserve * 2));
        Assert.False(AutonomousTestWorker.StrikeFuelHeldBack(false, 10)); // anyone else jumps as before

        // The colonist run spends it where the farm gives it back (observed 2026-12-26 14:21: 22 sectors walked with 177 aboard).
        Assert.True(AutonomousTestWorker.FerryMayJump(true, 177, false));
        Assert.True(AutonomousTestWorker.FerryMayJump(true, 12, true)); // just loaded: the snapshot lags
        Assert.True(AutonomousTestWorker.FerryMayJump(true, 111, false)); // the way back from Terra
        Assert.False(AutonomousTestWorker.FerryMayJump(true, 40, false));
        Assert.False(AutonomousTestWorker.FerryMayJump(true, null, false));
        Assert.False(AutonomousTestWorker.FerryMayJump(false, 177, false)); // home or a farm without fuel: kept for a strike
    }

    [Fact]
    public void SweepsFedSpaceOnlyForANewCharacter()
    {
        DateTimeOffset at = DateTimeOffset.UtcNow;
        GameSnapshot newcomer = new(1, 20_000, 2, new Ship("Galileo", string.Empty, "Sydney Shuttle", 1, 10, at), at)
        {
            Experience = 0
        };
        Assert.True(AutonomousTestWorker.ShouldSweepFedSpace(newcomer, 1));
        Assert.False(AutonomousTestWorker.ShouldSweepFedSpace(newcomer, 11));
        // 03 reborn at Sol after losing its pod (2026-11-29 13:23): 12,953 experience, corp 1.
        Assert.False(AutonomousTestWorker.ShouldSweepFedSpace(newcomer with { Experience = 12_953 }, 1));
        Assert.False(AutonomousTestWorker.ShouldSweepFedSpace(newcomer with { CorporationId = 1 }, 1));
        Assert.False(AutonomousTestWorker.ShouldSweepFedSpace(newcomer with { DensityScannerInstalled = true }, 1));
    }

    [Fact]
    public async Task RoutesAffordableHoloScannerShipTowardStarDockBeforeFedSpaceSweep()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            CreateMovementEligibleSituation() with
            {
                CurrentPromptObservedAt = observedAt,
                Snapshot = new GameSnapshot(
                    3,
                    AutonomousTradePolicy.MinimumHoloScannerUpgradeCredits,
                    65_520,
                    new Ship("Meridian", string.Empty, "Colonial Transport", 3, 27, observedAt),
                    observedAt)
                {
                    HoloScannerInstalled = false,
                    DensityScannerInstalled = true,
                    HoldsEmpty = 0,
                    HoldsTotal = 18,
                    FuelOre = 18,
                    Organics = 0,
                    Equipment = 0,
                    Shields = 10
                }
            });
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Follow the route to StarDock for the Holo Scanner.",
                2));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(551, 2, isFederationSpace: true),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(0, actionProvider.CallCount);
            Assert.Contains("Holo Scanner", statusStore.GetStatus("meridian").LastRationale);
            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 2),
                commandSender.Commands.Last());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RoutesScannerlessShipTowardStarDockDespiteStaleTradingObjective()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(20, 64, 500, null, observedAt)
                {
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Follow the route toward StarDock.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([3, 5]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Learn trading",
                    "Find another port trade.")),
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                nextSector: 3,
                isFederationSpace: false),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 3),
                commandSender.Commands.Single());
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ResumesDecidedExplorationMoveAfterStaleStatusRefresh()
    {
        DateTimeOffset promptAt = DateTimeOffset.UtcNow;
        GameSituationReport Situation(DateTimeOffset snapshotAt) => new(
            DateTimeOffset.UtcNow,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "Command",
            DateTimeOffset.UtcNow,
            new GameSnapshot(551, 1, 500, null, snapshotAt)
            {
                HoldsEmpty = 20,
                HoldsTotal = 20,
                FuelOre = 0,
                Organics = 0,
                Equipment = 0,
                DensityScannerInstalled = false,
                HoloScannerInstalled = false
            },
            []);
        // Call 2 is the pre-move revalidation: the model took long enough for the snapshot to go stale.
        var situationProvider = new CallTimeSituationProvider(call =>
            Situation(call == 2 ? DateTimeOffset.UtcNow.AddSeconds(-60) : DateTimeOffset.UtcNow));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.MoveToAdjacentSector, "Explore 172.", 172));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.Unknown, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Unknown, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Increase income", "Find a safe scanner-funding trade.")),
            gameWorldProvider: new FixedGameWorldProvider(551, isFederationSpace: true),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(null),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            Assert.Equal(GameCommand.RequestShipInformation, commandSender.Commands.Single().Command);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);

            Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 172), commandSender.Commands.Last());
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class CallTimeSituationProvider(Func<int, GameSituationReport> create) : IGameSituationProvider
    {
        private int _calls;

        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(create(Interlocked.Increment(ref _calls)));
    }

    [Fact]
    public async Task ExplorationObjectiveKeepsBlockedScannerGoalAtStarDock()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(551, 64, 500, null, observedAt)
                {
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Wait for a verified scanner purchase opportunity."));
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            new RecordingCommandSender(),
            new RecordingMoveTargetProvider([172, 173]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Learn trading", "Find another port trade.")),
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                nextSector: 172,
                isFederationSpace: true));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.True(actionProvider.ActionContext!.ExplorationRequired);
            Assert.Equal([172, 173], actionProvider.ActionContext.AvailableAdjacentSectors);
            Assert.StartsWith(
                "Explore an adjacent sector",
                actionProvider.ActionContext.ActiveObjective?.Goal,
                StringComparison.Ordinal);
            Assert.Contains(
                "Acquire the Density Scanner at StarDock sector 551",
                actionProvider.ActionContext.ActiveObjective?.Rationale,
                StringComparison.Ordinal);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BlocksScannerlessMovementIntoUnexploredSector()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(551, 64, 1, null, observedAt)
                {
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Travel to the funding trade.",
                172));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172],
                [new AdjacentSectorKnowledge(172, ExplorationStatus.Unknown, false, false)]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Fund the scanner", "Trade on a safe route.")),
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                nextSector: null,
                isFederationSpace: false),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.DoesNotContain(172, actionProvider.ActionContext!.AvailableAdjacentSectors);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task HidesUnexploredPortTradeRouteFromScannerlessPilot()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(551, 65441, 1, null, observedAt)
                {
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Wait for a safe scanner-funding option."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 206,
            TradeProduct.Organics,
            SellingExistingCargo: false)
        {
            TradeSector = 172,
            RouteSector = 172
        };
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172],
                [new AdjacentSectorKnowledge(172, ExplorationStatus.Unknown, false, false)]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Acquire the Density Scanner at StarDock sector 551 before World Trade.",
                    "Use only a scanner-safe route to fund the scanner.")),
            gameWorldProvider: new FixedGameWorldProvider(551, isFederationSpace: false),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity),
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (actionProvider.CallCount == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.True(
                actionProvider.CallCount > 0,
                statusStore.GetStatus("meridian").Activity);

            Assert.DoesNotContain(172, actionProvider.ActionContext!.AvailableAdjacentSectors);
            Assert.Null(actionProvider.ActionContext.PortTradeOpportunity);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExploresWhenScannerIsAffordableButNoStarDockRouteIsKnown(bool holdsFullOfFuelOreForDockShopper)
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(20, 3_000, 500, null, observedAt)
                {
                    HoldsEmpty = holdsFullOfFuelOreForDockShopper ? 0 : 20,
                    HoldsTotal = 20,
                    FuelOre = holdsFullOfFuelOreForDockShopper ? 20 : 0,
                    Organics = 0,
                    Equipment = 0,
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Chart a new sector to find a route to StarDock.",
                750));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.Explored, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Explored, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, isFederationSpace: false),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(PartnerSector: 172, TradeProduct.Organics, SellingExistingCargo: false)),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (commandSender.Commands.Count == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(new GameCommandRequest(GameCommand.PlotCourseToSector, 551), commandSender.Commands.Single());

            // The plot revealed no route, so the next decision explores instead of plotting again.
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
            deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (commandSender.Commands.Count < 2 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.True(actionProvider.ActionContext!.ExplorationRequired);
            Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 750), commandSender.Commands.Last());
            Assert.Equal(2, commandSender.Commands.Count);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FollowsPlottedStarDockRouteThroughUnexploredSectorWithoutScanner()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(20, 3_000, 500, null, observedAt)
                {
                    HoldsEmpty = 20,
                    HoldsTotal = 20,
                    FuelOre = 0,
                    Organics = 0,
                    Equipment = 0,
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait."));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.WarpOnly, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Explored, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, nextSector: 172, isFederationSpace: false),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(null),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (commandSender.Commands.Count == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 172), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SkipsNewBuysAndHeadsToStarDockOnceScannerIsAffordable()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(20, 8_000, 500, null, observedAt)
                {
                    HoldsEmpty = 20,
                    HoldsTotal = 20,
                    FuelOre = 0,
                    Organics = 0,
                    Equipment = 0,
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.TradeAtCurrentPort, "Buy more cargo."));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.Explored, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Explored, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, nextSector: 172, isFederationSpace: false),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(PartnerSector: 750, TradeProduct.Organics, SellingExistingCargo: false)),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (commandSender.Commands.Count == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 172), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BuysFuelOreForDockShopperBeforeReturningToStarDock()
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(20, 8_000, 500, null, observedAt)
                {
                    HoldsEmpty = 20,
                    HoldsTotal = 20,
                    FuelOre = 0,
                    Organics = 0,
                    Equipment = 0,
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.TradeAtCurrentPort, "Buy Fuel Ore for the Dock Shopper."));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.Explored, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Explored, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, nextSector: 172, isFederationSpace: false),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(PartnerSector: 551, TradeProduct.FuelOre, SellingExistingCargo: false)),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (commandSender.Commands.Count == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            GameCommandRequest command = commandSender.Commands.Single();
            Assert.Equal(GameCommand.TradeAtCurrentPort, command.Command);
            Assert.Equal(TradeProduct.FuelOre, command.Product);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExploresFromStarDockWhenNoScannerFundingTradeExists(bool singleExit)
    {
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var situationProvider = new RecordingSituationProvider(
            new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(551, 1, 500, null, observedAt)
                {
                    HoldsEmpty = 20,
                    HoldsTotal = 20,
                    FuelOre = 0,
                    Organics = 0,
                    Equipment = 0,
                    DensityScannerInstalled = false,
                    HoloScannerInstalled = false
                },
                []));
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Travel to the adjacent port.",
                172));
        var commandSender = new RecordingCommandSender();
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                singleExit ? [172] : [172, 750],
                [
                    new AdjacentSectorKnowledge(172, ExplorationStatus.Explored, false, false),
                    new AdjacentSectorKnowledge(750, ExplorationStatus.Explored, false, false)
                ]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Increase income", "Find a safe scanner-funding trade.")),
            gameWorldProvider: new FixedGameWorldProvider(551, isFederationSpace: true),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(null),
            statusStore: statusStore,
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (commandSender.Commands.Count == 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            AutonomousTestWorkerStatus status = statusStore.GetStatus("meridian");
            Assert.Equal(singleExit ? 0 : 1, actionProvider.CallCount);
            if (!singleExit)
            {
                Assert.True(actionProvider.ActionContext!.ExplorationRequired);
                Assert.Equal([172, 750], actionProvider.ActionContext.AvailableAdjacentSectors);
                Assert.StartsWith("Explore an adjacent sector", actionProvider.ActionContext.ActiveObjective?.Goal, StringComparison.Ordinal);
            }
            Assert.Equal("MoveToSector 172", status.LastAction);
            Assert.Equal(new GameCommandRequest(GameCommand.MoveToSector, 172), commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefreshesStatusWhenTheSnapshotExpiresDuringModelReasoning()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var freshSituation = CreateMovementEligibleSituation();
        var staleSituation = freshSituation with
        {
            CapturedAt = now,
            CurrentPromptObservedAt = now,
            Snapshot = freshSituation.Snapshot! with
            {
                ObservedAt = now.AddSeconds(-61)
            }
        };
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SequenceSituationProvider(
            freshSituation,
            staleSituation);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one verified hop.",
                3));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock via verified adjacent sectors.",
                    "Use the current route to move one hop at a time.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            statusStore: statusStore);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [new GameCommandRequest(GameCommand.RequestShipInformation)],
                commandSender.Commands);
            await WaitForActivityAsync(statusStore, "Status refresh sent");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RequestsFreshStatusInsteadOfMovingWhenSnapshotSynchronizationIsStale()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(
            CreateMovementEligibleSituation() with
            {
                Synchronization = GameSynchronizationState.Stale
            });
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one hop.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, actionProvider.CallCount);
            Assert.Equal(
                [new GameCommandRequest(GameCommand.RequestShipInformation)],
                commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ProvidesAdjacentKnowledgeWithoutEnablingMovement()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "The sector has not been physically explored.",
                3));
        var commandSender = new RecordingCommandSender();
        var moveTargetProvider = new RecordingMoveTargetProvider(
            [2, 3],
            [
                new AdjacentSectorKnowledge(2, ExplorationStatus.WarpOnly, true, false),
                new AdjacentSectorKnowledge(3, ExplorationStatus.Unknown, false, false)
            ]);
        var relevantKnowledge = new[]
        {
            new AutonomousActionKnowledgeItem(
                "scan-node",
                "Tactical",
                "Sector scanning",
                "A scanner should be used before judging adjacent sectors.",
                0.9m,
                "ExplicitText",
                ["line 12: scan current sector"])
        };
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider,
            allowGameActions: false,
            actionKnowledgeProvider: new RecordingActionKnowledgeProvider(relevantKnowledge));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await situationProvider.Captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            Assert.False(actionProvider.ActionContext?.GameActionsEnabled);
            Assert.Empty(actionProvider.ActionContext?.AvailableAdjacentSectors ?? []);
            Assert.Equal(
                [
                    new AdjacentSectorKnowledge(2, ExplorationStatus.WarpOnly, true, false),
                    new AdjacentSectorKnowledge(3, ExplorationStatus.Unknown, false, false)
                ],
                actionProvider.ActionContext?.AdjacentSectorKnowledge);
            Assert.Equal(relevantKnowledge, actionProvider.ActionContext?.RelevantKnowledge);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisplaysCurrentSectorBeforeSelectingMovementWhenTheProviderRequiresIt()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one verified hop.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider(
                [2, 3],
                requiresCurrentSectorDisplayBeforeMovement: true),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock via verified adjacent sectors.",
                    "Move one hop at a time.")),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [new GameCommandRequest(GameCommand.DisplayCurrentSector)],
                commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(2),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.DisplayCurrentSector),
                    new GameCommandRequest(GameCommand.MoveToSector, 3)
                ],
                commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LooksUpUnknownStarDockBeforeSelectingGameplayActions()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            CapturedAt = observedAt,
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(172, 6, 65_434, null, observedAt)
            {
                HoldsEmpty = 19,
                HoldsTotal = 20,
                FuelOre = 1
            }
        };
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next prompt."));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([551]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(starDockSector: null));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [new GameCommandRequest(GameCommand.FindStarDockSector)],
                commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForMovementToSettleWhenFreshSnapshotStillShowsOrigin(bool observe)
    {
        static GameSituationReport CreateSituation(int sector, DateTimeOffset observedAt) =>
            CreateMovementEligibleSituation() with
            {
                CapturedAt = observedAt,
                CurrentPromptObservedAt = observedAt,
                Snapshot = new GameSnapshot(sector, 1000, 5, null, observedAt)
            };

        var eventHub = new ProxyGameEventHub();
        var journal = new RecordingTacticalJournal();
        var situationProvider = new MutableSituationProvider(
            CreateSituation(1, DateTimeOffset.UtcNow));
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one verified hop.",
                3),
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next prompt."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new SectorMoveTargetProvider(
                new Dictionary<int, IReadOnlyList<int>>
                {
                    [1] = [2, 3],
                    [3] = [4]
                }),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock via verified adjacent sectors.",
                    "Move one hop at a time.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            statusStore: statusStore,
            tacticalJournal: observe ? journal : null);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    connectedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(20);

            situationProvider.Enqueue(CreateSituation(1, DateTimeOffset.UtcNow));
            DateTimeOffset originPromptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(originPromptAt, "ServerPrompt", PromptSurface: "Command")));
            await WaitForActivityAsync(
                statusStore,
                "Waiting for movement from sector 1 to sector 3 to settle");
            Assert.DoesNotContain(journal.Events, item => item.Terminal);

            situationProvider.Enqueue(CreateSituation(3, DateTimeOffset.UtcNow));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow.AddMilliseconds(1),
                    "PresenceHeartbeat",
                    PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 2);

            Assert.Equal(
                [new GameCommandRequest(GameCommand.MoveToSector, 3)],
                commandSender.Commands);
            Assert.True(actionProvider.ActionContexts[1].GameActionsEnabled);
            Assert.Equal([4], actionProvider.ActionContexts[1].AvailableAdjacentSectors);
            if (observe)
                Assert.Equal("Confirmed", Assert.Single(journal.Events, item => item.Terminal).Phase);
            else
                Assert.Empty(journal.Events);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("PresenceHeartbeat", "Confirmed", null)]
    [InlineData("Connected", "Unknown", "EventGap")]
    public async Task FullQueueLeavesAMoveUnconfirmedOnlyWhenAConnectionEventIsLost(string lost, string phase, string? reason)
    {
        static GameSituationReport CreateSituation(int sector) => CreateMovementEligibleSituation() with
        {
            CapturedAt = DateTimeOffset.UtcNow,
            CurrentPromptObservedAt = DateTimeOffset.UtcNow,
            Snapshot = new GameSnapshot(sector, 1000, 5, null, DateTimeOffset.UtcNow)
        };

        var eventHub = new ProxyGameEventHub();
        var journal = new RecordingTacticalJournal();
        var situationProvider = new MutableSituationProvider(CreateSituation(1));
        var commandSender = new RecordingCommandSender();
        void Publish(string kind, string? surface = null) =>
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, kind, PromptSurface: surface)));
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            new SequenceActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.MoveToAdjacentSector, "Move one verified hop.", 3),
                new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next prompt.")),
            commandSender,
            new SectorMoveTargetProvider(new Dictionary<int, IReadOnlyList<int>> { [1] = [2, 3], [3] = [4] }),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Reach StarDock.", "Move one hop at a time.")),
            // The worker is inside the move here, so nothing reads the queue while it overflows by one event.
            moveApprovalGate: new ImmediateMoveApprovalGate(() =>
            {
                Publish(lost);
                for (int i = 0; i < ProxyGameEventHub.Capacity; i++)
                    Publish("PresenceHeartbeat");
            }),
            tacticalJournal: journal);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Publish("Connected");
            Publish("ServerPrompt", "Command");
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, eventHub.GetDroppedEventCount("meridian"));
            await Task.Delay(20);

            situationProvider.Enqueue(CreateSituation(3));
            Publish("ServerPrompt", "Command");
            await journal.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            TacticalEvent terminal = Assert.Single(journal.Events, item => item.Terminal);
            Assert.Equal(phase, terminal.Phase);
            Assert.Equal(reason, Assert.IsType<MovementEvidence>(terminal.Evidence).Reason);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task KeepsLocalTradingAvailableWhenMovementVerificationFails()
    {
        static GameSituationReport CreateSituation(int sector, DateTimeOffset observedAt) =>
            CreateMovementEligibleSituation() with
            {
                CapturedAt = observedAt,
                CurrentPromptObservedAt = observedAt,
                Snapshot = new GameSnapshot(sector, 1000, 5, null, observedAt)
            };

        var eventHub = new ProxyGameEventHub();
        var situationProvider = new MutableSituationProvider(
            CreateSituation(1, DateTimeOffset.UtcNow));
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one verified hop.",
                3),
            new AutonomousTestActionDecision(
                AutonomousTestAction.TradeAtCurrentPort,
                "Trade at the current compatible port."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var localTradeOpportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 5,
            TradeProduct.Organics,
            SellingExistingCargo: false);
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3, 5]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Reach StarDock and continue trading.",
                    "Keep making safe local trade actions.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            statusStore: statusStore,
            portTradeOpportunityProvider: new SequencePortTradeOpportunityProvider(
                null,
                localTradeOpportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(connectedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    connectedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(20);

            situationProvider.Enqueue(CreateSituation(4, DateTimeOffset.UtcNow));
            DateTimeOffset failedMovePromptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    failedMovePromptAt,
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForActivityAsync(statusStore, "Movement verification failed");

            situationProvider.Enqueue(CreateSituation(4, DateTimeOffset.UtcNow));
            situationProvider.Enqueue(CreateSituation(4, DateTimeOffset.UtcNow));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.MoveToSector, 3),
                    new GameCommandRequest(
                        GameCommand.TradeAtCurrentPort,
                        Product: TradeProduct.Organics)
                    {
                        AvailableCredits = 1_000
                    }
                ],
                commandSender.Commands);
            Assert.Equal(2, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RequestsFreshStatusOnceInsteadOfRepeatingMovementBeforePostconditionIsObserved()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new RecordingSituationProvider(CreateMovementEligibleSituation());
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Move one hop.",
                3));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: 3,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Explore and map an adjacent sector safely.",
                    "Expand verified local knowledge before trading.")),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow.AddMilliseconds(2),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    DateTimeOffset.UtcNow,
                    "SynchronizedShipStatus")));
            var retryPromptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(retryPromptAt, "ServerPrompt", PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    retryPromptAt.AddMilliseconds(1),
                    "PresenceHeartbeat",
                    PromptSurface: "Command")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    retryPromptAt.AddMilliseconds(2),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await Task.Delay(100);

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.MoveToSector, 3),
                    new GameCommandRequest(GameCommand.RequestShipInformation)
                ],
                commandSender.Commands);
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ScansEachSectorOnlyOnceBeforeAskingForTheNextAction()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next prompt."));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new SectorSequenceSituationProvider(8, 8, 9, 8),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            for (int index = 0; index < 4; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        observedAt.AddMilliseconds(index + 1),
                        "ServerPrompt",
                        PromptSurface: "Command")));
            }

            await WaitForActionCallCountAsync(actionProvider, 2);

            Assert.Equal(
                [
                    new GameCommandRequest(GameCommand.DisplayCurrentSector),
                    new GameCommandRequest(GameCommand.DisplayCurrentSector)
                ],
                commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WorldTradeModeStartsWithEitherScannerOnlyAtStarDockAndSuppressesConflictingActions(
        bool densityScannerInstalled,
        bool holoScannerInstalled)
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                6_403,
                300,
                null,
                observedAt)
            {
                HoloScannerInstalled = holoScannerInstalled,
                DensityScannerInstalled = densityScannerInstalled
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.StartWorldTradeMode,
                "Start the fixed world-trade mode at StarDock."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(starDockSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider(
                [550],
                requiresCurrentSectorDisplayBeforeMovement: true),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551),
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(
                    550,
                    TradeProduct.Organics,
                    SellingExistingCargo: true)));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            for (int index = 0; index < 3; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        observedAt.AddMilliseconds(index + 1),
                        "ServerPrompt",
                        PromptSurface: "Command")));
            }

            await scriptRunner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await scriptRunner.StatusChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(actionProvider.ActionContext);
            Assert.Single(commandSender.Commands);
            Assert.Equal(GameCommand.DisplayCurrentSector, commandSender.Commands.Single().Command);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopsWorldTradeThatKeepsOfferingMoreCreditsThanTheShipHas()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset initialObservedAt = DateTimeOffset.UtcNow;
        GameSituationReport initialSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = initialObservedAt,
            Snapshot = new GameSnapshot(551, AutonomousTradePolicy.MinimumScannerUpgradeCredits, 300, null, initialObservedAt)
            {
                HoloScannerInstalled = true,
                DensityScannerInstalled = true
            }
        };
        var situationProvider = new MutableSituationProvider(initialSituation);
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait.")),
            new RecordingCommandSender(),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(initialObservedAt, "Connected")));
            for (int index = 0; index < 3; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(initialObservedAt.AddMilliseconds(index + 1), "ServerPrompt", PromptSurface: "Command")));
            }
            await scriptRunner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            DateTimeOffset loopAt = DateTimeOffset.UtcNow;
            GameSituationReport stuckSituation = initialSituation with
            {
                CurrentPrompt = "PortTradeOffer",
                CurrentPromptObservedAt = loopAt,
                RecentServerText =
                [
                    new ObservedGameText(loopAt.AddSeconds(-3), "You only have 697 credits!"),
                    new ObservedGameText(loopAt.AddSeconds(-2), "You only have 697 credits!"),
                    new ObservedGameText(loopAt.AddSeconds(-1), "You only have 697 credits!")
                ]
            };
            situationProvider.Enqueue(stuckSituation);
            situationProvider.Enqueue(stuckSituation);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(loopAt, "PresenceHeartbeat", PromptSurface: "PortTradeOffer")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(loopAt.AddMilliseconds(1), "PresenceHeartbeat", PromptSurface: "PortTradeOffer")));

            await scriptRunner.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorldTradeModeStopsOnlyAfterFreshFundingTargetIsReached()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset initialObservedAt = DateTimeOffset.UtcNow;
        GameSituationReport initialSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = initialObservedAt,
            Snapshot = new GameSnapshot(
                551,
                AutonomousTradePolicy.MinimumScannerUpgradeCredits,
                300,
                null,
                initialObservedAt)
            {
                HoloScannerInstalled = true,
                DensityScannerInstalled = true
            }
        };
        var situationProvider = new MutableSituationProvider(initialSituation);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.StopWorldTradeMode,
                "The fresh credit total reached the refurb target."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(initialObservedAt, "Connected")));
            for (int index = 0; index < 3; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        initialObservedAt.AddMilliseconds(index + 1),
                        "ServerPrompt",
                        PromptSurface: "Command")));
            }

            await scriptRunner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            DateTimeOffset fundedAt = DateTimeOffset.UtcNow;
            GameSituationReport fundedSituation = CreateMovementEligibleSituation() with
            {
                CurrentPromptObservedAt = fundedAt,
                Snapshot = new GameSnapshot(
                    551,
                    AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits,
                    299,
                    null,
                    fundedAt)
                {
                    HoloScannerInstalled = true,
                    DensityScannerInstalled = true
                }
            };
            situationProvider.Enqueue(fundedSituation);
            situationProvider.Enqueue(fundedSituation);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    fundedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await scriptRunner.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Stopping at the funding target is a fixed policy step; no Pilot call is spent on it.
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefurbPurchaseUsesLiveQuoteAndRequestsFreshComponentVerification()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(
            551,
            AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits,
            300,
            new Ship("Meridian", string.Empty, "Merchant Cruiser", 551, 100, observedAt),
            observedAt)
        {
            HoldsEmpty = 20,
            HoldsTotal = 20,
            Shields = 75,
            HoloScannerInstalled = true
        };
        var situation = new GameSituationReport(
            observedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "Command",
            observedAt,
            snapshot,
            []);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.InspectRefurbMenu,
                "Inspect the verified StarDock quote."),
            new AutonomousTestActionDecision(
                AutonomousTestAction.BuyFighters,
                "Use the quoted fighter price while preserving the reserve."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, currentRefurbPortClass: 9),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            for (int index = 0; index < 3; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        observedAt.AddMilliseconds(index + 1),
                        "ServerPrompt",
                        PromptSurface: "Command")));
            }

            await scriptRunner.RefurbMenuOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await scriptRunner.RefurbPurchaseExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [AutonomousRefurbUpgrade.Fighters],
                scriptRunner.RefurbUpgrades.ToArray());
            Assert.Contains(
                commandSender.Commands,
                command => command.Command == GameCommand.RequestShipInformation);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefurbRoutineBuysAtRefurbPortWithoutPilotCallsAndBeforeTrading()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(
            1,
            1_155_838,
            300,
            new Ship("Meridian", string.Empty, "Corporate FlagShip", 1, 7_027, observedAt),
            observedAt)
        {
            HoldsEmpty = 85,
            HoldsTotal = 85,
            Shields = 865,
            HoloScannerInstalled = true
        };
        var situation = new GameSituationReport(
            observedAt,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "Command",
            observedAt,
            snapshot,
            []);
        // The Pilot would hold; the routine must act without consulting it.
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, currentRefurbPortClass: 0),
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(
                    PartnerSector: 4,
                    Product: TradeProduct.FuelOre,
                    SellingExistingCargo: false)));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(observedAt, "Connected")));
            for (int index = 0; index < 3; index++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(observedAt.AddMilliseconds(index + 1), "ServerPrompt", PromptSurface: "Command")));
            }

            await scriptRunner.RefurbPurchaseExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal([AutonomousRefurbUpgrade.Fighters], scriptRunner.RefurbUpgrades.ToArray());
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedRefurbPurchaseClosesMenuRequestsStatusAndRetriesWithFreshQuote()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var snapshot = new GameSnapshot(
            1,
            1_294_260,
            300,
            new Ship("Meridian", string.Empty, "Corporate FlagShip", 1, 7_027, observedAt),
            observedAt)
        {
            HoldsEmpty = 85,
            HoldsTotal = 85,
            Shields = 865,
            HoloScannerInstalled = true
        };
        // Every capture is fresh, as the status refresh after a failure would provide.
        var situationProvider = new FreshSnapshotSituationProvider(snapshot);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        scriptRunner.FailNextRefurbPurchases(1);
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, currentRefurbPortClass: 0),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(observedAt, "Connected")));
            for (int prompt = 1; prompt <= 20 && !scriptRunner.RefurbPurchaseExecuted.Task.IsCompleted; prompt++)
            {
                DateTimeOffset promptAt = DateTimeOffset.UtcNow;
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(promptAt, "ServerPrompt", PromptSurface: "Command")));
                await Task.Delay(150);
            }

            await scriptRunner.RefurbPurchaseExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal([AutonomousRefurbUpgrade.Fighters], scriptRunner.RefurbUpgrades.ToArray());
            Assert.True(scriptRunner.RefurbMenuCloseCount >= 1);
            Assert.Contains(
                commandSender.Commands,
                command => command.Command == GameCommand.RequestShipInformation);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MovesToAnAdjacentKnownSellerInsteadOfSkippingTheTradePair()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Skip the trade plan and move toward the destination.",
                TargetSector: 3));
        var commandSender = new RecordingCommandSender();
        var objective = new AutonomousActionObjective(
            "Reach StarDock after building credits through port trades.",
            "Trade opportunities take priority over the StarDock route.");
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 1,
            TradeProduct.Organics,
            SellingExistingCargo: false)
        {
            TradeSector = 2,
            RouteSector = 2
        };
        GameSituationReport startingSituation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 500, 1000, null, DateTimeOffset.UtcNow)
            {
                DensityScannerInstalled = false,
                HoloScannerInstalled = false
            }
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(objective),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new FixedGameWorldProvider(551, 3),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 2),
                commandSender.Commands.Single());
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Equal(
                AutonomousTradePolicy.MinimumScannerUpgradeCredits,
                actionProvider.ActionContext!.ScannerFundingTargetCredits);
            Assert.Equal(2_000, actionProvider.ActionContext.ScannerFundingShortfallCredits);
            Assert.Contains(
                "shortfall of 2,000",
                actionProvider.ActionContext.ActiveObjective!.Rationale,
                StringComparison.Ordinal);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReturnsToStarDockForAffordableScannerBeforeTakingOptionalPortTrade()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport startingSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(172, 3_201, 1_000, null, observedAt)
            {
                DensityScannerInstalled = false,
                HoloScannerInstalled = false,
                HoldsEmpty = 20,
                HoldsTotal = 20,
                FuelOre = 0,
                Organics = 0,
                Equipment = 0
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.TradeAtCurrentPort,
                "Trade here before returning to StarDock."));
        var commandSender = new RecordingCommandSender();
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 173,
            TradeProduct.Organics,
            SellingExistingCargo: false)
        {
            TradeSector = 172,
            RouteSector = 172
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([551]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, nextSector: 551),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity),
            moveApprovalGate: new ImmediateMoveApprovalGate());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 551),
                commandSender.Commands.Single());
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradesAtPlannedSellerWhenItIsReached()
    {
        var eventHub = new ProxyGameEventHub();
        var situationProvider = new SectorSequenceSituationProvider(1, 1, 2, 2);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Use the verified trade plan."));
        var commandSender = new RecordingCommandSender();
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 3,
            TradeProduct.FuelOre,
            SellingExistingCargo: false)
        {
            TradeSector = 2,
            RouteSector = 2
        };
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective(
                    "Fund the scanner through the verified port pair.",
                    "Buy fuel ore at sector 2, then sell it at sector 3.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new FixedGameWorldProvider(551),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);

            GameCommandRequest[] commands = commandSender.Commands.ToArray();
            Assert.Equal(
                new GameCommandRequest(GameCommand.MoveToSector, 2),
                commands[0]);
            Assert.Equal(
                new GameCommandRequest(GameCommand.TradeAtCurrentPort, Product: TradeProduct.FuelOre)
                {
                    AvailableCredits = 1_000
                },
                commands[1]);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WaitsForFreshPortCimInsteadOfMovingWithCargoWithoutABuyer()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 730, 5, null, observedAt)
            {
                Alignment = 100, // FedSpace protects a good player under 1,000 experience: a safe place for a CIM run
                Experience = 100,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                Organics = 20
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Try another sector.",
                TargetSector: 2));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(null));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));

            await WaitForActivityAsync(
                statusStore,
                "Waiting for port CIM");

            Assert.Empty(commandSender.Commands);
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SkipsStalePortCimRefreshOutsideASafeSector()
    {
        // A CIM run leaves the agent deaf and defenceless for minutes (user, 2026-11-27): FedSpace does not protect an
        // evil player, so the refresh waits and the pilot plans without it.
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 730, 5, null, observedAt)
            {
                Alignment = -100,
                HoldsEmpty = 20,
                HoldsTotal = 20
            }
        };
        var cimProvider = new MutablePortCimOpportunityProvider(isFresh: false);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Plan without CIM."));
        var scriptRunner = new RecordingGameScriptRunner(cimProvider.MarkFresh);
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            new RecordingCommandSender(),
            moveTargetProvider: new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: cimProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Holding");

            Assert.Equal(0, scriptRunner.CimRefreshCount);
            Assert.True(actionProvider.CallCount >= 1);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RefreshesStalePortCimThenContinuesPlanningWithCarriedCargo()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 730, 5, null, observedAt)
            {
                Alignment = 100, // FedSpace protects a good player under 1,000 experience: a safe place for a CIM run
                Experience = 100,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                Organics = 20
            }
        };
        var cimProvider = new MutablePortCimOpportunityProvider(isFresh: false);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue after checking CIM."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner(cimProvider.MarkFresh);
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: cimProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await scriptRunner.CimRefreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForActivityAsync(statusStore, "Port and warp CIM refreshed");

            Assert.Equal(0, actionProvider.CallCount);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "PresenceHeartbeat", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Holding");

            Assert.True(cimProvider.IsPortCimFresh());
            Assert.Equal(1, scriptRunner.CimRefreshCount);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Null(actionProvider.ActionContext?.PortTradeOpportunity);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PortCimFailureDoesNotBlockNonTradePlanningWhenCargoHoldsAreEmpty()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 730, 5, null, observedAt)
            {
                Alignment = 100, // FedSpace protects a good player under 1,000 experience: a safe place for a CIM run
                Experience = 100,
                HoldsEmpty = 20,
                HoldsTotal = 20,
                FuelOre = 0,
                Organics = 0,
                Equipment = 0
            }
        };
        var cimProvider = new MutablePortCimOpportunityProvider(isFresh: false);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue with verified state."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner(
            cimRefreshException: new InvalidOperationException("No fresh port batch was recorded."));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: cimProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.Equal(1, scriptRunner.CimRefreshCount);
            Assert.False(cimProvider.IsPortCimFresh());
            Assert.Equal(1, actionProvider.CallCount);
            Assert.Null(actionProvider.ActionContext?.PortTradeOpportunity);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DefersWorldTradeUntilDensityScannerOwnershipIsVerified()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(551, 300, 300, null, observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.StartWorldTradeMode,
                "Try World Trade at StarDock."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(starDockSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550, 552]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(551),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActionCallCountAsync(actionProvider, 1);
            await Task.Delay(100);

            // Without a scanner, the invalid World Trade choice is replaced by bootstrap exploration.
            Assert.True(actionProvider.ActionContext!.ExplorationRequired);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.DoesNotContain(
                commandSender.Commands,
                command => command.Command != GameCommand.MoveToSector);
            Assert.False(scriptRunner.Started.Task.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BuysAndVerifiesDensityScannerWithoutStartingWorldTrade()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow.AddSeconds(-20);
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                35_927,
                65_520,
                new Ship("Meridian", string.Empty, "Merchant Cruiser", 551, 27, observedAt),
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 0,
                HoldsTotal = 18,
                FuelOre = 18,
                Organics = 0,
                Equipment = 0
            }
        };
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.RespondToScriptInputPrompt,
                "Refresh the shopper prices.")
            {
                ScriptInputResponse = "Y"
            },
            new AutonomousTestActionDecision(
                AutonomousTestAction.RespondToScriptInputPrompt,
                "Select long-range scanners.")
            {
                ScriptInputResponse = "R"
            },
            new AutonomousTestActionDecision(
                AutonomousTestAction.RespondToScriptInputPrompt,
                "Execute the purchase.")
            {
                ScriptInputResponse = "X"
            },
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue trading."));
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var situationProvider = new MutableSituationProvider(starDockSituation);
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                hasOwnedFighter: false,
                isFederationSpace: true),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await scriptRunner.DockShopperStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            string[] scriptPrompts =
            [
                "Item Costs Need To Be Updated, Proceed (Y/N)?",
                "StarDock Shopper menu:\r\n<R> Long Range Scanners 25,000:\r\n<Y> Tow & Outfit Another Ship\r\n<X> Execute Q - Quit\r\nCash On Hand : $6,403",
                "Scanner type (Y/N/D)? Holo=Y, Density=D",
                "StarDock Shopper menu:\r\n<R> Long Range Scanners 25,000: Density ($2,000)\r\n<X> Execute Q - Quit\r\nCash On Hand : $6,403"
            ];
            for (int inputCount = 1; inputCount <= scriptPrompts.Length; inputCount++)
            {
                DateTimeOffset promptAt = observedAt.AddSeconds(inputCount);
                situationProvider.Enqueue(starDockSituation with
                {
                    CapturedAt = promptAt,
                    ScriptInputPrompt = new GameScriptInputPrompt(
                        "ls-dock-shopper-v33.ts",
                        scriptPrompts[inputCount - 1],
                        SingleKey: true,
                        promptAt)
                });
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(promptAt, "PresenceHeartbeat")));
                await WaitForDockShopperInputCountAsync(scriptRunner, inputCount);
            }

            Assert.Equal(['Y', 'R', 'D', 'X'], scriptRunner.DockShopperInputs);
            Assert.Equal(0, actionProvider.CallCount);
            Assert.False(scriptRunner.Started.Task.IsCompleted);
            Assert.NotEqual(
                nameof(AutonomousTestAction.StartWorldTradeMode),
                statusStore.GetStatus("meridian").LastAction);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BuysHoloScannerAtFederationStarDockWithoutFighterOrShieldUpgrades()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow.AddSeconds(-20);
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits,
                65_520,
                new Ship("Meridian", string.Empty, "Colonial Transport", 551, 27, observedAt),
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = true,
                HoldsEmpty = 0,
                HoldsTotal = 18,
                FuelOre = 18,
                Organics = 0,
                Equipment = 0,
                Shields = 10
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "The Holo Scanner purchase is handled by the verified StarDock shopper."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var situationProvider = new MutableSituationProvider(starDockSituation);
        var portCimProvider = new MutablePortCimOpportunityProvider(isFresh: true);
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                hasOwnedFighter: false,
                isFederationSpace: true),
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: portCimProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await scriptRunner.DockShopperStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, actionProvider.CallCount);

            string[] scriptPrompts =
            [
                "Item Costs Need To Be Updated, Proceed (Y/N)?",
                "StarDock Shopper menu:\r\n<R> Long Range Scanners 25,000:\r\n<Y> Tow & Outfit Another Ship\r\n<X> Execute Q - Quit\r\nCash On Hand : $1,000,000",
                "Scanner type (Y/N/D)? Holo=Y, Density=D",
                "StarDock Shopper menu:\r\n<R> Long Range Scanners 25,000: Yes ($25,000)\r\n<X> Execute Q - Quit\r\nCash On Hand : $1,000,000"
            ];
            for (int inputCount = 1; inputCount <= scriptPrompts.Length; inputCount++)
            {
                DateTimeOffset promptAt = observedAt.AddSeconds(inputCount + 12);
                situationProvider.Enqueue(starDockSituation with
                {
                    CapturedAt = promptAt,
                    CurrentPromptObservedAt = promptAt,
                    Snapshot = starDockSituation.Snapshot! with
                    {
                        Ship = starDockSituation.Snapshot.Ship! with { ObservedAt = promptAt },
                        ObservedAt = promptAt
                    },
                    ScriptInputPrompt = new GameScriptInputPrompt(
                        "ls-dock-shopper-v33.ts",
                        scriptPrompts[inputCount - 1],
                        SingleKey: true,
                        promptAt)
                });
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(
                        promptAt,
                        "PresenceHeartbeat")));
                await WaitForDockShopperInputCountAsync(scriptRunner, inputCount);
            }

            Assert.Equal(['Y', 'R', 'Y', 'X'], scriptRunner.DockShopperInputs);
            Assert.Equal(0, actionProvider.CallCount);
            scriptRunner.SetDockShopperRunning(false);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddSeconds(5), "PresenceHeartbeat")));
            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(
                commandSender.Commands,
                request => request.Command == GameCommand.RequestShipInformation);

            DateTimeOffset scannerVerifiedAt = DateTimeOffset.UtcNow.AddMilliseconds(50);
            GameSituationReport scannerVerifiedSituation = new(
                scannerVerifiedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                scannerVerifiedAt,
                new GameSnapshot(
                    551,
                    AutonomousTradePolicy.MinimumWorldTradeUpgradeCredits,
                    65_520,
                    new Ship("Meridian", string.Empty, "Merchant Cruiser", 551, 27, scannerVerifiedAt),
                    scannerVerifiedAt)
                {
                    HoloScannerInstalled = true,
                    DensityScannerInstalled = true,
                    HoldsEmpty = 0,
                    HoldsTotal = 18,
                    FuelOre = 18,
                    Organics = 0,
                    Equipment = 0
                },
                []);
            situationProvider.Enqueue(scannerVerifiedSituation);
            situationProvider.Enqueue(scannerVerifiedSituation);
            await Task.Delay(TimeSpan.FromMilliseconds(60));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(DateTimeOffset.UtcNow, "PresenceHeartbeat")));
            await WaitForActionCallCountAsync(actionProvider, 1);
            AutonomousTestWorkerStatus worldTradeStatus = statusStore.GetStatus("meridian");
            Assert.False(scriptRunner.Started.Task.IsCompleted);

            Assert.Equal(1, actionProvider.CallCount);
            Assert.Null(actionProvider.ActionContext?.ScannerTarget);
            Assert.NotEqual(AutonomousTestAction.StartWorldTradeMode.ToString(), worldTradeStatus.LastAction);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task DoesNotDeployStarDockPrerequisiteFighterInFedSpaceOrWhenSectorSafetyIsUnknown(
        bool? isFederationSpace)
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset firstObservedAt = DateTimeOffset.UtcNow;
        GameSituationReport firstSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = firstObservedAt,
            Snapshot = new GameSnapshot(
                551,
                AutonomousTradePolicy.MinimumScannerUpgradeCredits,
                300,
                new Ship("Meridian", string.Empty, "Merchant Cruiser", 551, 30, firstObservedAt),
                firstObservedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                FuelOre = 20,
                Organics = 0,
                Equipment = 0
            }
        };
        var situationProvider = new MutableSituationProvider(firstSituation);
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.DeployStarDockShopperPrerequisiteFighter,
                "Deploy one fighter so Dock Shopper can start."),
            new AutonomousTestActionDecision(
                AutonomousTestAction.DeployStarDockShopperPrerequisiteFighter,
                "Retry only if the previous deployment was not observed."));
        var commandSender = new RecordingCommandSender();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                hasOwnedFighter: false,
                isFederationSpace: isFederationSpace));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(firstObservedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    firstObservedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);

            Assert.Equal(isFederationSpace, actionProvider.ActionContexts[0].CurrentSectorIsFederationSpace);
            Assert.False(actionProvider.ActionContexts[0].StarDockFighterDeploymentAvailable);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AllowsDockShopperAtFederationStarDockWithoutDeployingFighter()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                3_201,
                300,
                null,
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                FuelOre = 20,
                Organics = 0,
                Equipment = 0
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "A verified port sale would normally be available here."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var portSale = new AutonomousPortTradeOpportunity(
            551,
            TradeProduct.FuelOre,
            SellingExistingCargo: true)
        {
            TradeSector = 551
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(starDockSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                hasOwnedFighter: false,
                isFederationSpace: true),
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(portSale),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await scriptRunner.DockShopperStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, actionProvider.CallCount);
            Assert.Empty(commandSender.Commands);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddSeconds(1), "PresenceHeartbeat")));
            await WaitForActivityAsync(
                statusStore,
                "Dock Shopper is running; waiting for its next observed script prompt");
            Assert.Empty(scriptRunner.DockShopperInputs);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetriesDockShopperWhenTheScriptFailsBeforeStarting()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                2_813,
                300,
                null,
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                FuelOre = 20,
                Organics = 0,
                Equipment = 0
            }
        };
        var situationProvider = new MutableSituationProvider(starDockSituation);
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.RunStarDockShopper,
                "The scanner is affordable; run the approved Dock Shopper."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(
                551,
                hasOwnedFighter: false,
                isFederationSpace: true),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await scriptRunner.DockShopperStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            scriptRunner.SetDockShopperRunning(false);
            await Task.Delay(TimeSpan.FromSeconds(11));

            DateTimeOffset failedPromptAt = DateTimeOffset.UtcNow;
            GameSituationReport failedPromptSituation = starDockSituation with
            {
                CapturedAt = failedPromptAt,
                CurrentPromptObservedAt = failedPromptAt,
                Snapshot = starDockSituation.Snapshot! with { ObservedAt = failedPromptAt }
            };
            situationProvider.Enqueue(failedPromptSituation);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(failedPromptAt, "ServerPrompt", PromptSurface: "Command")));
            await WaitForActivityAsync(
                statusStore,
                "Dock Shopper stopped before the next menu action; checking its result");

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(failedPromptAt.AddMilliseconds(1), "PresenceHeartbeat")));
            await commandSender.StatusRequestSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            DateTimeOffset verifiedAt = DateTimeOffset.UtcNow;
            GameSituationReport verifiedSituation = starDockSituation with
            {
                CapturedAt = verifiedAt,
                CurrentPromptObservedAt = verifiedAt,
                Snapshot = starDockSituation.Snapshot! with { ObservedAt = verifiedAt }
            };
            situationProvider.Enqueue(verifiedSituation);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(verifiedAt, "ServerPrompt", PromptSurface: "Command")));
            try
            {
                await scriptRunner.DockShopperRetried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                AutonomousTestWorkerStatus status = statusStore.GetStatus("meridian");
                Assert.Fail(
                    $"The shopper was not retried. Activity={status.Activity}; " +
                    $"last action={status.LastAction}; rationale={status.LastRationale}; " +
                    $"starts={scriptRunner.DockShopperStartCount}.");
            }
            Assert.Equal(2, scriptRunner.DockShopperStartCount);
            Assert.Equal(2, scriptRunner.DockShopperStartCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DockShopperDecisionReportsWhenStarDockFighterPrerequisiteIsMissing()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                AutonomousTradePolicy.MinimumScannerUpgradeCredits,
                300,
                null,
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 0,
                HoldsTotal = 20,
                FuelOre = 20,
                Organics = 0,
                Equipment = 0
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "The full Fuel Ore holds are in place, but the StarDock fighter prerequisite is unknown."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(starDockSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(551, hasOwnedFighter: false),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));

            await WaitForActivityAsync(statusStore, "Holding");

            AutonomousTestWorkerStatus status = statusStore.GetStatus("meridian");
            Assert.False(actionProvider.ActionContext!.StarDockShopperReady);
            Assert.False(scriptRunner.DockShopperStarted.Task.IsCompleted);
            Assert.Contains("freshOwnedOrCorporateFighter=False", status.LastRationale);
            Assert.Contains("Dock Shopper readiness: ready=False", status.LastRationale);
            Assert.Empty(commandSender.Commands);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WaitsForFullFuelOreHoldsBeforeOfferingDockShopper()
    {
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport starDockSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                AutonomousTradePolicy.GetScannerFundingCredits(ScannerPurchaseTarget.Density, 20),
                300,
                null,
                observedAt)
            {
                HoloScannerInstalled = false,
                DensityScannerInstalled = false,
                HoldsEmpty = 20,
                HoldsTotal = 20,
                FuelOre = 0
            }
        };
        var actionProvider = new RecordingActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Acquire Fuel Ore first."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(starDockSituation),
            actionProvider,
            commandSender,
            moveTargetProvider: new RecordingMoveTargetProvider([550, 552]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            gameWorldProvider: new FixedGameWorldProvider(551, hasOwnedFighter: true),
            gameScriptRunner: scriptRunner);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 1);
            await Task.Delay(100);

            Assert.False(actionProvider.ActionContext!.StarDockShopperReady);
            Assert.Equal(TradeProduct.FuelOre, actionProvider.ActionContext.PreferredTradeProduct);
            // No Fuel Ore trade is known, so the worker explores to find one instead of holding.
            Assert.True(actionProvider.ActionContext.ExplorationRequired);
            Assert.False(scriptRunner.DockShopperStarted.Task.IsCompleted);
            Assert.DoesNotContain(
                commandSender.Commands,
                command => command.Command != GameCommand.MoveToSector);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradesAtACompatiblePortOnceBeforeResumingMovementDecisions()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.MoveToAdjacentSector,
                "Skip the current trade and move toward the destination.",
                TargetSector: 3),
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Wait for the next opportunity."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var startingSituation = CreateMovementEligibleSituation();
        startingSituation = startingSituation with
        {
            Snapshot = new GameSnapshot(
                1,
                1000,
                5,
                null,
                startingSituation.Snapshot!.ObservedAt)
            {
                HoldsEmpty = 20,
                HoldsTotal = 20,
                Organics = 0
            }
        };
        var situationProvider = new MutableSituationProvider(startingSituation);
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 2,
            TradeProduct.Organics,
            SellingExistingCargo: false);
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            Assert.Equal(
                new GameCommandRequest(GameCommand.DisplayCurrentSector),
                commandSender.Commands.ToArray()[0]);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);
            Assert.Equal(
                new GameCommandRequest(
                    GameCommand.TradeAtCurrentPort,
                    Product: TradeProduct.Organics)
                {
                    AvailableCredits = 1_000
                },
                commandSender.Commands.ToArray()[1]);
            Assert.Equal(1, actionProvider.CallCount);
            await WaitForActivityAsync(statusStore, "Port trade sent; awaiting verification");

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(3), "PresenceHeartbeat", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 3);
            Assert.Equal(
                    new GameCommandRequest(GameCommand.RequestShipInformation),
                    commandSender.Commands.ToArray()[2]);

            var verifiedSituation = CreateMovementEligibleSituation();
            situationProvider.Enqueue(verifiedSituation with
            {
                    Snapshot = new GameSnapshot(
                        1,
                        500,
                        4,
                        null,
                        DateTimeOffset.UtcNow)
                    {
                        HoldsEmpty = 0,
                        HoldsTotal = 20,
                        Organics = 20
                    }
            });
            eventHub.TryPublish(new ProxySessionEvent(
                    "meridian",
                    new ProxyGameEvent(promptAt.AddMilliseconds(4), "PresenceHeartbeat", PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 2);

            Assert.Equal(3, commandSender.Commands.Count);
            Assert.True(actionProvider.ActionContexts.Last().PortTradeAttemptedAtCurrentSector);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RecoversFailedPortTradeWithTheOriginalProductAndCreditContext()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.TradeAtCurrentPort,
                "Attempt the verified port trade."));
        var commandSender = new RecordingCommandSender
        {
            FailCommand = GameCommand.TradeAtCurrentPort
        };
        var statusStore = new AutonomousTestWorkerStatusStore();
        GameSituationReport startingSituation = CreateMovementEligibleSituation();
        startingSituation = startingSituation with
        {
            Snapshot = new GameSnapshot(
                1,
                1000,
                5,
                null,
                startingSituation.Snapshot!.ObservedAt)
            {
                HoldsEmpty = 20,
                HoldsTotal = 20,
                Organics = 0
            }
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(
                    PartnerSector: 2,
                    TradeProduct.Organics,
                    SellingExistingCargo: false)));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);
            await WaitForActivityAsync(
                statusStore,
                "Action failed (InvalidOperationException): Simulated port-command interruption.");

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(3),
                    "ServerPrompt",
                    PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Single(
                commandSender.Commands,
                command => command.Command == GameCommand.TradeAtCurrentPort);
            Assert.Equal(TradeProduct.Organics, commandSender.UntrackedRequestedProducts.Single());
            Assert.False(commandSender.UntrackedSellingExistingCargo.Single());
            Assert.Equal(1000, commandSender.UntrackedAvailableCredits.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetainsTradeIntentUntilVerificationForALateUntrackedPrompt()
    {
        var eventHub = new ProxyGameEventHub();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(
                AutonomousTestAction.TradeAtCurrentPort,
                "Attempt the verified port trade."),
            new AutonomousTestActionDecision(
                AutonomousTestAction.None,
                "Wait after the unverified trade."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        GameSituationReport startingSituation = CreateMovementEligibleSituation();
        startingSituation = startingSituation with
        {
            Snapshot = new GameSnapshot(
                1,
                1000,
                5,
                null,
                startingSituation.Snapshot!.ObservedAt)
            {
                HoldsEmpty = 20,
                HoldsTotal = 20,
                Organics = 0
            }
        };
        var situationProvider = new MutableSituationProvider(startingSituation);
        using var worker = CreateWorker(
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(
                    PartnerSector: 2,
                    TradeProduct.Organics,
                    SellingExistingCargo: false)));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 2);
            await WaitForActivityAsync(statusStore, "Port trade sent; awaiting verification");

            DateTimeOffset noChangeObservedAt = DateTimeOffset.UtcNow;
            situationProvider.Enqueue(startingSituation with
            {
                CapturedAt = noChangeObservedAt,
                CurrentPromptObservedAt = noChangeObservedAt,
                Snapshot = new GameSnapshot(1, 1000, 5, null, noChangeObservedAt)
                {
                    HoldsEmpty = 20,
                    HoldsTotal = 20,
                    Organics = 0
                }
            });
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(3),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForActionCallCountAsync(actionProvider, 2);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    promptAt.AddMilliseconds(4),
                    "ServerPrompt",
                    PromptSurface: "PortTradeQuantity")));
            await commandSender.PortTradeRecoveryRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(TradeProduct.Organics, commandSender.UntrackedRequestedProducts.Single());
            Assert.False(commandSender.UntrackedSellingExistingCargo.Single());
            Assert.Equal(1000, commandSender.UntrackedAvailableCredits.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BlocksPortTradeWhenShipHasEscapePodCapacity()
    {
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var situation = CreateMovementEligibleSituation();
        DateTimeOffset observedAt = situation.Snapshot!.ObservedAt;
        situation = situation with
        {
            Snapshot = new GameSnapshot(
                situation.Snapshot.CurrentSector,
                5_000,
                100,
                new Ship("Escape Pod", "Meridian", "Escape Pod", 1, 0, observedAt),
                observedAt)
            {
                HoldsEmpty = 1,
                HoldsTotal = 1,
                Organics = 0
            }
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(situation),
            new RecordingActionProvider(
                new AutonomousTestActionDecision(AutonomousTestAction.None, "No model action is required.")),
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            statusStore: statusStore,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(
                new AutonomousPortTradeOpportunity(2, TradeProduct.Organics, SellingExistingCargo: false)));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await commandSender.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActivityAsync(statusStore, "Port trading blocked; recover a viable ship before trading");

            Assert.DoesNotContain(
                commandSender.Commands,
                command => command.Command == GameCommand.TradeAtCurrentPort);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RevalidatesPortTradeWithTheSameFuelOrePreference()
    {
        var eventHub = new ProxyGameEventHub();
        var startingSituation = CreateFuelOreBootstrapSituation();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue after trade."));
        var commandSender = new RecordingCommandSender();
        var opportunityProvider = new PreferenceSensitivePortTradeOpportunityProvider();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(starDockSector: 2),
            portTradeOpportunityProvider: opportunityProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(GameCommand.TradeAtCurrentPort, Product: TradeProduct.FuelOre)
                {
                    AvailableCredits = 40_000
                },
                commandSender.Commands.Single());
            Assert.Equal(
                [TradeProduct.FuelOre, TradeProduct.FuelOre],
                opportunityProvider.PreferredProducts.ToArray());
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetriesWhenFreshPortOpportunityChangesInsteadOfGoingIdle()
    {
        var eventHub = new ProxyGameEventHub();
        var startingSituation = CreateFuelOreBootstrapSituation();
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue after trade."));
        var commandSender = new RecordingCommandSender();
        var statusStore = new AutonomousTestWorkerStatusStore();
        var opportunityProvider = new SequencePortTradeOpportunityProvider(
            new AutonomousPortTradeOpportunity(2, TradeProduct.FuelOre, SellingExistingCargo: false),
            new AutonomousPortTradeOpportunity(2, TradeProduct.Equipment, SellingExistingCargo: false),
            new AutonomousPortTradeOpportunity(2, TradeProduct.Equipment, SellingExistingCargo: false),
            new AutonomousPortTradeOpportunity(2, TradeProduct.Equipment, SellingExistingCargo: false));
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(starDockSector: 2),
            statusStore: statusStore,
            portTradeOpportunityProvider: opportunityProvider);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForActivityAsync(statusStore, "Port trade opportunity changed; retrying on the next heartbeat");
            Assert.Empty(commandSender.Commands);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(2), "PresenceHeartbeat", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(GameCommand.TradeAtCurrentPort, Product: TradeProduct.Equipment)
                {
                    AvailableCredits = 40_000
                },
                commandSender.Commands.Single());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SellsCarriedCargoAtStarDockWithoutWaitingForStalePortCim(bool observe)
    {
        var journal = new RecordingTacticalJournal();
        var eventHub = new ProxyGameEventHub();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        var startingSituation = CreateMovementEligibleSituation() with
        {
            CurrentPromptObservedAt = observedAt,
            Snapshot = new GameSnapshot(
                551,
                35_927,
                65_520,
                null,
                observedAt)
            {
                HoldsEmpty = 0,
                HoldsTotal = 18,
                FuelOre = 18,
                HoloScannerInstalled = false,
                DensityScannerInstalled = false
            }
        };
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "No model decision needed."));
        var commandSender = new RecordingCommandSender();
        var scriptRunner = new RecordingGameScriptRunner();
        var statusStore = new AutonomousTestWorkerStatusStore();
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            gameWorldProvider: new FixedGameWorldProvider(551, currentRefurbPortClass: 9),
            gameScriptRunner: scriptRunner,
            portTradeOpportunityProvider: new MutablePortCimOpportunityProvider(isFresh: false),
            statusStore: statusStore,
            tacticalJournal: observe ? journal : null);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(observedAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(1),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);
            Assert.Equal(
                new GameCommandRequest(GameCommand.DisplayCurrentSector),
                commandSender.Commands.ToArray()[0]);

            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(
                    observedAt.AddMilliseconds(2),
                    "ServerPrompt",
                    PromptSurface: "Command")));
            try
            {
                await WaitForCommandCountAsync(commandSender, 2);
            }
            catch (TaskCanceledException)
            {
                AutonomousTestWorkerStatus status = statusStore.GetStatus("meridian");
                throw new InvalidOperationException(
                    $"Expected StarDock cargo sale, but worker activity was '{status.Activity}' " +
                    $"with last action '{status.LastAction}' and reason '{status.LastRationale}'.");
            }

            if (observe)
            {
                Assert.Single(journal.Events.Select(e => e.OperationId).Distinct());
                Assert.DoesNotContain(journal.Events, e => e.Phase == "Multiple");
                Assert.Contains(journal.Events, e => e.Phase == "SaleAttempted");
            }
            else
                Assert.Empty(journal.Events);

            Assert.Equal(
                new GameCommandRequest(
                    GameCommand.TradeAtCurrentPort,
                    Product: TradeProduct.FuelOre)
                {
                    SellingExistingCargo = true,
                    AvailableCredits = 35_927
                },
                commandSender.Commands.ToArray()[1]);
            Assert.Equal(1, actionProvider.CallCount);
            Assert.False(scriptRunner.CimRefreshed.Task.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SendsThePlannedFollowUpBuyWithACarriedCargoSale()
    {
        var eventHub = new ProxyGameEventHub();
        var startingSituation = CreateMovementEligibleSituation();
        startingSituation = startingSituation with
        {
            Snapshot = new GameSnapshot(
                1,
                33_475,
                65_483,
                null,
                startingSituation.Snapshot!.ObservedAt)
            {
                HoldsEmpty = 0,
                HoldsTotal = 20,
                FuelOre = 20
            }
        };
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Continue after the planned port trade."));
        var commandSender = new RecordingCommandSender();
        var opportunity = new AutonomousPortTradeOpportunity(
            PartnerSector: 2,
            TradeProduct.FuelOre,
            SellingExistingCargo: true)
        {
            FollowUpBuyProduct = TradeProduct.Organics,
            FollowUpPartnerSector = 2
        };
        using var worker = CreateWorker(
            eventHub,
            new RecordingSituationProvider(startingSituation),
            actionProvider,
            commandSender,
            new RecordingMoveTargetProvider([2, 3]),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            portTradeOpportunityProvider: new RecordingPortTradeOpportunityProvider(opportunity));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            DateTimeOffset promptAt = DateTimeOffset.UtcNow;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt, "Connected")));
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(1), "ServerPrompt", PromptSurface: "Command")));
            await WaitForCommandCountAsync(commandSender, 1);

            Assert.Equal(
                new GameCommandRequest(
                    GameCommand.TradeAtCurrentPort,
                    Product: TradeProduct.FuelOre)
                {
                    SellingExistingCargo = true,
                    FollowUpBuyProduct = TradeProduct.Organics,
                    AvailableCredits = 33_475
                },
                commandSender.Commands.Single());
            Assert.Equal(1, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static AutonomousTestWorker CreateWorker(
        ProxyGameEventHub eventHub,
        IGameSituationProvider situationProvider,
        IAutonomousTestActionProvider actionProvider,
        RecordingCommandSender commandSender,
        IAutonomousMoveTargetProvider? moveTargetProvider = null,
        bool allowGameActions = false,
        int maximumActionsPerSession = 1,
        IAutonomousActionKnowledgeProvider? actionKnowledgeProvider = null,
        IAutonomousActionObjectiveProvider? actionObjectiveProvider = null,
        IAutonomousMoveApprovalGate? moveApprovalGate = null,
        AutonomousTestWorkerStatusStore? statusStore = null,
        string modelName = "qwen3:8b",
        IAutonomousGameWorldProvider? gameWorldProvider = null,
        IAutonomousGameScriptRunner? gameScriptRunner = null,
        IAutonomousPortTradeOpportunityProvider? portTradeOpportunityProvider = null,
        IAgentStore? agentStore = null,
        IReactiveEventStore? reactiveEventStore = null,
        IAutonomousFedSpaceFastStartProvider? fedSpaceFastStartProvider = null,
        IAgentTeamStore? teamStore = null,
        string? teamId = null,
        string sessionName = "",
        ITacticalJournal? tacticalJournal = null,
        Microsoft.Extensions.Logging.ILogger<AutonomousTestWorker>? logger = null) =>
        new(
            "meridian",
            modelName,
            new Uri("http://localhost:11434/"),
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            logger ?? NullLogger<AutonomousTestWorker>.Instance,
            moveTargetProvider,
            allowGameActions,
            maximumActionsPerSession,
            actionKnowledgeProvider,
            actionObjectiveProvider,
            moveApprovalGate,
            statusStore,
            gameWorldProvider: gameWorldProvider,
            gameScriptRunner: gameScriptRunner,
            portTradeOpportunityProvider: portTradeOpportunityProvider,
            agentStore: agentStore,
            reactiveEventStore: reactiveEventStore,
            fedSpaceFastStartProvider: fedSpaceFastStartProvider,
            teamStore: teamStore,
            teamId: teamId,
            sessionName: sessionName,
            tacticalJournal: tacticalJournal);

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<AutonomousTestWorker>
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
    }

    private sealed class RecordingAgentTeamStore(IReadOnlyList<AgentTeamStatus> members)
        : IAgentTeamStore
    {
        public AgentTeamStatus? PublishedStatus { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpsertStatusAsync(
            AgentTeamStatus status,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PublishedStatus = status;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AgentTeamStatus>> GetRecentTeamMembersAsync(
            string teamId,
            string excludingAgentId,
            DateTimeOffset updatedSince,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(members);
        }
    }

    private sealed class RecordingAgentStore(AgentContainer agent) : IAgentStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<AgentContainer>> GetAgentsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentContainer>>([agent]);

        public Task<AgentContainer?> GetAgentAsync(
            string agentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentContainer?>(
                string.Equals(agentId, agent.AgentId, StringComparison.OrdinalIgnoreCase)
                    ? agent
                    : null);

        public Task SaveAgentAsync(
            AgentContainer value,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task AppendJournalEntryAsync(
            string agentId,
            AgentJournalEntry entry,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task MovementApprovalGatePublishesAndResolvesOnlyTheMatchingRequest()
    {
        var gate = new AutonomousMoveApprovalGate();
        var request = new AutonomousMoveApprovalRequest(
            "approval-1",
            "meridian",
            1,
            3,
            1,
            "Scout one adjacent sector.");

        var decision = gate.RequestApprovalAsync(request);

        Assert.Equal(request, gate.PendingRequest);
        Assert.True(gate.Resolve(request.ApprovalId, approved: true));
        Assert.True(await decision);
        Assert.Null(gate.PendingRequest);
        Assert.False(gate.Resolve(request.ApprovalId, approved: true));
    }

    private static GameSituationReport CreateEligibleSituation()
    {
        var now = DateTimeOffset.UtcNow;
        return new GameSituationReport(
            now,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Stale,
            "Command",
            now,
            null,
            ["Synchronization health"]);
    }

    private static GameSituationReport CreateMovementEligibleSituation()
    {
        var now = DateTimeOffset.UtcNow;
        return new GameSituationReport(
            now,
            GamePresenceState.Connected,
            GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy,
            "Command",
            now,
            new GameSnapshot(1, 1000, 5, null, now),
            []);
    }

    private static GameSituationReport CreateFuelOreBootstrapSituation()
    {
        GameSituationReport situation = CreateMovementEligibleSituation();
        return situation with
        {
            Snapshot = new GameSnapshot(
                2,
                40_000,
                5,
                null,
                situation.Snapshot!.ObservedAt)
            {
                HoldsEmpty = 18,
                HoldsTotal = 18,
                FuelOre = 0,
                HoloScannerInstalled = false,
                DensityScannerInstalled = false
            },
            IntegratedGameClient = new IntegratedGameClientSnapshot(
                DateTimeOffset.UtcNow,
                TerminalConnected: true,
                TwxDatabaseAvailable: true,
                ScriptServiceAvailable: true,
                SectorCount: 1_000,
                CurrentSector: 2,
                StarDockSector: 2,
                LastPortCimAt: null,
                RelevantSectors: [],
                RunningScripts: [],
                ScriptCapabilities: [])
        };
    }

    private sealed class RecordingSituationProvider(GameSituationReport situation) : IGameSituationProvider
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Captured { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            Captured.TrySetResult();
            return Task.FromResult(situation);
        }
    }

    private sealed class SequenceSituationProvider(params GameSituationReport[] situations)
        : IGameSituationProvider
    {
        private int _index;

        public int CallCount => Volatile.Read(ref _index);

        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            var index = Math.Min(Interlocked.Increment(ref _index) - 1, situations.Length - 1);
            return Task.FromResult(situations[index]);
        }
    }

    /// <summary>Returns the same ship at a Command prompt, stamped fresh on every capture.</summary>
    private sealed class FreshSnapshotSituationProvider(GameSnapshot snapshot) : IGameSituationProvider
    {
        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return Task.FromResult(new GameSituationReport(
                now,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                now,
                snapshot with { ObservedAt = now },
                []));
        }
    }

    private sealed class MutableSituationProvider(GameSituationReport defaultSituation)
        : IGameSituationProvider
    {
        private readonly ConcurrentQueue<GameSituationReport> _queuedSituations = new();

        public void Enqueue(GameSituationReport situation) => _queuedSituations.Enqueue(situation);

        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                _queuedSituations.TryDequeue(out GameSituationReport? situation)
                    ? situation
                    : defaultSituation);
        }
    }

    private sealed class SectorSequenceSituationProvider(params int[] sectors)
        : IGameSituationProvider
    {
        private int _index;

        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = Math.Min(Interlocked.Increment(ref _index) - 1, sectors.Length - 1);
            var observedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                new GameSnapshot(sectors[index], 1000, 5, null, observedAt),
                []));
        }
    }

    private sealed class RecordingActionProvider(AutonomousTestActionDecision decision)
        : IAutonomousTestActionProvider
    {
        private int _callCount;

        public string Id => "Ollama";
        public int CallCount => Volatile.Read(ref _callCount);
        public ModelConfiguration? ModelConfiguration { get; private set; }
        public AutonomousTestActionContext? ActionContext { get; private set; }

        public Task<AutonomousTestActionDecision> DecideAsync(
            ModelConfiguration configuration,
            AutonomousTestActionContext context,
            CancellationToken cancellationToken = default)
        {
            ModelConfiguration = configuration;
            ActionContext = context;
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(decision);
        }
    }

    private sealed class RecordingReactiveEventStore(IReadOnlyList<ReactiveEventRecord> records)
        : IReactiveEventStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveAsync(
            ReactiveEventRecord record,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ReactiveEventRecord>> GetRecentAsync(
            string? agentId = null,
            int limit = 100,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ReactiveEventRecord>>(
                records
                    .Where(record =>
                        agentId is null ||
                        string.Equals(record.Event.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
                    .Take(limit)
                    .ToArray());
        }
    }

    private sealed class SequenceActionProvider(params AutonomousTestActionDecision[] decisions)
        : IAutonomousTestActionProvider
    {
        private int _callCount;
        private readonly ConcurrentQueue<AutonomousTestActionContext> _actionContexts = new();

        public string Id => "Ollama";
        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyList<AutonomousTestActionContext> ActionContexts => _actionContexts.ToArray();

        public Task<AutonomousTestActionDecision> DecideAsync(
            ModelConfiguration configuration,
            AutonomousTestActionContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _actionContexts.Enqueue(context);
            var index = Math.Min(Interlocked.Increment(ref _callCount) - 1, decisions.Length - 1);
            return Task.FromResult(decisions[index]);
        }
    }

    [Fact]
    public async Task FundedHoloShipTravelsMultiHopRouteToRefurbWithoutPilotCalls()
    {
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender();
        var warps = new Dictionary<int, IReadOnlyList<int>>
        {
            [10] = [11, 20],
            [11] = [10, 12],
            [12] = [11, 13],
            [13] = [12],
            [20] = [10]
        };
        var actionProvider = new SequenceActionProvider(
            new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold."));
        using var worker = CreateWorker(
            eventHub,
            new MoveTrackingSituationProvider(10, commandSender),
            actionProvider,
            commandSender,
            new SectorMoveTargetProvider(warps),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Upgrade the ship.", "The refurb budget is verified.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new GraphGameWorldProvider(warps, starDockSector: 13));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await DriveUntilMovesAsync(eventHub, commandSender, expectedMoves: 3);

            Assert.Equal(
                [11, 12, 13],
                commandSender.Commands
                    .Where(command => command.Command == GameCommand.MoveToSector)
                    .Select(command => command.TargetSector ?? 0)
                    .ToArray());
            Assert.Equal(0, actionProvider.CallCount);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)] // the move paid the toll; its prompt event was still queued
    [InlineData(false)] // answered now: the route is planned afresh, as before
    public async Task ATripGoesOnAfterATollTheMoveAlreadyPaid(bool alreadyAnswered)
    {
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender { EncountersAlreadyAnswered = alreadyAnswered };
        var logger = new RecordingLogger();
        var warps = new Dictionary<int, IReadOnlyList<int>>
        {
            [10] = [11],
            [11] = [10, 12],
            [12] = [11, 13],
            [13] = [12]
        };
        using var worker = CreateWorker(
            eventHub,
            new MoveTrackingSituationProvider(10, commandSender),
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold.")),
            commandSender,
            new SectorMoveTargetProvider(warps),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Upgrade the ship.", "The refurb budget is verified.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new GraphGameWorldProvider(warps, starDockSector: 13),
            logger: logger);
        int Moves() => commandSender.Commands.Count(command => command.Command == GameCommand.MoveToSector);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await DriveUntilMovesAsync(eventHub, commandSender, expectedMoves: 1);
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", CurrentSector: 10, PromptSurface: "FighterEncounter")));
            for (int prompt = 0; prompt < 20 && Moves() < 3; prompt++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
                await Task.Delay(100);
            }

            Assert.Contains(commandSender.Commands, command => command.Command == GameCommand.ResolveFighterEncounter);
            Assert.Equal(3, Moves());
            Assert.Equal(alreadyAnswered ? 0 : 1, logger.Lines.Count(line => line.Contains("encounter interrupted the route")));
            // A paid toll leaves the way back open (corp-d's only road from home, 2026-12-27 10:15).
            var shunned = (System.Collections.IDictionary)typeof(AutonomousTestWorker)
                .GetField("_combatSectors", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(worker)!;
            Assert.False(shunned.Contains(10)); // and FedSpace is never closed by an encounter
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(191_000_000L, true)]  // corp-a, 2026-12-26 17:23
    [InlineData(8_500_000L, false)]   // the reserve is not for planets
    [InlineData(null, false)]         // a new corp has no treasury: its mates pay
    public void TheCeoAsksItsMatesForPlanetMoneyOnlyWhenTheTreasuryCannotPay(long? treasury, bool pays) =>
        Assert.Equal(pays, AutonomousTestWorker.TreasuryPaysPlanetWork(treasury, 8_000_000));

    [Theory]
    [InlineData(true, 3)]  // boxed in: the planned way past the avoid list is flown to its end
    [InlineData(false, 0)] // an ordinary trip never enters an avoided sector
    public async Task ATripPlannedPastTheAvoidListGoesOnAfterItsFirstHop(bool boxedIn, int expectedMoves)
    {
        // Both CEOs, 2026-12-26 16:55: one hop out, "no known route remains from sector 7", the farm closed for ten minutes.
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender();
        var logger = new RecordingLogger();
        var warps = new Dictionary<int, IReadOnlyList<int>>
        {
            [10] = [11],
            [11] = [10, 12],
            [12] = [11, 13],
            [13] = [12]
        };
        using var worker = CreateWorker(
            eventHub,
            new MoveTrackingSituationProvider(10, commandSender),
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold.")),
            commandSender,
            new SectorMoveTargetProvider(warps),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Upgrade the ship.", "The refurb budget is verified.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new GraphGameWorldProvider(warps, starDockSector: 13),
            logger: logger);
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var avoided = (System.Collections.Concurrent.ConcurrentDictionary<int, byte>)
            typeof(AutonomousTestWorker).GetField("_serverAvoidedSectors", hidden)!.GetValue(worker)!;
        avoided[12] = 0;
        if (boxedIn)
        {
            typeof(AutonomousTestWorker).GetField("_relaxRoutesUntil", hidden)!.SetValue(worker, DateTimeOffset.UtcNow.AddMinutes(10));
        }
        int Moves() => commandSender.Commands.Count(command => command.Command == GameCommand.MoveToSector);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (int prompt = 0; prompt < 20 && Moves() < 3; prompt++)
            {
                eventHub.TryPublish(new ProxySessionEvent(
                    "meridian", new ProxyGameEvent(DateTimeOffset.UtcNow, "ServerPrompt", PromptSurface: "Command")));
                await Task.Delay(100);
            }

            Assert.Equal(expectedMoves, Moves());
            Assert.DoesNotContain(logger.Lines, line => line.Contains("no known route remains"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void OnlyAnEncounterTheShipIsNotThroughStopsItsTrip()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow, met = started.AddSeconds(5);
        Assert.True(AutonomousTestWorker.EncounterStopsTrip(met, null, started)); // also a retreat, which clears the mark
        Assert.False(AutonomousTestWorker.EncounterStopsTrip(met, met, started));
        Assert.True(AutonomousTestWorker.EncounterStopsTrip(met.AddSeconds(5), met, started)); // a later one
        Assert.False(AutonomousTestWorker.EncounterStopsTrip(started.AddSeconds(-5), null, started));
        Assert.False(AutonomousTestWorker.EncounterStopsTrip(null, null, started));
    }

    [Fact]
    public async Task TravelRoutineStopsBeforeHazardousHop()
    {
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender();
        var warps = new Dictionary<int, IReadOnlyList<int>>
        {
            [10] = [11],
            [11] = [10, 12],
            [12] = [11, 13],
            [13] = [12]
        };
        using var worker = CreateWorker(
            eventHub,
            new MoveTrackingSituationProvider(10, commandSender),
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold.")),
            commandSender,
            new SectorMoveTargetProvider(warps),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Upgrade the ship.", "The refurb budget is verified.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new GraphGameWorldProvider(warps, starDockSector: 13, hazardousSectors: new HashSet<int> { 12 }));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await DriveUntilMovesAsync(eventHub, commandSender, expectedMoves: 2);

            Assert.DoesNotContain(
                commandSender.Commands,
                command => command.Command == GameCommand.MoveToSector && command.TargetSector == 12);
            Assert.Contains(
                commandSender.Commands,
                command => command.Command == GameCommand.MoveToSector && command.TargetSector == 11);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(13, false, 0)] // the destination itself is hostile
    [InlineData(11, false, 0)] // the only way there is hostile
    [InlineData(11, true, 3)] // hostile, but there is a way round
    public async Task ATripRefusedAsHostileIsNotStartedAgainUnlessThereIsAWayRound(int hostile, bool wayRound, int expectedMoves)
    {
        var eventHub = new ProxyGameEventHub();
        var commandSender = new RecordingCommandSender();
        var journal = new RecordingTacticalJournal();
        var warps = new Dictionary<int, IReadOnlyList<int>>
        {
            [10] = hostile == 13 ? [13, 20] : [11, 20],
            [11] = [10, 13],
            [13] = [11, 21],
            [20] = wayRound ? [10, 21] : [10],
            [21] = [20, 13]
        };
        using var worker = CreateWorker(
            eventHub,
            // Enough fighters that the trip planner goes through hostile sectors when nothing else is left.
            new MoveTrackingSituationProvider(10, commandSender, fighters: 65_000),
            new SequenceActionProvider(new AutonomousTestActionDecision(AutonomousTestAction.None, "Hold.")),
            commandSender,
            new SectorMoveTargetProvider(warps),
            allowGameActions: true,
            maximumActionsPerSession: AutonomousTestWorker.UnlimitedActionsPerSession,
            actionObjectiveProvider: new RecordingActionObjectiveProvider(
                new AutonomousActionObjective("Upgrade the ship.", "The refurb budget is verified.")),
            moveApprovalGate: new ImmediateMoveApprovalGate(),
            gameWorldProvider: new GraphGameWorldProvider(warps, starDockSector: 13),
            gameScriptRunner: new HostileTerritoryScriptRunner(hostile),
            tacticalJournal: journal);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await DriveUntilMovesAsync(eventHub, commandSender, Math.Max(expectedMoves, 1), prompts: 10);

            Assert.Equal(
                wayRound ? [20, 21, 13] : Array.Empty<int>(),
                commandSender.Commands
                    .Where(command => command.Command == GameCommand.MoveToSector)
                    .Select(command => command.TargetSector ?? 0)
                    .ToArray());
            Assert.Single(journal.Events, item => item.Evidence is MovementEvidence { Reason: "HostileTerritory" });
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static async Task DriveUntilMovesAsync(
        ProxyGameEventHub eventHub,
        RecordingCommandSender commandSender,
        int expectedMoves,
        int prompts = 30)
    {
        DateTimeOffset promptAt = DateTimeOffset.UtcNow;
        eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(promptAt, "Connected")));
        for (int prompt = 1; prompt <= prompts; prompt++)
        {
            int before = commandSender.Commands.Count;
            eventHub.TryPublish(new ProxySessionEvent(
                "meridian",
                new ProxyGameEvent(promptAt.AddMilliseconds(prompt), "ServerPrompt", PromptSurface: "Command")));
            using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            try
            {
                while (commandSender.Commands.Count == before)
                {
                    await Task.Delay(10, wait.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }

            if (commandSender.Commands.Count(command => command.Command == GameCommand.MoveToSector) >= expectedMoves)
            {
                return;
            }
        }
    }

    /// <summary>Reports the ship in the sector of the last recorded move, funded and with a verified Holo Scanner.</summary>
    private sealed class MoveTrackingSituationProvider(int startSector, RecordingCommandSender commandSender, int fighters = 2_000)
        : IGameSituationProvider
    {
        public Task<GameSituationReport> CaptureSituationAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int sector = commandSender.Commands
                .Where(command => command.Command == GameCommand.MoveToSector)
                .Select(command => command.TargetSector ?? 0)
                .LastOrDefault(startSector);
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            var snapshot = new GameSnapshot(
                sector,
                2_400_000,
                500,
                new Ship("Meridian", string.Empty, "Merchant Cruiser", sector, fighters, observedAt),
                observedAt)
            {
                HoldsEmpty = 85,
                HoldsTotal = 85,
                Shields = 0,
                HoloScannerInstalled = true,
                DensityScannerInstalled = true
            };
            return Task.FromResult(new GameSituationReport(
                observedAt,
                GamePresenceState.Connected,
                GameAuthenticationState.Authenticated,
                GameSynchronizationState.Healthy,
                "Command",
                observedAt,
                snapshot,
                []));
        }
    }

    /// <summary>A small warp graph with breadth-first routing; StarDock is the only refurb port.</summary>
    private sealed class GraphGameWorldProvider(
        IReadOnlyDictionary<int, IReadOnlyList<int>> warps,
        int starDockSector,
        IReadOnlySet<int>? hazardousSectors = null)
        : IAutonomousGameWorldProvider
    {
        public IReadOnlyList<int> SmallTolls { get; init; } = [];

        public Task<bool> IsSmallTollSectorAsync(int sector, CancellationToken cancellationToken = default) => Task.FromResult(SmallTolls.Contains(sector));

        public Task<int?> GetStarDockSectorAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(starDockSector);

        public Task<int?> GetNextSectorTowardStarDockAsync(int currentSector, CancellationToken cancellationToken = default) =>
            GetNextSectorTowardSectorAsync(currentSector, starDockSector, cancellationToken);

        public Task<int?> GetNextSectorTowardSectorAsync(
            int currentSector,
            int targetSector,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<int> route = FindRoute(currentSector, targetSector);
            return Task.FromResult<int?>(route.Count > 1 ? route[1] : null);
        }

        public Task<bool> HasFreshOwnedFighterInSectorAsync(int sector, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool?> IsFederationSpaceAsync(int sector, CancellationToken cancellationToken = default) =>
            Task.FromResult<bool?>(false);

        public Task<int?> GetCurrentRefurbPortClassAsync(int sector, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(sector == starDockSector ? 9 : null);

        public Task<int?> GetNextSectorTowardNearestRefurbPortAsync(
            int currentSector,
            CancellationToken cancellationToken = default) =>
            GetNextSectorTowardSectorAsync(currentSector, starDockSector, cancellationToken);

        public Task<IReadOnlyList<int>> GetRouteAsync(
            int currentSector,
            int targetSector,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FindRoute(currentSector, targetSector));

        public Task<IReadOnlyList<int>> GetRouteAvoidingAsync(
            int currentSector,
            int targetSector,
            IReadOnlySet<int> avoidSectors,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FindRoute(currentSector, targetSector, avoidSectors));

        public Task<IReadOnlyList<int>> GetRouteThroughHostilesAsync(
            int currentSector,
            int targetSector,
            IReadOnlySet<int> avoidSectors,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FindRoute(currentSector, targetSector, avoidSectors));

        public Task<int?> GetNearestRefurbPortSectorAsync(int currentSector, CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(currentSector == starDockSector ? null : starDockSector);

        public Task<bool> IsSectorHazardousAsync(int sector, CancellationToken cancellationToken = default) =>
            Task.FromResult(hazardousSectors?.Contains(sector) == true);

        private IReadOnlyList<int> FindRoute(int origin, int target, IReadOnlySet<int>? avoid = null)
        {
            var previous = new Dictionary<int, int> { [origin] = origin };
            var queue = new Queue<int>([origin]);
            while (queue.TryDequeue(out int sector) && sector != target)
            {
                foreach (int next in warps.GetValueOrDefault(sector) ?? [])
                {
                    if ((next == target || avoid?.Contains(next) != true) && previous.TryAdd(next, sector))
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            if (!previous.ContainsKey(target))
            {
                return [];
            }

            var route = new List<int> { target };
            while (route[^1] != origin)
            {
                route.Add(previous[route[^1]]);
            }

            route.Reverse();
            return route;
        }
    }

    private sealed class RecordingMoveTargetProvider(
        IReadOnlyList<int> adjacentSectors,
        IReadOnlyList<AdjacentSectorKnowledge>? knowledge = null,
        bool requiresCurrentSectorDisplayBeforeMovement = false)
        : IAutonomousMoveTargetProvider
    {
        public bool RequiresCurrentSectorDisplayBeforeMovement =>
            requiresCurrentSectorDisplayBeforeMovement;

        public Task<IReadOnlyList<int>> GetFreshAdjacentSectorIdsAsync(
            int? currentSector,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(adjacentSectors);

        public Task<IReadOnlyList<AdjacentSectorKnowledge>> GetSectorKnowledgeAsync(
            IReadOnlyList<int> sectorIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(knowledge ?? Array.Empty<AdjacentSectorKnowledge>());
    }

    private sealed class SectorMoveTargetProvider(
        IReadOnlyDictionary<int, IReadOnlyList<int>> adjacentSectorsByOrigin)
        : IAutonomousMoveTargetProvider
    {
        public Task<IReadOnlyList<int>> GetFreshAdjacentSectorIdsAsync(
            int? currentSector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                currentSector is { } sectorId &&
                adjacentSectorsByOrigin.TryGetValue(sectorId, out var adjacentSectors)
                    ? adjacentSectors
                    : (IReadOnlyList<int>)Array.Empty<int>());
        }

        public Task<IReadOnlyList<AdjacentSectorKnowledge>> GetSectorKnowledgeAsync(
            IReadOnlyList<int> sectorIds,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<AdjacentSectorKnowledge>>([]);
        }
    }

    private sealed class RecordingActionKnowledgeProvider(
        IReadOnlyList<AutonomousActionKnowledgeItem> knowledge)
        : IAutonomousActionKnowledgeProvider
    {
        public Task<IReadOnlyList<AutonomousActionKnowledgeItem>> GetRelevantKnowledgeAsync(
            string agentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(knowledge);
    }

    private sealed class RecordingActionObjectiveProvider(AutonomousActionObjective? objective)
        : IAutonomousActionObjectiveProvider
    {
        public ConcurrentQueue<string> RequestedReasons { get; } = new();

        public Task<AutonomousActionObjective?> GetOrCreateActiveObjectiveAsync(
            string agentId,
            GameSnapshot snapshot,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(objective);

        public void RequestStrategicReview(string agentId, string reason) =>
            RequestedReasons.Enqueue(reason);
    }

    private sealed class RecordingCommandSender :
        IGameCommandSender,
        IAutonomousPortTradePromptRecovery
    {
        public ConcurrentQueue<GameCommandRequest> Commands { get; } = new();
        public GameCommand? FailCommand { get; init; }
        public string FailMessage { get; init; } = "Simulated port-command interruption.";
        public bool EncountersAlreadyAnswered { get; init; }
        public bool PortTradesAlreadyAnswered { get; init; }
        public ConcurrentQueue<DateTimeOffset> UntrackedPortTradePrompts { get; } = new();
        public ConcurrentQueue<TradeProduct?> UntrackedFollowUpBuyProducts { get; } = new();
        public ConcurrentQueue<long?> UntrackedAvailableCredits { get; } = new();
        public ConcurrentQueue<TradeProduct?> UntrackedRequestedProducts { get; } = new();
        public ConcurrentQueue<bool> UntrackedSellingExistingCargo { get; } = new();
        public TaskCompletionSource Sent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StatusRequestSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PortTradeRecoveryRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondPortTradeRecoveryRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SendAsync(
            string agentId,
            GameCommandRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.ObserveMovement is { } observe)
            {
                observe(MovementPhase.MoveKeyAttempted);
                observe(MovementPhase.MoveKeyAccepted);
                observe(MovementPhase.SectorPromptObserved);
                observe(MovementPhase.TargetAttempted);
                observe(MovementPhase.TargetAccepted);
                request = request with { ObserveMovement = null };
            }
            Commands.Enqueue(request);
            Sent.TrySetResult();
            if (request.Command == GameCommand.RequestShipInformation)
            {
                StatusRequestSent.TrySetResult();
            }
            if (request.Command == GameCommand.ResolveFighterEncounter && EncountersAlreadyAnswered)
            {
                throw new FighterEncounterAnsweredException("Simulated later prompt.");
            }
            if (request.Command == FailCommand)
            {
                throw new InvalidOperationException(FailMessage);
            }

            return Task.CompletedTask;
        }

        public Task RecoverUntrackedPortTradeAsync(
            string agentId,
            DateTimeOffset promptObservedAt,
            TradeProduct? followUpBuyProduct = null,
            CancellationToken cancellationToken = default,
            long? availableCredits = null,
            TradeProduct? requestedProduct = null,
            bool sellingExistingCargo = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UntrackedPortTradePrompts.Enqueue(promptObservedAt);
            UntrackedFollowUpBuyProducts.Enqueue(followUpBuyProduct);
            UntrackedAvailableCredits.Enqueue(availableCredits);
            UntrackedRequestedProducts.Enqueue(requestedProduct);
            UntrackedSellingExistingCargo.Enqueue(sellingExistingCargo);
            if (UntrackedPortTradePrompts.Count == 1)
            {
                PortTradeRecoveryRequested.TrySetResult();
            }
            else if (UntrackedPortTradePrompts.Count == 2)
            {
                SecondPortTradeRecoveryRequested.TrySetResult();
            }

            return PortTradesAlreadyAnswered
                ? Task.FromException(new PortTradeAnsweredException("Simulated later prompt."))
                : Task.CompletedTask;
        }
    }

    private sealed class FixedGameWorldProvider(
        int? starDockSector,
        int? nextSector = null,
        bool hasOwnedFighter = false,
        int? currentRefurbPortClass = null,
        bool? isFederationSpace = null)
        : IAutonomousGameWorldProvider
    {
        public Task<int?> GetStarDockSectorAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(starDockSector);
        }

        public Task<int?> GetNextSectorTowardStarDockAsync(
            int currentSector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(nextSector);
        }

        public Task<int?> GetNextSectorTowardSectorAsync(
            int currentSector,
            int targetSector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(nextSector);
        }

        public Task<bool> HasFreshOwnedFighterInSectorAsync(
            int sector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(hasOwnedFighter);
        }

        public Task<bool?> IsFederationSpaceAsync(
            int sector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(isFederationSpace);
        }

        public Task<int?> GetNextSectorTowardNearestRefurbPortAsync(
            int currentSector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<int?>(nextSector);
        }

        public Task<int?> GetCurrentRefurbPortClassAsync(
            int sector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(currentRefurbPortClass);
        }
    }

    private sealed class RecordingPortTradeOpportunityProvider(
        AutonomousPortTradeOpportunity? opportunity)
        : IAutonomousPortTradeOpportunityProvider
    {
        public Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
            int currentSector,
            int? previousSector,
            int? nextSector,
            GameSnapshot snapshot,
            CancellationToken cancellationToken = default,
            IReadOnlySet<int>? excludedTradeSectors = null,
            TradeProduct? preferredProduct = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(opportunity);
        }
    }

    private sealed class RecordingFedSpaceFastStartProvider(
        int? nextSweepSector,
        AutonomousPortTradeOpportunity? tradeOpportunity = null)
        : IAutonomousFedSpaceFastStartProvider
    {
        public IReadOnlySet<int> LastVisitedSectors { get; private set; } = new HashSet<int>();
        public int SweepCallCount { get; private set; }

        public Task<int?> GetNextFedSpaceSweepSectorAsync(
            int currentSector,
            IReadOnlySet<int> visitedSectors,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SweepCallCount++;
            LastVisitedSectors = new HashSet<int>(visitedSectors);
            return Task.FromResult(nextSweepSector);
        }

        public Task<AutonomousPortTradeOpportunity?> GetFedSpaceTradeOpportunityAsync(
            int currentSector,
            int? nextSector,
            GameSnapshot snapshot,
            IReadOnlySet<int> excludedTradeSectors,
            TradeProduct? preferredProduct = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(tradeOpportunity);
        }

        public Task<int?> GetNextSectorTowardFedSpaceTradeTargetAsync(
            int currentSector,
            int targetSector,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<int?>(currentSector == targetSector ? null : targetSector);
        }
    }

    private sealed class PreferenceSensitivePortTradeOpportunityProvider
        : IAutonomousPortTradeOpportunityProvider
    {
        public ConcurrentQueue<TradeProduct?> PreferredProducts { get; } = new();

        public Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
            int currentSector,
            int? previousSector,
            int? nextSector,
            GameSnapshot snapshot,
            CancellationToken cancellationToken = default,
            IReadOnlySet<int>? excludedTradeSectors = null,
            TradeProduct? preferredProduct = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PreferredProducts.Enqueue(preferredProduct);
            TradeProduct product = preferredProduct ?? TradeProduct.Equipment;
            return Task.FromResult<AutonomousPortTradeOpportunity?>(
                new AutonomousPortTradeOpportunity(2, product, SellingExistingCargo: false));
        }
    }

    private sealed class SequencePortTradeOpportunityProvider(
        params AutonomousPortTradeOpportunity?[] opportunities)
        : IAutonomousPortTradeOpportunityProvider
    {
        private int _index;

        public Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
            int currentSector,
            int? previousSector,
            int? nextSector,
            GameSnapshot snapshot,
            CancellationToken cancellationToken = default,
            IReadOnlySet<int>? excludedTradeSectors = null,
            TradeProduct? preferredProduct = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = Math.Min(Interlocked.Increment(ref _index) - 1, opportunities.Length - 1);
            return Task.FromResult(opportunities[index]);
        }
    }

    /// <summary>A session whose latest scan shows a race holding one sector.</summary>
    private sealed class HostileTerritoryScriptRunner(int hostileSector) : RecordingGameScriptRunner, IAutonomousCombatOperations
    {
        public CombatEncounterState ReadCombatEncounter(string agentId) => new(null, null, null, null, false);

        public Task<CombatRoundResult> AttackAlienAsync(string agentId, int fighters, CancellationToken cancellationToken = default,
            string? targetName = null, int? expectedEnemyFighters = null) => throw new NotSupportedException();

        public IReadOnlyList<int> ReadHostileTerritorySectors(string agentId) => [hostileSector];
    }

    private class RecordingGameScriptRunner(
        Action? afterCimRefresh = null,
        Exception? cimRefreshException = null) :
        IAutonomousGameScriptRunner,
        IAutonomousGameCimRefresher
    {
        private int _isRunning;
        private int _isDockShopperRunning;
        private int _dockShopperStartCount;
        private int _cimRefreshCount;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DockShopperStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DockShopperRetried { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DockShopperStartCount => Volatile.Read(ref _dockShopperStartCount);
        public TaskCompletionSource StatusChecked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CimRefreshed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<char> DockShopperInputs { get; } = new();
        public ConcurrentQueue<AutonomousRefurbUpgrade> RefurbUpgrades { get; } = new();
        public TaskCompletionSource RefurbMenuOpened { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RefurbPurchaseExecuted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CimRefreshCount => Volatile.Read(ref _cimRefreshCount);

        public Task StartWorldTradeModeAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _isRunning, 1);
            Started.TrySetResult();
            return Task.CompletedTask;
        }

        public Task StopWorldTradeModeAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _isRunning, 0);
            Stopped.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<bool> IsWorldTradeModeRunningAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StatusChecked.TrySetResult();
            return Task.FromResult(Volatile.Read(ref _isRunning) != 0);
        }

        public Task StartStarDockShopperAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _isDockShopperRunning, 1);
            if (Interlocked.Increment(ref _dockShopperStartCount) > 1)
            {
                DockShopperRetried.TrySetResult();
            }
            DockShopperStarted.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<bool> IsStarDockShopperRunningAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Volatile.Read(ref _isDockShopperRunning) != 0);
        }

        public Task SendStarDockShopperInputAsync(
            string agentId,
            char input,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DockShopperInputs.Enqueue(input);
            return Task.CompletedTask;
        }

        public Task<AutonomousRefurbQuote> OpenRefurbMenuAsync(
            string agentId,
            int currentSector,
            int portClass,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RefurbMenuOpened.TrySetResult();
            return Task.FromResult(new AutonomousRefurbQuote(
                currentSector,
                portClass,
                100_000,
                5,
                10,
                100,
                10,
                100,
                DateTimeOffset.UtcNow));
        }

        public Task ExecuteRefurbUpgradeAsync(
            string agentId,
            AutonomousRefurbUpgrade upgrade,
            AutonomousRefurbQuote quote,
            long synchronizedCredits,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Decrement(ref _refurbFailuresRemaining) >= 0)
            {
                throw new InvalidOperationException(
                    "The Refurb quote is no longer fresh; inspect the menu again before purchasing.");
            }
            RefurbUpgrades.Enqueue(upgrade);
            RefurbPurchaseExecuted.TrySetResult();
            return Task.CompletedTask;
        }

        private int _refurbFailuresRemaining;
        private int _refurbMenuCloseCount;

        public int RefurbMenuCloseCount => Volatile.Read(ref _refurbMenuCloseCount);

        public void FailNextRefurbPurchases(int count) =>
            Volatile.Write(ref _refurbFailuresRemaining, count);

        public Task CloseRefurbMenuAsync(
            string agentId,
            int portClass,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _refurbMenuCloseCount);
            return Task.CompletedTask;
        }

        public void SetDockShopperRunning(bool isRunning) =>
            Volatile.Write(ref _isDockShopperRunning, isRunning ? 1 : 0);

        public Task RefreshCimAsync(
            string agentId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _cimRefreshCount);
            if (cimRefreshException is not null)
            {
                throw cimRefreshException;
            }

            afterCimRefresh?.Invoke();
            CimRefreshed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class MutablePortCimOpportunityProvider(bool isFresh) :
        IAutonomousPortTradeOpportunityProvider,
        IAutonomousPortCimFreshnessProvider
    {
        private int _isFresh = isFresh ? 1 : 0;

        public bool IsPortCimFresh() => Volatile.Read(ref _isFresh) != 0;

        public void MarkFresh() => Volatile.Write(ref _isFresh, 1);

        public Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
            int currentSector,
            int? previousSector,
            int? nextSector,
            GameSnapshot snapshot,
            CancellationToken cancellationToken = default,
            IReadOnlySet<int>? excludedTradeSectors = null,
            TradeProduct? preferredProduct = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }
    }

    private sealed class FixedLoginCredentialProvider(AutonomousGameLoginCredentials credentials)
        : IAutonomousGameLoginCredentialProvider
    {
        public AutonomousGameLoginCredentials? GetCredentials(string agentId) => credentials;
    }

    private sealed class RecordingLoginIdentityProvider : IAutonomousLoginIdentityProvider
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public Task<string> ChooseServerLoginNameAsync(
            ModelConfiguration configuration,
            AutonomousLoginIdentityContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("login-name");
            return Task.FromResult("Meridian");
        }

        public Task<string> ChooseTraderAliasAsync(
            ModelConfiguration configuration,
            AutonomousLoginIdentityContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("trader-alias");
            return Task.FromResult("StarMap");
        }

        public Task<string> ChooseShipNameAsync(
            ModelConfiguration configuration,
            AutonomousLoginIdentityContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("ship-name");
            return Task.FromResult("Starward Crown");
        }

        public Task<string> ChooseHomePlanetNameAsync(
            ModelConfiguration configuration,
            AutonomousLoginIdentityContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("home-planet-name");
            return Task.FromResult("New Terra");
        }

        public Task<string> GenerateGamePasswordAsync(
            ModelConfiguration configuration,
            AutonomousLoginIdentityContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult("NovaPass42");
    }

    private sealed class RecordingLoginInputSender : IAutonomousGameLoginInputSender
    {
        public ConcurrentQueue<string> Inputs { get; } = new();
        public TaskCompletionSource InputSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendLoginInputAsync(
            string agentId,
            ReadOnlyMemory<byte> input,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inputs.Enqueue(Encoding.ASCII.GetString(input.Span));
            InputSent.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static async Task WaitForActivityAsync(
        AutonomousTestWorkerStatusStore statusStore,
        string expectedActivity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!string.Equals(
                   statusStore.GetStatus("meridian").Activity,
                   expectedActivity,
                   StringComparison.Ordinal))
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForLoginInputCountAsync(
        RecordingLoginInputSender loginInputSender,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (loginInputSender.Inputs.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForCommandCountAsync(
        RecordingCommandSender commandSender,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (commandSender.Commands.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForDockShopperInputCountAsync(
        RecordingGameScriptRunner scriptRunner,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (scriptRunner.DockShopperInputs.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForActionCallCountAsync(
        SequenceActionProvider actionProvider,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (actionProvider.CallCount < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForActionCallCountAsync(
        RecordingActionProvider actionProvider,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (actionProvider.CallCount < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class PendingMoveApprovalGate : IAutonomousMoveApprovalGate
    {
        private readonly TaskCompletionSource<bool> _decision =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public AutonomousMoveApprovalRequest? PendingRequest { get; private set; }
        public TaskCompletionSource<AutonomousMoveApprovalRequest> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> RequestApprovalAsync(
            AutonomousMoveApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            PendingRequest = request;
            Requested.TrySetResult(request);
            return _decision.Task.WaitAsync(cancellationToken);
        }

        public bool Resolve(string approvalId, bool approved) =>
            PendingRequest is { } request &&
            string.Equals(request.ApprovalId, approvalId, StringComparison.Ordinal) &&
            _decision.TrySetResult(approved);

        public void Resolve(bool approved) => _decision.TrySetResult(approved);
    }

    private sealed class ImmediateMoveApprovalGate(Action? onRequest = null) : IAutonomousMoveApprovalGate
    {
        public AutonomousMoveApprovalRequest? PendingRequest => null;

        public Task<bool> RequestApprovalAsync(
            AutonomousMoveApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            onRequest?.Invoke();
            return Task.FromResult(true);
        }

        public bool Resolve(string approvalId, bool approved) => false;
    }

    [Fact]
    public void ACapturedAlienIsNoLongerAThreatOnTheDisplayFromBeforeTheFight()
    {
        // Corp-a's capture pilot, 2026-12-26 13:41: it took the Negh'Var, then fled "37,767 fighters" and left the prize behind.
        DateTimeOffset shown = new(2026, 12, 26, 13, 40, 58, TimeSpan.Zero);
        SectorAlien taken = new("Klingon", "Dread Pirate", "Tan'ket", 37_767, "Klingon Negh'Var FlagShip");
        SectorAlien other = new("Klingon", "Menace", "Kor'loth", 50_000, "Klingon Negh'Var FlagShip");
        var scan = new SectorAlienScan(7882, false, shown, [taken, other]);
        var beaten = new Dictionary<string, DateTimeOffset> { ["Dread Pirate Tan'ket"] = shown.AddSeconds(4) };

        Assert.Equal([other], AutonomousTestWorker.WithoutBeaten(scan, beaten).Aliens);
        // A display from after the fight is believed: aliens can return under the same name.
        Assert.Equal(2, AutonomousTestWorker.WithoutBeaten(scan with { SeenAt = shown.AddMinutes(5) }, beaten).Aliens.Count);
        Assert.Equal("Not fleeing: Tan'ket is gone on a fresh scan", AutonomousTestWorker.NotFleeingText("Tan'ket", []));
        Assert.Contains("15,590", AutonomousTestWorker.NotFleeingText("Tan'ket", [taken with { Fighters = 15_590 }]));
    }
}
