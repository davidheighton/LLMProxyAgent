using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpDirectiveTests
{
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
