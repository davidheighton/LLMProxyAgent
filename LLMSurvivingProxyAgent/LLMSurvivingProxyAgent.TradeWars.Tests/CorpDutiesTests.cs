using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpDutiesTests
{
    public static TheoryData<string?> Roles => new() { null, "ops", "earner", "colonizer", "defender", "capturer", "hunter" };

    [Theory]
    [MemberData(nameof(Roles))]
    public void EachRolesDefaultBundleGrantsExactlyWhatTheOldRoleDid(string? role)
    {
        // Phase 1.5 renames the work; it must not change it.
        foreach (AutonomousTestWorker.CorpTask task in Enum.GetValues<AutonomousTestWorker.CorpTask>())
        {
            Assert.Equal(AutonomousTestWorker.LegacyRoleAllowsTask(role, task), AutonomousTestWorker.RoleAllowsTask(role, task));
        }
    }

    [Fact]
    public void ASoloPlayerHoldsEveryDuty()
    {
        Assert.Equal(CorpDuties.All, CorpDuties.DefaultBundle(null));
        Assert.All(Enum.GetValues<AutonomousTestWorker.CorpTask>(),
            task => Assert.True(CorpDuties.Allows(CorpDuties.DefaultBundle(null), task)));
    }

    [Fact]
    public void DefaultBundlesFollowTheVeteranPairings()
    {
        Assert.Equal("CEO + XO + Intel Officer + Explorer", CorpDuties.Format(CorpDuties.DefaultBundle("ops")));
        Assert.Equal("Explorer + Trader + Gridder", CorpDuties.Format(CorpDuties.DefaultBundle("earner")));
        Assert.Equal("Colonizer + Builder", CorpDuties.Format(CorpDuties.DefaultBundle("colonizer")));
        Assert.Equal("Colonizer + Hunter + Killer + Capper", CorpDuties.Format(CorpDuties.DefaultBundle("capturer")));
    }

    [Fact]
    public void TheStrongestCombatHullsPilotIsTheFlaggerWhateverItsRole()
    {
        // 2026-12-01: VORTEXCLIMB is the colonizer and flies the Galaxy, the corp's biggest stick.
        IReadOnlySet<CorpDuty> galaxy = CorpDuties.Assign("colonizer", fliesStrongestCombatHull: true);
        Assert.Contains(CorpDuty.Flagger, galaxy);
        Assert.Contains(CorpDuty.Killer, galaxy);
        Assert.True(CorpDuties.Allows(galaxy, AutonomousTestWorker.CorpTask.Defense));
        Assert.DoesNotContain(CorpDuty.Flagger, CorpDuties.Assign("ops", fliesStrongestCombatHull: true)); // the CEO stays the CEO
    }

    [Fact]
    public void BundlesRoundTripOnTheBusAndSkipUnknownDuties()
    {
        IReadOnlySet<CorpDuty> bundle = CorpDuties.Assign("earner", fliesStrongestCombatHull: false);
        Assert.Equal(bundle, CorpDuties.Parse(CorpDuties.Serialize(bundle)));
        Assert.Equal(new HashSet<CorpDuty> { CorpDuty.Trader }, CorpDuties.Parse("Trader,Diplomat"));
    }

    [Fact]
    public void OnlyMembersWithoutTheTraderDutySkipThePilot()
    {
        Assert.False(AutonomousTestWorker.PilotIdleForDuties(null, CorpDuties.All)); // solo
        Assert.False(AutonomousTestWorker.PilotIdleForDuties("earner", CorpDuties.DefaultBundle("earner")));
        Assert.True(AutonomousTestWorker.PilotIdleForDuties("colonizer", CorpDuties.Assign("colonizer", true)));
    }

    [Fact]
    public void CorpChatAnnouncesOnlyABundleBeyondTheRolesDefaults()
    {
        static string Name(string id) => id == "learner-02" ? "VORTEXCLIMB" : id;
        Assert.Null(CorpChat.Line("duties", "learner-03|earner|Trader,Gridder,Explorer", Name));
        Assert.Equal(
            "VORTEXCLIMB, you're Colonizer + Builder + Killer + Flagger: you fly the corp's biggest stick.",
            CorpChat.Line("duties", "learner-02|colonizer|Colonizer,Builder,Flagger,Killer", Name));
    }

    [Fact]
    public void TheCorpStatusPageShowsEachMembersDuties()
    {
        DateTimeOffset at = DateTimeOffset.Parse("2026-12-01T08:00:00Z");
        AgentTeamMessage Post(long id, string kind, string body) => new(id, "corp-x", "learner-01", null, kind, body, at.AddSeconds(id));
        CorpStatusReport report = CorpStatus.Build("corp-x",
        [
            Post(1, "role", "learner-02|colonizer"),
            Post(2, "duties", "learner-02|colonizer|Colonizer,Builder,Flagger,Killer"),
            Post(3, "role", "learner-03|earner")
        ]);
        Assert.Equal("Colonizer + Builder + Killer + Flagger",
            report.Members.Single(member => member.AgentId == "learner-02").Duties);
        Assert.Equal("Explorer + Trader + Gridder", // no bundle posted: the role's defaults
            report.Members.Single(member => member.AgentId == "learner-03").Duties);
    }
}
