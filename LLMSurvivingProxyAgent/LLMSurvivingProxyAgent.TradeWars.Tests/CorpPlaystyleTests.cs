using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpPlaystyleTests
{
    [Theory]
    [InlineData("evil", true)]
    [InlineData(" Evil ", true)]
    [InlineData("good", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheNamedPlaystyleIsEvil(string? value, bool evil) => Assert.Equal(evil, CorpPlaystyle.IsEvil(value));

    [Theory]
    [InlineData(true, 0L, true)]
    [InlineData(true, -99L, true)]
    [InlineData(true, -100L, false)]
    [InlineData(false, 500L, false)]
    public void AnEvilMemberTurnsUntilItCanSteal(bool evil, long alignment, bool must) =>
        Assert.Equal(must, CorpPlaystyle.MustTurn(evil, alignment));

    [Theory]
    [InlineData("3", 3)]
    [InlineData("", 5)]
    [InlineData(null, 5)]
    [InlineData("0", 5)]
    public void TheElectionWaitsForTheCorpsOwnSize(string? value, int size) => Assert.Equal(size, CorpIdentity.ResolveSize(value));

    [Fact]
    public void AShipWithoutAScannerBuysOneBeforeItTurns()
    {
        var bare = new GameSnapshot(2623, 59_406, null, null, DateTimeOffset.UtcNow);
        Assert.False(CorpPlaystyle.ShipReady(null));
        Assert.False(CorpPlaystyle.ShipReady(bare with { DensityScannerInstalled = false }));
        Assert.True(CorpPlaystyle.ShipReady(bare with { DensityScannerInstalled = true }));
        Assert.True(CorpPlaystyle.ShipReady(bare with { HoloScannerInstalled = true }));
    }

    [Fact]
    public void AFederationPortIsRecognizedByItsRefusal()
    {
        Assert.True(CorpPlaystyle.IsFederationPort(["All systems ready for assault on Star Port New Mithra", "Attacks on Federation ports are prohibited!"]));
        Assert.False(CorpPlaystyle.IsFederationPort(["All systems ready for assault on Star Port Far Away"]));
    }

    [Theory]
    [InlineData(500, 53, false)] // the ships corp-e started with
    [InlineData(5_000, 53, false)]
    [InlineData(5_000, 500, true)]
    [InlineData(null, null, false)]
    public void PortsAreAttackedOnlyByAStrongShip(int? fighters, int? shields, bool may) =>
        Assert.Equal(may, CorpPlaystyle.MayAttackPorts(fighters, shields));

    [Theory]
    [InlineData(1_000_000L, null, true, true)]
    [InlineData(1_000_000L, 0L, false, true)]
    [InlineData(1_000_000L, 0L, false, true, 12)]
    [InlineData(1_000_000L, 500_000L, false, false, 12)] // the day is young: a restart is not taxed, so nothing is spent
    [InlineData(1_000_000L, 500_000L, true, false)] // the account is full: straight on to the treasury
    [InlineData(1_000_000L, 500_000L, false, true)] // no treasury either: holds, fighters and shields
    [InlineData(300_000L, 0L, false, false)]
    [InlineData(null, 0L, false, false)]
    public void ARichMemberBanksBeforeItLogsOut(long? credits, long? balance, bool treasury, bool visits, int hour = 6) =>
        Assert.Equal(visits, AutonomousTestWorker.BanksOnTheWayHome(credits, balance, treasury,
            AutonomousTestWorker.DayShiftsSoon(new DateTimeOffset(2026, 12, 29, hour, 30, 0, TimeSpan.Zero))));

    [Theory]
    [InlineData(500, 2623, 500)]
    [InlineData(null, 2623, 2623)]
    [InlineData(null, null, null)]
    public void ACorpWithoutAHomeDocksAtStarDock(int? home, int? starDock, int? docksAt) =>
        Assert.Equal(docksAt, AutonomousTestWorker.CallHomeSector(home, starDock));

    [Fact]
    public void AStealCircuitGoesBackAndForthBetweenTwoEquipmentBuyers()
    {
        AutonomousNearbyPort[] fromA = [new(100, 8, 0), new(7, 8, 1), new(150, 1, 1), new(200, 3, 1), new(300, 2, 2)];
        AutonomousNearbyPort[] fromB = [new(200, 3, 0), new(100, 8, 1), new(300, 2, 2)];
        Assert.Equal(200, CorpPlaystyle.NextStealPort(fromA, 100, port => port == 100)); // not FedSpace's 7, not the seller 150
        Assert.Equal(100, CorpPlaystyle.NextStealPort(fromB, 200, port => port == 200));
        Assert.Equal(300, CorpPlaystyle.NextStealPort(fromB, 200, port => port is 200 or 100)); // busted at A
        Assert.Null(CorpPlaystyle.NextStealPort(fromB, 200, _ => true));
        Assert.Equal(150, CorpPlaystyle.NextStealPort(fromA, 100, _ => false, equipmentAboard: false)); // empty holds: a seller first
    }

    [Fact]
    public void AnEmptyDockIsSeenBeforeStealing()
    {
        string[] table = [" Items     Status  Trading On Dock OnBoard", "Fuel Ore   Selling     85      85       0", "Organics   Buying    2910       0       0",
            "Equipment  Buying    1,910     1,230       0"];
        Assert.Equal(85, CorpPlaystyle.OnDock(table, "Fuel Ore"));
        Assert.Equal(0, CorpPlaystyle.OnDock(table, "Organics"));
        Assert.Equal(1230, CorpPlaystyle.OnDock(table, "Equipment"));
        Assert.Null(CorpPlaystyle.OnDock(["Equipment  Buying    1910    100%       0"], "Equipment")); // the commerce report is another table
    }

    [Theory]
    [InlineData(21L, 123, false, 123)]
    [InlineData(60L, 125, false, 125)] // 59 first and then a full load turned nobody
    [InlineData(1L, 125, true, null)] // only the first drop counts
    [InlineData(-64L, 100, true, null)]
    [InlineData(-64L, 100, false, 100)] // a new login tries once more
    [InlineData(0L, 125, false, null)]
    public void OnlyOneFullLoadOfColonistsIsDropped(long alignment, int holds, bool spent, int? load) =>
        Assert.Equal(load, CorpPlaystyle.ColonistLoad(alignment, holds, spent));

    [Fact]
    public void InAMixedCorpOnlyTheCeoStaysGood()
    {
        Assert.True(CorpPlaystyle.IsEvil("mixed"));
        Assert.True(CorpPlaystyle.StaysGood(true, "m-01", "M-01"));
        Assert.False(CorpPlaystyle.StaysGood(true, "m-02", "m-01"));
        Assert.True(CorpPlaystyle.StaysGood(true, "m-02", null)); // nobody turns before the CEO is known
        Assert.False(CorpPlaystyle.StaysGood(false, "m-01", "m-01"));
        Assert.StartsWith("mixed", CorpPlaystyle.Describe(true, new Dictionary<string, long> { ["m-02"] = -102 }, mixed: true));
        // Corp-f's strategist read "learner-9ecb07-01 36 (still turning)" of its good CEO (2026-12-28 11:27).
        string told = CorpPlaystyle.Describe(true, new Dictionary<string, long> { ["m-01"] = 36, ["m-02"] = -64 }, mixed: true, ceo: "m-01")!;
        Assert.Contains("m-01 36 (the CEO, stays good)", told);
        Assert.Contains("m-02 -64 (still turning)", told);
    }

    [Fact]
    public void BustsOutliveARestartForAWeek()
    {
        DateTimeOffset now = new(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);
        string saved = CorpPlaystyle.WriteBusts(new Dictionary<int, DateTimeOffset> { [100] = now.AddDays(7), [200] = now.AddMinutes(-1) });
        Assert.Equal([100], CorpPlaystyle.ReadBusts(saved, now).Keys);
        Assert.Empty(CorpPlaystyle.ReadBusts(null, now));
        Assert.Empty(CorpPlaystyle.ReadBusts("nonsense,1:2:3", now));
    }

    [Fact]
    public void AnEvilCorpsStrategistIsNotOfferedTheEnterpriseTrip()
    {
        Assert.Contains("- EnterpriseTrip", LLMSurvivingProxyAgent.Models.OllamaCorpStrategyProvider.RuleBrief());
        string evil = LLMSurvivingProxyAgent.Models.OllamaCorpStrategyProvider.RuleBrief(evil: true);
        Assert.DoesNotContain("- EnterpriseTrip", evil);
        Assert.DoesNotContain("- WithdrawSavings", evil);
        Assert.DoesNotContain("Raise alignment", evil);
        Assert.DoesNotContain("Hunt a villain", evil);
        Assert.Contains("Raise alignment", LLMSurvivingProxyAgent.Models.OllamaCorpStrategyProvider.RuleBrief());
    }

    [Fact]
    public void ColonistsAreCarriedPastStarDockAndTheFederationPortsAroundIt()
    {
        AutonomousNearbyPort[] ports = [new(2, 8, 1), new(17956, 3, 3), new(2623, 8, 4), new(7147, 2, 5), new(5228, 1, 6)];
        Assert.Equal(17956, CorpPlaystyle.DumpSector(ports, 1, 2623, new HashSet<int>()));
        Assert.Equal(5228, CorpPlaystyle.DumpSector(ports, 17956, 2623, new HashSet<int> { 17956, 7147 }));
        Assert.Null(CorpPlaystyle.DumpSector(ports, 1, 2623, new HashSet<int> { 17956, 7147, 5228 }));
    }

    [Theory]
    [InlineData(null, 20_000L, false)]
    [InlineData(2L, 499_999L, false)]
    [InlineData(1L, 1_001_621L, true)] // corp-f's leader after nine minutes of World Trade
    [InlineData(1_000L, 0L, true)]
    public void WorldTradeComesBeforeTurningEvil(long? experience, long credits, bool builtUp) =>
        Assert.Equal(builtUp, CorpPlaystyle.BuiltUp(experience, credits));

    [Fact]
    public void TheFirstMemberAfterTheCeoExplodesThePlanetWhenAllHaveTurned()
    {
        var turned = new Dictionary<string, long> { ["m-01"] = -120, ["m-02"] = -100, ["m-03"] = -300 };
        var turning = new Dictionary<string, long>(turned) { ["m-03"] = 0 };
        Assert.True(CorpPlaystyle.ExplodesPlanet("m-02", "m-01", turned, true, TimeSpan.Zero));
        Assert.False(CorpPlaystyle.ExplodesPlanet("m-01", "m-01", turned, true, TimeSpan.Zero));
        Assert.False(CorpPlaystyle.ExplodesPlanet("m-03", "m-01", turned, true, TimeSpan.Zero));
        Assert.False(CorpPlaystyle.ExplodesPlanet("m-02", "m-01", turning, true, TimeSpan.FromHours(2)));
        Assert.False(CorpPlaystyle.ExplodesPlanet("m-02", "m-01", turning, false, TimeSpan.FromMinutes(5)));
        Assert.True(CorpPlaystyle.ExplodesPlanet("m-02", "m-01", turning, false, TimeSpan.FromMinutes(31)));
    }

    [Theory]
    [InlineData(0L, 1_000_000L, 27_500L)]
    [InlineData(150L, 1_000_000L, 65_000L)]
    [InlineData(-95L, 1_000_000L, 3_750L)]
    [InlineData(0L, 200_000L, null)] // too little left to work with
    [InlineData(200L, 9_000_000L, null)] // the Underground's door stays shut
    [InlineData(-100L, 9_000_000L, null)] // turned already
    public void AContractBuysTheAlignmentThatIsMissing(long alignment, long credits, long? price) =>
        Assert.Equal(price, CorpPlaystyle.ContractCredits(alignment, credits, hasWord: false));

    [Theory]
    [InlineData(-84L, 20_641L, 6_500L)] // corp-e's CEO, 14:57
    [InlineData(-84L, 11_000L, null)]
    [InlineData(-100L, 20_641L, null)]
    public void AContractIsCheapWithTheWordInHand(long alignment, long credits, long? price) =>
        Assert.Equal(price, CorpPlaystyle.ContractCredits(alignment, credits, hasWord: true));

    [Fact]
    public void TheUndergroundIsTriedWithOurWordThenTheDefaultThenTheGrimyTraders()
    {
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("OURS", CorpPlaystyle.PasswordToTry("OURS", failed));
        Assert.Equal("BEWARE OF KAL DURAK", CorpPlaystyle.PasswordToTry(null, failed));
        failed.Add("OURS");
        Assert.Equal("BEWARE OF KAL DURAK", CorpPlaystyle.PasswordToTry("OURS", failed));
        failed.Add("beware of kal durak");
        Assert.Null(CorpPlaystyle.PasswordToTry("OURS", failed));
        Assert.Matches("^[A-Z]{12}$", CorpPlaystyle.NewUndergroundPassword());
        Assert.NotEqual(CorpPlaystyle.NewUndergroundPassword(), CorpPlaystyle.NewUndergroundPassword());
    }

    [Fact]
    public void ABustSitePostNamesItsSectorAndPlanet()
    {
        Assert.Equal((4321, "Bust 4321"), CorpPlaystyle.ReadBustSite("4321|Bust 4321"));
        Assert.Null(CorpPlaystyle.ReadBustSite("7|Bust 7"));
        Assert.Null(CorpPlaystyle.ReadBustSite("nonsense"));
    }

    [Fact]
    public void TheCorpIsJoinedBeforeAnyoneTurns()
    {
        Assert.False(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: false, TimeSpan.FromMinutes(10)));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: true, TimeSpan.Zero));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: false, inCorp: false, TimeSpan.Zero));
        Assert.True(CorpPlaystyle.MayTurn(hasTeam: true, inCorp: false, TimeSpan.FromMinutes(90)));
    }

    [Theory]
    [InlineData(false, "Robber", true, false, true)]
    [InlineData(false, "Captain", false, false, false)]
    [InlineData(true, "Captain", false, false, true)]
    [InlineData(true, "Captain", false, true, false)] // never in FedSpace
    [InlineData(true, "Robber", true, false, false)]
    [InlineData(true, "", false, false, false)] // Species 8472 raised alignment
    public void EachSideHuntsTheOther(bool evil, string rank, bool criminal, bool fedSpace, bool prey) =>
        Assert.Equal(prey, CorpPlaystyle.IsPrey(evil, rank, criminal, fedSpace));

    [Fact]
    public void ColonistsAreDumpedOnlyWhileItCostsAlignment()
    {
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(0, 0));
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(1, 0));
        Assert.False(CorpPlaystyle.ColonistsWorthDumping(2, 0));
        Assert.True(CorpPlaystyle.ColonistsWorthDumping(5, 12));
    }

    [Fact]
    public void PlanetsWaitUntilTheirAlignmentCanBeSpared()
    {
        Assert.True(CorpPlaystyle.MayMakePlanets(evil: false, 0));
        Assert.False(CorpPlaystyle.MayMakePlanets(evil: true, -150));
        Assert.True(CorpPlaystyle.MayMakePlanets(evil: true, -200));
        Assert.False(CorpPlaystyle.MayMakePlanets(evil: true, null));
    }

    [Fact]
    public void TheStrategistHearsWhoIsStillTurning()
    {
        string text = CorpPlaystyle.Describe(true, new Dictionary<string, long> { ["m-02"] = -140, ["m-01"] = 3 })!;
        Assert.Contains("m-01 3 (still turning), m-02 -140 (evil)", text);
        Assert.Null(CorpPlaystyle.Describe(false, new Dictionary<string, long>()));
        Assert.Contains("PlayEvil", OllamaCorpStrategyProvider.EvilBrief);
        Assert.Contains(PolicyRegistry.Rules, rule => rule.Id == "PlayEvil");
    }

    [Theory]
    [InlineData("Which product? (1)Fuel Ore, (2)Organics or (3)Equipment (Q=Quit) ?", "3")] // Game X, 2026-12-28
    [InlineData("Which product?", "3")]
    [InlineData("Steal (F)uel Ore, (O)rganics or (E)quipment?", "E")]
    public void TheStealQuestionGetsTheKeyItLists(string prompt, string key)
    {
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(prompt, CorpPlaystyle.StealProductPrompt,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.True(match.Success);
        Assert.Equal(key, CorpPlaystyle.StealProductKey(match.Value, 3, "Equipment"));
    }

    [Fact]
    public void TheGamesOwnStealFactorDecidesTheHolds()
    {
        string[] lines = ["Clear Bust Days=7", "Steal Factor=50%", "Rob Factor=100%"];
        Assert.Equal(50, CorpPlaystyle.GameSetting(lines, "Steal Factor"));
        Assert.Null(CorpPlaystyle.GameSetting(lines, "MBBS Compatibility"));
        Assert.Equal(15, CorpPlaystyle.ExperiencePerHold(50));
        Assert.Equal(21, CorpPlaystyle.ExperiencePerHold(null)); // 70%, as before
    }

    [Theory]
    [InlineData("Enter your choice: S", 200, true)]
    [InlineData("Enter your choice:", 3, true)]
    [InlineData("Enter your choice:", 200, false)]
    public void TheMenuAfterTheSettingsIsNotItsEcho(string prompt, int milliseconds, bool echo) =>
        Assert.Equal(echo, AutonomousTestWorker.IsMenuEcho(prompt, TimeSpan.FromMilliseconds(milliseconds)));

    [Theory]
    [InlineData("Do you wish to kill off some Colonists?", true)]
    [InlineData("How many fighters do you want to use (0 to 221) ?", false)]
    public void TheKillQuestionIsAnsweredWithYes(string prompt, bool yes) =>
        Assert.Equal(yes, System.Text.RegularExpressions.Regex.IsMatch(prompt, CorpPlaystyle.KillColonistsQuestion, System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    [Theory]
    [InlineData("MirisOryeth", "", "MirisOryeth")] // the ship reading has no owner in this game
    [InlineData(null, "MirisOryeth", "MirisOryeth")]
    [InlineData("", " ", null)]
    public void AContractNamesThePilotItself(string? known, string? shipOwner, string? expected) =>
        Assert.Equal(expected, CorpPlaystyle.OwnTrader(known, shipOwner));

    [Theory]
    [InlineData("\"Can you give me a new password?\" ", true)]
    [InlineData("asks, \"What's the password, eh?\"", false)]
    [InlineData("Guido says, \"That password is getting old and I can't think of a new one.\"", false)]
    [InlineData("\"All systems secured, welcome to StarGate Alpha I\", comes over your ship's", false)]
    public void OnlyAWhollyQuotedQuestionWaitsForAnAnswer(string line, bool waits) => Assert.Equal(waits, CorpPlaystyle.IsQuotedQuestion(line));

    [Theory]
    [InlineData(false, false, false, false, false, UndergroundAnswer.None)] // still at the bar or the door
    [InlineData(true, true, false, false, false, UndergroundAnswer.NewWord)]
    [InlineData(true, false, false, false, false, UndergroundAnswer.Post)]
    [InlineData(true, false, true, false, false, UndergroundAnswer.Trader)]
    [InlineData(true, false, true, true, false, UndergroundAnswer.Credits)]
    [InlineData(true, false, true, true, true, UndergroundAnswer.Leave)]
    public void TheUndergroundIsAnsweredInTheScriptsOrder(bool replied, bool wantsNewWord, bool posted, bool named, bool paid, UndergroundAnswer expected) =>
        Assert.Equal(expected, CorpPlaystyle.NextUndergroundAnswer(replied, wantsNewWord, posted, named, paid));

    [Theory]
    [InlineData("\"Can you give me a new password?\" ", "N")]
    [InlineData("Do you wish to kill off some Colonists?", "N")]
    [InlineData("Planetary Attack Command [Q] ", "Q")]
    [InlineData("Your reply :", null)] // a wrong word there can get the pilot murdered
    [InlineData("Password? ", null)]
    [InlineData("> ", "")]
    [InlineData("> Y", "")]
    [InlineData("<StarDock> Where to? (?=Help) ", null)]
    public void AStalledEvilQuestionIsLeft(string prompt, string? key) => Assert.Equal(key, KeyTiming.EvilQuestionExit(prompt));

    [Theory]
    [InlineData("How many holds of Equipment to swipe? [125] 24", true)]
    [InlineData("How many holds of Equipment to swipe? [125] 123", false)]
    [InlineData("How many holds of Equipment to swipe? [125]", false)]
    public void ADryDockIsLeftAlone(string line, bool dry) => Assert.Equal(dry, CorpPlaystyle.DockRanDry([line, "Success!"], 125));

    [Theory]
    [InlineData(10_000, 2_232, 1_116)]
    [InlineData(10_000, 60_000, 10_000)]
    [InlineData(10_000, 0, 10_000)] // not known
    public void AHandedOverShipKeepsHalfItsFighters(int wanted, int atHome, int stay) =>
        Assert.Equal(stay, AutonomousTestWorker.HandOffHomeGuard(wanted, atHome));

    [Fact]
    public void APirateOfAMixedCorpIsNotOfferedColonizing()
    {
        var options = CorpDirectives.RoleOptions("m1", null, ["m1", "m2", "m3"], pirates: true);
        Assert.DoesNotContain("colonizer", options["m2"]);
        Assert.Contains("earner", options["m2"]);
    }

    [Theory]
    [InlineData("\"Great, what is it?\" >", 1.2, false, true)]
    [InlineData("\"Great, what is it?\" >", 0.3, false, false)] // the game may still be writing
    [InlineData("\"Great, what is it?\" >", 5, true, false)] // text followed
    [InlineData("\"Can you give me a new password?\" Yes", 5, false, false)] // the echo of our answer
    public void AnUnfinishedLineThatStaysIsAQuestion(string text, double seconds, bool newer, bool asks) =>
        Assert.Equal(asks, KeyTiming.IsSettledQuestion(text, "\"Can you give me a new password?\"", TimeSpan.FromSeconds(seconds), newer));

    [Theory]
    [InlineData(1, true)]
    [InlineData(21, false)]
    [InlineData(-1, false)]
    public void ASpentDropIsRememberedForADay(int hoursAgo, bool spent)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(spent, CorpPlaystyle.ReadDropSpent(now.AddHours(-hoursAgo).ToUnixTimeSeconds().ToString(), now) is not null);
        Assert.Null(CorpPlaystyle.ReadDropSpent("", now));
    }

    [Theory]
    [InlineData("> ", null, true)]
    [InlineData("> ", ">", true)] // his next question looks the same
    [InlineData("> mafia", ">", false)] // our answer's echo
    public void TheGrimyTradersBarePromptIsAQuestion(string text, string? answered, bool asks) =>
        Assert.Equal(asks, KeyTiming.IsSettledQuestion(text, answered, TimeSpan.FromSeconds(1.5), false));

    [Theory]
    [InlineData("How many fighters do you wish to use? 442 [0 to quit] ", 300, 300)]
    [InlineData("How many fighters do you wish to use? 1,442 [0 to quit] ", 5_000, 1_442)]
    [InlineData("How many fighters do you wish to use?", 300, 0)]
    public void ColonistsAreShotWithTheFightersAboard(string prompt, int wanted, int sent) =>
        Assert.Equal(sent, CorpPlaystyle.FightersToUse(prompt, wanted));

    [Theory]
    [InlineData(4_603, true)]
    [InlineData(442, false)]
    [InlineData(null, false)]
    public void AnArmedCourierMayDetour(int? fighters, bool may) => Assert.Equal(may, AutonomousTestWorker.MayDetourThroughAvoided(fighters));

    [Theory]
    [InlineData(-86L, 221, 160)]
    [InlineData(1L, 4_603, 1_030)]
    [InlineData(-64L, 100, 90)]
    [InlineData(-300L, 500, 1)]
    public void EnoughFightersAreSentToTurn(long alignment, int aboard, int sent) => Assert.Equal(sent, CorpPlaystyle.FightersToTurn(alignment, aboard));

    [Theory]
    [InlineData(9868, true, 9868)]
    [InlineData(9868, false, null)] // home comes first
    [InlineData(21072, true, null)]
    [InlineData(0, true, null)]
    public void NoFarmAwayBeforeHomeHasACitadel(int site, bool homeHasCitadel, int? away) =>
        Assert.Equal(away, AutonomousTestWorker.AwaySite(site, 21072, homeHasCitadel));

    [Theory]
    [InlineData(false, 1_041, 0, true)] // corp-e, 14:45
    [InlineData(true, 1_041, 0, false)] // the treasury stays where it is
    [InlineData(false, 400, 0, false)]
    [InlineData(false, 1_041, 700, false)]
    public void AFarmHalfWayToACitadelBecomesHome(bool homeHasCitadel, long farm, long home, bool moves) =>
        Assert.Equal(moves, AutonomousTestWorker.FarmBecomesHome(homeHasCitadel, farm, home));

    [Theory]
    [InlineData(212_000, 0)]
    [InlineData(2_969_000, 0)]
    [InlineData(2_970_001, 3_300_000)]
    [InlineData(5_400_000, 5_999_999)]
    [InlineData(9_000_000, 3_400_000)]
    public void OnlyAMegaRobIsWorthThePort(long shown, long asked) => Assert.Equal(asked, CorpPlaystyle.RobAmount(shown));

    [Theory]
    [InlineData("The password today is \"\"", "")]
    [InlineData("The password today is \"SWORDFISH\"", "SWORDFISH")]
    public void AnEmptyPasswordIsAPassword(string line, string word)
    {
        var told = System.Text.RegularExpressions.Regex.Match(line, CorpPlaystyle.PasswordTold);
        Assert.True(told.Success);
        Assert.Equal(word, told.Groups["word"].Value);
    }

    [Theory]
    [InlineData(true, 496_947L, 13_630, true)]
    [InlineData(true, 496_947L, 300, false)] // next to no fighters: arm first
    [InlineData(true, 5_000_000L, 13_630, false)]
    [InlineData(false, 496_947L, 13_630, false)]
    public void ThePlanetsMoneyIsNotSpentOnFighters(bool planetsPending, long credits, int fighters, bool kept) =>
        Assert.Equal(kept, AutonomousTestWorker.HullMoneyKept(AutonomousTestWorker.UpgradeEatsPlanetMoney(planetsPending, credits), fighters));

    [Fact]
    public void TheCitadelsFerryTakesNoBreak()
    {
        Assert.True(AutonomousTestWorker.FerryBreakDue(1_000, false));
        Assert.False(AutonomousTestWorker.FerryBreakDue(1_000, true));
        Assert.False(AutonomousTestWorker.FerryBreakDue(0, false));
    }

    [Theory]
    [InlineData("The corp s first TransWarp drive purchase should be made immediately on the FlagShip: 130,000 credits is required.", true)]
    [InlineData("The FlagShip's TransWarp drive must be fitted before fuel can be carried; a missing drive stalls income.", true)]
    [InlineData("When the CEO s holds are at 90/90 and no drive is fitted, outfit the drive before hunting or trading.", true)]
    [InlineData("In an evil new corp with no treasury, the first priority is to fund a drive and then run World Trade.", true)]
    [InlineData("A TransWarp burns about 3 Fuel Ore a hop.", false)]
    [InlineData("PlayEvil members can steal Equipment from ports only after -100 alignment.", false)]
    public void ALessonToBuyADriveIsOverOnceItIsFitted(string lesson, bool asks) =>
        Assert.Equal(asks, CorpStrategist.AsksForADrive(lesson));

    [Fact]
    public void NobodyFleesIntoTheDanger()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var dangerous = new Dictionary<int, DateTimeOffset> { [21072] = now.AddMinutes(5), [1] = now.AddMinutes(-5) };
        Assert.False(AutonomousTestWorker.RefugeIsClear(21072, 21072, new Dictionary<int, DateTimeOffset>(), now));
        Assert.False(AutonomousTestWorker.RefugeIsClear(21072, 10096, dangerous, now));
        Assert.True(AutonomousTestWorker.RefugeIsClear(1, 10096, dangerous, now));
    }

    [Fact]
    public void AMatesPlanetAtHomeIsLookedAtBeforeOneIsBought()
    {
        string[] standing = ["Meridian 03-1348-1", "Meridian 03-1349-2"];
        Assert.Equal("Meridian 03-1349-2", AutonomousTestWorker.PlanetToAdopt(0, false, standing, ["Meridian 03-1348-1"]));
        Assert.Null(AutonomousTestWorker.PlanetToAdopt(0, false, standing, standing));
        Assert.Null(AutonomousTestWorker.PlanetToAdopt(1, false, standing, []));
        Assert.Null(AutonomousTestWorker.PlanetToAdopt(0, true, standing, []));
        Assert.Equal("Meridian 03-1349-2", AutonomousTestWorker.PlanetToAdopt(1, false, standing, ["Meridian 03-1348-1"], refused: true));
        string[] five = ["Farm 1", "Halcyon 01-0935-1", "Halcyon 01-0935-2", "Halcyon 01-0935-3", "Halcyon 03-1224-1"]; // corp-f's home, 14:41
        Assert.Equal("Halcyon 01-0935-1", AutonomousTestWorker.PlanetToAdopt(1, false, five, ["Farm 1"]));
        Assert.Null(AutonomousTestWorker.PlanetToAdopt(3, false, five, ["Farm 1"]));
    }

    [Fact]
    public void AnUnpaidTollIsNoticed()
    {
        Assert.True(KeyTiming.TollRefused(["Do you want to pay it? Yes", "You do not have enough credits."]));
        Assert.False(KeyTiming.TollRefused(["Do you want to pay it? Yes", "You have 25 credits."]));
    }

    [Fact]
    public void ADonorSetsOutOnlyWhereTheWayIsOpen()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var closed = new Dictionary<int, DateTimeOffset> { [2623] = now.AddMinutes(9), [40] = now.AddMinutes(-1) };
        Assert.False(AutonomousTestWorker.ReachableNow(2623, closed, now));
        Assert.True(AutonomousTestWorker.ReachableNow(40, closed, now));
        Assert.True(AutonomousTestWorker.ReachableNow(null, closed, now));
    }

    [Fact]
    public void TheStrategistHearsThatHomeHasNoPlanet()
    {
        string poor = AutonomousTestWorker.NoHomePlanetNeeds(89);
        Assert.Contains("has no planet yet", poor);
        Assert.Contains("has 89; the members bring it the rest", poor);
        Assert.DoesNotContain("members bring", AutonomousTestWorker.NoHomePlanetNeeds(1_200_000));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(3, false)]
    [InlineData(11, true)]
    public void APodCallsForHelpAtOnce(int? minutesAgo, bool asks)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(asks, AutonomousTestWorker.PodAsksNow(minutesAgo is { } ago ? now.AddMinutes(-ago) : null, now));
    }

    [Fact]
    public void ThePortsCashIsRead()
    {
        Assert.Equal(0, CorpPlaystyle.PortCashShown(["The Trade Journals estimate this port has in excess of 0 creds onhand."]));
        Assert.Equal(1_234_567, CorpPlaystyle.PortCashShown(["The Trade Journals estimate this port has in excess of 1,234,567 credits on hand."]));
        Assert.Null(CorpPlaystyle.PortCashShown(["You have 1,000 credits and 125 empty cargo holds."]));
    }

    [Fact]
    public void TheTradersOfferIsNotTheDoorOrGuido()
    {
        Assert.Matches(CorpPlaystyle.PasswordOffer, "\"Would ye like to know the password to get in?\" ");
        Assert.DoesNotMatch(CorpPlaystyle.PasswordOffer, "\"What's the password, eh?\"");
        Assert.DoesNotMatch(CorpPlaystyle.PasswordOffer, "\"Can you give me a new password?\"");
    }

    [Fact]
    public async Task TwoPortsTwoWarpsApartServeWhenNoNeighboursAreFree()
    {
        // 20 and 40 both buy, with 30 between them.
        Task<IReadOnlyList<AutonomousNearbyPort>> Within(int from, int hops) => Task.FromResult<IReadOnlyList<AutonomousNearbyPort>>(
            from == 40 ? [new(40, 4, 0), new(20, 2, 2)] : [new(20, 2, from == 20 ? 0 : 1), new(40, 4, from == 20 ? 2 : 3)]);
        Task<IReadOnlyList<int>> Route(int from, int to) => Task.FromResult<IReadOnlyList<int>>([from, from == 20 ? 30 : 31, to]);

        Assert.Equal((20, 40, 31, 30), await CorpPlaystyle.FindStealPairViaAsync(Within, Route, 20, 12, null, _ => false));
        Assert.Null(await CorpPlaystyle.FindStealPairViaAsync(Within, (_, _) => Task.FromResult<IReadOnlyList<int>>([]), 20, 12, null, _ => false));
        Assert.Null(await CorpPlaystyle.FindStealPairViaAsync(Within, Route, 20, 12, null, port => port == 40));
    }

    [Fact]
    public async Task TheStealScriptGetsTwoNeighbouringPortsWithAWarpEachWay()
    {
        // 100 -> 200 only one way; 300 <-> 400 both ways; 500 beside 300 sells Equipment.
        var warps = new Dictionary<int, int[]> { [50] = [7, 100], [7] = [50], [100] = [200], [200] = [300], [300] = [200, 400, 500], [400] = [300], [500] = [300] };
        var classes = new Dictionary<int, int> { [7] = 8, [100] = 2, [200] = 1, [300] = 3, [400] = 4, [500] = 7 };
        Task<IReadOnlyList<AutonomousNearbyPort>> Within(int from, int hops)
        {
            var seen = new Dictionary<int, int> { [from] = 0 };
            for (int hop = 1; hop <= hops; hop++)
            {
                foreach (int next in seen.Where(at => at.Value == hop - 1).SelectMany(at => warps[at.Key]).ToArray())
                {
                    seen.TryAdd(next, hop);
                }
            }
            return Task.FromResult<IReadOnlyList<AutonomousNearbyPort>>(
                seen.Where(at => classes.ContainsKey(at.Key)).Select(at => new AutonomousNearbyPort(at.Key, classes[at.Key], at.Value)).ToArray());
        }

        Assert.Equal((300, 400), await CorpPlaystyle.FindStealPairAsync(Within, 50, 12, null, _ => false));
        Assert.Equal((400, 300), await CorpPlaystyle.FindStealPairAsync(Within, 50, 12, 300, _ => false)); // stole there last: start at the other
        Assert.Null(await CorpPlaystyle.FindStealPairAsync(Within, 50, 12, null, port => port == 400)); // busted there
        Assert.Null(await CorpPlaystyle.FindStealPairAsync(Within, 50, 2, null, _ => false)); // too far
    }

    [Fact]
    public void AWordThatOpenedTheUndergroundIsToldToTheCorpOnce()
    {
        var visit = new ContractPosting([], Entered: true, PasswordChanged: false, "SOME WORD");
        Assert.Equal("SOME WORD", CorpPlaystyle.WordToShare(visit, null));
        Assert.Equal("SOME WORD", CorpPlaystyle.WordToShare(visit, "AN OLDER WORD"));
        Assert.Null(CorpPlaystyle.WordToShare(visit, "SOME WORD"));
        Assert.Null(CorpPlaystyle.WordToShare(visit with { Entered = false }, null)); // the door stayed shut
    }

    [Theory]
    [InlineData(false, false, true)] // a first citadel is made of colonists: the runs go on
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public void ACorpWithoutACitadelKeepsColonizing(bool hasCitadel, bool asked, bool colonizes)
    {
        CorpStrategySettings current = CorpStrategist.Defaults(0.03, 2_000_000);
        CorpStrategyDirectives raw = new("Fine.", "economy", current with { Colonizing = asked }, [], null, []);
        Assert.Equal(colonizes, CorpStrategist.Sanitize(raw, current, [], hasCitadel).Settings.Colonizing);
    }

    [Fact]
    public void ADonorsWaitStartsAnewWhenItComesBack()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(now, AutonomousTestWorker.DonorWaitSince(null, null, now));
        Assert.Equal(now.AddMinutes(-4), AutonomousTestWorker.DonorWaitSince(now.AddMinutes(-4), now.AddMinutes(-1), now)); // still standing there
        Assert.Equal(now, AutonomousTestWorker.DonorWaitSince(now.AddMinutes(-11), now.AddMinutes(-9), now)); // flew off in between
    }

    [Fact]
    public void GoodsAreNotFetchedFromAStandInName()
    {
        Assert.Null(AutonomousTestWorker.CitadelSource("Farm 2", noCitadelYet: true, knownFarm: null));
        Assert.Equal("Farm 9868-1", AutonomousTestWorker.CitadelSource("Farm 2", noCitadelYet: true, knownFarm: "Farm 9868-1"));
        Assert.Equal("Farm 1", AutonomousTestWorker.CitadelSource("Farm 1", noCitadelYet: false, knownFarm: "Farm 4"));
    }

    [Theory]
    [InlineData(1, 100, false)]
    [InlineData(null, 100, false)]
    [InlineData(50, 100, true)]
    [InlineData(100, 100, true)]
    [InlineData(20, 30, true)] // little experience: only 30 holds may be stolen
    public void AStealNeedsALoadToSellFirst(int? equipment, long holds, bool loaded) => Assert.Equal(loaded, CorpPlaystyle.HasStealLoad(equipment, holds));

    [Fact]
    public void AnAskerWaitsForItsDonor()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(AutonomousTestWorker.StaysForDonor(now.AddMinutes(-1), now, false, false, false));
        Assert.False(AutonomousTestWorker.StaysForDonor(null, now, false, false, false)); // nobody comes
        Assert.False(AutonomousTestWorker.StaysForDonor(now.AddMinutes(-6), now, false, false, false)); // the donor is late
        Assert.False(AutonomousTestWorker.StaysForDonor(now.AddMinutes(-1), now, true, false, false));
        Assert.False(AutonomousTestWorker.StaysForDonor(now.AddMinutes(-1), now, false, true, false));
        Assert.False(AutonomousTestWorker.StaysForDonor(now.AddMinutes(-1), now, false, false, true));
    }

    [Theory]
    [InlineData("When the CEO s holds are at capacity, outfit the TransWarp drive before hunting; a ship can t transWarp to trade without it.", true)]
    [InlineData("In an evil new corp with no treasury, the first priority is to fund a drive and then run World Trade to bank the first 500,000 credits.", true)]
    [InlineData("The CEO s flagship holds are full (90/90) and fighters are maxed.", true)]
    [InlineData("Earner alignment is already at -199 and -549, verifying the PlayEvil style is in force.", true)]
    [InlineData("A steal circuit with 100 holds earned 121,765 credits and its bust cost 10% of the experience.", false)]
    public void WhatTheShipsFactsSayIsNoLesson(string lesson, bool passing) => Assert.Equal(passing, CorpStrategist.IsPassingState(lesson));

    [Theory]
    [InlineData(true, -2025, 9_000, false)]
    [InlineData(true, -2025, 1_000, true)]
    [InlineData(true, 50, 1_000, false)] // still turning
    [InlineData(false, 300, 9_000, true)] // the good side's own limits hold
    public void AnEvilMemberDoesNotFarmPlanetsForRank(bool evil, long alignment, long experience, bool farms) =>
        Assert.Equal(farms, CorpPlaystyle.FarmsPlanetsForRank(evil, alignment, experience, 4_096));

    [Theory]
    [InlineData(true, -3250, 150_256, true)]
    [InlineData(true, -3250, 40_000, false)] // too poor to trade well
    [InlineData(true, 20, 150_256, false)]
    [InlineData(false, -3250, 150_256, false)]
    public void AnEvilMemberWithMoneyToTradeAsksForNone(bool evil, long alignment, long credits, bool earns) =>
        Assert.Equal(earns, CorpPlaystyle.EarnsForItself(evil, alignment, credits));

    [Fact]
    public void ColonistRunsNeedNoMoreCash()
    {
        Assert.True(AutonomousTestWorker.HasCashForColonistRuns(true, 290_985));
        Assert.False(AutonomousTestWorker.HasCashForColonistRuns(true, 43_900));
        Assert.False(AutonomousTestWorker.HasCashForColonistRuns(false, 290_985)); // goods or a planet to buy
    }

    [Fact]
    public void TheStrategistReadsItsCeosAlignmentAsItIsNow()
    {
        Dictionary<string, long> noted = new() { ["a-01"] = 36, ["a-02"] = -1121 };

        string? told = CorpPlaystyle.Describe(true, CorpPlaystyle.WithOwn(noted, "a-01", 2_144), mixed: true, ceo: "a-01");

        Assert.Contains("a-01 2144 (the CEO, stays good), a-02 -1121 (evil)", told);
        Assert.Same(noted, CorpPlaystyle.WithOwn(noted, "a-01", null)); // not read: what was noted stands
    }

    [Fact]
    public void TheStrategistAsksForNoDriveThatIsFitted()
    {
        Assert.True(CorpStrategist.DriveRequestIsIdle("FitTransWarpFirst", driveFitted: true));
        Assert.False(CorpStrategist.DriveRequestIsIdle("FitTransWarpFirst", driveFitted: false));
        Assert.False(CorpStrategist.DriveRequestIsIdle("PlayEvil", driveFitted: true));
        Assert.True(CorpStrategist.OutfitPriorityIsIdle("outfit", driveFitted: true));
        Assert.False(CorpStrategist.OutfitPriorityIsIdle("economy", driveFitted: true));
    }

    [Theory]
    [InlineData("earner", 4_153_752, 4_280, 40_000, true)]
    [InlineData("earner", 1_547_968, 4_280, 40_000, false)] // still building up
    [InlineData("earner", 4_041_904, 24_683, 40_000, false)] // can guard the treasury
    [InlineData("earner", 4_153_752, 200, 0, false)] // a hull that takes no such load
    [InlineData("colonizer", 4_153_752, 4_280, 40_000, false)] // has its own rule
    public void ARichEarnerArmsBeforeItTradesOn(string role, long credits, int aboard, int maximum, bool arms) =>
        Assert.Equal(arms, AutonomousTestWorker.RichEarnerArmsFirst(role, credits, aboard, maximum));

    [Theory]
    [InlineData(3_100_000, 4_041_904, true)]
    [InlineData(4_300_000, 4_041_904, false)]
    [InlineData(1_000_000, 2_273_701, false)]
    [InlineData(250_000, 950_000, true)]
    [InlineData(250_000, 800_000, false)]
    public void ATradingDonorPaysWhatOneAtThePromptWould(long asked, long held, bool pays) =>
        Assert.Equal(pays, AutonomousTestWorker.CanPay(asked, held));

    [Theory]
    [InlineData(1_850, 20)] // corp-f's 02 at 19,000
    [InlineData(900, 10)] // corp-e's 02 at 9,644
    [InlineData(-360, 5)] // forty steals and no bust
    public void TheRestAfterStealingFitsWhatItCost(long lost, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), CorpPlaystyle.StealRest(lost));

    [Theory]
    [InlineData("With no treasury and no citadel, World Trade must fund all growth; keep huntBudgetShare at 0.", true)]
    [InlineData("Keep huntBudgetShare at 0 until the home citadel exists and treasury grows above 6M.", true)]
    [InlineData("The next citadel level wants 2,000 Fuel Ore and 2,500 Equipment.", false)]
    [InlineData("Bank profits in the citadel before the day changes.", false)]
    public void ALessonFromBeforeTheCitadelIsOverOnceItStands(string lesson, bool old) =>
        Assert.Equal(old, CorpStrategist.SaysThereIsNoCitadel(lesson));

    [Fact]
    public void NoPirateIsMadeColonizer()
    {
        Assert.True(CorpPlaystyle.NamesColonizer(colonistsWanted: true, pirates: false));
        Assert.False(CorpPlaystyle.NamesColonizer(colonistsWanted: true, pirates: true));
        // One that still holds the role from before may be given another.
        Dictionary<string, string> roles = new() { ["m1"] = "ops", ["m2"] = "colonizer", ["m3"] = "earner" };
        Assert.Equal(["keep", "earner"], CorpDirectives.RoleOptions("m1", null, roles.Keys, roles, pirates: true)["m2"]);
        Assert.Equal(["keep"], CorpDirectives.RoleOptions("m1", null, roles.Keys, roles)["m2"]);
    }

    [Fact]
    public void NoTradePlanDocksAtAPortThatBustedTheTrader()
    {
        // Corp-f's 02, 2026-12-28 18:39: busted stealing at 29235, then again selling there.
        AutonomousPortTradeOpportunity plan = new(15121, TradeProduct.Equipment, false);
        Assert.True(CorpPlaystyle.TradesAtBustedPort(plan, 29235, port => port == 29235));
        Assert.True(CorpPlaystyle.TradesAtBustedPort(plan, 29235, port => port == 15121));
        Assert.True(CorpPlaystyle.TradesAtBustedPort(plan with { TradeSector = 7147 }, 29235, port => port == 7147));
        Assert.False(CorpPlaystyle.TradesAtBustedPort(plan with { TradeSector = 7147 }, 29235, port => port == 29235));
    }

    [Fact]
    public void TheScriptsKnowTheBustedPortsAndForgetTheClearedOnes()
    {
        Dictionary<int, string> marks = new() { [4] = "1", [5] = "1" };
        BustedPortMarks.Sync(10, sector => marks.GetValueOrDefault(sector, ""), (sector, mark) => marks[sector] = mark, new[] { 5, 9 });
        Assert.Equal([5, 9], marks.Where(pair => pair.Value == "1").Select(pair => pair.Key).Order());
    }

    [Theory]
    [InlineData("The next citadel level refuses 2,000 Fuel Ore and 2,500 Equipment; once trade income lifts the treasury, those gaps will auto-fill.", true)]
    [InlineData("With treasury at 0, earner mode is active; ensure the earner remains in trade until credits recover above ~30M.", true)]
    [InlineData("Earner mode stays on until the treasury climbs above 15M; until then, prioritize trade runs.", true)]
    [InlineData("RivalPosture remains defensive; do not escalate until the treasury reaches ~50M to fund losses.", false)]
    [InlineData("Members can steal Equipment from ports only after hitting -100 alignment.", false)]
    [InlineData("Fit a drive: 130,000 credits, then fuel.", false)]
    public void ALessonThatQuotesAPassingFigureIsNotKept(string lesson, bool quotes) =>
        Assert.Equal(quotes, CorpStrategist.QuotesFigures(lesson));

    [Theory]
    [InlineData(13, 3, 100, true)]
    [InlineData(0, 0, 100, true)]
    [InlineData(13, 87, 100, false)]
    [InlineData(0, 50, 100, false)]
    public void APortThatCannotFillTheFirstLoadIsLeft(int aboard, int bought, long holds, bool dry) =>
        Assert.Equal(dry, CorpPlaystyle.PortRanDry(aboard, bought, holds));

    [Theory]
    [InlineData("P", "Command [TL=00:00:00]:[9868] (?=Help)? :", true)]
    [InlineData("P", "Command [TL=00:00:00]:[4512] (?=Help)? :", false)]
    [InlineData("P", "Computer command [TL=00:00:00]:[9868] (?=Help)?", false)]
    [InlineData("J", "Command [TL=00:00:00]:[9868] (?=Help)? :", false)]
    public void NoRoutineDocksAtABustedPort(string keys, string prompt, bool refused) =>
        Assert.Equal(refused, BustedPortMarks.RefusesDocking(keys, prompt, new HashSet<int> { 9868 }));

    [Theory]
    [InlineData(945, 65_000, true)]
    [InlineData(26_000, 65_000, false)]
    [InlineData(1_500, 2_500, false)]
    [InlineData(100, 0, false)] // a trade ship
    [InlineData(null, 65_000, false)]
    public void ABareWarshipArmsBeforeItSteals(int? fighters, int maximum, bool bare) =>
        Assert.Equal(bare, CorpPlaystyle.HullIsBare(fighters, maximum));

    [Fact]
    public void TheTreasuryFactSpeaksOfADriveOnlyWhileTheShipWantsOne()
    {
        Assert.Equal("Corp treasury: 4,776,889, reserve kept 2,000,000.", CorpStrategist.TreasuryFact(4_776_889, 2_000_000, 80_000, wantsDrive: false));
        Assert.EndsWith("can fund a drive (draw it at home).", CorpStrategist.TreasuryFact(4_776_889, 2_000_000, 80_000, wantsDrive: true));
        Assert.EndsWith("cannot fund a drive yet.", CorpStrategist.TreasuryFact(2_000_000, 2_000_000, 80_000, wantsDrive: true));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]  // a mate colonizes: the CEO tends its own site
    [InlineData(true, false, false, false)] // a good corp's CEO, as before
    [InlineData(false, true, false, false)] // a pirate
    public void ACeoOfPiratesFerriesForTheNextCitadelItself(bool ceo, bool pirates, bool mateColonizes, bool ferries) =>
        Assert.Equal(ferries, CorpPlaystyle.CeoFerriesForNextCitadel(ceo, pirates, mateColonizes));

    [Fact]
    public void TheStrategistIsNotShownARuleThatFoundNothing()
    {
        string[] lines = [$"Rule RunPlanetSellOff: ran 1, passed 102; {RuleLedger.FoundNothing}, and looks again by itself.", "Rule BankSavings: ran 1, passed 97."];
        Assert.Equal([lines[1]], CorpStrategist.WorthAnAnswer(lines));
        Assert.True(CorpStrategist.SaysThereIsNoCitadel("Without a citadel and under 6M treasury, huntBudgetShare must stay 0."));
    }

    [Theory]
    [InlineData(false, 3_865, true, false, true)] // corp-e's 02, 2026-12-29: 183 holds
    [InlineData(false, 3_000, true, false, false)]
    [InlineData(true, 3_000, true, false, true)] // aboard already: a bust does not send it back
    [InlineData(true, 1_800, true, false, false)] // no more than its warship carries
    [InlineData(false, 9_000, true, true, false)] // corp-f is the comparison
    [InlineData(false, 9_000, false, false, false)]
    public void APirateWithTheExperienceFliesTheStealShip(bool flying, long experience, bool pirate, bool mixed, bool wants) =>
        Assert.Equal(wants, CorpPlaystyle.WantsStealShip(flying, experience, 21, pirate, mixed));

    [Theory]
    [InlineData(true, "4 Dragons Ltd Oberth Courier Ported=4 Kills=0", true)]
    [InlineData(false, "4 Dragons Ltd Oberth Courier", false)] // a good earner in one is still escorted
    [InlineData(true, "Ahsil Colonial HoloShip", false)]
    [InlineData(true, null, false)]
    public void APirateInTheStealShipNeedsNoEscort(bool pirates, string? hull, bool inIt) => Assert.Equal(inIt, CorpPlaystyle.InStealShip(pirates, hull));

    [Theory]
    [InlineData("defender", true, 3_000_000)]
    [InlineData("defender", false, 20_000_000)]
    public void APirateInTheStealShipBanksAsAnEarner(string role, bool inIt, long above) =>
        Assert.Equal(above, AutonomousTestWorker.TreasuryDepositLine(AutonomousTestWorker.DepositRole(role, inIt), spareReadyAtHome: false).Above);

    [Fact]
    public void AKillsSalvagedHoldsAreCounted() => Assert.Equal(20, LLMSurvivingProxyAgent.Core.CombatText.SalvagedHolds(
    [
        "You destroyed the ship and salvaged these cargo holds:", "   17 with equipment", "    1 with fuel ore", "    2 empty", "",
        "You receive 818 experience point(s).", "    5 with organics"
    ]));

    [Theory]
    [InlineData(162, 157, null, 2_300, 5)] // corp-f's 02 with a hold full of fuel, 2026-12-30
    [InlineData(100, 8, null, 3_142, 92)] // corp-e's 03 with fuel aboard, 2026-12-29
    [InlineData(100, null, null, 3_142, 100)]
    [InlineData(175, 20, 5, 2_121, 100)]
    [InlineData(100, null, null, 0, 0)]
    public void OtherCargoTakesHoldsFromASteal(int total, int? fuel, int? organics, long experience, int holds) =>
        Assert.Equal(holds, CorpPlaystyle.StealHolds(new GameSnapshot(null, null, null, null, DateTimeOffset.UtcNow) { HoldsTotal = total, FuelOre = fuel, Organics = organics, Experience = experience }, 21));

    [Theory]
    [InlineData(18_597, 100, true, true)] // corp-e's 03 after a bust
    [InlineData(5_364, 100, true, true)]
    [InlineData(2_979, 100, true, true)] // corp-e's 02 traded 46 minutes here instead
    [InlineData(1_100, 100, true, true)]
    [InlineData(900, 100, true, false)] // 41 holds: World Trade earns as much
    [InlineData(18_597, 100, false, false)] // the CEO has colonists to fetch
    [InlineData(18_597, 0, true, false)]
    public void AnEarnerStealsOnWhileItsExperienceCoversItsHolds(long experience, int hull, bool earns, bool on) =>
        Assert.Equal(on, CorpPlaystyle.StealsOn(experience / 21 - 1, hull, earns));
}
