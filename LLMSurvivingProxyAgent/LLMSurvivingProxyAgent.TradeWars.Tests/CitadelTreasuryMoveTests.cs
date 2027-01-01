using System.Reflection;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class WornChatTests
{
    private static readonly string[] Heard =
    [
        "Teamwork keeps us on track. Halcyon's stars are checked.",
        "Halcyon's stars are checked? Our team remains afloat. Teamwork, OryorSoleth.",
        "Halcyon's stars? Checkin' the wrong box. Defiant's still afloat!",
        "Halcyon's stars? Check the box. Teamwork keeps us afloat, OryorSoleth.",
        "Vexala, teamwork keeps the Meridians afloat. Now, who's truly on track?",
        "Xenon, you beat that pirate? Me and crew ain't stuck."
    ];

    [Fact]
    public void LinesMadeOfTheSameFewWordsAreWornAndNewOnesAreNot()
    {
        IReadOnlySet<string> worn = FedBanter.WornWords(Heard, ["OryorSoleth", "XenonVark"]);

        Assert.True(FedBanter.IsWorn("Halcyon's stars? Teamwork keeps us afloat.", worn));
        Assert.False(FedBanter.IsWorn("Xenon, you beat that pirate? Me and crew ain't stuck.", worn));
        Assert.False(FedBanter.IsWorn("OryorSoleth, how did the hunt go?", worn)); // a name is no worn word
        Assert.Empty(FedBanter.WornWords(Heard.TakeLast(3), []));
    }

    [Fact]
    public void WornLinesAreNotShownAgainButTheLastOneHeardIs()
    {
        FedCommLine[] heard = Heard.Take(5).Select((text, index) =>
            new FedCommLine(DateTimeOffset.UnixEpoch.AddMinutes(index), "XenonVark", text, false, false, CommsChannels.Federation)).ToArray();
        FedCommLine own = new(DateTimeOffset.UnixEpoch.AddMinutes(9), "OryorSoleth", "Who wants to race to the tavern?", true, false, CommsChannels.Federation);

        IReadOnlyList<FedCommLine> shown = FedBanter.WithoutWorn([.. heard, own], ["OryorSoleth", "XenonVark"]);

        Assert.Contains(heard[4], shown);
        Assert.Contains(own, shown);
        Assert.True(shown.Count < heard.Length);
    }

    [Fact]
    public void TheStrategistIsToldThatANewCorpHasNoTreasury()
    {
        Assert.Contains("not a treasury", CorpStrategist.TreasuryNow(null, solo: false)); // corp-d, 2026-12-27 08:52
        Assert.Contains("1,056,000,000", CorpStrategist.TreasuryNow(1_056_000_000, solo: false));
        Assert.DoesNotContain("citadel", CorpStrategist.TreasuryNow(null, solo: true));
        Assert.EndsWith("Earner mode is off; it is only for a treasury under 6,000,000.",
            CorpStrategist.TreasuryNow(30_988_998, solo: false, earnerMode: false)); // corp-c, 17:16
        Assert.DoesNotContain("arner mode", CorpStrategist.TreasuryNow(null, solo: false, earnerMode: true));
    }

    [Theory]
    [InlineData("capture", null, null, true)] // corp-d, 2026-12-27 08:52
    [InlineData("capture", null, 59_000_000L, true)]
    [InlineData("capture", null, 60_000_000L, false)]
    [InlineData("capture", "learner-03", 2_000_000L, false)]
    [InlineData("economy", null, null, false)]
    public void CaptureIsNoPriorityWithoutAPilotOrTheMoneyForOne(string priority, string? pilot, long? treasury, bool idle) =>
        Assert.Equal(idle, CorpStrategist.CapturePriorityIsIdle(priority, pilot, treasury));

    [Theory]
    [InlineData(null, false, "no capture pilot")]
    [InlineData("learner-03", false, "earner mode is off")]
    [InlineData("learner-03", true, "is in earner mode")]
    public void TheStrategistIsToldWhatTheCapturePilotDoes(string? pilot, bool earnerMode, string said) =>
        Assert.Contains(said, CorpStrategist.CapturePilotNow(pilot, earnerMode));
}

