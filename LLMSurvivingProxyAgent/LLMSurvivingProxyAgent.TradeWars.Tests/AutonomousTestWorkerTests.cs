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
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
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

    [Fact]
    public async Task SendsMovementOnlyToAStillAdjacentSectorFromAHealthySnapshot()
    {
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
            moveApprovalGate: moveApprovalGate);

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

            moveApprovalGate.Resolve(approved: true);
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
            new RecordingMoveTargetProvider([172]),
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
            Assert.Equal([172], actionProvider.ActionContext.AvailableAdjacentSectors);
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

    [Fact]
    public async Task ExploresFromStarDockWhenNoScannerFundingTradeExists()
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
                [172, 750],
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
            Assert.Equal(1, actionProvider.CallCount);
            Assert.True(actionProvider.ActionContext!.ExplorationRequired);
            Assert.Equal([172, 750], actionProvider.ActionContext.AvailableAdjacentSectors);
            Assert.StartsWith("Explore an adjacent sector", actionProvider.ActionContext.ActiveObjective?.Goal, StringComparison.Ordinal);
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

    [Fact]
    public async Task WaitsForMovementToSettleWhenFreshSnapshotStillShowsOrigin()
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
            statusStore: statusStore);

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
    public async Task RefreshesStalePortCimThenContinuesPlanningWithCarriedCargo()
    {
        var eventHub = new ProxyGameEventHub();
        var statusStore = new AutonomousTestWorkerStatusStore();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        GameSituationReport situation = CreateMovementEligibleSituation() with
        {
            Snapshot = new GameSnapshot(1, 730, 5, null, observedAt)
            {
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
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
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
            moveTargetProvider: new RecordingMoveTargetProvider([550]),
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

    [Fact]
    public async Task SellsCarriedCargoAtStarDockWithoutWaitingForStalePortCim()
    {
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
            statusStore: statusStore);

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
        string sessionName = "") =>
        new(
            "meridian",
            modelName,
            new Uri("http://localhost:11434/"),
            eventHub,
            situationProvider,
            actionProvider,
            commandSender,
            NullLogger<AutonomousTestWorker>.Instance,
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
            sessionName: sessionName);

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

    private static async Task DriveUntilMovesAsync(
        ProxyGameEventHub eventHub,
        RecordingCommandSender commandSender,
        int expectedMoves)
    {
        DateTimeOffset promptAt = DateTimeOffset.UtcNow;
        eventHub.TryPublish(new ProxySessionEvent("meridian", new ProxyGameEvent(promptAt, "Connected")));
        for (int prompt = 1; prompt <= 30; prompt++)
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
    private sealed class MoveTrackingSituationProvider(int startSector, RecordingCommandSender commandSender)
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
                new Ship("Meridian", string.Empty, "Merchant Cruiser", sector, 2_000, observedAt),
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
            Commands.Enqueue(request);
            Sent.TrySetResult();
            if (request.Command == GameCommand.RequestShipInformation)
            {
                StatusRequestSent.TrySetResult();
            }
            if (request.Command == FailCommand)
            {
                throw new InvalidOperationException("Simulated port-command interruption.");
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

            return Task.CompletedTask;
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

    private sealed class RecordingGameScriptRunner(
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (loginInputSender.Inputs.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForCommandCountAsync(
        RecordingCommandSender commandSender,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (commandSender.Commands.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForDockShopperInputCountAsync(
        RecordingGameScriptRunner scriptRunner,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (scriptRunner.DockShopperInputs.Count < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForActionCallCountAsync(
        SequenceActionProvider actionProvider,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (actionProvider.CallCount < expectedCount)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitForActionCallCountAsync(
        RecordingActionProvider actionProvider,
        int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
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

    private sealed class ImmediateMoveApprovalGate : IAutonomousMoveApprovalGate
    {
        public AutonomousMoveApprovalRequest? PendingRequest => null;

        public Task<bool> RequestApprovalAsync(
            AutonomousMoveApprovalRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public bool Resolve(string approvalId, bool approved) => false;
    }
}
