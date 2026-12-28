using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpStrikeTests
{
    /// <summary>Corp-b 03, 2026-12-26 11:22: Pirate Koz'ket had left 1978 before the attack and stood in 16026, still with no fighters.</summary>
    [Theory]
    [InlineData("Villain attack failed: No alien target was offered; nothing was attacked.", 16026, false)]
    [InlineData("Villain attack failed: No alien target was offered; nothing was attacked.", 1978, true)]
    [InlineData("The attack ended before a wave could be sent.", 16026, true)]
    public void AVillainThatLeftBeforeTheAttackMayBeAttackedElsewhere(string failure, int seenIn, bool held)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        (DateTimeOffset until, int? onlyIn) = Assert.NotNull(AutonomousTestWorker.HoldAfterFailedAttack(failure, 1978, now));
        Assert.Equal(held, AutonomousTestWorker.VillainHeld(until, onlyIn, seenIn, now));
        Assert.False(AutonomousTestWorker.VillainHeld(until, onlyIn, seenIn, until.AddMinutes(1)));
    }

    [Fact]
    public void AnAttackThatNeverLeftTheShipIsTriedAgain() =>
        // Corp-b 03, 2026-12-27 00:52: Gul'Poklok's Galor stood in the sector with 21,357 fighters, and was left there.
        Assert.Null(AutonomousTestWorker.HoldAfterFailedAttack("Attacking an alien requires a verified Command prompt.", 25505, DateTimeOffset.UtcNow));

    [Fact]
    public void PlansAStrikeTheTwoFleetsCanFinishTogether()
    {
        // The Soyuz (125,167) and a full Nova (75,000) against a 60,000-fighter Ferengi Marauder of unknown odds.
        StrikePlan? plan = CorpStrike.Plan(60_000, 125_167, 75_000, (1.1, false), 2_000);
        Assert.NotNull(plan);
        Assert.Equal(30_000, plan!.Leave); // half each
        Assert.Equal(37_950, plan.DefenderSpend);
    }

    [Fact]
    public void DeclinesWhatTheCapturerTakesAloneOrTheDefenderCannotWearDown()
    {
        Assert.Null(CorpStrike.Plan(35_000, 125_167, 75_000, (1.1, false), 2_000)); // the Soyuz alone suffices
        // Vatak's Battle Cruiser, 2026-12-27: at 130,000 the pilot takes it alone; at 94,888 it could win but has not twice as many.
        Assert.Null(CorpStrike.Plan(59_966, 130_000, 86_855, (0.93, true), 2_000));
        Assert.Equal("the capture pilot can hunt it alone", CorpStrike.NotStruckBecause(59_966, 130_000, 0.93));
        Assert.True(AutonomousTestWorker.HuntsSighting(59_966, 130_000, CorpFleetPlanner.RoleCapturer, 0.93, oddsKnown: true));
        StrikePlan? shared = CorpStrike.Plan(59_966, 94_888, 86_855, (0.93, true), 2_000);
        Assert.Equal(29_983, shared?.Leave);
        Assert.Equal("too many for two ships", CorpStrike.NotStruckBecause(150_000, 94_888, 0.93));
        Assert.Null(CorpStrike.Plan(20_000, 10_000, 75_000, (1.1, false), 2_000));  // too small for a strike
        // A 90,000-fighter Breen Interdictor Warship needs ~61,000 from the defender: 05's 64,171 leaves under the reserve.
        Assert.Null(CorpStrike.Plan(90_000, 125_167, 64_171, (1.1, false), 2_000));
        Assert.Null(CorpStrike.Plan(90_000, 125_167, 75_000, (1.1, false), 2_000)); // the salvos alone fit, the alien's own fire does not
        Assert.NotNull(CorpStrike.Plan(90_000, 125_167, 130_000, (1.1, false), 2_000));
    }

    /// <summary>
    /// Recorded strikes through the plan of 2026-12-28: the fighters each ship had, the Soyuz's 1.27 and the defender hull's own rate. A first version with a
    /// rate of fire per hull refused the Warbirds and Vor'Chas here, all captured.
    /// </summary>
    [Theory]
    [InlineData(104_973, 130_000, 121_204, 0.65)] // Warbird, 12-05 02:01
    [InlineData(104_986, 128_332, 119_328, 0.65)] // Warbird, 12-05 06:45
    [InlineData(112_487, 126_617, 138_953, 0.65)] // Vor'Cha, 12-08 11:22
    [InlineData(93_881, 128_926, 129_096, 0.65)]  // Vor'Cha, 12-26 23:41
    [InlineData(89_983, 128_023, 119_903, 0.65)]  // D'Kora, 12-09 10:07
    [InlineData(69_768, 128_124, 129_918, 0.65)]  // Galor, 12-26 23:28
    [InlineData(59_994, 94_182, 60_000, 0.8)]     // Marauder, 12-28 04:03
    public void StrikesThatWonAreStillFlown(int alien, int pilot, int defender, double defenderRate)
    {
        StrikePlan plan = Assert.IsType<StrikePlan>(CorpStrike.Plan(alien, pilot, defender, (1.27, true), 2_000, defenderRate));
        Assert.True(plan.Leave <= alien / 2 + 1 || plan.DefenderSpend + alien * CorpStrike.StrikeFireOnDefender >= defender - CorpStrike.DefenderReserve - 2);
        Assert.True(plan.Leave * 1.27 + alien * CorpStrike.StrikeFireOnPilot <= pilot - 2_000);
        Assert.True(plan.DefenderSpend + alien * CorpStrike.StrikeFireOnDefender <= defender - CorpStrike.DefenderReserve + 2);
    }

    [Fact]
    public void ThePilotIsNeverLeftNearlyTheWholeAlien()
    {
        // N'pok, 2026-12-28 04:54: 67,216 fighters, of which corp-d's pilot was left 65,280.
        StrikePlan? plan = CorpStrike.Plan(67_216, 109_842, 60_000, (1.27, true), 2_000, 0.8);
        Assert.True(plan is null || plan.Leave < 42_000);
        Assert.Equal(33_608, CorpStrike.Plan(67_216, 109_842, 100_000, (1.27, true), 2_000, 0.8)?.Leave);
        Assert.Null(CorpStrike.Plan(112_486, 58_136, 140_000, (1.27, true), 2_000, 0.65)); // its fire alone could take this pilot
    }

    [Fact]
    public void TheDefenderSalvoStopsAtTheCapturersShareAndItsReserve()
    {
        Assert.Equal(20_240, CorpStrike.DefenderSalvo(60_000, 41_600, 75_000, 1.1));
        Assert.Equal(0, CorpStrike.DefenderSalvo(41_000, 41_600, 75_000, 1.1));
        Assert.Equal(1_000, CorpStrike.DefenderSalvo(60_000, 41_600, 6_000, 1.1)); // keeps its 5,000 reserve
    }
}

