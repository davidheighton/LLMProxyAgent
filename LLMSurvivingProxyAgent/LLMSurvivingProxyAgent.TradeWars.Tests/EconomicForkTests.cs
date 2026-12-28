using System.Collections.Immutable;
using System.Text.Json;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class EconomicForkTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly EconomicScope Scope = new("game", "episode", "epoch", "objective", 1, "pilot");
    private static readonly EconomicWait Pending = new(
        EconomicWaitReason.AwaitMarket, "market:7", EconomicWake.MarketUpdate, Now.AddSeconds(8));
    private static readonly AutonomousTravelDestination Dock = new(55, "StarDock", 1) { VerifiedDirectRoute = true };
    private static readonly GameSnapshot Ship = new(30, 1_200_000, 80, null, Now)
        { HoldsTotal = 50, FuelOre = 7, Equipment = 20 };
    private static readonly AutonomousPortTradeOpportunity Sale = new(30, TradeProduct.Equipment, true);
    private static readonly AutonomousTestActionContext Context = new(
        new GameSituationReport(Now, GamePresenceState.Connected, GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy, "Command", Now, Ship, []), [55])
    {
        AgentId = "pilot", GameActionsEnabled = true, ActiveObjective = new("Build capital", ""),
        PortTradeOpportunity = Sale, TravelDestinations = [Dock], StarDockSector = 55
    };
    private static readonly EconomicForkEvidence Facts = new(Now, Now.AddSeconds(10))
    {
        ScopeKey = "epoch:objective:1:pilot", Emergency = false, ControlAvailable = true,
        PromptReady = true, RoleAllowed = true, ShipViable = true, SaleVerified = true,
        CargoReserved = false, UpgradeNeeded = true, UpgradeFunded = true, MoveWithinBudget = true,
        GoalAllowsSale = true, GoalAllowsUpgrade = true
    };
    private static EconomicFork Fork(AutonomousTestActionContext? context = null, EconomicForkEvidence? facts = null) =>
        EconomicForkClassifier.Classify(context ?? Context, facts ?? Facts);
    private static EconomicOffer Offer(EconomicWait? pending = null) =>
        Assert.IsType<EconomicOffer>(EconomicAuthority.Issue("offer", Scope, Fork(), Now.AddSeconds(3), pending));
    private static EconomicChoice Choose(string id) => new("offer", id, "Use the verified opportunity", [id + ":proof"]);
    private static EconomicChoice Wait => new("offer", "wait", "Market update due", [Pending.ObservationId], Pending);

    [Fact]
    public void CountsApproachesNotAliasesAndFreezesBindings()
    {
        var destinations = new List<AutonomousTravelDestination> { Dock, Dock, new(77, "Class 0", 1) { VerifiedDirectRoute = true } };
        var context = Context with { TravelDestinations = destinations };
        var facts = Facts with { ClassZeroSector = 77 };
        var fork = Fork(context, facts);
        Assert.Equal(EconomicForkKind.Multiple, fork.Kind);
        Assert.Equal(EconomicForkKind.Single, Fork(context with { PortTradeOpportunity = null }, facts).Kind);
        destinations.Clear();
        Assert.Equal(new[] { "sell", "travel:55", "travel:77" }, fork.Options.Select(o => o.Id));
        Assert.Equal(new EconomicOption("sell", EconomicOptionKind.Sell, 0, TradeProduct.Equipment, 20), fork.Options[0]);
        Assert.Equal(EconomicForkKind.Blocked, Fork(context with { PortTradeOpportunity = null }, facts).Kind);
        Assert.Equal("sell", Assert.Single(Fork(context, facts).Options).Id);
    }

    [Fact]
    public void InvalidSaleIsNeverOffered()
    {
        foreach (var fork in new[]
        {
            Fork(Context with { PortTradeAttemptedAtCurrentSector = true }),
            Fork(Context with { PortTradeOpportunity = Sale with { FollowUpBuyProduct = TradeProduct.FuelOre } }),
            Fork(Context with { PortTradeOpportunity = Sale with { SellingExistingCargo = false } }),
            Fork(Context with { PortTradeOpportunity = Sale with { TradeSector = 55 } }),
            Fork(Context with { PortTradeOpportunity = Sale with { Product = TradeProduct.FuelOre } },
                Facts with { CargoReserved = true }),
            Fork(facts: Facts with { SaleVerified = false }),
            Fork(facts: Facts with { GoalAllowsSale = false })
        })
        {
            Assert.Equal(EconomicForkKind.Single, fork.Kind);
            Assert.Equal("travel:55", Assert.Single(fork.Options).Id);
        }
    }

    [Fact]
    public void NoEligibleUpgradeOrGoalMismatchDoesNotMakeAFork()
    {
        foreach (var fork in new[]
        {
            Fork(Context with { TravelDestinations = [Dock with { Hops = 2 }] }),
            Fork(Context with { StarDockSector = 70 }),
            Fork(facts: Facts with { UpgradeNeeded = false }),
            Fork(facts: Facts with { UpgradeFunded = false }),
            Fork(facts: Facts with { MoveWithinBudget = false }),
            Fork(facts: Facts with { GoalAllowsUpgrade = false })
        })
        {
            Assert.Equal("sell", Assert.Single(fork.Options).Id);
            Assert.Null(EconomicAuthority.Issue("offer", Scope, fork, Now.AddSeconds(1), Pending));
        }
        Assert.Equal(EconomicForkKind.Blocked,
            Fork(facts: Facts with { GoalAllowsSale = false, GoalAllowsUpgrade = false }).Kind);
    }

    [Fact]
    public void MissingProofIsNotAnObservedSingle()
    {
        foreach (var fork in new[]
        {
            Fork(Context with { TravelDestinations = [Dock with { VerifiedDirectRoute = false }] }),
            Fork(facts: Facts with { TravelAssessed = false }),
            Fork(facts: Facts with { SaleAssessed = false }),
            Fork(facts: Facts with { SaleVerified = null }),
            Fork(facts: Facts with { FreshUntil = Now }),
            Fork(facts: Facts with { PromptReady = null })
        })
        {
            Assert.Equal(EconomicForkKind.Indeterminate, fork.Kind);
            Assert.Null(EconomicAuthority.Issue("offer", Scope, fork, Now.AddSeconds(1)));
        }
    }

    [Fact]
    public void AnUnprovenExtraRouteDoesNotHideAProvenFork()
    {
        var unproven = new AutonomousTravelDestination(77, "Class 0", 1) { VerifiedDirectRoute = false };
        var facts = Facts with { ClassZeroSector = 77 };
        var fork = Fork(Context with { TravelDestinations = [Dock, unproven] }, facts);
        Assert.Equal(EconomicForkKind.Multiple, fork.Kind);
        Assert.Equal(new[] { "sell", "travel:55" }, fork.Options.Select(o => o.Id));
        // With one approach proven, the missing sale proof could still make a fork.
        Assert.Equal(EconomicForkKind.Indeterminate,
            Fork(Context with { TravelDestinations = [Dock, unproven] }, facts with { SaleVerified = null }).Kind);
    }

    [Fact]
    public void SafetyAndMandatoryOwnershipPrecedeDiscretion()
    {
        Assert.Equal(EconomicForkKind.Emergency, Fork(Context with { ActiveTravel = Dock }, Facts with { Emergency = true }).Kind);
        Assert.Equal(EconomicForkKind.Mandatory, Fork(Context with { ActiveTravel = Dock }).Kind);
        Assert.Equal(EconomicForkKind.Mandatory, Fork(facts: Facts with { MandatoryReason = "scanner-return" }).Kind);
        Assert.Equal(EconomicForkKind.Blocked, Fork(facts: Facts with { RoleAllowed = false }).Kind);
        Assert.Equal(EconomicForkKind.Blocked, Fork(facts: Facts with { ControlAvailable = false }).Kind);
    }

    [Fact]
    public void HeartbeatAndPreferenceDoNotReopenOrInvalidateTheFork()
    {
        var later = Now.AddSeconds(1);
        var updated = Fork(Context with
        {
            Situation = Context.Situation with { CapturedAt = later, CurrentPromptObservedAt = later,
                Snapshot = Ship with { ObservedAt = later } }
        }, Facts with { Now = later, FreshUntil = later.AddSeconds(10),
            Constraints = [new("earn", EconomicRule.Prefer, EconomicOptionKind.Sell, "earn locally")] });
        Assert.Equal(Fork().MaterialFingerprint, updated.MaterialFingerprint);
        Assert.Equal(EconomicDisposition.Accepted,
            EconomicAuthority.Validate(Offer(), Choose("travel:55"), Scope, updated, later).Disposition);
    }

    [Fact]
    public void MandatoryConflictsNeverBecomeAdvisory()
    {
        var must = new EconomicConstraint("coach", EconomicRule.Require, EconomicOptionKind.Sell, "settle");
        var veto = new EconomicConstraint("reserve", EconomicRule.Prohibit, EconomicOptionKind.Sell, "reserved");
        Assert.Equal(EconomicForkKind.Mandatory, Fork(facts: Facts with { Constraints = [must] }).Kind);
        Assert.Equal(EconomicForkKind.Blocked, Fork(facts: Facts with { Constraints = [must, veto] }).Kind);
        var onlyTravel = Fork(facts: Facts with { Constraints = [veto] });
        Assert.Equal("travel:55", Assert.Single(onlyTravel.Options).Id);
        var noWait = Fork(facts: Facts with { Constraints = [veto with { Approach = EconomicOptionKind.Wait }] });
        var offer = Assert.IsType<EconomicOffer>(EconomicAuthority.Issue("offer", Scope, noWait, Now.AddSeconds(3), Pending));
        Assert.Null(offer.Wait);
    }

    [Theory]
    [InlineData("sell", AutonomousTestAction.TradeAtCurrentPort, 0)]
    [InlineData("travel:55", AutonomousTestAction.TravelToSector, 55)]
    public void MapsOnlyFrozenTargetAndConsumesOnce(string id, AutonomousTestAction action, int target)
    {
        var grant = Assert.IsType<EconomicGrant>(EconomicAuthority.Grant("token", Offer(), Choose(id), Scope, Fork(), Now));
        var (result, spent) = EconomicAuthority.Consume(grant, ImmutableHashSet<string>.Empty, true, Scope, Fork(), Now);
        var decision = Assert.IsType<AutonomousTestActionDecision>(result.Decision);
        Assert.Equal(action, decision.Action);
        Assert.Equal(target, decision.TargetSector);
        Assert.Equal(EconomicDisposition.AlreadyUsed, EconomicAuthority.Consume(grant, spent, true, Scope, Fork(), Now).Result.Disposition);
    }

    [Fact]
    public void DenialAndChangedEvidenceInvalidateEvenAnAcceptedGrant()
    {
        var grant = Assert.IsType<EconomicGrant>(EconomicAuthority.Grant("token", Offer(), Choose("sell"), Scope, Fork(), Now));
        var empty = ImmutableHashSet<string>.Empty;
        var denied = EconomicAuthority.Consume(grant, empty, false, Scope, Fork(), Now);
        Assert.Equal(EconomicDisposition.Denied, denied.Result.Disposition);
        Assert.Null(EconomicAuthority.Consume(grant, denied.Spent, true, Scope, Fork(), Now).Result.Decision);
        foreach (var current in new[]
        {
            Fork(Context with { Situation = Context.Situation with { Snapshot = Ship with { Equipment = 19 } } }),
            Fork(Context with { Situation = Context.Situation with { Snapshot = Ship with { Turns = 79 } } }),
            Fork(Context with { AgentId = "other" }),
            Fork(facts: Facts with { Emergency = true })
        })
            Assert.Equal(EconomicDisposition.Stale, EconomicAuthority.Consume(grant, empty, true, Scope, current, Now).Result.Disposition);
        foreach (var scope in new[] { Scope with { Revision = 2 }, Scope with { OwnerId = "script" }, Scope with { Epoch = "next" } })
            Assert.Equal(EconomicDisposition.Stale, EconomicAuthority.Consume(grant, empty, true, scope, Fork(), Now).Result.Disposition);
        Assert.Equal(EconomicDisposition.Stale,
            EconomicAuthority.Consume(grant, empty, true, Scope, Fork(), Now.AddSeconds(3)).Result.Disposition);
    }

    [Fact]
    public void RejectsUnsupportedParametersAndUnlinkedEvidence()
    {
        var choice = Choose("sell");
        foreach (var invalid in new EconomicChoice?[]
        {
            null, choice with { OfferId = "wrong" }, choice with { OptionId = "travel:77" },
            choice with { Reason = "" }, choice with { EvidenceIds = [] }, choice with { EvidenceIds = ["travel:55:proof"] },
            choice with { EvidenceIds = ["sell:proof", "invented"] }, choice with { Wait = Pending }
        })
            Assert.Equal(EconomicDisposition.Invalid, EconomicAuthority.Validate(Offer(), invalid, Scope, Fork(), Now).Disposition);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EconomicChoice>(
            """{"OfferId":"offer","OptionId":"sell","Reason":"sell","EvidenceIds":["sell:proof"],"TargetSector":77}"""));
    }

    [Fact]
    public void WaitIsBoundedOnceAndNeverBecomesInput()
    {
        var offer = Offer(Pending);
        var fork = Fork();
        var result = EconomicAuthority.Validate(offer, Wait, Scope, fork, Now, Pending);
        Assert.Equal(EconomicDisposition.Waiting, result.Disposition);
        Assert.Null(result.Decision);
        Assert.Null(EconomicAuthority.Grant("token", offer, Wait, Scope, fork, Now));
        Assert.False(EconomicAuthority.ShouldWake(offer, Scope, fork, Now.AddSeconds(4), Pending));
        Assert.True(EconomicAuthority.ShouldWake(offer, Scope, fork, Pending.ExpiresAt, Pending));
        Assert.True(EconomicAuthority.ShouldWake(offer, Scope, fork, Now, null));
        Assert.True(EconomicAuthority.ShouldWake(offer, Scope with { Revision = 2 }, fork, Now, Pending));
        Assert.True(EconomicAuthority.ShouldWake(offer, Scope, Fork(facts: Facts with { Emergency = true }), Now, Pending));
        Assert.Equal(EconomicDisposition.Stale, EconomicAuthority.Validate(offer, Wait, Scope, fork, Now, Pending, offer.Generation).Disposition);
        Assert.Equal(EconomicDisposition.Invalid, EconomicAuthority.Validate(Offer(), Wait, Scope, fork, Now, Pending).Disposition);
        Assert.Null(Offer(Pending with { ExpiresAt = Now.AddMinutes(1) }).Wait);
        Assert.Null(Offer(Pending with { Wake = EconomicWake.TeamConfirmation }).Wait);
        Assert.Equal(EconomicDisposition.Invalid, EconomicAuthority.Validate(offer,
            Wait with { Wait = Pending with { ExpiresAt = Now.AddSeconds(9) } }, Scope, fork, Now, Pending).Disposition);
    }
}
