using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace LLMSurvivingProxyAgent.Core;

public sealed record EconomicScope(
    string GameId, string EpisodeId, string Epoch, string ObjectiveId, long Revision, string OwnerId);

public enum EconomicWake { MarketUpdate, TeamConfirmation }
public enum EconomicWaitReason { AwaitMarket, AwaitTeam }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EconomicWait(
    [property: JsonRequired] EconomicWaitReason Reason,
    string ObservationId,
    [property: JsonRequired] EconomicWake Wake,
    DateTimeOffset ExpiresAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EconomicChoice(
    string OfferId, string OptionId, string Reason, IReadOnlyList<string> EvidenceIds, EconomicWait? Wait = null);

public sealed record EconomicProof(string Id, DateTimeOffset ObservedAt, DateTimeOffset ExpiresAt);

/// <summary>Created only from a complete fork. No ranking, policy reasons or mutable model arguments.</summary>
public sealed class EconomicOffer
{
    public int Version => EconomicFork.Version;
    public string Id { get; }
    public EconomicScope Scope { get; }
    public string AgentId { get; }
    public string Goal { get; }
    public int Sector { get; }
    public string Generation { get; }
    public DateTimeOffset Deadline { get; }
    public ImmutableArray<EconomicOption> Options { get; }
    public ImmutableArray<EconomicProof> Evidence { get; }
    public EconomicWait? Wait { get; }

    internal EconomicOffer(string id, EconomicScope scope, EconomicFork fork, DateTimeOffset deadline,
        EconomicWait? wait)
    {
        Id = id;
        Scope = scope;
        AgentId = fork.AgentId;
        Goal = fork.Goal ?? throw new ArgumentException("Missing goal.", nameof(fork));
        Sector = fork.Sector ?? throw new ArgumentException("Missing sector.", nameof(fork));
        Generation = fork.MaterialFingerprint;
        Deadline = deadline;
        Wait = wait;
        Options = wait is null ? fork.Options : fork.Options.Add(new("wait", EconomicOptionKind.Wait, 0));
        Evidence = [.. fork.Options.Select(o => new EconomicProof(o.Id + ":proof", fork.ObservedAt, fork.FreshUntil))];
        if (wait is not null)
            Evidence = Evidence.Add(new(wait.ObservationId, fork.ObservedAt, wait.ExpiresAt));
    }
}

public enum EconomicDisposition { Invalid, Stale, Accepted, Waiting, AlreadyUsed, Denied }

/// <summary>Worker-only binding. The model never supplies a grant, approval or dispatch token.</summary>
public sealed class EconomicGrant
{
    internal EconomicOffer Offer { get; }
    internal EconomicChoice Choice { get; }
    public string Token { get; }
    internal EconomicGrant(string token, EconomicOffer offer, EconomicChoice choice)
    {
        Token = token;
        Offer = offer;
        Choice = choice with { EvidenceIds = choice.EvidenceIds.ToImmutableArray() };
    }
}

public sealed record EconomicResult(EconomicDisposition Disposition, string Reason,
    EconomicOption? Selection = null, EconomicWait? Wait = null)
{
    public AutonomousTestActionDecision? Decision => Selection?.Kind switch
    {
        EconomicOptionKind.Sell => new(AutonomousTestAction.TradeAtCurrentPort, Reason, 0),
        EconomicOptionKind.Travel => new(AutonomousTestAction.TravelToSector, Reason, Selection.TargetSector),
        _ => null
    };
}

public static class EconomicAuthority
{
    public static EconomicGrant? Grant(string token, EconomicOffer offer, EconomicChoice choice,
        EconomicScope scope, EconomicFork current, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(token) &&
        Validate(offer, choice, scope, current, now).Disposition == EconomicDisposition.Accepted
            ? new(token, offer, choice) : null;

    /// <summary>
    /// Pure transition. The single dispatch owner must retain the returned set before acting,
    /// including on denial or stale proof. Only one token may be outstanding per offer.
    /// </summary>
    public static (EconomicResult Result, ImmutableHashSet<string> Spent) Consume(EconomicGrant grant,
        ImmutableHashSet<string> spent, bool approved, EconomicScope scope, EconomicFork current, DateTimeOffset now)
    {
        if (spent.Contains(grant.Token))
            return (new(EconomicDisposition.AlreadyUsed, "spent-grant"), spent);
        var result = approved
            ? Validate(grant.Offer, grant.Choice, scope, current, now)
            : new EconomicResult(EconomicDisposition.Denied, "approval-denied");
        return (result, spent.Add(grant.Token));
    }

    /// <summary>Pending is supplied by the worker only for an outstanding external observation.</summary>
    public static EconomicOffer? Issue(string offerId, EconomicScope scope, EconomicFork fork,
        DateTimeOffset deadline, EconomicWait? pending = null, string? waitedGeneration = null)
    {
        if (!fork.IsFork || string.IsNullOrWhiteSpace(offerId) || string.IsNullOrWhiteSpace(fork.ScopeKey) ||
            string.IsNullOrWhiteSpace(fork.AgentId) || string.IsNullOrWhiteSpace(fork.Goal) ||
            string.IsNullOrWhiteSpace(scope.GameId) || string.IsNullOrWhiteSpace(scope.EpisodeId) ||
            string.IsNullOrWhiteSpace(scope.Epoch) || string.IsNullOrWhiteSpace(scope.ObjectiveId) ||
            string.IsNullOrWhiteSpace(scope.OwnerId) || scope.Revision < 0 ||
            deadline <= fork.ObservedAt || deadline > fork.FreshUntil)
            return null;

        bool allowWait = pending is not null && !fork.WaitProhibited &&
            waitedGeneration != fork.MaterialFingerprint && !string.IsNullOrWhiteSpace(pending.ObservationId) &&
            fork.Options.All(o => o.Id + ":proof" != pending.ObservationId) &&
            pending.ExpiresAt > fork.ObservedAt && pending.ExpiresAt <= fork.FreshUntil &&
            (pending.Reason, pending.Wake) is (EconomicWaitReason.AwaitMarket, EconomicWake.MarketUpdate)
                or (EconomicWaitReason.AwaitTeam, EconomicWake.TeamConfirmation);
        return new(offerId, scope, fork, deadline, allowWait ? pending : null);
    }

    public static EconomicResult Validate(EconomicOffer offer, EconomicChoice? choice, EconomicScope scope,
        EconomicFork current, DateTimeOffset now, EconomicWait? pending = null, string? waitedGeneration = null)
    {
        if (now >= offer.Deadline || !Current(offer, scope, current, now))
            return new(EconomicDisposition.Stale, "expired-or-changed");
        if (choice is null || choice.OfferId != offer.Id || string.IsNullOrWhiteSpace(choice.Reason) ||
            choice.Reason.Length > 256 || choice.EvidenceIds is not { Count: > 0 } ids ||
            ids.Count > offer.Evidence.Length || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count ||
            ids.Any(id => !offer.Evidence.Any(p => p.Id == id && now < p.ExpiresAt)))
            return new(EconomicDisposition.Invalid, "invalid-identity-reason-or-evidence");
        var option = offer.Options.FirstOrDefault(o => o.Id == choice.OptionId);
        if (option is null)
            return new(EconomicDisposition.Invalid, "unoffered-option");
        if (option.Kind != EconomicOptionKind.Wait)
            return choice.Wait is null && ids.Contains(option.Id + ":proof", StringComparer.Ordinal)
                ? new(EconomicDisposition.Accepted, choice.Reason, option)
                : new(EconomicDisposition.Invalid, "unexpected-wait-or-missing-proof");
        if (offer.Wait is not { } wait || choice.Wait != wait ||
            !ids.Contains(wait.ObservationId, StringComparer.Ordinal))
            return new(EconomicDisposition.Invalid, "invalid-wait");
        if (waitedGeneration == offer.Generation || ShouldWake(offer, scope, current, now, pending))
            return new(EconomicDisposition.Stale, "wait-spent-or-withdrawn");
        return new(EconomicDisposition.Waiting, choice.Reason, option, wait);
    }

    // After acceptance the reply deadline is irrelevant; the original observation deadline still binds.
    public static bool ShouldWake(EconomicOffer offer, EconomicScope scope, EconomicFork current,
        DateTimeOffset now, EconomicWait? pending) =>
        offer.Wait is not { } wait || pending != wait || now >= wait.ExpiresAt ||
        wait.ExpiresAt > current.FreshUntil || !Current(offer, scope, current, now);

    private static bool Current(EconomicOffer offer, EconomicScope scope, EconomicFork current, DateTimeOffset now) =>
        current.IsFork && scope == offer.Scope && current.MaterialFingerprint == offer.Generation &&
        current.ObservedAt >= offer.Evidence[0].ObservedAt && current.ObservedAt <= now &&
        now < current.FreshUntil && now < offer.Evidence[0].ExpiresAt;
}