public sealed class CitadelTreasuryMoveTests
{
    private const string Meridian = "Meridian 03-1424-14";

    /// <summary>Two citadel planets: answers the few calls a treasury move makes and refuses all others.</summary>
    public class TwoCitadels : DispatchProxy
    {
        public Dictionary<string, long> Balances { get; } = new() { [Meridian] = 170_115_088, ["Farm 1"] = 43_091_166 };
        public long Ship { get; set; } = 1_789_955;
        public int GuardLeft { get; set; } = 10_000;
        public string? RefuseDepositOn { get; set; }
        public bool SaysNothing { get; set; }
        public string? LandedOn { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "LandOnPlanetAsync":
                    Assert.Null(LandedOn);
                    LandedOn = (string)args![1]!;
                    return Task.FromResult(new PlanetReport(1, 25959, LandedOn, 'M', "Earth type", []));
                case "LeavePlanetAsync":
                    Assert.NotNull(LandedOn);
                    LandedOn = null;
                    return Task.CompletedTask;
                case "LeavePlanetFightersAsync":
                    return Task.FromResult(GuardLeft);
                case "WithdrawCitadelTreasuryAsync":
                    return Transfer(-(long)args![1]!);
                case "DepositCitadelTreasuryAsync":
                    return LandedOn == RefuseDepositOn
                        ? Task.FromException<IReadOnlyList<string>>(new TimeoutException("no answer"))
                        : Transfer((long)args![1]!);
                default:
                    throw new NotSupportedException(method.Name);
            }
        }

