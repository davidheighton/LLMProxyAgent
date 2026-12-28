using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class KeyTimingTests
{
    [Theory]
    [InlineData("How many holds of Fuel Ore do you want to take ([175] empty holds) ? 17", 175, 17)] // 99 units on the planet, corp-c 23:20:22
    [InlineData("How many holds of Fuel Ore do you want to take ([175] empty holds) ? 175", 175, 175)]
    [InlineData("How many holds of Fuel Ore do you want to take ([175] empty holds) ?", 175, 175)]
    [InlineData("You load the Fuel Ore aboard your ship.", 60, 60)]
    public void TheEchoTellsTheAmountTaken(string line, int typed, int accepted) => Assert.Equal(accepted, KeyTiming.AcceptedAmount([line], typed));

    private static readonly DateTimeOffset Sent = new(2026, 12, 26, 13, 40, 31, TimeSpan.Zero);

    [Fact]
    public void ADisplayIsAnsweredByAWaitingCommandPromptNotByItsOwnEcho()
    {
        const string waiting = "Command [TL=00:00:00]:[1820] (?=Help)? : ";
        Assert.False(KeyTiming.CommandAnswered([(Sent.AddMilliseconds(-5), waiting)], Sent));
        Assert.False(KeyTiming.CommandAnswered([(Sent.AddMilliseconds(60), waiting + "D")], Sent));
        Assert.True(KeyTiming.CommandAnswered([(Sent.AddMilliseconds(60), waiting + "D"), (Sent.AddMilliseconds(75), waiting)], Sent));
    }

    [Fact]
    public void AQuestionSeenTwiceIsAnsweredOnce()
    {
        Assert.True(KeyTiming.MayAnswer(Sent, null));
        Assert.False(KeyTiming.MayAnswer(Sent.AddMilliseconds(6), Sent));
        Assert.True(KeyTiming.MayAnswer(Sent.AddSeconds(5), Sent)); // still asked: the first yes was lost
    }

    [Fact]
    public void APromptSeenBeforeItsChoicesArrivedIsNotTheWholeQuestion()
    {
        // Corp-a 02 at the Hardware Emporium, 2026-12-26 14:11:07.841 and .902.
        Assert.True(KeyTiming.WasCutShort("Which would you like? ", ["Which would you like? (1/2/U/Quit) "]));
        Assert.False(KeyTiming.WasCutShort("Which would you like? ", ["Which would you like? "]));
        Assert.False(KeyTiming.WasCutShort("Which would you like? ", ["<StarDock> Where to? (?=Help) "]));
        Assert.False(KeyTiming.WasCutShort(" ", ["Command [TL=00:00:00]:[1] (?=Help)? : "]));
    }

    [Fact]
    public void ADisplayLineCaughtHalfPrintedIsNotAPrompt()
    {
        // Corp-a 02 selling a freighter, 2026-12-27 01:38:17.
        Assert.True(KeyTiming.BecameALine("Trade-in  Value        :", ["Trade-in  Value        :     66,469"]));
        Assert.True(KeyTiming.BecameALine("           (Breen Scout) ", ["Warps to Sector(s) :  4 - 5", "           (Breen Scout)"]));
        Assert.False(KeyTiming.BecameALine("Still interested ? ", ["Trade-in  Value        :     66,469"])); // a real question, still open
        Assert.False(KeyTiming.BecameALine("  ", ["anything"]));
    }

    [Fact]
    public void AnUpgradeStepThatSentNothingIsTriedAgainAtOnce()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), LLMSurvivingProxyAgent.Runtime.AutonomousTestWorker.UpgradeRetryAfter(
            new InvalidOperationException("Transporting to another ship requires a verified Command prompt.")));
        Assert.Equal(TimeSpan.FromMinutes(15), LLMSurvivingProxyAgent.Runtime.AutonomousTestWorker.UpgradeRetryAfter(
            new InvalidDataException("Emporium item W purchase stopped at an unrecognized prompt")));
    }
}