public sealed class UnarmedPrizeTests
{
    private static readonly SectorAlien Kozket = new("Klingon", "Infamous Pirate", "Koz'ket", 0, "Klingon B'rel Bird of Prey");
    private static readonly SectorAlien Armed = new("Cardassi", "Dread Pirate", "Gul'Poklok", 74_991, "Cardassian Galor");

    private static (int Sector, SectorAlien Alien)? Find(
        int sector, SectorAlien[] aliens, int ours = 92_594, bool capturePilot = true, bool worth = true) =>
        CorpStrike.UnarmedPrizeNextDoor(
            new Dictionary<int, IReadOnlyList<SectorAlien>> { [sector] = aliens, [1217] = [] },
            22872, 6423, new HashSet<int> { 1978 }, ours, capturePilot, _ => worth);

    [Fact]
    public void TheCapturePilotGoesForAnUnarmedAlienNextDoor()
    {
        Assert.Equal((16026, Kozket), Find(16026, [Kozket])); // corp-b 03, 2026-12-26: scanned for three hours, never taken
    }

    [Fact]
    public void AnUnarmedAlienIsLeftWhereGoingInIsUnsafeOrPointless()
    {
        Assert.Null(Find(16026, [Kozket, Armed])); // an armed alien beside it
        Assert.Null(Find(1978, [Kozket]));         // avoided
        Assert.Null(Find(22872, [Kozket]));        // our own sector: the in-sector hunt decides
        Assert.Null(Find(6423, [Kozket]));         // StarDock
        Assert.Null(Find(7, [Kozket]));            // FedSpace
        Assert.Null(Find(16026, [Kozket], worth: false)); // already captured, or not a criminal
        Assert.Null(Find(16026, [Armed]));
    }

