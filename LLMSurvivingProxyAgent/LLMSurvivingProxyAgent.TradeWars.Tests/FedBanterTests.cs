using LLMSurvivingProxyAgent.Core;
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

        Assert.Equal([CommsChannels.Corp, CommsChannels.Federation, CommsChannels.Federation, CommsChannels.Federation],
            heard.Select(line => line.Channel));
        Assert.True(heard[1].FromSelf);
        Assert.False(heard[2].FromSelf || heard[2].FromCorpMate);
        Assert.Equal("Nyrael", heard[2].Sender);
        Assert.Equal("Says the man paying our tolls all day.", heard[2].Text);
        Assert.True(heard[3].FromCorpMate);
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
    [InlineData("I'll visit Terra tomorrow.")]
    [InlineData("We're leaving soon, don't wait up.")]
    [InlineData("Our citadel has a million fighters.")]
    [InlineData("Try me, I have fifty thousand reasons to win.")]
    [InlineData("We fly seven warships and you fly a bucket.")]
    [InlineData("I am artificial intelligence.")]
    [InlineData("I'm only a computer program, but I still win.")]
    public void WithholdsLinesThatRevealPlacesPlansOrAutomation(string said) =>
        Assert.Null(FedBanter.Safe(said, ["Meridian 03-1424-14"]));

    [Theory]
    [InlineData("Halcyon couldn't haggle a fair price at a flea market.", "Halcyon couldn't haggle a fair price at a flea market.")]
    [InlineData("\u201CNice ship, Nyrael \u2014 did it come with training wheels?\u201D", "Nice ship, Nyrael - did it come with training wheels?")]
    [InlineData("`'= Stay frosty out there.", "Stay frosty out there.")]
    [InlineData("I've seen scrap heaps with better pilots than you.", "I've seen scrap heaps with better pilots than you.")]
    [InlineData("We never lose, you just run out of excuses.", "We never lose, you just run out of excuses.")]
    public void KeepsBanterAsPlainText(string said, string expected) =>
        Assert.Equal(expected, FedBanter.Safe(said, []));

    [Fact]
    public void ParsesTheModelsAnswer()
    {
        Assert.Equal(new FedBanterAnswer("Bring it on."), OllamaFedBanterProvider.Parse("{\"say\": \" Bring it on. \"}"));
        Assert.Equal(new FedBanterAnswer(null), OllamaFedBanterProvider.Parse("{\"say\": \"\"}"));
        Assert.Equal(new FedBanterAnswer(null, "Nyrael", "Owes me a rematch.", true),
            OllamaFedBanterProvider.Parse("{\"say\":\"\",\"about\":\"Nyrael\",\"remember\":\"Owes me a rematch.\",\"quiet\":true}"));
        Assert.Null(OllamaFedBanterProvider.Parse("not json"));
    }
}
