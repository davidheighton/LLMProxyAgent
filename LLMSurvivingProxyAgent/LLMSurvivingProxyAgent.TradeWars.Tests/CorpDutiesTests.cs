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

    [Theory]
    [InlineData(135_708, 110_708)] // corp-c's 02 after its GunStar, 2026-12-27 08:52: it kept 120
    [InlineData(20_000, 0)]
    [InlineData(280_000, 150_000)]
    [InlineData(1_000_000, 500_000)]
    public void ANewHullIsOutfittedDownToATradingStake(long credits, long budget)
    {
        Assert.True(AutonomousTestWorker.OutfitsInOnePurchase(credits));
        Assert.Equal(budget, AutonomousTestWorker.NewHullOutfitBudget(credits));
    }

    [Theory]
    [InlineData(true, true, 0, 124, true, true)] // corp-d's CEO, 2026-12-27 09:35: 40 of 125 holds
    [InlineData(true, true, 0, 124, false, false)] // later on a bare ship arms first
    [InlineData(false, true, 600, 700, false, true)]
    [InlineData(true, false, 0, 0, true, false)]
    [InlineData(false, false, 2_000, 500, false, true)]
    [InlineData(false, false, 600, 700, true, false)]
    public void AStartingCorpsTraderBuysHoldsWithItsFirstArms(bool unarmed, bool fewHolds, int fighters, int shields, bool startingOut, bool holds) =>
        Assert.Equal(holds, AutonomousTestWorker.BuysHoldsWhenArming(unarmed, fewHolds, fighters, shields, startingOut));

    [Theory]
    [InlineData(487, 82, 106_354)] // corp-c's 02, 2026-12-27 09:40
    [InlineData(1_047, 85, 160_395)] // a Courier from 40 holds to its 125
    [InlineData(1_047, 0, 0)]
    public void HoldsCostTwentyMoreEach(int nextCost, int holds, long total)
    {
        Assert.Equal(total, CargoHoldPrices.Total(nextCost, holds));
        Assert.Equal(holds, CargoHoldPrices.Affordable(nextCost, 200, total));
        Assert.Equal(Math.Min(holds, 5), CargoHoldPrices.Affordable(nextCost, 5, total));
    }

    [Theory]
    [InlineData(400_000, 40, 125, true)] // corp-d, 2026-12-27 09:58
    [InlineData(199_000, 40, 125, false)]
    [InlineData(400_000, 94, 125, false)]
    [InlineData(400_000, null, 125, false)]
    [InlineData(400_000, 40, 0, false)] // the hull is not in the catalog yet
    public void AShipShortOfHoldsLeavesItsTradeToBuyThem(long credits, int? holds, int maxHolds, bool trip) =>
        Assert.Equal(trip, CargoHoldPrices.WorthATrip(credits, holds, maxHolds));

    [Theory]
    // Corp-d's 03 at 27122, 2026-12-27 10:06:38: the toll was paid.
    [InlineData("Command", "Option? (A,D,I,R,P,S,?):?", "Do you want to pay it?", "Command [TL=00:00:00]:[27122] (?=Help)? :", "Command [TL=00:00:00]:[27122] (?=Help)? : I")]
    [InlineData("Command", "Option? (A,D,I,R,P,S,?):?", "Command [TL=00:00:00]:[27122] (?=Help)? :")]
    [InlineData(null, "Command [TL=00:00:00]:[8542] (?=Help)? :", "Option? (A,D,I,R,P,S,?):?")]
    [InlineData(null, "Command [TL=00:00:00]:[8542] (?=Help)? :", "Option? (A,D,I")] // still printing
    [InlineData(null, "Command [TL=00:00:00]:[8542] (?=Help)? :", "Option? (A,D,I,R,P,S,?):?", "Do you want to pay it?")]
    [InlineData(null)]
    public void AHalfEchoedKeyDoesNotReopenAnAnsweredEncounter(string? at, params string[] prompts) =>
        Assert.Equal(at, KeyTiming.PromptAfterEncounter(prompts
            .Select(text => (text, TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(text, out string surface) ? surface : null))
            .ToArray()));

    [Theory]
    [InlineData("Do you wish to tow a manned ship? (Y/N) ", "N")]
    [InlineData("Choose which ship to tow (Q=Quit) ?", "Q")]
    [InlineData("Do you wish to tow a manned ship? (Y/N) Yes", "N")]
    [InlineData("Command [TL=00:00:00]:[13296] (?=Help)? :", null)]
    public void AnUnansweredTowQuestionHasAWayOut(string prompt, string? key) =>
        Assert.Equal(key, KeyTiming.TowQuestionExit(prompt));

    [Theory]
    [InlineData("XenonKdx", true)]
    [InlineData("MirisBrenix", false)]
    [InlineData("Cardassian Gul'R'V'had", false)]
    public void AMateOnTheCeosOwnFightersIsNoThreat(string who, bool mate) =>
        Assert.Equal(mate, AutonomousTestWorker.IsCorpMate(who, ["TanionDraion", "OryonQuoeth", "XenonKdx"]));

    [Fact]
    public void TheDockedShipHearsOnlyAnEscortThatCameForItsOwnRequest()
    {
        DateTimeOffset asked = new(2026, 12, 27, 10, 22, 45, TimeSpan.Zero);
        AgentTeamMessage Post(string kind, string body, int seconds) => new(1, "corp-d", "ceo", null, kind, body, asked.AddSeconds(seconds));

        Assert.True(AutonomousTestWorker.EscortReported([Post("escort-here", "ship-03", 29)], "ship-03", asked));
        Assert.False(AutonomousTestWorker.EscortReported([Post("escort-ack", "ship-03", 6)], "ship-03", asked)); // still on its way
        Assert.False(AutonomousTestWorker.EscortReported([Post("escort-here", "ship-02", 29)], "ship-03", asked));
        Assert.False(AutonomousTestWorker.EscortReported([Post("escort-here", "ship-03", -600)], "ship-03", asked)); // an earlier tow
    }

    [Theory]
    [InlineData(125, false, false, true)] // corp-c's 03, made earner with colonists in every hold, 2026-12-27 10:23
    [InlineData(125, false, true, true)]
    [InlineData(0, true, true, true)]
    [InlineData(0, true, false, false)] // an earner passing Terra fetches none
    [InlineData(0, false, true, false)]
    public void ColonistsAboardAreDeliveredWhateverTheRole(int aboard, bool atTerra, bool colonizer, bool handled) =>
        Assert.Equal(handled, AutonomousTestWorker.HandlesColonists(aboard, atTerra, colonizer));

    [Theory]
    [InlineData(2623, false)]
    [InlineData(22240, false)]
    [InlineData(5228, true)]
    public void AnEncounterNeverClosesStarDockOrHome(int sector, bool shunned) =>
        Assert.Equal(shunned, AutonomousTestWorker.MayShunAfterEncounter(sector, 2623, 22240));

    [Theory]
    [InlineData(1, 1, true)] // corp-d's 03: a tow to StarDock asked for, now bound for Terra
    [InlineData(2623, 1, false)]
    [InlineData(null, 1, false)]
    [InlineData(null, 16, true)]
    public void ATripElsewhereEndsTheWaitForAnEscort(int? travellingTo, int minutesWaited, bool ends) =>
        Assert.Equal(ends, AutonomousTestWorker.EscortNoLongerWanted(travellingTo, 2623, TimeSpan.FromMinutes(minutesWaited)));

    [Theory]
    [InlineData(4, 13296, true)] // corp-d's CEO: it had asked for a meeting at home and now waits at StarDock
    [InlineData(4, 2623, false)]
    [InlineData(4, null, false)]
    [InlineData(11, 2623, true)]
    public void AShipWaitingAtStarDockAsksThereAtOnce(int minutesSincePost, int? askedToMeetAt, bool due)
    {
        DateTimeOffset now = new(2026, 12, 27, 10, 47, 9, TimeSpan.Zero);
        Assert.Equal(due, AutonomousTestWorker.WaitingNeedDue(now, now.AddMinutes(10 - minutesSincePost), askedToMeetAt, 2623));
    }

    [Theory]
    [InlineData(103, false, true)]
    [InlineData(-600, false, true)]
    [InlineData(501, false, false)]
    [InlineData(103, true, false)]
    [InlineData(null, false, false)] // not read yet
    public void AMemberTooLowInAlignmentHasNoCommission(int? alignment, bool granted, bool lacks) =>
        Assert.Equal(lacks, AutonomousTestWorker.LacksCommission(alignment, granted));

    [Theory]
    [InlineData("NoDrive", true, false)]
    [InlineData("NoDrive", false, true)]
    [InlineData("NotEnoughFuel", true, false)] // the ship deals with it itself
    [InlineData("NoLocatorBeam", true, true)]
    public void AFittedDriveEndsTheMissingDriveSignal(string reason, bool fitted, bool told) =>
        Assert.Equal(told, AutonomousTestWorker.RefusalStillHolds(reason, fitted));

    [Theory]
    [InlineData("learner-c48fbf-01", true, true)]
    [InlineData("learner-c48fbf-03", true, false)]
    [InlineData("learner-c48fbf-01", false, false)] // replayed at sign-on
    public void APaidShipMayAskAgainAtOnce(string paid, bool live, bool free) =>
        Assert.Equal(free, AutonomousTestWorker.PaymentFreesNextRequest(paid, "learner-c48fbf-01", live));

    [Theory]
    [InlineData(170, false, true)]
    [InlineData(-1, false, false)]
    [InlineData(null, false, false)]
    [InlineData(170, true, false)] // 1,000 alignment: the Federation's beacon needs no fighter
    public void ARefusedBeamIsNotAskedForAgain(int? minutesLeft, bool federation, bool refused)
    {
        DateTimeOffset now = new(2026, 12, 27, 11, 19, 0, TimeSpan.Zero);
        Assert.Equal(refused, AutonomousTestWorker.BeamRefusedLately(minutesLeft is { } left ? now.AddMinutes(left) : null, now, federation));
    }

    [Fact]
    public void ACeoDoesNotUpgradeAPortWithThePlanetMoney()
    {
        Assert.True(AutonomousTestWorker.UpgradeEatsPlanetMoney(true, 962_394));
        Assert.False(AutonomousTestWorker.UpgradeEatsPlanetMoney(false, 962_394));
        Assert.False(AutonomousTestWorker.UpgradeEatsPlanetMoney(true, 20_000_000));
    }

    [Theory]
    [InlineData("colonizer", true, false, 103, true)]
    [InlineData("colonizer", true, false, 1_000, false)] // the Federation beams it to Terra: it needs its fuel
    [InlineData("colonizer", true, true, 103, false)]
    [InlineData("colonizer", false, false, 103, false)]
    [InlineData("ops", true, false, 103, false)]
    [InlineData("ops", true, false, -14_815, true)] // an evil corp's CEO is its colonizer
    [InlineData("ops", false, false, -14_815, false)]
    public void AColonizerOnFootKeepsItsHoldsForColonists(string role, bool colonizing, bool away, int alignment, bool onFoot) =>
        Assert.Equal(onFoot, AutonomousTestWorker.CarriesColonistsOnFoot(role, colonizing, away, alignment));

    [Fact]
    public void NobodyBanksInACitadelThatIsNotBuilt()
    {
        Assert.True(AutonomousTestWorker.FirstCitadelUnbuilt(null, homeHasCitadel: false));
        Assert.False(AutonomousTestWorker.FirstCitadelUnbuilt(null, homeHasCitadel: true));
        Assert.False(AutonomousTestWorker.FirstCitadelUnbuilt(5_000_000, homeHasCitadel: false));
    }

    [Theory]
    [InlineData(8_542_333L, 7_500_000L)]
    [InlineData(3_050_000L, 2_000_000L)]
    [InlineData(1_200_000L, 250_000L)]
    [InlineData(40_000_000L, 15_000_000L)]
    [InlineData(null, 15_000_000L)]
    public void TheCeoAsksForWhatAMateCanPay(long? richest, long ask) => Assert.Equal(ask, AutonomousTestWorker.CeoCashAsk(richest));

    [Fact]
    public void ARequestPaidMeanwhileIsNoLongerOpen()
    {
        DateTimeOffset asked = new(2026, 12, 27, 11, 45, 20, TimeSpan.Zero);
        AgentTeamMessage paid = new(1, "corp-d", "learner-c48fbf-03", null, "funded", "learner-c48fbf-01", asked.AddSeconds(47));
        Assert.True(AutonomousTestWorker.PaidAfter([paid], "learner-c48fbf-01", asked));
        Assert.False(AutonomousTestWorker.PaidAfter([paid], "learner-c48fbf-01", asked.AddSeconds(62))); // asked again
        Assert.False(AutonomousTestWorker.PaidAfter([paid], "learner-c48fbf-02", asked));
    }

    [Theory]
    [InlineData(true, 15, 457_000, 4)]
    [InlineData(true, 15, 7_000_000, 1)]
    [InlineData(true, 1, 7_000_000, 39)] // it found nothing to bring
    [InlineData(false, 15, 7_000_000, 8)]
    [InlineData(false, 15, 297_000, 8)] // the purse is filled meanwhile
    [InlineData(false, 7, 7_000_000, 10)] // it ended by itself
    [InlineData(false, 1, 7_000_000, 39)]
    public void MaterialsForTheFirstCitadelAreGatheredWithoutLongRests(bool first, int ran, long credits, int rest) =>
        Assert.Equal(TimeSpan.FromMinutes(rest), AutonomousTestWorker.MassUpgradeRest(first, TimeSpan.FromMinutes(ran), credits));

    private static PlanetReport HomePlanet(int number, long fuel, long organics) => new(number, 22240, $"P{number}", 'M', "Earth type",
        [new(PlanetProduct.FuelOre, fuel, 3, 0, 100_000), new(PlanetProduct.Organics, organics, 7, 0, 100_000), new(PlanetProduct.Equipment, 0, 13, 0, 100_000)]);

    [Theory]
    [InlineData(2_000_000, 340, 2_645, 1_660)] // corp-c, 2026-12-27
    [InlineData(2_000_000, 553, 480, 380)]     // corp-d: the lender keeps 100,000
    [InlineData(2_000_000, 340, 110, null)]
    [InlineData(2_000_000, 1_995, 2_645, 5)]   // the last few are worth it
    [InlineData(2_000_000, 2_000, 2_645, null)]
    public void ANeighbourLendsTheFirstCitadelItsColonists(long needed, long standing, long neighbour, int? lent)
    {
        PlanetReport target = HomePlanet(9, standing, 0);
        var found = AutonomousTestWorker.NeighbourColonists(needed, target, [("Meridian 01-0947-1", target), ("Farm 1", HomePlanet(24, neighbour, 0))]);
        Assert.Equal(lent, found?.Thousands);
        Assert.Equal(lent is null ? null : "Farm 1", found?.Planet);
    }

    [Fact]
    public void TheNextCitadelGetsItsColonistsFromTheFullFarm()
    {
        // Corp-c's home, 2026-12-27 14:55.
        PlanetReport k = HomePlanet(10, 300, 0), o = HomePlanet(11, 250, 0), m = HomePlanet(9, 2_100, 0), farm = HomePlanet(24, 8_850, 0);
        (string, PlanetReport, IReadOnlyList<string>)[] home =
        [
            ("M", m, ["You need 4,000,000 Colonists."]),
            ("O", o, ["You need 2,800,000 Colonists to build a citadel."]),
            ("K", k, ["You need 2,000,000 Colonists to build a citadel.", "You need 4,000 units of Fuel Ore to build a citadel."]),
            ("Farm 1", farm, ["You need 7,000 units of Equipment."])
        ];
        Assert.Equal(("K", 2_000_000L), AutonomousTestWorker.NextCitadelForColonists(home));
        Assert.Equal(("M", 4_000_000L), AutonomousTestWorker.NextCitadelForColonists(home[..1]));
        Assert.Null(AutonomousTestWorker.NextCitadelForColonists(home[3..]));
        const int keeps = AutonomousTestWorker.LenderOfALaterCitadelKeepsThousands;
        Assert.Equal(1_700, AutonomousTestWorker.NeighbourColonists(2_000_000, k, [("Farm 1", farm)], keeps)?.Thousands);
        Assert.Null(AutonomousTestWorker.NeighbourColonists(2_000_000, k, [("Farm 1", HomePlanet(24, 4_000, 0))], keeps));
    }

    [Theory]
    [InlineData(1, false)] // corp-d 03, 2026-12-27 14:58
    [InlineData(10, false)]
    [InlineData(2623, false)]
    [InlineData(13296, false)]
    [InlineData(22727, true)]
    public void AnEncounterNeverClosesFedSpace(int sector, bool closes) =>
        Assert.Equal(closes, AutonomousTestWorker.MayShunAfterEncounter(sector, starDock: 2623, home: 13296));

    [Theory]
    [InlineData(1_550_000, true, null)] // corp-c's CEO, 2026-12-27 16:23
    [InlineData(531_730, true, 1_268_270L)]
    [InlineData(531_730, false, 7_500_000L)]
    public void ACeoWithATreasuryAsksOnlyForWorkingCash(long held, bool treasury, long? ask) =>
        Assert.Equal(ask, AutonomousTestWorker.CeoCashAsk(8_542_333, held, treasury));

    [Theory]
    [InlineData(32_006_328L, 1_114_795, true)] // corp-d's CEO, 2026-12-27 22:06
    [InlineData(1_500_000L, 1_114_795, false)]
    [InlineData(0L, 250_000, false)]
    [InlineData(null, 250_000, false)]
    public void AFullTreasuryPaysTheCeoRatherThanAMate(long? treasury, long ask, bool pays) =>
        Assert.Equal(pays, AutonomousTestWorker.TreasuryPaysWorkingCash(treasury, ask));

    [Theory]
    [InlineData(1_890, 18, 157, true)] // corp-c's CEO, 2026-12-27 22:11
    [InlineData(76, 0, 175, true)]
    [InlineData(76, 9, 0, false)] // full of something else
    [InlineData(302, 175, 0, false)]
    [InlineData(100, 100, 75, false)] // one load either way
    [InlineData(1_890, 170, 5, false)]
    [InlineData(6_000, 9, 166, true)] // corp-d's Fuel Ore for Farm 2, 2026-12-27 21:44
    public void JumpFuelIsSetDownWhenItCostsColonistLoads(int thousands, int empty, int fuel, bool parks) =>
        Assert.Equal(parks, AutonomousTestWorker.ParksFuelForLoads(thousands, empty, fuel));

    [Theory]
    [InlineData(1, 51, 49, true, false)] // corp-d 02, 2026-12-27 22:32
    [InlineData(8, 0, 100, true, false)]
    [InlineData(13296, 51, 49, true, true)]
    [InlineData(13296, 51, 49, false, false)]
    [InlineData(13296, 0, 0, false, true)]
    public void HoldsAreNeverClearedInFedSpace(int sector, int empty, int fuel, bool onFoot, bool clears) =>
        Assert.Equal(clears, AutonomousTestWorker.ClearsHoldsForColonists(sector, empty, fuel, onFoot));

    [Fact]
    public void ALandingTellsHowManyHoldsAreFree()
    {
        // Corp-d's CEO on Farm 1, 2026-12-27 23:08:11; its last ship status had the holds full.
        Assert.Equal(175, PlanetReport.ReadFreeHolds(["Planet #22 in sector 13296: Farm 1", "You have 175 free cargo holds."]));
        Assert.Null(PlanetReport.ReadFreeHolds(["You have 5,309,094 credits and 21 empty cargo holds."]));
        PlanetReport farm = HomePlanet(22, 4_701, 0);
        Assert.Equal(175, (farm with { FreeHolds = 175 }).NextLoad(0, 701));
        Assert.Equal(1, (farm with { FreeHolds = 175 }).NextLoad(0, 1));
        Assert.Equal(0, (farm with { FreeHolds = 0 }).NextLoad(175, 701));
        Assert.Equal(60, farm.NextLoad(60, 701));
    }

    [Fact]
    public void ASurveyFollowsTheGoods()
    {
        PlanetReport planet = new(18, 13296, "Halcyon 01-1011-7", 'C', "Glacial",
            [new PlanetProductionRow(PlanetProduct.Organics, 0, 50, 4_000, 10_000), new PlanetProductionRow(PlanetProduct.Equipment, 18_304, 2, 5_598, 150_000)]);
        PlanetReport after = planet.After(PlanetProduct.Equipment, -4_550);
        Assert.Equal((1_048, 4_000), (after.Row(PlanetProduct.Equipment)!.PlanetAmount, after.Row(PlanetProduct.Organics)!.PlanetAmount));
        Assert.Equal(0, after.After(PlanetProduct.Equipment, -2_000).Row(PlanetProduct.Equipment)!.PlanetAmount);
    }

    [Fact]
    public void ADrainedPlanetIsLeftAlone()
    {
        PlanetReport With(long fuel) => new(10, 22240, "Meridian 01-0947-2", 'K', "Desert wasteland",
            [new PlanetProductionRow(PlanetProduct.FuelOre, 20_405, 1, fuel, 500_000, 20_405)]);
        Assert.Equal(3_000, With(8_488).FerryLoad(PlanetProduct.FuelOre, 3_000, 50));
        Assert.Equal(99, With(99).FerryLoad(PlanetProduct.FuelOre, 3_000, 50));
        Assert.Equal(0, With(17).FerryLoad(PlanetProduct.FuelOre, 2_850, 50));
        Assert.Equal(8, With(17).FerryLoad(PlanetProduct.FuelOre, 8, 50)); // the last few of a price
        Assert.Equal(3_000, With(99).FerryLoad(PlanetProduct.Organics, 3_000, 50)); // a report without the row
    }

    [Fact]
    public void WhatWasJustFerriedIsNoLongerAskedFor()
    {
        string[] replies = ["You need 2,000 units of Fuel Ore to build it. You need 4,500 units of Organics to build it."];
        Assert.Equal("FuelOre=2000;Organics=4500", AutonomousTestWorker.GoodsAsked(replies));
        Assert.Equal("Organics=4000", AutonomousTestWorker.GoodsAsked(replies,
            new Dictionary<PlanetProduct, long> { [PlanetProduct.FuelOre] = 2_000, [PlanetProduct.Organics] = 500 }));
    }

    [Fact]
    public void GoodsTheFerriesBroughtAreNotBoughtAgain()
    {
        string[] replies = ["You need 2,000 units of Fuel Ore to build it."];
        Assert.True(AutonomousTestWorker.StillShortOfProducts(replies, new Dictionary<PlanetProduct, long> { [PlanetProduct.FuelOre] = 500 }));
        Assert.False(AutonomousTestWorker.StillShortOfProducts(replies, new Dictionary<PlanetProduct, long> { [PlanetProduct.FuelOre] = 2_000 }));
    }

    [Theory]
    [InlineData(31_551_059, 69, false)] // corp-c, 2026-12-27 22:25: on since 21:16 over a treasury read as empty
    [InlineData(16_000_000, 69, null)]
    [InlineData(16_000_000, 121, false)]
    public void EarnerModeEndsAtOnceAtTwiceTheAmount(long treasury, int minutes, bool? decision) =>
        Assert.Equal(decision, AutonomousTestWorker.EarnerModeDecision(true, treasury, TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void CitadelsShortOfGoodsAreVisitedWhenGatheringMayGoOn()
    {
        DateTimeOffset now = new(2026, 12, 27, 15, 56, 0, TimeSpan.Zero);
        DateTimeOffset usual = now.AddMinutes(90);
        Assert.Equal(now.AddMinutes(27), AutonomousTestWorker.NextVisitWhenShort(usual, now.AddMinutes(27), false, now));
        Assert.Equal(now.AddMinutes(15), AutonomousTestWorker.NextVisitWhenShort(usual, now, false, now));
        Assert.Equal(now.AddMinutes(8), AutonomousTestWorker.NextVisitWhenShort(usual, now.AddMinutes(27), true, now));
        Assert.Equal(now, AutonomousTestWorker.NextVisitWhenShort(now, now.AddMinutes(27), false, now));
    }

    [Fact]
    public void APlanetKeepsTheGoodsItsOwnCitadelIsPaidWith()
    {
        string[] reply = ["This planet does not have a Citadel on it.", "You need 40,000 units of Equipment to build a citadel."];
        PlanetReport farm = HomePlanet(20, 2_000, 825);
        Assert.True(AutonomousTestWorker.KeepsItsPrice(farm, reply, PlanetProduct.Organics));
        Assert.True(AutonomousTestWorker.KeepsItsPrice(farm, reply, PlanetProduct.FuelOre));
        Assert.False(AutonomousTestWorker.KeepsItsPrice(farm, reply, PlanetProduct.Equipment));
        Assert.False(AutonomousTestWorker.KeepsItsPrice(farm, ["<Enter Citadel>"], PlanetProduct.Organics));
        Assert.False(AutonomousTestWorker.KeepsItsPrice(HomePlanet(20, 100, 0),
            ["You need 2,800,000 Colonists to build a citadel."], PlanetProduct.Organics)); // its citadel is far off
    }

    [Fact]
    public void TheCeoReadsItsMailBeforeItPlans()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset? waiting = null;
        Assert.True(AutonomousTestWorker.PlansNow(now.AddSeconds(-50), ref waiting, now)); // an idle cycle
        Assert.False(AutonomousTestWorker.PlansNow(now.AddMinutes(-17), ref waiting, now)); // after Mass Upgrade
        Assert.True(AutonomousTestWorker.PlansNow(now.AddMinutes(-19), ref waiting, now.AddMinutes(2.1))); // no read came: plan anyway
        Assert.True(AutonomousTestWorker.PlansNow(now, ref waiting, now));
        Assert.Null(waiting);
    }

    [Theory]
    [InlineData("Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ?", true)]
    [InlineData("Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ? Y", false)] // answered already
    [InlineData("Command [TL=00:00:00]:[5228] (?=Help)? :", false)]
    [InlineData("Do you want to pay it?", false)]
    public void TheAutopilotsStopQuestionIsKnown(string prompt, bool asks) =>
        Assert.Equal(asks, LLMSurvivingProxyAgent.Core.KeyTiming.AsksToStopHere(prompt));

    [Fact]
    public async Task APromptThatComesInTimeIsWaitedFor()
    {
        int looks = 0;
        Assert.True(await LLMSurvivingProxyAgent.Core.KeyTiming.WithinAsync(() => ++looks >= 3, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(await LLMSurvivingProxyAgent.Core.KeyTiming.WithinAsync(() => false, TimeSpan.FromMilliseconds(120), CancellationToken.None));
    }

    [Fact]
    public void ALenderKeepsTheColonistsItsOwnCitadelAsksFor()
    {
        PlanetReport target = HomePlanet(10, 2_002, 0);
        (string, PlanetReport)[] home = [("M1", HomePlanet(9, 11_937, 0)), ("Farm 1", HomePlanet(24, 19_064, 0))];
        Dictionary<string, long> asked = new() { ["M1"] = 12_000_000 };
        Assert.Equal(("Farm 1", PlanetProduct.FuelOre, 2_798), AutonomousTestWorker.NeighbourColonists(4_800_000, target, home, 4_000, asked));
        Assert.Equal("Farm 1", AutonomousTestWorker.NeighbourColonists(4_800_000, target, home, 4_000)?.Planet); // it has more
        Assert.Null(AutonomousTestWorker.NeighbourColonists(4_800_000, target, home[..1], 4_000, asked));
    }

    [Fact]
    public void EveryHomeCitadelIsVisitedOnce() => Assert.Equal(["M1", "M2", "M3", "Farm 1"],
        AutonomousTestWorker.WithEveryCitadel(["M1", "M2", "M3"], [("M1", 3), ("Farm 1", 3), ("Farm 2", 0)]));

    [Fact]
    public void PlanetFailuresAnHourApartAreNotInARow()
    {
        DateTimeOffset first = new(2026, 12, 27, 16, 0, 30, TimeSpan.Zero);
        Assert.Equal(1, AutonomousTestWorker.PlanetFailuresInARow(0, default, first));
        Assert.Equal(1, AutonomousTestWorker.PlanetFailuresInARow(1, first, first.AddMinutes(65)));
        Assert.Equal(2, AutonomousTestWorker.PlanetFailuresInARow(1, first, first.AddSeconds(30)));
    }

    [Fact]
    public void MoneyDrawnForAnOrderIsNotGivenAway()
    {
        DateTimeOffset drawn = new(2026, 12, 27, 16, 35, 42, TimeSpan.Zero);
        Assert.Equal(397_274, AutonomousTestWorker.FreeToGive(8_200_000, 7_802_726, drawn, drawn.AddSeconds(2)));
        Assert.Equal(0, AutonomousTestWorker.FreeToGive(1_200_000, 7_802_726, drawn, drawn.AddMinutes(2)));
        Assert.Equal(5_000_000, AutonomousTestWorker.FreeToGive(5_000_000, 7_802_726, drawn, drawn.AddMinutes(20)));
        Assert.Equal(5_000_000, AutonomousTestWorker.FreeToGive(5_000_000, 0, default, drawn));
    }

    [Theory]
    [InlineData("The citadel Meridian 01-948-3 requires 10k fighters to complete its price, but the treasury can only fund a drive.", true)]
    [InlineData("A citadel deposit needs a guard: earner.on_below 6000000 is enough.", false)]
    public void NoCitadelIsPaidInFighters(string lesson, bool dropped) => Assert.Equal(dropped, CorpStrategist.IsPassingState(lesson));

    [Fact]
    public void AReadingWithAClockTimeIsNoLesson() => Assert.True(CorpStrategist.IsPassingState(
        "The home planet's citadel lacks 40,000 Equipment units at 16:00 UTC, indicating a need for faster farm surveys to meet demand."));

    [Fact]
    public void TheNextCitadelToldOfIsTheCheapest()
    {
        string[] Refused(int ore) => ["This planet does not have a Citadel on it.", $"You need {ore:N0} units of Fuel Ore to build a citadel."];
        string told = AutonomousTestWorker.NextCitadelNeeds(
            [(HomePlanet(9, 4_000, 0), ["<Enter Citadel>"]), (HomePlanet(10, 2_175, 0), Refused(4_000)), (HomePlanet(11, 3_100, 0), Refused(10_000))])!;
        Assert.StartsWith("The home already has a citadel. The next one, on home planet 'P10'", told);
        Assert.DoesNotContain("first citadel", told);
        Assert.Null(AutonomousTestWorker.NextCitadelNeeds([(HomePlanet(9, 4_000, 0), ["<Enter Citadel>"])]));
    }

    [Fact]
    public void APlanetWithoutItsDriveIsNoStarvedRule()
    {
        Assert.True(RuleLedger.IsNormalWait("no TransWarp drive on Meridian 01-0947-1"));
        Assert.False(RuleLedger.IsNormalWait("no fresh survey of home"));
        Assert.False(ReflexAnalyst.StillHolds("learner-5723ae-01 (ops): RunPlanetTrade never ran in the last 1 h; its top gate was 'no TransWarp drive on M' (542 cycles).",
            "learner-5723ae-01", []));
    }

    [Theory]
    [InlineData("The corp lacks a treasury balance until a citadel is built (Meridian 01-0947-1 has 1,766,000 colonists but no treasury).", true)]
    [InlineData("The corp has no capture pilot, which is essential for hunting and defense when the treasury reaches 60M.", true)]
    [InlineData("TransWarp drives are missing on Meridian 01-0947-1, 01-0947-2, and 01-0948-3, blocking planet trade (per signals).", true)]
    [InlineData("A class M citadel costs 2,000,000 colonists and 3,000 Fuel Ore.", false)]
    public void WhatTheCorpDoesNotHaveYetIsNoLesson(string lesson, bool passing) =>
        Assert.Equal(passing, CorpStrategist.DistinctLessons([lesson]).Count == 0);

    private static readonly string[] CourseShown =
    [
        "The shortest path (7 hops, 21 turns) from sector 4461 to sector 22240 is:",
        "4461 > 25073 > 10331 > (13933) > 27508 >",
        " 4979 > 27274 > 22240",
        "Engage the Autopilot? (Y/N/Single step/Express) [Y]"
    ];

    [Fact]
    public void TheCourseOfferedIsReadWhole()
    {
        Assert.Equal([4461, 25073, 10331, 13933, 27508, 4979, 27274, 22240], ExpressRoute.Parse(CourseShown, 22240));
        Assert.Empty(ExpressRoute.Parse(CourseShown.Take(2), 22240)); // the rest has not come yet
        Assert.Empty(ExpressRoute.Parse(CourseShown, 1));
        Assert.Empty(ExpressRoute.Parse(["Computed."], 22240));
    }

    [Fact]
    public void ADeclinedCourseIsCrossedInStagesAlongTheWalkedWay()
    {
        // corp-c's 02, 2026-12-27 13:49: the game's 10 hops cross a rival's fighters, the ship's 13 do not.
        int[] offered = [22240, 1488, 26401, 22274, 29556, 2073, 18696, 2868, 2292, 3, 1];
        int[] walked = [1, 2, 9, 17956, 2623, 5228, 20056, 891, 26900, 29556, 22274, 26401, 1488, 22240];
        Assert.Equal(29556, ExpressRoute.StopsToTry(offered, 2073, walked, 22240, 1)[0]);
        Assert.Equal([17956, 5228], ExpressRoute.StopsToTry([29556, 2073, 1], 2073, walked, 29556, 1));
        Assert.Equal([22240, 1488, 26401], ExpressRoute.LastWay(walked, 22240, 26401)); // walked the other way
        Assert.Empty(ExpressRoute.LastWay(walked, 22240, 777));
        Assert.Empty(ExpressRoute.StopsToTry([], null, [], 1, 2));
        Assert.Equal([5, 6, 7], ExpressRoute.LastWay([5, 9, 7, 5, 6, 7], 5, 7)); // the latest, not the first
    }

    [Theory]
    [InlineData(9_300_000, 250_000, false)] // corp-c's CEO, just paid
    [InlineData(202_355, 250_000, true)]
    [InlineData(3_900_000, 6_300_000, true)]
    public void ARichCeoDoesNotCallAMateForSmallChange(long held, long ask, bool worth) =>
        Assert.Equal(worth, AutonomousTestWorker.WorthAsking(held, ask));

    [Fact]
    public void NoSectorIsShunnedBeforeTheShipKnowsItsHome()
    {
        Assert.False(AutonomousTestWorker.KnowsWhereItIs(null, corpPlay: true, corpPostsRead: false));
        Assert.True(AutonomousTestWorker.KnowsWhereItIs(13296, corpPlay: true, corpPostsRead: false));
        Assert.True(AutonomousTestWorker.KnowsWhereItIs(null, corpPlay: true, corpPostsRead: true)); // a corp without a home
        Assert.True(AutonomousTestWorker.KnowsWhereItIs(null, corpPlay: false, corpPostsRead: false)); // alone
    }

    [Theory]
    [InlineData(13_700_000, 14_299_649, 13_299_649)] // corp-d, 2026-12-27 14:01
    [InlineData(6_300_000, 7_793_552, 6_300_000)]
    [InlineData(250_000, 1_493_542, 250_000)]
    public void ADonorGivesWhatItCanSpareOfALargeRequest(long asked, long held, long given) =>
        Assert.Equal(given, AutonomousTestWorker.Gives(asked, held));

    [Fact]
    public void AScriptWaitsForMoneyOnItsWay()
    {
        DateTimeOffset now = new(2026, 12, 27, 13, 52, 12, TimeSpan.Zero);
        Assert.True(AutonomousTestWorker.MoneyOnItsWay(now.AddSeconds(-47), now));
        Assert.False(AutonomousTestWorker.MoneyOnItsWay(now.AddMinutes(-6), now));
        Assert.False(AutonomousTestWorker.MoneyOnItsWay(null, now));
    }

    [Fact]
    public void OnlyARouteJustWalkedIsCrossedByExpress()
    {
        DateTimeOffset now = new(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        TimeSpan hour = TimeSpan.FromHours(1);
        var crossed = new Dictionary<int, DateTimeOffset> { [2] = now.AddMinutes(-5), [3] = now.AddMinutes(-50), [4] = now.AddMinutes(-70) };
        Assert.Null(ExpressRoute.FirstUnsafe([1, 2, 3], crossed, _ => false, now, hour));
        Assert.Equal(4, ExpressRoute.FirstUnsafe([1, 2, 4], crossed, _ => false, now, hour)); // too long ago
        Assert.Equal(5, ExpressRoute.FirstUnsafe([1, 5, 2], crossed, _ => false, now, hour)); // never seen
        Assert.Equal(3, ExpressRoute.FirstUnsafe([1, 2, 3], crossed, hop => hop == 3, now, hour)); // an alien there
    }

    [Fact]
    public void ARefusedDepositIsNoNewsOnceOneWentThrough()
    {
        string[] events =
        [
            "2026-12-27 17:37 03 treasury: Did not deposit: Meridian 01-0947-1 could not be brought to 10,000 fighters.",
            "2026-12-27 18:24 03 treasury: Left 0 fighters on Meridian 01-0947-1 and deposited 6,032,977 credits",
            "2026-12-27 18:40 03 treasury: Did not deposit: the way was closed."
        ];
        Assert.Equal(events[1..], AutonomousTestWorker.EventsOfTheLastHours(events, new DateTimeOffset(2026, 12, 27, 18, 52, 0, TimeSpan.Zero)));
        Assert.Equal(events[..1], AutonomousTestWorker.EventsOfTheLastHours(events[..1], new DateTimeOffset(2026, 12, 27, 18, 52, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData("Earner mode activated: focus on profitable hunts to recover treasury capital.", false, true)] // corp-c, 18:53
    [InlineData("Earner mode activated: focus on profitable hunts.", true, false)]
    [InlineData("Earner mode is off; keep trading.", true, true)]
    [InlineData("Earner mode is now off; keep trading.", false, false)]
    [InlineData("The earner brings the Fuel Ore.", false, false)]
    [InlineData(null, false, false)]
    public void AFalseWordOnEarnerModeIsNotPassedOn(string? text, bool on, bool wrong) =>
        Assert.Equal(wrong, CorpStrategist.MisstatesEarnerMode(text, on));

    [Fact]
    public void TheSameNewsIsToldTheStrategistOnce() => Assert.Equal(
        ["2026-12-27 11:00 01 yard: a", "2026-12-27 12:23 03 treasury: no deposit"],
        AutonomousTestWorker.EventsOfTheLastHours(
            ["2026-12-27 11:00 01 yard: a", "2026-12-27 11:17 03 treasury: no deposit", "2026-12-27 12:23 03 treasury: no deposit"],
            new DateTimeOffset(2026, 12, 27, 12, 39, 0, TimeSpan.Zero)));

    [Theory]
    [InlineData(true, 0, 100, 75)]
    [InlineData(false, 0, 100, int.MaxValue)] // on foot: every hold
    [InlineData(true, 0, null, int.MaxValue)]
    public void AColonizerOnFootFillsEveryHoldAtTerra(bool jumps, int fuel, int? empty, int groups) =>
        Assert.Equal(groups, AutonomousTestWorker.ColonistGroupsAtTerra(jumps, fuel, empty));

    [Fact]
    public void ANewCorpsCeoAsksForItsCitadelWithFewFighters()
    {
        Assert.True(7_637 >= AutonomousTestWorker.CitadelWorkFighters(true));
        Assert.True(7_637 < AutonomousTestWorker.CitadelWorkFighters(false));
    }

    [Fact]
    public void AColonistCountIsNoLesson() => Assert.True(CorpStrategist.IsPassingState(
        "The home planet Meridian 01-0947-1 requires 2,000,000 colonists to complete its citadel (current: 125,000)."));

    private static readonly string[] RefusedFirstCitadel =
    [
        "<Build Citadel>", "This planet does not have a Citadel on it.  If you wish to construct one,", "Do you wish to construct one? Yes",
        "You need 2,000,000 Colonists to build a citadel.", "You need 3,000 units of Fuel Ore to build a citadel.",
        "Try again later when you have enough of everything on this planet."
    ];

    [Fact]
    public void ThePostSaysWhatTheFirstCitadelLacks()
    {
        Assert.Equal(["This planet does not have a Citadel on it.", "You need 2,000,000 Colonists to build a citadel.",
            "You need 3,000 units of Fuel Ore to build a citadel."], AutonomousTestWorker.CitadelReplyInShort(RefusedFirstCitadel));
        string[] standing = ["<Enter Citadel>", "Citadel treasury contains 5 credits."];
        Assert.Same(standing, AutonomousTestWorker.CitadelReplyInShort(standing));
    }

    [Fact]
    public void TheStrategistIsToldWhatStandsOnTheCitadelPlanet()
    {
        PlanetReport report = new(9, 22240, "Meridian 01-0947-1", 'M', "Earth Type",
            [new(PlanetProduct.FuelOre, 0, 2, 1_974, 200_000), new(PlanetProduct.Equipment, 125, 5, 2, 250_000)]);
        string? told = AutonomousTestWorker.FirstCitadelNeeds(report, RefusedFirstCitadel);
        Assert.Contains("refused for 2,000,000 Colonists, 3,000 units of Fuel Ore.", told);
        Assert.Contains("125,000 colonists, 1,974 FuelOre, 2 Equipment", told);
        Assert.Null(AutonomousTestWorker.FirstCitadelNeeds(report, ["<Enter Citadel>"]));
    }

    [Fact]
    public void TheColonizerHearsTheCitadelsAsk()
    {
        DateTimeOffset now = new(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);
        Assert.Equal(("Meridian 01-0947-1", 2_000_000L), AutonomousTestWorker.ReadCitadelColonists("Meridian 01-0947-1|2000000"));
        Assert.Null(AutonomousTestWorker.ReadCitadelColonists("|5"));
        Assert.True(AutonomousTestWorker.CitadelAskStands(2_000_000, now.AddHours(-1), now));
        Assert.False(AutonomousTestWorker.CitadelAskStands(0, now, now));
        Assert.False(AutonomousTestWorker.CitadelAskStands(2_000_000, now.AddHours(-7), now));
    }

    [Fact]
    public void ThePilotIsToldWhyStarDockIsClosed()
    {
        DateTimeOffset now = new(2026, 12, 27, 10, 34, 41, TimeSpan.Zero);
        var closed = new Dictionary<int, DateTimeOffset> { [2623] = now.AddMinutes(1.5) };

        Assert.Contains("StarDock 2623 is closed to this ship for 2 more minutes", AutonomousTestWorker.ClosedTrip(2623, closed, now));
        Assert.Equal(string.Empty, AutonomousTestWorker.ClosedTrip(2623, closed, now.AddMinutes(2)));
        Assert.Equal(string.Empty, AutonomousTestWorker.ClosedTrip(null, closed, now));
    }

    [Fact]
    public void AShipShortOfHoldsIsNotCalledFullyOutfitted()
    {
        Assert.DoesNotContain("fully outfitted", AutonomousTestWorker.NoUpgradeTripReason(maxed: false));
        Assert.Contains("fully outfitted", AutonomousTestWorker.NoUpgradeTripReason(maxed: true));
    }

    [Theory]
    [InlineData(true, -60, true)] // read again after a restart (corp-c's CEO, 2026-12-27 09:25)
    [InlineData(false, 5, true)] // posted five minutes ago
    [InlineData(false, -60, false)]
    public void AMemberThatTradesAgainWithdrawsItsRequestForMoney(bool requestOnBus, int nextPostInMinutes, bool withdraws)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(withdraws, AutonomousTestWorker.WithdrawsOwnRequest(requestOnBus, now.AddMinutes(nextPostInMinutes), now));
    }

    [Theory]
    [InlineData("Sub-space radio (2984): [<ENTER> for multiple lines]", true)]
    [InlineData("Corporate command [TL=00:00:00]:[2623] (?=Help)?", false)]
    public void ADialogWaitsForARadioMessageUnderWay(string prompt, bool waits) =>
        Assert.Equal(waits, LLMSurvivingProxyAgent.Core.KeyTiming.IsRadioMessageUnderWay(prompt));

    [Fact]
    public void ARichMemberOutfitsThroughTheRefurbMenu() => Assert.False(AutonomousTestWorker.OutfitsInOnePurchase(1_500_000));

    [Theory]
    [InlineData(true, false, false, false, true)] // no home yet
    [InlineData(true, true, true, false, true)] // corp-d's CEO, 2026-12-27 09:04: a home, no planets
    [InlineData(true, true, true, true, false)]
    [InlineData(true, true, false, false, false)] // just restarted: the farm records are not read yet
    [InlineData(false, false, false, false, false)] // nor the corp's posts
    public void ACorpStartsOutUntilItHasPlanets(bool postsRead, bool hasHome, bool farmsRead, bool hasFarms, bool startingOut) =>
        Assert.Equal(startingOut, CorpDuties.IsStartingOut(postsRead, hasHome, farmsRead, hasFarms));

    [Theory]
    [InlineData("ops")]
    [InlineData("colonizer")]
    [InlineData("defender")]
    [InlineData("capturer")]
    public void EveryRoleTradesWhileTheCorpIsStartingOut(string role)
    {
        // Corp-c's CEO, 2026-12-27 08:34: "ops", 50,585 credits, no home sector found yet, and nothing to do.
        IReadOnlySet<CorpDuty> atHome = CorpDuties.DefaultBundle(role);
        Assert.True(AutonomousTestWorker.PilotIdleForDuties(role, atHome));
        IReadOnlySet<CorpDuty> homeless = CorpDuties.StartingOut(atHome);
        Assert.False(AutonomousTestWorker.PilotIdleForDuties(role, homeless));
        Assert.True(CorpDuties.Allows(homeless, AutonomousTestWorker.CorpTask.WorldTrade));
        Assert.Superset(atHome.ToHashSet(), homeless.ToHashSet());
        Assert.DoesNotContain(CorpDuty.Trader, atHome); // the shared default is left as it was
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
