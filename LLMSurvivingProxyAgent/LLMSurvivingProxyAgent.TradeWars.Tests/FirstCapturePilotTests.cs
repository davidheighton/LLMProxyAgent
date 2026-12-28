using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>A corp without a capture pilot names its first one from its treasury (user, 2026-12-26).</summary>
public sealed class FirstCapturePilotTests
{
    private static ShipSpec Hull(string name, long cost, int holds, int fighters, double odds, long experience = 0) =>
        new(name, cost, holds, fighters, 6_000, 4, true, odds, experience);

    // Corp-b on 2026-12-26, with enough of the catalog for the plan to order warships.
    private static readonly ShipSpec[] Catalog =
    [
        Hull("Enterprise StarShip", 329_000, 160, 55_000, 1.5), Hull("Galaxy StarShip", 2_000_000, 240, 130_000, 3.0, 131_072),
        Hull("Defiant FlagShip", 900_000, 120, 65_000, 2.0), Hull("Intrepid GunStar", 400_000, 100, 1_000, 1.0),
        Hull("Soyuz Destroyer", 774_000, 120, 130_000, 1.5),
        .. Enumerable.Range(1, CorpFleetPlanner.FirstPageHulls).Select(n => Hull($"Filler {n}", 50_000, 20, 100, 0.5))
    ];

    private static readonly FleetMember[] Corp =
    [
        new("ceo", "Sverdlov Defiant FlagShip", 4_130), new("defender", "Seeschlange Galaxy StarShip", 386_519),
        new("earner", "Yokotosaki Intrepid GunStar", 2_838)
    ];

    private static IReadOnlyDictionary<string, FleetAssignment> Plan(long? treasury, FleetMember[]? corp = null, string? pilot = null,
        bool earnerMode = false, string[]? outOfStock = null, string[]? driveRefused = null) =>
        CorpFleetPlanner.PlanCorpFleet("ceo", corp ?? Corp, Catalog, false, pilot, treasury ?? 0, outOfStock: outOfStock,
            earnerMode: earnerMode, driveRefused: driveRefused, treasury: treasury);

    [Fact]
    public void AThreeMemberCorpHuntsFromSixtyMillion()
    {
        IReadOnlyDictionary<string, FleetAssignment> plan = Plan(60_000_000);

        Assert.Equal(CorpFleetPlanner.RoleOps, plan["ceo"].Role);
        Assert.Equal(CorpFleetPlanner.RoleDefender, plan["defender"].Role); // the pilot's strike partner
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["earner"].Role);
        Assert.Equal("Soyuz Destroyer", plan["earner"].Ship);
    }

    [Theory]
    [InlineData(59_999_999L)]
    [InlineData(null)] // not read yet
    public void BelowThatItKeepsEarning(long? treasury) => Assert.Equal(CorpFleetPlanner.RoleEarner, Plan(treasury)["earner"].Role);

    [Fact]
    public void OnceNamedThePilotStaysWhileTheTreasuryPaysForTheHunt() =>
        Assert.Equal(CorpFleetPlanner.RoleCapturer, Plan(30_000_000, pilot: "earner")["earner"].Role);

    [Fact]
    public void NobodyIsNamedInEarnerModeOrWithoutASoyuzOrAStrikePartner()
    {
        Assert.Equal(CorpFleetPlanner.RoleEarner, Plan(900_000_000, earnerMode: true)["earner"].Role);
        Assert.Equal(CorpFleetPlanner.RoleEarner, Plan(900_000_000, outOfStock: ["Soyuz Destroyer"])["earner"].Role);
        Assert.Equal(CorpFleetPlanner.RoleEarner, Plan(900_000_000, driveRefused: ["Soyuz Destroyer"])["earner"].Role);
        // The only other member is the defender: it stays one.
        Assert.DoesNotContain(Plan(900_000_000, Corp[..2]).Values, assignment => assignment.Role == CorpFleetPlanner.RoleCapturer);
    }

    [Fact]
    public void ACapturedHullALittleStrongerDoesNotCostTheStrikePartnerItsWarship()
    {
        // Corp-c, 2026-12-28 04:48.
        ShipSpec[] specs = [.. Catalog, Hull("Saber BattleShip", 1_575_000, 100, 60_000, 2.3),
            new("Marauder", 0, 180, 80_000, 5_000, 3, true, 1.9, 0, 1.7, ShipSpec.CapturedSource)];
        FleetMember[] corp = [Corp[0], new("partner", "Martin Ind Saber BattleShip Ported=249 Kills=0", 67_957),
            new("pilot", "Animoso Soyuz Destroyer Ported=57 Kills=0", 40_000)];
        IReadOnlyDictionary<string, FleetAssignment> plan = CorpFleetPlanner.PlanCorpFleet("ceo", corp, specs, true, "pilot", 31_000_000,
            ["Marauder"], currentDefender: "partner", treasury: 30_000_000);

        Assert.Equal(CorpFleetPlanner.RoleColonizer, plan["partner"].Role);
        Assert.Equal("Saber BattleShip", plan["partner"].Ship);
        Assert.Contains("defends home", plan["partner"].Reason);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, plan["pilot"].Role);
    }

    [Fact]
    public void OlderAdviceToEarnDoesNotTakeThePilotOffTheHunt()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CorpRoleRecommendation advice = new("earner", CorpFleetPlanner.RoleEarner, "credits");
        (MemberDirective? directive, _) = CorpDirectives.Validate(advice, "ceo", null, ["ceo", "defender", "earner"], now);

        Assert.NotNull(directive);
        Assert.Equal(CorpFleetPlanner.RoleCapturer, CorpDirectives.ApplyRole(CorpFleetPlanner.RoleCapturer, directive, now));
        Assert.Equal(CorpFleetPlanner.RoleEarner, CorpDirectives.ApplyRole(CorpFleetPlanner.RoleColonizer, directive, now));
    }

    [Theory]
    [InlineData(29_999_999L, true)]
    [InlineData(30_000_000L, false)]
    [InlineData(null, true)]
    public void TheStrategistEndsTheHuntOnlyWellBelowSixtyMillion(long? treasury, bool allowed) =>
        Assert.Equal(allowed, AutonomousTestWorker.EarnerAdviceAllowed(treasury));

    [Theory]
    [InlineData(true, 60_000_000L, true)]
    [InlineData(true, 59_999_999L, false)]
    [InlineData(false, 90_000_000L, false)]
    [InlineData(true, null, false)]
    public void FromSixtyMillionTheCorpHuntsAgain(bool earnerMode, long? treasury, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.HuntsAgain(earnerMode, treasury));
}
