using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpStatusTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 6, 0, 0, TimeSpan.Zero);
    private static long _id;

    private static AgentTeamMessage Post(string from, string kind, string body, int minute) =>
        new(++_id, "corp-x", from, null, kind, body, Start.AddMinutes(minute));

    [Fact]
    public void FoldsTheTeamChannelIntoTheCorpPicture()
    {
        AgentTeamMessage[] messages =
        [
            Post("learner-e109e0-01", "home", "20784|14743", 0),
            Post("learner-e109e0-02", "trader", "VORTEXCLIMB", 0),
            Post("learner-e109e0-02", "ship", "Murene Galaxy StarShip Ported=61 Kills=0|56879|145746", 1),
            Post("learner-e109e0-01", "role", "learner-e109e0-02|colonizer", 2),
            Post("learner-e109e0-01", "fleet", "learner-e109e0-02|Galaxy StarShip|145,746 experience qualifies for the Galaxy", 2),
            Post("learner-e109e0-05", "ship", "4 Dragons Ltd Soyuz Destroyer Ported=222 Kills=2|130000|60128", 3),
            Post("learner-e109e0-01", "farm-site", "learner-e109e0-02|22367", 4),
            Post("learner-e109e0-01", "citadel",
                "Planet #9 'Farm 2' (Class M): <Enter Citadel> | Citadel treasury contains 12,996,543 credits. | " +
                "You may not upgrade while the Planetary TransWarp Drive System is being built. || " +
                "Planet #10 'Farm 3' (Class L): <Enter Citadel> | Citadel treasury contains 0 credits.", 5),
            Post("learner-e109e0-02", "citadel", "Planet #386 'Farm 22367-1' (Class L): <Enter Citadel> | Citadel treasury contains 0 credits.", 6),
            Post("learner-e109e0-01", "spare", "MC Enterpris 04|20784|ready", 7),
            Post("learner-e109e0-01", "spare", "MC Lander 2|20784|unstocked", 7),
            Post("learner-e109e0-01", "spare", "MC Lander 2|0|gone", 8),
            Post("learner-e109e0-05", "threat", "761|Romulen Dread Pirate Likis (Romulen D'deridex Warbird, 104,996 fighters)", 9),
            Post("learner-e109e0-01", "hunt-budget", "389896", 9),
            Post("learner-e109e0-03", "commission", "no", 10),
            Post("learner-e109e0-02", "strike-cancel", "learner-e109e0-05|the defender's TransWarp to 8036 failed (NotEnoughFuel)", 11)
        ];

        CorpStatusReport report = CorpStatus.Build("corp-x", messages);

        Assert.Equal("learner-e109e0-01", report.CeoAgentId);
        Assert.Equal((20784, 14743), (report.HomeSector!.Value, report.HomeGate!.Value));
        Assert.Equal(12_996_543, report.Treasury);
        Assert.Equal(389_896, report.HuntBudget);

        CorpMemberStatus galaxy = report.Members.Single(member => member.AgentId == "learner-e109e0-02");
        Assert.Equal(("VORTEXCLIMB", "colonizer", 56_879, 145_746L, "Galaxy StarShip", 22367),
            (galaxy.TraderName, galaxy.Role, galaxy.Fighters!.Value, galaxy.Experience!.Value, galaxy.OrderedShip, galaxy.FarmSite!.Value));
        Assert.True(report.Members.Single(member => member.AgentId == "learner-e109e0-05").IsSoyuzPilot);
        Assert.False(report.Members.Single(member => member.AgentId == "learner-e109e0-03").Commissioned);

        // Home and the backup home at the away farm, each with its planets.
        Assert.Equal([20784, 22367], report.Sectors.Select(sector => sector.Sector));
        Assert.Equal(["Farm 2", "Farm 3"], report.Sectors[0].Planets.Select(planet => planet.Name));
        Assert.Equal("Planetary TransWarp Drive System", report.Sectors[0].Planets[0].Building);
        Assert.Equal("Backup home", report.Sectors[1].Kind);
        Assert.Equal(["learner-e109e0-02"], report.Sectors[1].AssignedMembers);

        Assert.Equal(["MC Enterpris 04"], report.Ships.Select(ship => ship.Name)); // the lander was boarded and is gone
        Assert.Equal(104_996, report.Threats.Single(threat => threat.Sector == 761).Fighters);
        Assert.Contains(report.Events, entry => entry.Kind == "strike-cancel");
    }

    [Fact]
    public void AnAwayFarmsPlanetBelongsToItsSector()
    {
        Assert.Equal(22367, CorpStatus.FarmSector("Farm 22367-2"));
        Assert.Null(CorpStatus.FarmSector("Farm 2"));
    }
}