    [Theory]
    [InlineData(0, 92_594, true, true)]
    [InlineData(0, 92_594, false, false)] // a defender fights to destroy
    [InlineData(0, 5_000, true, false)]   // too few of our own to wear shields down
    [InlineData(1, 92_594, true, false)]  // armed, however lightly: the budget rules decide
    public void OnlyAWellArmedCapturePilotTakesAnUnarmedShip(int shown, int ours, bool capturePilot, bool expected)
    {
        Assert.Equal(expected, CorpStrike.UnarmedPrize(shown, ours, capturePilot));
    }
}

public sealed class SoloHuntBudgetTests
{
    [Fact]
    public void AWeakCapturePilotCallsNoStrike()
    {
        Assert.Null(CorpStrike.Plan(89_993, 2_589, 130_000, (1.98, true), 500)); // the Soyuz at 09:21
        Assert.Null(CorpStrike.Plan(89_993, 60_000, 130_000, (1.0, true), 500)); // its fire alone may take 54,000
        Assert.NotNull(CorpStrike.Plan(89_993, 100_000, 130_000, (1.0, true), 500));
    }

    [Fact]
    public void TheAliensOwnFireCountsInAHuntsCost()
    {
        // Lous's Warbird, 35,816 fighters: 96,916 of ours gone, 30,001 of them in our waves (2026-12-27 04:23).
        Assert.Equal(36_770, CorpStrike.ReturnFireLosses(35_816));
        Assert.Equal(0, CorpStrike.ReturnFireLosses(5_000)); // the shields take a small ship's fire
        Assert.True(CorpStrike.SoloCaptureByStrength(130_000, 35_816, 1.5));
        Assert.False(CorpStrike.SoloCaptureByStrength(130_000, 49_825, 1.5)); // as first reported: 129,000 expected
        Assert.Equal(1_500 * 200, CorpStrike.SoloHuntCost(1_000, 1.5));
        Assert.Equal((53_724 + 36_770) * 200L, CorpStrike.SoloHuntCost(35_816, 1.5));

        Assert.Equal(33_084, AutonomousTestWorker.OwnFightersRemaining(
            ["You lost 15,000 fighter(s), 55,779 remain.", "You destroyed 10,897 enemy fighters, 9,140 remain.", "You lost 1 fighter(s), 33,084 remain."]));
        Assert.Null(AutonomousTestWorker.OwnFightersRemaining(["You destroyed 10,897 enemy fighters, 9,140 remain."]));
    }

    /// <summary>The rate at which each alien's fire took our fighters, measured shot by shot in the logs of December 2026.</summary>
    [Theory]
    [InlineData("Romulen D'deridex Warbird", 1.3, 2.47)]       // the Soyuz
    [InlineData("Romulen D'deridex Warbird", 1.9, 1.68)]       // the Galaxy
    [InlineData("Klingon Vor'Cha Attack Cruiser", 2.1, 1.59)]  // a Warbird of ours
    [InlineData("Ferengi Marauder", 1.3, 1.45)]
    [InlineData("Ferengi Marauder", 1.9, 1.0)]                 // the Saber
    [InlineData("Cardassian Hideki", 1.3, 3.14)]
    public void AnAliensFireFollowsTheTwoHullsOdds(string hull, double ourDefense, double measured) =>
        Assert.InRange(CapturePrize.FireRate(hull, ourDefense)!.Value, measured * 0.96, measured * 1.04);

    [Fact]
    public void AHullWithoutASheetKeepsTheGeneralFormula()
    {
        Assert.Null(CapturePrize.FireRate("Breen Interdictor Warship", 1.3));
        Assert.Null(CapturePrize.FireRate("Ferengi Marauder", null));
        Assert.Equal(CorpStrike.SoloHuntCost(35_816, 1.5), CorpStrike.SoloHuntCost(35_816, 1.5, null));
    }

    /// <summary>Whole solo fights of the Soyuz: fighters and shields gone in our waves and to the alien's fire.</summary>
    [Theory]
    [InlineData("Marauder", 59_840, 1.13, 77_075)]
    [InlineData("Marauder", 52_883, 1.13, 71_236)]
    [InlineData("Marauder", 50_455, 1.13, 72_104)]
    [InlineData("Battle Cruiser", 59_992, 0.93, 70_886)]
    [InlineData("K'Vort Bird of Prey", 65_075, 1.0, 82_940)]
    [InlineData("D'deridex Warbird", 48_860, 1.4, 87_093)]
    public void AFightsLossesAreForetoldFromTheHulls(string hull, int alien, double ownRate, int lost)
    {
        double expected = CorpStrike.SoloHuntLosses(alien, ownRate, CapturePrize.FireRate(hull, 1.3));
        Assert.InRange(expected, lost * 0.8, lost * 1.25);
        Assert.True(CorpStrike.SoloHuntLosses(alien, ownRate) > lost * 1.25); // the general formula asks far more
    }