        private Task<IReadOnlyList<string>> Transfer(long toTreasury)
        {
            Balances[LandedOn!] += toTreasury;
            Ship -= toTreasury;
            return Task.FromResult<IReadOnlyList<string>>(SaysNothing
                ? []
                : [$"You have {Ship:N0} credits, and the Treasury has {Balances[LandedOn!]:N0}",
                    "Vexalax paid the toll of 5 credits to your fighters in sector 25703"]);
        }
    }

    private static (IAutonomousPlanetOperations Planets, TwoCitadels State) Home()
    {
        IAutonomousPlanetOperations planets = DispatchProxy.Create<IAutonomousPlanetOperations, TwoCitadels>();
        return (planets, (TwoCitadels)(object)planets);
    }

    private static Task<(long Moved, long Aboard, string Note)> MoveAsync(IAutonomousPlanetOperations planets) =>
        CitadelTreasury.MoveAsync(planets, "learner-01", Meridian, "Farm 1", 170_115_088, 10_000, 0, CancellationToken.None);

    [Theory]
    [InlineData(10_000, true)]
    [InlineData(-1, false)]
    public async Task CreditsAreBankedOnlyOnceThePlanetHasItsGuard(int guardLeft, bool banks)
    {
        (IAutonomousPlanetOperations planets, TwoCitadels state) = Home();
        state.GuardLeft = guardLeft;
        long before = state.Balances["Farm 1"];

        (bool banked, long? balance, string note) = await CitadelTreasury.BankAsync(planets, "learner-01", "Farm 1", 1_000_000, 10_000, 19_957, CancellationToken.None);

        Assert.Equal(banks, banked);
        Assert.Equal(banks ? before + 1_000_000 : null, balance);
        Assert.Equal(balance, CitadelTreasury.LastBalance([note])); // what the mates read in the post
        Assert.StartsWith(banks ? "Banked " : "Not banked", note);
        Assert.Equal(before + (banks ? 1_000_000 : 0), state.Balances["Farm 1"]);
        Assert.Null(state.LandedOn);
    }

    [Theory]
    [InlineData(64_957, 19_957)] // corp-d's CEO: enough for the 10,000 the planet needs
    [InlineData(24_686, 12_343)] // corp-f's battleship, which can never hold 45,000
    [InlineData(16_381, 0)]      // its earner
    [InlineData(null, 0)]
    public void AShipGuardsTheTreasuryWithWhatItCanSpare(int? aboard, int spare) =>
        Assert.Equal(spare, AutonomousTestWorker.GuardToSpare(aboard));

    [Fact]
    public void AnEarnerLeavesAnUnguardedTreasuryAloneForAWhile()
    {
        DateTimeOffset now = new(2026, 12, 27, 14, 40, 0, TimeSpan.Zero);
        Assert.True(AutonomousTestWorker.TreasuryAwaitsGuard(8_510_614, now.AddMinutes(30), now));
        Assert.False(AutonomousTestWorker.TreasuryAwaitsGuard(8_510_614, now, now));
        Assert.False(AutonomousTestWorker.TreasuryAwaitsGuard(25_000_000, now.AddMinutes(30), now));
    }

    [Fact]
    public async Task TheMoneyOfASecondCitadelGoesToTheTreasuryAndTheShipKeepsItsOwn()
    {
        (IAutonomousPlanetOperations planets, TwoCitadels state) = Home();

        (long moved, long aboard, string note) = await MoveAsync(planets);

        Assert.True(moved == 170_115_088 && aboard == 0, note);
        Assert.Equal(0, state.Balances[Meridian]);
        Assert.Equal(213_206_254, state.Balances["Farm 1"]);
        Assert.Equal(1_789_955, state.Ship);
        Assert.Null(state.LandedOn);
        // The post every member reads its corp's reserve from.
        Assert.EndsWith("the Treasury has 213,206,254.", note); // a post ending in a number is read as cut off
        Assert.Equal(213_206_254, AutonomousTestWorker.CorpTreasuryReading([note], "Farm 1"));
    }

    [Fact]
    public void TheCorpHearsTheBalanceAWithdrawalLeft()
    {
        long left = CitadelTreasury.LastBalance(
            ["You have 2,430,704 credits, and the Treasury has 88,510,310", "You have 8,200,000 credits, and the Treasury has 82,741,014"])!.Value;
        string post = AutonomousTestWorker.TreasuryAfterDraw("Farm 1", left);
        Assert.Equal(82_741_014, AutonomousTestWorker.CorpTreasuryReading([AutonomousTestWorker.WithoutCutOffNumber(post)], "Farm 1"));
        // A deposit's post ends with its newest balance; only a post at the 400-character limit may end in half a number.
        string deposit = "Deposited: the Treasury has 1,000 | the Treasury has 5,000";
        Assert.Equal(5_000, AutonomousTestWorker.CorpTreasuryReading([AutonomousTestWorker.WithoutCutOffNumber(deposit)], "Farm 1"));
        string cut = "the Treasury has 1,000 | " + new string('x', 400) + " the Treasury has 82,7";
        Assert.Equal(1_000, AutonomousTestWorker.CorpTreasuryReading([AutonomousTestWorker.WithoutCutOffNumber(cut)], "Farm 1"));
    }

    [Fact]
    public async Task NoMoneyLeavesItsCitadelForAPoorlyGuardedOne()
    {
        (IAutonomousPlanetOperations planets, TwoCitadels state) = Home();
        state.GuardLeft = -1;

        Assert.Equal((0, 0), ((await MoveAsync(planets)) is var result ? (result.Moved, result.Aboard) : default));
        Assert.Equal(170_115_088, state.Balances[Meridian]);
        Assert.Null(state.LandedOn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoneyStillInTheShipIsReportedSoThatItIsBankedNext(bool depositRefused)
    {
        (IAutonomousPlanetOperations planets, TwoCitadels state) = Home();
        state.RefuseDepositOn = depositRefused ? "Farm 1" : null;
        state.SaysNothing = !depositRefused;

        (long moved, long aboard, _) = await MoveAsync(planets);

        Assert.Equal((0, 170_115_088), (moved, aboard));
        Assert.Equal(1_789_955 + 170_115_088, state.Ship);
        Assert.Null(state.LandedOn);
    }

    [Fact]
    public void ACitadelShowsItsBalanceOnEntry()
    {
        Assert.Equal(170_115_088, CitadelTreasury.EntryBalance(
            ["<Enter Citadel>", "There are no other Traders in the Citadel.", "Citadel treasury contains 170,115,088 credits."]));
        Assert.Null(CitadelTreasury.EntryBalance(["This planet does not have a Citadel on it."]));
    }
}
