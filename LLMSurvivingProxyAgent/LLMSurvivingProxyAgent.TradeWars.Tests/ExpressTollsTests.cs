using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ExpressTollsTests
{
    private const string Toll = "Option? (A,D,I,R,P,S,?):?";
    private const string Pay = "Do you want to pay it?";
    private const string Stop = "Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ?";

    // Corp-d 03 on its way home from Terra, 2026-12-27 18:18:30.
    private static List<string> AtTheToll() =>
    [
        "Sector  : 8458 in uncharted space.", "Sector  : 21 in uncharted space.",
        "Fighters: 1 (belong to Corp#1, Meridian Collective) [Toll]", "Your fighters: 60,000 vs. theirs: 1"
    ];

    [Fact]
    public void ASmallTollIsPaidAndTheFlightGoesOn()
    {
        var tolls = new ExpressTolls();
        List<string> lines = AtTheToll();
        Assert.False(tolls.GivesUp(Toll));
        Assert.Equal("P", tolls.Answer(Toll, lines));
        Assert.Null(tolls.Answer(Toll, lines)); // printed again by a fighter report
        lines.Add("These fighters will let you pass for a toll of 5 credits.");
        Assert.Equal("Y", tolls.Answer(Pay, lines));
        Assert.Null(tolls.Answer(Pay, lines));
        lines.Add("Sector  : 21 in uncharted space.");
        Assert.Equal("N", tolls.Answer(Stop, lines));
        Assert.Null(tolls.Answer(Stop, lines));
        lines.Add("Sector  : 26690 in uncharted space.");
        Assert.Equal("N", tolls.Answer(Stop, lines)); // the next sector asks anew
        Assert.False(tolls.GivesUp(Toll));
        Assert.Equal("P", tolls.Answer(Toll, lines)); // a second toll on the way
        Assert.Equal(1, tolls.Paid);
    }

    [Fact]
    public void AHalfPrintedStopQuestionGetsNoKey()
    {
        // Printed in two pieces, 30 ms apart (2026-12-27 20:23:34.648 and .678).
        Assert.False(KeyTiming.AsksToStopHere("Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N]"));
        Assert.True(KeyTiming.AsksToStopHere("Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ? "));
        Assert.False(KeyTiming.AsksToStopHere("Stop in this sector (Y,N,E,I,R,S,D,P,?) (?=Help) [N] ? Y"));
    }

    [Fact]
    public void AHighTollAndGuardsWithoutOneAreLeftToTheFighterRoutine()
    {
        var tolls = new ExpressTolls();
        Assert.True(tolls.GivesUp("Option? (A,D,I,R,S,?):?"));
        Assert.Equal("P", tolls.Answer(Toll, AtTheToll()));
        Assert.Equal("N", tolls.Answer(Pay, ["These fighters will let you pass for a toll of 25,000 credits."]));
        Assert.True(tolls.GivesUp(Toll));
        Assert.Equal(0, tolls.Paid);
    }

    [Fact]
    public void AnUnknownPriceIsNotPaid()
    {
        var tolls = new ExpressTolls();
        Assert.Equal("P", tolls.Answer(Toll, []));
        Assert.Equal("N", tolls.Answer(Pay, []));
    }
}
