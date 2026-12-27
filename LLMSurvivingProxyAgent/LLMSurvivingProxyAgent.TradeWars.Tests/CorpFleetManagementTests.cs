using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpFleetManagementTests
{
    private const int Home = 20784;

    private static readonly ShipSpec Galaxy = new("Galaxy StarShip", 1_000_000, 250, 5_000, 1_000, 3, true, 1.0, 0);
    private static readonly ShipSpec Freighter = new("Freighter", 10_000, 30, 100, 0, 1, false, 0.5, 0);
    private static readonly ShipSpec[] Specs = [Galaxy, Freighter];
    private static readonly string[] Flown = ["Galaxy StarShip"];

    private static FleetShip Ship(string name, string type, bool personal = false) =>
        new(1, Home, name, 100, 0, 0, type, personal);

    [Fact]
    public void APersonalShipIsHandedBackToItsOwnerToMakeCorporate()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("MC Sydney 03", "Sydney Shuttle", personal: true), Specs, Flown, false);

        Assert.Equal(FleetCall.MakeCorp, decision.Call);
    }

    [Fact]
    public void AHullNotInTheShipDatabaseIsInventoriedNotSold()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("MC Mystery 1", "Mystery Warship"), Specs, Flown, false);

        Assert.Equal(FleetCall.Inventory, decision.Call);
    }

    [Fact]
    public void AnEscapePodIsSold()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("Pod", "Escape Pod"), Specs, Flown, false);

        Assert.Equal(FleetCall.Sell, decision.Call);
    }

    [Fact]
    public void AHullTheCorpFliesIsKept()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("MC Nova 1", "Galaxy StarShip"), Specs, Flown, false);

        Assert.Equal(FleetCall.Keep, decision.Call);
    }

    [Fact]
    public void AHullWithAnInterdictorIsKeptWhateverItsHoldsAndCombat()
    {
        ShipSpec soyuz = new("Soyuz Destroyer", 100_000, 30, 100, 0, 1, false, 0.5, 0);
        ShipSpec raider = new("Orion Raider", 0, 30, 100, 0, 1, false, 0.5, 0, Interdictor: true);

        Assert.Equal(FleetCall.Keep, CorpFleetManagement.Decide(Ship("Meridian Interd", "Soyuz Destroyer"), [.. Specs, soyuz], Flown, false).Call);
        Assert.Equal(FleetCall.Keep, CorpFleetManagement.Decide(Ship("MC Raider 1", "Orion Raider"), [.. Specs, raider], Flown, false).Call);
    }

    [Fact]
    public void ALowValueHullWithNoEdgeOverTheFlownOnesIsSold()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("MC Freight 1", "Freighter"), Specs, Flown, false);

        Assert.Equal(FleetCall.Sell, decision.Call);
    }

    [Fact]
    public void TheBestOwnedShipAtItsJobIsKeptWhateverItsSpec()
    {
        FleetCallDecision decision = CorpFleetManagement.Decide(Ship("MC Freight 1", "Freighter"), Specs, Flown, protectedShip: true);

        Assert.Equal(FleetCall.Keep, decision.Call);
    }

    [Fact]
    public void APlanKeepsAShipTheDecisionKeepsEvenWhenHullRulesWouldSellIt()
    {
        var fleet = new[] { new FleetShip(1, Home, "MC Freight 1", 0, 0, 0, "Freighter") };

        IReadOnlyList<FleetJob> jobs = CorpFleetCleanup.Plan(fleet, Home, [], [], calls: new Dictionary<string, FleetCall>
        {
            ["MC Freight 1"] = FleetCall.Keep,
        });

        Assert.DoesNotContain(jobs, job => job.Kind == FleetJobKind.Sell);
    }

    [Fact]
    public void APlanSellsAShipTheDecisionSellsEvenWhenHullRulesWouldKeepIt()
    {
        var fleet = new[] { new FleetShip(2, Home, "MC Weird 1", 100, 0, 0, "Weird Hull") };

        IReadOnlyList<FleetJob> jobs = CorpFleetCleanup.Plan(fleet, Home, [], [], calls: new Dictionary<string, FleetCall>
        {
            ["MC Weird 1"] = FleetCall.Sell,
        });

        Assert.Contains(jobs, job => job.Kind == FleetJobKind.Sell && job.Number == 2);
    }

    [Fact]
    public void AMembersPersonalShipsAreListedWithOrWithoutAShuttleFilter()
    {
        string[] lines =
        [
            "MC Sydney 03 [Owned by] TRADERX, w/ 250 ftrs,",
            "(Bofors Sydney Shuttle)",
            "MC Lander 1 [Owned by] TRADERX, w/ 0 ftrs,",
            "(Enterprise StarShip)",
            "MC Corp 1 [Owned by] Meridian Collective [1], w/ 5 ftrs,",
            "(Galaxy StarShip)",
        ];

        Assert.Equal(2, AutonomousTestWorker.PersonalShipsHere(lines, "TRADERX").Count);
        Assert.Single(AutonomousTestWorker.PersonalShuttlesHere(lines, "TRADERX"));
    }

    private const int Backup1 = 22199;
    private const int Backup2 = 22200;

    private static FleetShip GalaxyAt(int number, int sector, int fighters) =>
        new(number, sector, "MC Galaxy " + number, fighters, 0, 0, "Galaxy StarShip");

    [Fact]
    public void ADuplicateHomeHullMovesToAFreeBackupHome()
    {
        // Two Galaxies at home: the stronger keeps the home slot, the weaker moves to an empty backup home.
        var kept = new[] { GalaxyAt(1, Home, 9_000), GalaxyAt(2, Home, 5_000) };

        IReadOnlyDictionary<int, int> moves = CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]);

        Assert.Equal(Backup1, moves[2]);
        Assert.False(moves.ContainsKey(1));
    }

    [Fact]
    public void ACopyStaysWhenEveryBackupHomeAlreadyHasOneOfThatType()
    {
        var kept = new[] { GalaxyAt(1, Home, 9_000), GalaxyAt(2, Home, 5_000), GalaxyAt(3, Backup1, 4_000), GalaxyAt(4, Backup2, 4_000) };

        Assert.Empty(CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]));
    }

    [Fact]
    public void ABackupHomeWithAnyWarshipTakesNoDuplicate()
    {
        // Backup homes hold one warship each, whatever its type: a Keldon in backup 1 sends the Galaxy duplicate to backup 2.
        var kept = new[]
        {
            GalaxyAt(1, Home, 9_000), GalaxyAt(2, Home, 5_000),
            new FleetShip(3, Backup1, "MC Keldon 1", 40_000, 0, 0, "Keldon Warship"),
        };

        IReadOnlyDictionary<int, int> moves = CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]);

        Assert.Equal(Backup2, moves[2]);
    }

    [Fact]
    public void AHomeSectorKeepsOneOfEachTypeWhileDifferentTypesStayHome()
    {
        // One Galaxy and one Keldon at home: nothing is a duplicate, so nothing moves.
        var kept = new[] { GalaxyAt(1, Home, 9_000), new FleetShip(2, Home, "MC Keldon 1", 40_000, 0, 0, "Keldon Warship") };

        Assert.Empty(CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]));
    }

    [Fact]
    public void ABackupHomeDuplicateMovesOnToAnotherFreeBackupHome()
    {
        // Two Galaxies share backup 1: the weaker moves on to backup 2, which has none.
        var kept = new[] { GalaxyAt(1, Backup1, 9_000), GalaxyAt(2, Backup1, 5_000) };

        IReadOnlyDictionary<int, int> moves = CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]);

        Assert.Equal(Backup2, moves[2]);
        Assert.False(moves.ContainsKey(1));
    }

    [Fact]
    public void ShipsOutsideHomeAndBackupHomesAreNotMoved()
    {
        var kept = new[] { GalaxyAt(1, 555, 9_000), GalaxyAt(2, 555, 5_000) };

        Assert.Empty(CorpFleetCleanup.SpreadDuplicates(kept, Home, [Backup1, Backup2]));
    }
}