    [Fact]
    public void AFullSoyuzTakesAMarauderAloneButNotAWarbird()
    {
        double? marauder = CapturePrize.FireRate("Marauder", 1.3), warbird = CapturePrize.FireRate("D'deridex Warbird", 1.3);
        Assert.False(CorpStrike.SoloCaptureByStrength(130_000, 59_994, 1.13)); // before: 134,000 expected
        Assert.True(CorpStrike.SoloCaptureByStrength(130_000, 59_994, 1.13, marauder));
        Assert.False(CorpStrike.SoloCaptureByStrength(119_000, 59_994, 1.13, marauder)); // still twice the alien's fighters
        Assert.False(CorpStrike.SoloCaptureByStrength(130_000, 60_000, 1.4, warbird));
        Assert.Null(CorpStrike.Plan(59_994, 130_000, 60_000, (1.13, true), 2_000, 0.8, marauder)); // so it needs no strike
        Assert.Equal("the capture pilot can hunt it alone", CorpStrike.NotStruckBecause(59_994, 130_000, 1.13, marauder));
    }

    [Fact]
    public void ADistressCallIsMadeOnlyWhenThePilotWouldAnswer()
    {
        // Gul'Poklok's Galor, 73,912 fighters, and corp-a's pilot with 116,905 (2026-12-27 04:54).
        Assert.False(AutonomousTestWorker.AnswersDistress(116_905, 73_912, 1.3));
        Assert.True(AutonomousTestWorker.AnswersDistress(116_905, 20_000, 1.3));
    }

    [Fact]
    public void EarlierCorpsOddsAreAStartNotAVerdict()
    {
        var odds = AutonomousTestWorker.PriorOdds(
            ["Klingon Vor'Cha;1.9;30000", "Klingon Vor'Cha;2.0;10000", "Breen Scout;2.9;518", "broken", "Breen Scout;x;5"]);
        Assert.Equal(2, odds.Count);
        Assert.Equal(AutonomousTestWorker.PriorOddsWeight, odds["klingon vor'cha"].Killed);
        Assert.Equal(1.925, odds["Klingon Vor'Cha"].OddsTimesKilled / odds["Klingon Vor'Cha"].Killed, 3);
        Assert.Equal(518, odds["Breen Scout"].Killed); // a small sample stays small
    }

    [Fact]
    public void ANewFarmPlanetTakesAFreeName()
    {
        Assert.Equal(("Farm 1", 1), AutonomousTestWorker.FreeFarmPlanetName(null, 0, []));
        Assert.Equal(("Farm 3", 3), AutonomousTestWorker.FreeFarmPlanetName(null, 0, ["farm 1", "Farm 2 "]));
        Assert.Equal(("Farm 4225-2", 2), AutonomousTestWorker.FreeFarmPlanetName(4225, 1, ["Farm 2"]));
    }

    [Fact]
    public void AShipTwiceAsStrongCallsNobody()
    {
        Assert.True(AutonomousTestWorker.NeedsNoHelp(170_000, 73_912));
        Assert.False(AutonomousTestWorker.NeedsNoHelp(100_000, 73_912));
        Assert.False(AutonomousTestWorker.NeedsNoHelp(null, 73_912));
    }

    [Fact]
    public void TwoMembersSetBackMeansTheServerWentBack()
    {
        Assert.True(AutonomousTestWorker.LostProgress(34_600, 5_170));
        Assert.True(AutonomousTestWorker.LostProgress(165_588, 24_258));
        Assert.False(AutonomousTestWorker.LostProgress(108_000, 97_200)); // a destroyed ship
        Assert.False(AutonomousTestWorker.LostProgress(0, 5_170));
        DateTimeOffset now = new(2026, 12, 27, 6, 20, 0, TimeSpan.Zero);
        Assert.False(AutonomousTestWorker.GameRolledBack([now], now)); // one member may have lost its character
        Assert.True(AutonomousTestWorker.GameRolledBack([now, now.AddMinutes(-2)], now));
        Assert.False(AutonomousTestWorker.GameRolledBack([now, now.AddHours(-2)], now));
    }

