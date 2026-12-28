using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpFarmSitesTests
{
    [Fact]
    public void AFarmKeepsWhatItsOwnCitadelNeeds()
    {
        Assert.True(AutonomousTestWorker.SourceNeedsItFirst(2_500, 15_000)); // corp-b's site 16026, 2026-12-27 00:49
        Assert.False(AutonomousTestWorker.SourceNeedsItFirst(40_000, 2_500)); // the smaller need is met first
        Assert.False(AutonomousTestWorker.SourceNeedsItFirst(null, 15_000)); // it lacks none, or its colonists are far off
    }

    // The home bubble behind gate 14743: home 20784 is its deepest sector.
    private static readonly AutonomousHomeCandidate HomeBubble =
        new(20784, 14743, 8, 6, 30, 17, 2, 80.0) { SectorsDeepestFirst = [20784, 5001, 5002, 5003, 5004, 5005] };

    private static readonly AutonomousHomeCandidate Backup =
        new(7000, 6999, 6, 5, 25, 20, 1, 60.0) { SectorsDeepestFirst = [7000, 7001, 7002] };

    private static readonly AutonomousHomeCandidate BetterBackup =
        new(8000, 7999, 12, 9, 28, 22, 3, 70.0) { SectorsDeepestFirst = [8000, 8001] };

    [Fact]
    public void SitesFillTheHomeBubbleDeepestFirstThenTheBestBackupBubbles()
    {
        IReadOnlyList<int> sites = CorpFarmSites.Sites(20784, [Backup, HomeBubble, BetterBackup]);

        // Three more sectors behind the home gate, then backup homes by score.
        Assert.Equal([5001, 5002, 5003, 8000, 7000], sites);
    }

    [Fact]
    public void WithoutTheHomeBubbleOnTheMapOnlyBackupHomesAreSites()
    {
        Assert.Equal([8000, 7000], CorpFarmSites.Sites(20784, [Backup, BetterBackup]));
    }

    [Fact]
    public void TheHomeBubbleIsUsedEvenWhenItIsNotACandidate()
    {
        // Our own planets keep the home bubble off the candidate list; its sectors are passed in from the map.
        IReadOnlyList<int> sites = CorpFarmSites.Sites(20784, [Backup], [20784, 6001, 6002, 6003, 6004]);

        Assert.Equal([6001, 6002, 6003, 7000], sites);
    }

    [Fact]
    public void FarmersKeepTheirSitesAndNewcomersTakeTheNextFreeOne()
    {
        IReadOnlyList<int> sites = [5001, 5002, 8000];
        var current = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["b"] = 5002 };

        IReadOnlyDictionary<string, int> assigned = CorpFarmSites.Assign(["a", "b", "c"], sites, current);

        Assert.Equal(5002, assigned["b"]);
        Assert.Equal(5001, assigned["a"]);
        Assert.Equal(8000, assigned["c"]);
    }

    [Fact]
    public void AFarmerStaysAtItsSiteOnceOurOwnPlanetsStandThere()
    {
        // corp-a's CEO, 2026-12-27 03:27: 3488 left the candidate list because our planets stood in it, and 2788 was next.
        var current = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ceo"] = 3488 };
        IReadOnlyList<int> open = CorpFarmSites.WithHeldSites([2788, 7000], current.Values, new HashSet<int>());
        Assert.Equal([2788, 7000, 3488], open);
        Assert.Equal(3488, CorpFarmSites.Assign(["ceo"], open, current, [])["ceo"]);

        // A site a rival took is given up.
        IReadOnlyList<int> lost = CorpFarmSites.WithHeldSites([2788, 7000], current.Values, new HashSet<int> { 3488 });
        Assert.Equal(2788, CorpFarmSites.Assign(["ceo"], lost, current, [])["ceo"]);
    }

    [Fact]
    public void ASiteNoLongerOnTheMapIsReassigned()
    {
        var current = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["a"] = 9999 };

        Assert.Equal(5001, CorpFarmSites.Assign(["a"], [5001], current)["a"]);
    }

    [Fact]
    public void FarmSitePostsRoundTrip()
    {
        Assert.Equal(("learner-02", 5001), CorpFarmSites.Parse(CorpFarmSites.Format("learner-02", 5001)));
        Assert.Null(CorpFarmSites.Parse("garbage"));
    }

    [Fact]
    public void ACitadelRefusedForProductsCallsForMassUpgrade()
    {
        // Observed 2026-11-27 on Farm 3: the build was refused until the planet held 150 Equipment.
        string[] refused =
        [
            "Planet #10 'Farm 3' (Class L): <Build Citadel> | Do you wish to construct one? Yes | " +
            "You need 150 units of Equipment to build a citadel. | Try again later when you have enough of everything on this planet."
        ];
        string[] busy = ["Planet #9 'Farm 2' (Class M): <Enter Citadel> | You may not upgrade while the Quasar Cannon is being built."];

        Assert.True(AutonomousTestWorker.CitadelShortOfProducts(refused));
        Assert.False(AutonomousTestWorker.CitadelShortOfProducts(busy));
    }

    [Fact]
    public void ProductsWaitWhileMostOfACitadelsColonistsAreMissing()
    {
        // Farm 16246-5, 2026-12-26 18:42; the second is corp-b's home planet, 1,405,000 of 2,000,000 on 2026-12-22.
        string[] newFarm = ["You need 2,800,000 Colonists to build a citadel.", "You need 10,000 units of Fuel Ore to build a citadel."];
        string[] nearly = ["You need 2,000,000 Colonists to build a citadel.", "You need 3,000 units of Fuel Ore to build a citadel."];
        string[] enough = ["You need 3,000 units of Fuel Ore to build a citadel."];

        Assert.True(AutonomousTestWorker.CitadelColonistsFar(0, newFarm));
        Assert.False(AutonomousTestWorker.CitadelColonistsFar(1_405_000, nearly));
        // An upgrade says it shorter (corp-b, 2026-12-26 18:53).
        Assert.True(AutonomousTestWorker.CitadelColonistsFar(5_000_000, ["You need 14,000,000 Colonists."]));
        Assert.False(AutonomousTestWorker.CitadelColonistsFar(0, enough));
    }

    [Fact]
    public void AnUpgradeShortOnlyOfColonistsTakesTheCeosLoads()
    {
        // Corp-b's home planet, 2026-12-27 00:21: every product for the TransWarp drive, 9,420,000 of 14,000,000 colonists.
        string[] colonistsOnly = ["You need 14,000,000 Colonists.", "Try again later when you have enough of everything on this planet."];
        string[] fuelToo = ["You need 14,000,000 Colonists.", "You need 7,000 units of Fuel Ore."];

        Assert.Equal(14_000_000, AutonomousTestWorker.ColonistsNeeded(colonistsOnly));
        Assert.True(AutonomousTestWorker.UpgradeWaitsForColonists(9_420_000, colonistsOnly, underWay: false));
        Assert.True(AutonomousTestWorker.UpgradeWaitsForColonists(9_420_000, fuelToo, underWay: false));
        string[] equipmentToo = ["You need 14,000,000 Colonists.", "You need 8,000 units of Equipment."];
        Assert.False(AutonomousTestWorker.UpgradeWaitsForColonists(9_420_000, equipmentToo, underWay: false));
        Assert.True(AutonomousTestWorker.UpgradeWaitsForColonists(9_420_000, equipmentToo, underWay: true));
        Assert.False(AutonomousTestWorker.UpgradeWaitsForColonists(5_000_000, colonistsOnly, underWay: true));
        Assert.False(AutonomousTestWorker.UpgradeWaitsForColonists(14_100_000, ["You need 7,000 units of Fuel Ore."], underWay: true));
        Assert.False(AutonomousTestWorker.UpgradeWaitsForColonists(1_500_000, ["You need 2,000,000 Colonists to build a citadel."], underWay: false));
    }

    [Fact]
    public void WhatTheCitadelWaitsForSurvivesARestart()
    {
        DateTimeOffset at = new(2026, 12, 27, 0, 21, 16, TimeSpan.Zero);
        (string, DateTimeOffset, long?, bool)? upgrade = ("Halcyon 03-1318-1", at, 14_000_000, true);
        (string, DateTimeOffset, long?, bool)? first = ("Farm 2", at, null, false);

        Assert.Equal(upgrade, AutonomousTestWorker.ReadCitadelWants(AutonomousTestWorker.SaveCitadelWants(upgrade)));
        Assert.Equal(first, AutonomousTestWorker.ReadCitadelWants(AutonomousTestWorker.SaveCitadelWants(first)));
        Assert.Equal(first, AutonomousTestWorker.ReadCitadelWants($"Farm 2|{at:O}")); // as older builds saved it
        Assert.Null(AutonomousTestWorker.ReadCitadelWants(string.Empty));
        Assert.Equal(string.Empty, AutonomousTestWorker.SaveCitadelWants(null));
    }

    [Fact]
    public void OnlyTheTreasuryPlanetsCitadelGivesTheCorpBalance()
    {
        // Observed 2026-11-27: a farm citadel's empty treasury was taken as the corp's balance.
        string post =
            "Planet #9 'Farm 2' (Class M): <Enter Citadel> | Citadel treasury contains 21,830,506 credits. | You leave the citadel || " +
            "Planet #10 'Farm 3' (Class L): <Enter Citadel> | Citadel treasury contains 0 credits. | You leave the citadel";
        Assert.Equal(21_830_506, AutonomousTestWorker.CorpTreasuryReading([post]));

        string[] landedOnFarm = ["Planet #380 in sector 22199: Farm 22199-2", "Planet has a level 1 Citadel, treasury contains 0 credits."];
        Assert.Null(AutonomousTestWorker.CorpTreasuryReading(landedOnFarm));

        string[] withdrawal = ["You have 1,700,000 credits, and the Treasury has 16,629,315"];
        Assert.Equal(16_629_315, AutonomousTestWorker.CorpTreasuryReading(withdrawal));
    }

    [Fact]
    public void AHoloShipShortOfABeaconFighterOrTwoIsStillFull()
    {
        // Game X catalog: Colonial HoloShip 250 holds, 500 fighters, 1,000 shields.
        var holo = new ShipSpec("Colonial HoloShip", 71_000, 250, 500, 1_000, 5, false, 0.6, 0);

        Assert.True(AutonomousTestWorker.HullAtMaximums(498, 1_000, 250, holo)); // two beacon fighters left behind
        Assert.False(AutonomousTestWorker.HullAtMaximums(300, 1_000, 250, holo));
        Assert.False(AutonomousTestWorker.HullAtMaximums(500, 1_000, 200, holo)); // holds still to buy
        Assert.False(AutonomousTestWorker.HullAtMaximums(500, null, 250, holo)); // shields unknown
    }

    [Fact]
    public void AFarmerOnAFarBackupSiteMovesIntoAFreeHomeBubbleSite()
    {
        IReadOnlyList<int> sites = [22199, 5002, 509];
        int[] homeBubble = [22199, 5002];
        var current = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ceo"] = 22199, ["defender"] = 509 };

        IReadOnlyDictionary<string, int> assigned = CorpFarmSites.Assign(["ceo", "defender"], sites, current, homeBubble);

        Assert.Equal(22199, assigned["ceo"]);
        Assert.Equal(5002, assigned["defender"]); // out of the far bubble, behind the home gate

        // With no home-bubble site free, the backup site is kept.
        IReadOnlyDictionary<string, int> full = CorpFarmSites.Assign(["ceo", "other", "defender"], sites,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ceo"] = 22199, ["other"] = 5002, ["defender"] = 509 }, homeBubble);
        Assert.Equal(509, full["defender"]);
    }

    [Fact]
    public void WorldTradesOwnPromptGivesTheSectorTheSnapshotMissed()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var situation = new GameSituationReport(now, GamePresenceState.Connected, GameAuthenticationState.Authenticated,
            GameSynchronizationState.Healthy, "Command", now, new GameSnapshot(23005, 5_800_000, 0, null, now), [])
        {
            RecentServerText =
            [
                new ObservedGameText(now, "Command [TL=00:00:00]:[23005] (?=Help)? :"),
                new ObservedGameText(now, "Computer command [TL=00:00:00]:[7163] (?=Help)?"),
                new ObservedGameText(now, "Command [TL=00:00:00]:[7163] (?=Help)? :")
            ]
        };

        Assert.Equal(7163, AutonomousTestWorker.LatestPromptSector(situation));
        Assert.Null(AutonomousTestWorker.LatestPromptSector(situation with { RecentServerText = [] }));
    }

    [Fact]
    public void GridFighterReportsBecomeSightings()
    {
        // Observed 2026-11-28: every corp member receives these from the corp's toll fighters.
        string[] lines =
        [
            "Deployed Fighters Report Sector 7163: Cardassian Gul'K'T'lok's Hideki entered sector.",
            "Borg 18 of Subjunction  3 destroyed 1 of your fighters in sector 3668",
            "Deployed Fighters Report Sector 9116: Borg 8 of SubJunction  3's Probe entered sector."
        ];

        var reports = AutonomousTestWorker.ParseGridReports(lines);

        Assert.Equal(2, reports.Count);
        Assert.Equal((7163, "Cardassian Gul'K'T'lok", "Hideki"), reports[0]);
        Assert.Equal((9116, "Borg 8 of SubJunction  3", "Probe"), reports[1]);
    }

    [Fact]
    public void ARepeatedThreatIsPostedOncePerFiveMinutes()
    {
        var recent = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        const string body = "23005|Maquis Pirate Hovar Smith (Maquis Defiant Escort, 70,000 fighters)";

        Assert.False(AutonomousTestWorker.IsRepeatAlert(recent, "threat", body, now));
        Assert.True(AutonomousTestWorker.IsRepeatAlert(recent, "threat", body, now.AddSeconds(2)));
        Assert.False(AutonomousTestWorker.IsRepeatAlert(recent, "threat", body, now.AddMinutes(6)));
        Assert.False(AutonomousTestWorker.IsRepeatAlert(recent, "swap-need", "x", now));
        Assert.False(AutonomousTestWorker.IsRepeatAlert(recent, "swap-need", "x", now)); // only alerts are deduplicated
    }

    [Fact]
    public void SpareErrandsWaitWhileAStrongerAlienHoldsStarDock()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var threats = new Dictionary<int, (int Fighters, DateTimeOffset At, string Text)>
        {
            [23005] = (3_000, now.AddMinutes(-2), "23005|Robber Jean Painter (Bajoran Freighter, 3,000 fighters)")
        };
        Assert.True(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 500, now));
        Assert.False(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 75_000, now)); // we outgun it
        Assert.False(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 500, now.AddMinutes(25))); // stale sighting
        Assert.False(AutonomousTestWorker.DockGuardedByThreat(threats, 1, 500, now)); // another sector
        // More than half our fighters, criminal: the flee reflex would leave it at once, so the trip waits.
        threats[23005] = (78_912, now.AddMinutes(-1), "23005|Terrorist Vor (Vulcan StarShip, 78,912 fighters)");
        Assert.True(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 112_272, now));
        Assert.False(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 160_000, now));
        // A good-aligned Vulcan (observed 2026-12-05: Lieutenant J.G. Sovrick) does not hold StarDock for sales.
        threats[23005] = (78_912, now.AddMinutes(-1), "23005|Vulcan Lieutenant J.G. Sovrick (Vulcan StarShip, 78,912 fighters)");
        Assert.False(AutonomousTestWorker.DockGuardedByThreat(threats, 23005, 112_272, now));
    }

    [Fact]
    public void OnlyShipsTheAlienCouldBeatShunItsSector()
    {
        Assert.False(AutonomousTestWorker.ShunsCombatSector(3_000, 75_000)); // the CEO's Nova goes to StarDock
        Assert.True(AutonomousTestWorker.ShunsCombatSector(3_000, 500)); // a HoloShip stays clear
        Assert.True(AutonomousTestWorker.ShunsCombatSector(3_000, 5_999)); // under twice its fighters
        Assert.True(AutonomousTestWorker.ShunsCombatSector(null, 75_000)); // attacked by something unknown
        Assert.True(AutonomousTestWorker.ShunsCombatSector(0, 75_000)); // a grid report with no strength
    }

    [Fact]
    public void ADroppedConnectionSendsTowsBackForTheShip()
    {
        Assert.Equal(("Out", "None"), AutonomousTestWorker.TowStagesAfterDisconnect("Home", "None"));
        Assert.Equal(("None", "Recover"), AutonomousTestWorker.TowStagesAfterDisconnect("None", "Home"));
        Assert.Equal(("None", "Recover"), AutonomousTestWorker.TowStagesAfterDisconnect("None", "HomeFuel"));
        Assert.Equal(("Fuel", "Buy"), AutonomousTestWorker.TowStagesAfterDisconnect("Fuel", "Buy")); // nothing in tow yet
    }

    [Fact]
    public void TheEscortsArrivalKeepsTheRequesterUndocked()
    {
        Assert.True(AutonomousTestWorker.MateArrived(["Yorktown IV", "DraisKorix warps into the sector."], "DraisKorix"));
        Assert.False(AutonomousTestWorker.MateArrived(["Yorktown IV", "You leave the port."], "DraisKorix"));
        Assert.False(AutonomousTestWorker.MateArrived(["anything"], string.Empty)); // nobody named
    }

    [Fact]
    public void TheLoginAvoidListingIsReadAsAlreadySet()
    {
        IReadOnlySet<int> listed = AutonomousTestWorker.ParseLoginAvoidList([
            "Delete messages? (Y/N) [N]",
            "<Scanning for Hazardous Sectors you have marked to Avoid>",
            "858   3199   3515",
            "  21045  21046  29182",
            "Do you wish to clear some avoids? (Y/N) [N]",
            "Sector  : 4419 in uncharted space."]);
        Assert.Equal(new HashSet<int> { 858, 3199, 3515, 21045, 21046, 29182 }, listed);
        Assert.Empty(AutonomousTestWorker.ParseLoginAvoidList(["Sector  : 4419 in uncharted space.", "1 2 3"]));
    }

    [Fact]
    public void AMissedNamePromptIsAnsweredOnceAfterAShortWait()
    {
        DateTimeOffset connected = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.ShouldNudgeLoginPrompt(true, false, false, connected, connected.AddSeconds(9)));
        Assert.False(AutonomousTestWorker.ShouldNudgeLoginPrompt(true, false, false, connected, connected.AddSeconds(3))); // too soon
        Assert.False(AutonomousTestWorker.ShouldNudgeLoginPrompt(true, true, false, connected, connected.AddSeconds(9))); // prompt seen
        Assert.False(AutonomousTestWorker.ShouldNudgeLoginPrompt(true, false, true, connected, connected.AddSeconds(9))); // once only
        Assert.False(AutonomousTestWorker.ShouldNudgeLoginPrompt(false, false, false, connected, connected.AddSeconds(9))); // logged in
        Assert.False(AutonomousTestWorker.ShouldNudgeLoginPrompt(true, false, false, null, connected.AddSeconds(9))); // not connected
        Assert.True(TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(AutonomousTestWorker.TwgsNamePromptText, out string surface));
        Assert.Equal("BBSName", surface);
    }

    [Fact]
    public void WarshipsRefillToTheirCatalogFightersAtClassZeroPorts()
    {
        ShipSpec[] catalog =
        [
            new("Nova StarShip", 700_000, 180, 75_000, 6_000, 4, true, 1.6, 30_000),
            new("Colonial HoloShip", 71_000, 250, 500, 1_000, 5, false, 1.0, 0)
        ];
        Assert.Equal(75_000, AutonomousTestWorker.ClassZeroMaximumFighters("Bofors Nova StarShip", catalog));
        Assert.Equal(0, AutonomousTestWorker.ClassZeroMaximumFighters("Martin Ind Colonial HoloShip", catalog)); // a trade ship
        Assert.Equal(55_000, AutonomousTestWorker.ClassZeroMaximumFighters("Enterprise StarShip", catalog));
        Assert.Equal(0, AutonomousTestWorker.ClassZeroMaximumFighters("Unknown Freighter", catalog));
    }

    [Fact]
    public void OnlyTheArmedCapturePilotChasesSightingsOfUnknownStrength()
    {
        Assert.False(AutonomousTestWorker.HuntsSighting(0, 55_000, AutonomousTestWorker.RoleOps, 1.1)); // the CEO stays out
        Assert.True(AutonomousTestWorker.HuntsSighting(0, 74_000, AutonomousTestWorker.RoleCapturer, 1.1));
        Assert.False(AutonomousTestWorker.HuntsSighting(0, 30_000, AutonomousTestWorker.RoleCapturer, 1.1)); // under-armed
        Assert.True(AutonomousTestWorker.HuntsSighting(6_000, 55_000, AutonomousTestWorker.RoleDefender, 1.1)); // known and weak
        Assert.False(AutonomousTestWorker.HuntsSighting(60_000, 55_000, AutonomousTestWorker.RoleDefender, 1.1)); // known and strong
        Assert.False(AutonomousTestWorker.HuntsSighting(6_000, 75_000, AutonomousTestWorker.RoleOps, 1.1)); // the CEO starts nothing
    }

    [Fact]
    public void AStrongerAlienWarpingInIsFledEvenWhenDocked()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ObservedGameText[] lines =
        [
            new(now.AddSeconds(-60), "Shipboard Computers Bajoran Bolka Opren destroyed 1302 shield points and 32160 fighters."),
            new(now.AddSeconds(-59), "You fled from Bajoran Bolka Opren to sector 16669"),
            new(now.AddSeconds(-30), "Bolka Opren warps into the sector."),
            new(now.AddSeconds(-29), "a Bajoran ship docks at Great Shahr.")
        ];
        (int, string)[] threats = [(75_000, "21842|Bajoran Lieutenant Bolka Opren (Bajoran StarShip, 75,000 fighters)")];
        SectorAlien? arrived = AutonomousTestWorker.ArrivedHostile(lines, threats, 41_046, now);
        Assert.NotNull(arrived);
        Assert.Equal("Bolka Opren", arrived!.Name);
        Assert.Equal(75_000, arrived.Fighters);
        // Weaker and never shot at us: no flight.
        Assert.Null(AutonomousTestWorker.ArrivedHostile([new(now.AddSeconds(-5), "Kemp warps into the sector.")],
            [(3_000, "1|Kemp (Freighter, 3,000 fighters)")], 41_046, now));
        // It arrived before our last move: a different sector.
        Assert.Null(AutonomousTestWorker.ArrivedHostile(
            [new(now.AddSeconds(-20), "Bolka Opren warps into the sector."), new(now.AddSeconds(-10), "To which Sector ? 2596")],
            threats, 41_046, now));
    }

    [Fact]
    public void TheComputerAndCorporateMenusAreNotTheCommandPrompt()
    {
        Assert.True(TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface("Computer command [TL=00:00:00]:[23005] (?=Help)?", out string computer));
        Assert.Equal("Computer", computer);
        Assert.True(TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface("Corporate command [TL=00:00:00]:[20784] (?=Help)?", out string corporate));
        Assert.Equal("Corporate", corporate);
        Assert.True(TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface("Command [TL=00:00:00]:[23005] (?=Help)? :", out string command));
        Assert.Equal("Command", command);
    }

    [Fact]
    public void TheCeoDoesNotStartVillainFights()
    {
        Assert.False(AutonomousTestWorker.StartsVillainFight(AutonomousTestWorker.RoleOps));
        Assert.True(AutonomousTestWorker.StartsVillainFight(AutonomousTestWorker.RoleCapturer));
        Assert.True(AutonomousTestWorker.StartsVillainFight(AutonomousTestWorker.RoleDefender));
    }

    [Fact]
    public void AnEscortIsAskedForOnlyOnceTheShipIsEmptyOfFighters()
    {
        Assert.True(AutonomousTestWorker.EscortBeaconEmptiedShip(500, 502)); // all 500 dropped beside 2 already there
        Assert.True(AutonomousTestWorker.EscortBeaconEmptiedShip(500, 500));
        Assert.False(AutonomousTestWorker.EscortBeaconEmptiedShip(500, 2)); // refused: "You are limited to 500"
        Assert.False(AutonomousTestWorker.EscortBeaconEmptiedShip(0, 0)); // no fighter to be the locator beam
    }

    [Fact]
    public void ASwapIsAskedForOnlyWithABeaconInTheSector()
    {
        string[] refused = ["You have 0 fighters available.", "How many fighters do you want defending this sector?  2",
            "You don't have that many fighters available."];
        Assert.False(AutonomousTestWorker.SwapBeaconPlaced(refused, 0));
        Assert.True(AutonomousTestWorker.SwapBeaconPlaced(refused, 1)); // a corp fighter already stands here
        Assert.True(AutonomousTestWorker.SwapBeaconPlaced(["You have 500 fighters available.", "Done."], 0));
    }

    [Fact]
    public void TheCapturePilotGoesAfterHullsTheCorpDoesNotKnow()
    {
        string[] known = ["Nova StarShip", "Colonial HoloShip", "Romulen Battle Cruiser", "Maquis Defiant Escort", "Cardassian Freighter"];
        Assert.True(AutonomousTestWorker.IsUnknownHull("Breen Interdictor Warship", known));
        Assert.False(AutonomousTestWorker.IsUnknownHull("Romulen Battle Cruiser", known)); // fought already
        Assert.False(AutonomousTestWorker.IsUnknownHull("Defiant Escort", known)); // the yard's short name for a known hull
        Assert.False(AutonomousTestWorker.IsUnknownHull(null, known));
        Assert.Equal("Breen Interdictor Warship",
            AutonomousTestWorker.SightingHull("25441|Breen Shige Noibog (Breen Interdictor Warship, 90,979 fighters)"));
        Assert.Equal("Bioprobe", AutonomousTestWorker.SightingHull("20146|Species 8472 Eenn'Vaa (Bioprobe) - grid report"));
        Assert.Null(AutonomousTestWorker.SightingHull("23005| Hovar Smith (unknown ship, 70,000 fighters)"));
    }

    [Fact]
    public void TheCapturePilotsErrandFundsARealRefill()
    {
        Assert.Equal((128_000 - 29_229) * 200L, AutonomousTestWorker.HunterRefillCost(29_229)); // about 19.8M
        Assert.Equal(0, AutonomousTestWorker.HunterRefillCost(130_000));
    }

    [Fact]
    public void AnUnderArmedWarshipTakesTheHomeSurplusFirst()
    {
        Assert.Equal(46_525, AutonomousTestWorker.HomeSurplusToTake(76_550, 22_000, 46_525)); // the room aboard caps it
        Assert.Equal(54_550, AutonomousTestWorker.HomeSurplusToTake(76_550, 22_000, 100_000)); // the guard stays
        Assert.Equal(0, AutonomousTestWorker.HomeSurplusToTake(23_000, 22_000, 50_000)); // too little to bother
    }

    [Fact]
    public void FightingMembersKeepTheirFightersToppedUp()
    {
        Assert.True(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleOps, 60_000, 75_000)); // 80%
        Assert.False(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleOps, 70_000, 75_000)); // 93%
        Assert.True(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleDefender, 53_534, 75_000));
        Assert.True(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleColonizer, 50_000, 75_000));
        Assert.False(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleEarner, 0, 75_000)); // earners trade
        Assert.False(AutonomousTestWorker.WarshipNeedsTopUp(AutonomousTestWorker.RoleOps, 0, 0)); // not a warship
    }

    [Fact]
    public void WorldTradeStopsForTerritoryNotYetOnTheAvoidList()
    {
        Assert.True(AutonomousTestWorker.HasUnavoidedTerritory([18492], [26991, 3199]));
        Assert.False(AutonomousTestWorker.HasUnavoidedTerritory([18492], [18492]));
        Assert.False(AutonomousTestWorker.HasUnavoidedTerritory([], [18492]));
    }

    [Fact]
    public void YardGivesUpOnAShipWithNoSafeRouteAfterTwoMinutes()
    {
        var since = new DateTimeOffset(2026, 11, 28, 21, 25, 0, TimeSpan.Zero);
        Assert.False(AutonomousTestWorker.YardRouteGivenUp(since, since.AddSeconds(90)));
        Assert.True(AutonomousTestWorker.YardRouteGivenUp(since, since.AddMinutes(2)));
    }

    [Fact]
    public void LoginAvoidListReadsEveryRowOfALongList()
    {
        IReadOnlySet<int> listed = AutonomousTestWorker.ParseLoginAvoidList([
            "<Scanning for Hazardous Sectors you have marked to Avoid>",
            "    527   1220   1460   1563   2363   3199   3515   3578   3998   5095   5951",
            "   6434   6596   6921   7928   9218  10257  10709  11036  11064  12100  12309",
            "  27993  29691",
            "Sector  : 1639 in uncharted space."
        ]);
        Assert.Equal(24, listed.Count);
        Assert.Contains(29691, listed);
        Assert.DoesNotContain(1639, listed);

        // The game repeats a row it redraws (observed 2026-12-02 07:05:36 on 05's login): partial and full copies both parse.
        IReadOnlySet<int> redrawn = AutonomousTestWorker.ParseLoginAvoidList([
            "[Pause] - Delete messages? (Y/N) [N] ",
            "<Scanning for Hazardous Sectors you have marked to Avoid>",
            "   6921   6950   7022   7174   7210   7238   7264   7273   7375   7393   ",
            "   6921   6950   7022   7174   7210   7238   7264   7273   7375   7393   7448",
            "   8721   8790   8838   8879   8905   8929",
            "   8721   8790   8838   8879   8905   8929   9064   9218   9564   9869  10012",
            "Do you wish to clear some avoids? (Y/N) [N] "
        ]);
        Assert.Equal(22, redrawn.Count);
        Assert.Contains(6921, redrawn);
        Assert.Contains(10012, redrawn);
    }

    [Fact]
    public void OnlyLiveUnavoidPostsRebuildTheShipAvoidList()
    {
        var started = new DateTimeOffset(2026, 11, 28, 23, 0, 30, TimeSpan.Zero);
        Assert.False(AutonomousTestWorker.IsLiveTeamPost(started.AddHours(-3), started)); // replayed history
        Assert.True(AutonomousTestWorker.IsLiveTeamPost(started.AddMinutes(4), started));
    }
}
