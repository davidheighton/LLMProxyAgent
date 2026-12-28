using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpDirectiveTests
{
    [Fact]
    public void ARoleThatWouldBeRefusedIsNotOffered()
    {
        var roles = new Dictionary<string, string> { ["m1"] = "ops", ["m2"] = "colonizer", ["m3"] = "earner" };
        IReadOnlyDictionary<string, string[]> options = CorpDirectives.RoleOptions("m1", null, roles.Keys, roles);
        Assert.Equal(["keep"], options["m2"]);
        Assert.Equal(["keep"], options["m3"]);
        roles["m4"] = "earner";
        Assert.Equal(["keep", "colonizer", "earner"], CorpDirectives.RoleOptions("m1", null, roles.Keys, roles)["m3"]);
        Assert.Equal(["keep", "colonizer", "earner"], CorpDirectives.RoleOptions("m1", null, roles.Keys, roles, colonizing: false)["m2"]);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Members = ["c", "m2", "m3", "m4", "pilot"];

    private static (MemberDirective? Directive, string? Refusal) Check(CorpRoleRecommendation recommendation) =>
        CorpDirectives.Validate(recommendation, "c", "pilot", Members, Now);

    [Fact]
    public void AnEarnerDirectiveForAMemberIsAccepted()
    {
        (MemberDirective? directive, string? refusal) = Check(new CorpRoleRecommendation("m2", "colonizer", "farms need hands"));
        Assert.Null(refusal);
        Assert.Equal("colonizer", directive!.Role);
        Assert.Equal(Now + CorpDirectives.Lasts, directive.Expires);
    }

    [Theory]
    [InlineData("c", "earner")]
    [InlineData("pilot", "colonizer")]
    [InlineData("m2", "ops")]
    [InlineData("m2", "defender")]
    [InlineData("m2", "capturer")]
    [InlineData("stranger", "earner")]
    public void DirectivesTheCorpDoesNotAllowAreRefusedWithAReason(string member, string role)
    {
        (MemberDirective? directive, string? refusal) = Check(new CorpRoleRecommendation(member, role, "x"));
        Assert.Null(directive);
        Assert.False(string.IsNullOrWhiteSpace(refusal));
    }

    [Fact]
    public void TheOnlyEarnerKeepsEarning()
    {
        var one = new Dictionary<string, string> { ["c"] = "ops", ["m2"] = "colonizer", ["m3"] = "earner" };
        var two = new Dictionary<string, string>(one) { ["m4"] = "earner" };

        // corp-d, 2026-12-27 08:52
        Assert.Contains("only earner", Refusal(new CorpRoleRecommendation("m3", "colonizer", "growth"), one));
        Assert.Contains("only earner", Refusal(new CorpRoleRecommendation("m3", "keep", "growth") { RemoveDuties = ["Trader"] }, one));
        Assert.Null(Refusal(new CorpRoleRecommendation("m3", "colonizer", "growth"), two));
        // corp-c, 2026-12-27 15:22
        Assert.Contains("only colonizer", Refusal(new CorpRoleRecommendation("m2", "earner", "capital"), one));
        Assert.Null(Refusal(new CorpRoleRecommendation("m2", "earner", "capital"), new Dictionary<string, string>(one) { ["m4"] = "colonizer" }));

        static string? Refusal(CorpRoleRecommendation advice, IReadOnlyDictionary<string, string> roles) =>
            CorpDirectives.Validate(advice, "c", null, Members, Now, roles: roles).Refusal;
    }

    [Fact]
    public void AMemberKeepsTheDutyItsRoleIsFor()
    {
        var roles = new Dictionary<string, string> { ["c"] = "ops", ["m2"] = "colonizer", ["m3"] = "earner", ["m4"] = "earner" };

        // corp-c, 2026-12-27 13:24: "The colonizer is overworked (96% of cycles)"
        var overworked = new CorpRoleRecommendation("m2", "colonizer", "overworked") { RemoveDuties = ["Colonizer"] };
        Assert.Contains("what the role", CorpDirectives.Validate(overworked, "c", null, Members, Now, roles: roles).Refusal);
        Assert.Contains("what the role", CorpDirectives.Validate(overworked with { Role = "keep" }, "c", null, Members, Now, roles: roles).Refusal);
        (MemberDirective? kept, _) = CorpDirectives.Validate(overworked with { RemoveDuties = ["Colonizer", "Builder"] }, "c", null, Members, Now, roles: roles);
        Assert.Equal([CorpDuty.Builder], kept!.Remove);
        roles["m3"] = "colonizer";
        (MemberDirective? moved, _) = CorpDirectives.Validate(overworked with { Role = "earner" }, "c", null, Members, Now, roles: roles);
        Assert.Equal([CorpDuty.Colonizer], moved!.Remove); // it leaves the role, so the duty may go
    }

    [Fact]
    public void ColonistRunsAreNotLoweredAndNotCalledCrowding()
    {
        Assert.NotNull(StrategistGuard.MayNotBeLowered("RunPlanetRoutine", RuleLevel.Low));
        Assert.NotNull(StrategistGuard.MayNotBeLowered("RunPlanetRoutine", RuleLevel.Hold));
        Assert.Null(StrategistGuard.MayNotBeLowered("RunPlanetRoutine", RuleLevel.High));
        Assert.Null(StrategistGuard.MayNotBeLowered("RunPlanetSellOff", RuleLevel.Low));
        Assert.NotNull(StrategistGuard.NeedsACapturePilot("RunHunterPlanetErrand", RuleLevel.High, null));
        Assert.Null(StrategistGuard.NeedsACapturePilot("RunHunterPlanetErrand", RuleLevel.High, "learner-03"));
        Assert.Null(StrategistGuard.NeedsACapturePilot("RunPlanetSellOff", RuleLevel.High, null));
        Assert.False(ReflexAnalyst.StillHolds("learner-5723ae-02 (colonizer): RunPlanetRoutine took 96% of the 138 cycles claimed in the last 1 h.", "ceo", []));
        Assert.True(ReflexAnalyst.StillHolds("learner-1 (ops): RunPlanetRoutine took 96% of the 138 cycles claimed in the last 1 h.", "ceo", []));
    }

    [Fact]
    public void NobodyIsMadeColonizerWhileColonizingIsHeld()
    {
        var advice = new CorpRoleRecommendation("m2", "colonizer", "focus on TransWarp readiness");
        Assert.NotNull(CorpDirectives.Validate(advice, "c", "pilot", Members, Now, colonizing: false).Refusal);
        Assert.Null(CorpDirectives.Validate(advice, "c", "pilot", Members, Now, colonizing: true).Refusal);
        Assert.Null(CorpDirectives.Validate(advice with { Role = "earner" }, "c", "pilot", Members, Now, colonizing: false).Refusal);
    }

    [Fact]
    public void DutiesAreAddedAndRemovedOnlyFromTheChangeableSet()
    {
        (MemberDirective? directive, _) = Check(new CorpRoleRecommendation("m3", "keep", "more income")
        {
            AddDuties = ["Trader", "Pirate", "Ceo", "nonsense"],
            RemoveDuties = ["Builder", "Flagger"]
        });
        Assert.Null(directive!.Role);
        Assert.Equal([CorpDuty.Trader], directive.Add);
        Assert.Equal([CorpDuty.Builder], directive.Remove);
    }

    [Fact]
    public void ADirectiveThatChangesNothingAllowedIsRefused()
    {
        (MemberDirective? directive, string? refusal) = Check(new CorpRoleRecommendation("m3", "keep", "x") { AddDuties = ["Pirate"] });
        Assert.Null(directive);
        Assert.NotNull(refusal);
    }

    [Fact]
    public void TheDirectiveChangesTheRoleAndBundleOnlyWhileItLasts()
    {
        MemberDirective directive = Check(new CorpRoleRecommendation("m2", "earner", "capital")
        {
            AddDuties = ["Gridder"],
            RemoveDuties = ["Colonizer"]
        }).Directive!;
        Assert.Equal("earner", CorpDirectives.ApplyRole("colonizer", directive, Now.AddHours(1)));
        Assert.Equal("colonizer", CorpDirectives.ApplyRole("colonizer", directive, Now.AddHours(4)));
        Assert.Equal("ops", CorpDirectives.ApplyRole("ops", directive, Now.AddHours(1)));
        IReadOnlySet<CorpDuty> planned = CorpDuties.DefaultBundle("colonizer");
        IReadOnlySet<CorpDuty> changed = CorpDirectives.ApplyDuties(planned, directive, Now.AddHours(1));
        Assert.Contains(CorpDuty.Gridder, changed);
        Assert.DoesNotContain(CorpDuty.Colonizer, changed);
        Assert.Equal(planned, CorpDirectives.ApplyDuties(planned, directive, Now.AddHours(4)));
    }

    [Fact]
    public void AMemberNeverEndsWithNoDuty()
    {
        MemberDirective directive = Check(new CorpRoleRecommendation("m2", "keep", "x") { RemoveDuties = ["Colonizer", "Builder"] }).Directive!;
        IReadOnlySet<CorpDuty> planned = CorpDuties.DefaultBundle("colonizer");
        Assert.Equal(planned, CorpDirectives.ApplyDuties(planned, directive, Now));
    }

    [Fact]
    public void TheModelsDutyListsAreParsedAndKept()
    {
        CorpStrategyDirectives parsed = OllamaCorpStrategyProvider.Parse("""
            {"assessment":"a","priority":"economy","huntBudgetShare":0.02,"colonizing":true,"treasuryReserve":2000000,
             "lessons":[],"corpMessage":"","ruleAdjustments":[],
             "roleRecommendations":[{"member":"m2","role":"keep","addDuties":["Trader"],"removeDuties":[],"why":"income"}]}
            """);
        CorpRoleRecommendation item = Assert.Single(parsed.RoleRecommendations);
        Assert.Equal(["Trader"], item.AddDuties);
        CorpStrategyDirectives safe = CorpStrategist.Sanitize(parsed, CorpStrategist.Defaults(0.03, 2_000_000), ["m2"]);
        Assert.Equal(["Trader"], Assert.Single(safe.RoleRecommendations).AddDuties);
    }
}