    [Fact]
    public void AShipHeldForAMateIsNotAttacked()
    {
        DateTimeOffset now = new(2026, 12, 27, 4, 46, 13, TimeSpan.Zero);
        Assert.True(AutonomousTestWorker.HoldsPrizeAt(24875, now.AddMinutes(3), 24875, now));
        Assert.False(AutonomousTestWorker.HoldsPrizeAt(24875, now.AddMinutes(3), 25774, now));
        Assert.False(AutonomousTestWorker.HoldsPrizeAt(24875, now.AddSeconds(-1), 24875, now));
    }

    [Fact]
    public void TheCeoBudgetDecidesWhichSoloHuntsAreAffordable()
    {
        long budget = CorpStrike.SoloHuntBudget(18_447_593); // the treasury after the Marauder fight, 2026-11-30 01:14
        Assert.Equal(553_427, budget);
        // The 61,019-fighter Ferengi Marauder at 1.98 losses per kill would cost about 24M in fighters: strike only.
        Assert.False(CorpStrike.SoloHuntAffordable(61_019, 1.98, budget));
        Assert.True(CorpStrike.SoloHuntAffordable(1_500, 1.1, budget)); // a small Bird of Prey still fits
        Assert.False(CorpStrike.SoloHuntAffordable(0, 1.1, budget)); // unknown strength: no solo fight
        Assert.False(CorpStrike.SoloHuntAffordable(1_500, 1.1, null)); // no budget from the CEO yet
        // A grid report of an unknown small hull (a Breen Tradeship) is worth a look; the scan there decides.
        Assert.True(CorpStrike.SoloHuntTripAffordable(0, 1.1, budget));
        Assert.False(CorpStrike.SoloHuntTripAffordable(61_019, 1.98, budget));
    }
}

public sealed class GridStrikeTests
{
    [Fact]
    public void ReadsTheDeployedFighterDisplay()
    {
        string[] lines =
        [
            "Command [TL=00:00:00]:[20784] (?=Help)? : G",
            "                 Deployed  Fighter  Scan",
            " Sector    Fighters    Personal/Corp    Mode",
            "===========================================================",
            "  20784      10,000       Corp         Defensive",
            "  20859           1       Corp         Defensive",
            "   9064           2       Corp         Defensive",
            "                     12,003 Total"
        ];
        Assert.Equal([20784, 20859, 9064], LLMSurvivingProxyAgent.Runtime.DeployedFighterList.Parse(lines));
    }

    [Fact]
    public void BigHullsInGridReportsCallAStrike()
    {
        Assert.True(DeployedFighterList.IsStrikeHull("Interdictor Warship")); // Breen Loshu Shuathoj, 2026-11-29
        Assert.True(DeployedFighterList.IsStrikeHull("Vor'Cha Attack Cruiser"));
        Assert.True(DeployedFighterList.IsStrikeHull("D'Kora Marauder"));
        Assert.False(DeployedFighterList.IsStrikeHull("Probe"));
        Assert.False(DeployedFighterList.IsStrikeHull("Cargo Vessel"));
    }

    [Fact]
    public void PicksOurFighterNextToTheHitAsTheBeacon()
    {
        var ours = new HashSet<int> { 20859, 9064, 5 };
        Assert.Equal(20859, AutonomousTestWorker.PickGridBeacon(20860, [5, 20859], ours, new HashSet<int>(), 23005));
        Assert.Null(AutonomousTestWorker.PickGridBeacon(20860, [5, 20861], ours, new HashSet<int>(), 23005)); // FedSpace only
        Assert.Null(AutonomousTestWorker.PickGridBeacon(20860, [20859], ours, new HashSet<int> { 20859 }, 23005)); // alien territory
    }

    [Fact]
    public void MatchesTheReportedAlienOnTheHoloScan()
    {
        var seen = new LLMSurvivingProxyAgent.Core.SectorAlien("Breen", "Captain", "Loshu Shuathoj", 89_998, "Interdictor Warship");
        Assert.True(AutonomousTestWorker.SameAlien("Breen Loshu Shuathoj", seen));
        Assert.False(AutonomousTestWorker.SameAlien("Klingon Koz'rak", seen));
    }

