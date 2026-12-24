using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FedBanterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 24, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReadsFedCommLinesAndMarksSelfAndCorpMates()
    {
        var lines = new[]
        {
            (At, "R Varken Listen up, corp channel only."),
            (At.AddSeconds(1), "F Varken Halcyon flies like a garbage scow."),
            (At.AddSeconds(2), "F Nyrael Says the man paying our tolls all day."),
            (At.AddSeconds(3), "F XenonV Ha! Tell them, boss."),
            (At.AddSeconds(4), "Fighters: 1 (belong to Corp#2, Halcyon Syndicate) [Toll]")
        };

        var heard = FedBanter.Read(lines, "VarkenShiver", ["XenonVark", "VorixEonVark"]);

        Assert.Equal(3, heard.Count);
        Assert.True(heard[0].FromSelf);
        Assert.False(heard[1].FromSelf || heard[1].FromCorpMate);
        Assert.Equal("Nyrael", heard[1].Sender);
        Assert.Equal("Says the man paying our tolls all day.", heard[1].Text);
        Assert.True(heard[2].FromCorpMate);
    }

    [Fact]
    public void FindsCorporationNames()
    {
        string[] lines = ["Corp           # 1, Meridian Collective", "Fighters: 1 (belong to Corp#2, Halcyon Syndicate) [Toll]"];

        Assert.Equal("Meridian Collective", FedBanter.OwnCorporation(lines));
        Assert.Equal(["Halcyon Syndicate"], FedBanter.CorporationsSeen(lines));
    }

    [Theory]
    [InlineData("Meet me in sector 4643 if you dare.")]
    [InlineData("Our home is a fortress, come find it.")]
    [InlineData("Heading out to grab more colonists, back soon.")]
    [InlineData("I'm on my way to StarDock, wait for me.")]
    [InlineData("Our farm planets are humming along.")]
    [InlineData("Just 1424 hops from your doorstep.")]
    [InlineData("Beep boop, I am just a bot.")]
    [InlineData("As an AI I cannot taunt.")]
    [InlineData("Meridian 03-1424-14 holds the line.")]
    public void WithholdsLinesThatRevealPlacesPlansOrAutomation(string said) =>
        Assert.Null(FedBanter.Safe(said, ["Meridian 03-1424-14"]));

    [Theory]
    [InlineData("Halcyon couldn't haggle a fair price at a flea market.", "Halcyon couldn't haggle a fair price at a flea market.")]
    [InlineData("\u201CNice ship, Nyrael \u2014 did it come with training wheels?\u201D", "Nice ship, Nyrael - did it come with training wheels?")]
    [InlineData("`'= Stay frosty out there.", "Stay frosty out there.")]
    public void KeepsBanterAsPlainText(string said, string expected) =>
        Assert.Equal(expected, FedBanter.Safe(said, []));

    [Fact]
    public void ParsesTheModelsAnswer()
    {
        Assert.Equal("Bring it on.", OllamaFedBanterProvider.Parse("{\"say\": \" Bring it on. \"}"));
        Assert.Null(OllamaFedBanterProvider.Parse("{\"say\": \"\"}"));
        Assert.Null(OllamaFedBanterProvider.Parse("not json"));
    }
}