    [Fact]
    public void ADestroyedAliensOldSightingsAreDroppedAndLaterOnesStay()
    {
        DateTimeOffset gone = new(2026, 12, 26, 11, 33, 2, TimeSpan.Zero);
        var sightings = new Dictionary<int, (int Fighters, DateTimeOffset At, string Text)>
        {
            [16026] = (0, gone.AddMinutes(-1), "16026|Klingon Infamous Pirate Koz'ket (Klingon B'rel Bird of Prey, 0 fighters) - unarmed, seen next door"),
            [1978] = (0, gone.AddMinutes(-13), "1978|Klingon Koz'ket (B'rel Bird of Prey) - grid report"),
            [4521] = (0, gone.AddMinutes(-5), "4521|Romulen Lokis (Battle Cruiser) - grid report"),
            [77] = (0, gone.AddMinutes(5), "77|Klingon Koz'ket (B'rel Bird of Prey) - grid report")
        };

        Assert.Equal(2, AutonomousTestWorker.ForgetAlien(sightings, "Infamous Pirate Koz'ket", gone));

        Assert.Equal([77, 4521], sightings.Keys.Order());
    }

    [Theory]
    [InlineData("5|Klingon Koz'ket (B'rel) - grid report", "Infamous Pirate Koz'ket", true)]
    [InlineData("5|Klingon Koz'ketta (B'rel) - grid report", "Infamous Pirate Koz'ket", false)]
    [InlineData("5|Klingon Tan'ket (Koz'ket) - grid report", "Infamous Pirate Koz'ket", false)]
    [InlineData("5|no hull given", "Pirate given", false)]
    [InlineData("5|Klingon Koz'ket (B'rel)", "", false)]
    public void ASightingBelongsToAnAlienByItsName(string sighting, string fought, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.SightingIsOf(sighting, fought));

    [Fact]
    public void TheDrivesPriceIsInCreditsAndOnlyShownWhileItIsNotFitted()
    {
        Assert.DoesNotContain("130,000", AutonomousTestWorker.DriveFact("drive FITTED: a TransWarp route works", fitted: true));
        Assert.Contains("130,000 credits", AutonomousTestWorker.DriveFact("drive NOT fitted", fitted: false));
    }

    [Theory]
    [InlineData(0, 175, 175, 600, false)] // corp-a's CEO: full of fuel in a 175-hold hull
    [InlineData(0, 250, 200, 600, false)]
    [InlineData(0, 200, 0, 600, true)]    // full of colonists
    [InlineData(0, 200, null, 600, true)]
    [InlineData(0, 200, null, 6, false)]  // fuel bought seconds ago, the status lags
    [InlineData(20, 200, 0, 600, false)]
    [InlineData(null, 200, 0, 600, false)]
    public void HoldsAreEmptiedForJumpFuelOnlyWhenOtherCargoFillsThem(int? empty, int? total, int? fuel, int sinceBought, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.HoldsBlockJumpFuel(empty, total, fuel, TimeSpan.FromSeconds(sinceBought)));

    [Theory]
    [InlineData(0, 313_964L, "FetchFunds")]
    [InlineData(0, 630_594L, "ReArm")]
    [InlineData(5_000, 1L, "None")]
    [InlineData(null, 1L, "None")]
    [InlineData(0, null, "None")]
    public void AnUnshieldedPilotReArmsOrFetchesFundsWhateverItsFuel(int? shields, long? credits, string expected) =>
        Assert.Equal(expected, AutonomousTestWorker.NextUnshieldedStep(shields, credits, 400_000).ToString());

    [Theory]
    [InlineData("An Interdictor Generator in this sector holds you fast!", true)]
    [InlineData("in Halcyon Interdictor (Seeschlange Soyuz Destroyer)", false)]
    [InlineData("Interdictor ON : Yes", false)]
    public void TheInterdictorsHoldIsRecognized(string line, bool expected) =>
        Assert.Equal(expected, LLMSurvivingProxyAgent.Core.InterdictorText.HoldsShip(line));

    [Theory]
    [InlineData("capturer", true, true, true)]
    [InlineData(null, true, true, false)]        // a solo player follows its learning objective
    [InlineData("capturer", true, null, false)]  // no holo scanner yet: the scanner goal still applies
    [InlineData("capturer", false, true, false)]
    public void NoLearningReviewIsAskedForWhenRoutinesSetTheGoal(string? role, bool actions, bool? holo, bool expected) =>
        Assert.Equal(expected, AutonomousTestWorker.RoutinesSetTheGoal(role, CorpDuties.DefaultBundle(role), actions, holo));
}
