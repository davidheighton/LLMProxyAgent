using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FedBanterTests
{
    [Fact]
    public void StageDirectionsAreNotSpoken()
    {
        const string said = "Hail the Meridian Collective! Vexalax, the Sverdlov Defiant... [keep a light tone and add a joke or something],";
        Assert.Null(FedBanter.Safe(said, []));
        Assert.Null(FedBanter.SafeForCorp(said));
        Assert.NotNull(FedBanter.SafeForCorp("Good flying today, Varken. Drinks are on me."));
    }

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

    [Theory]
    [InlineData("I've been thinking about a planet of my own, something that reflects the goals we share. Let's call it 'Elysium Prime'\u2014a",
        "I've been thinking about a planet of my own, something that reflects the goals we share.")]
    [InlineData("I've been thinking about the alien race you trust least, and why,", "I've been thinking about the alien race you trust least, and why.")]
    [InlineData("Good hunting, mates", "Good hunting, mates")]
    public void ALineTheModelLeftHangingIsTidied(string said, string expected) =>
        Assert.Equal(expected, FedBanter.SafeForCorp(said));

    [Fact]
    public void ALongLineEndsWhereAThoughtEnds()
    {
        string whole = "Good flying out there, crew. We keep the lanes busy and the drinks cold.";
        Assert.Equal(whole, FedBanter.SafeForCorp(whole + " " + string.Join(' ', Enumerable.Repeat("and then", 20))));
        string clause = "Surviving out here is like a long haul through the dark, " + string.Join(' ', Enumerable.Repeat("ever", 30));
        Assert.Equal("Surviving out here is like a long haul through the dark.", FedBanter.SafeForCorp(clause));
        string run = FedBanter.SafeForCorp(string.Join(' ', Enumerable.Repeat("ever", 50)))!;
        Assert.EndsWith("ever...", run);
        Assert.True(run.Length <= FedBanter.MaximumLength);
    }

    [Fact]
    public void AnOldJokeIsNeitherAnsweredNorShownWhenSomethingNewIsStarted()
    {
        // Both corps, 2026-12-27.
        string[] said =
        [
            "OryonQ, your fridge jokes are so cold, I think the whole galaxy's got a fever!",
            "XenonKdx, your fridge jokes are the quietest kind of humor in the syndicate too!",
            "Tanion, you're the quiet one with the fridge jokes-now I'm the galaxy's quietest comm-link!",
            "Your fridge jokes? I've got a better one-Halcyon N-'no sound' is a quiet crew's name, not a comm-link glitch!",
            "MirisB's fridge jokes are sassy too-now I'm calling my next planet 'The Bold One'!"
        ];
        IReadOnlySet<string> worn = FedBanter.WornWords(said, ["OryonQuoeth", "XenonKdx", "TanionDraion", "MirisBrenix"]);
        var last = new FedCommLine(DateTimeOffset.UnixEpoch, "MirisB", said[4], false, false);

        Assert.True(FedBanter.CarriesOldJoke(said[4], worn));
        Assert.False(FedBanter.CarriesOldJoke("Anyone know a port that sells decent holds?", worn));
        Assert.False(FedBanter.CarriesOldJoke("My fridge broke, who sells parts?", worn)); // one worn word is still a question to answer
        Assert.Equal([last], FedBanter.WithoutWorn([last], [], worn));
        Assert.Empty(FedBanter.WithoutWorn([last], [], worn, keepLast: false));
        Assert.True(FedBanter.HasWorn("OryonQuoeth: Loves fridge jokes and has a great sense of humor", worn)); // a note with it is not shown either
    }

    [Theory]
    [InlineData("Meridian 01-0947-2", "Meridian 01-0947-1", 22240)] // a farm out trading: the treasury stayed
    [InlineData("Meridian 01-0947-1", "meridian 01-0947-1", 1644)] // the home planet itself: the corp goes where it is
    [InlineData("Meridian 01-0947-2", null, 22240)]
    public void HomeGoesOnlyWithThePlanetThatHoldsTheTreasury(string away, string? treasury, int home) =>
        Assert.Equal(home, AutonomousTestWorker.HomeWhilePlanetIsAway(22240, away, 1644, treasury));

    [Theory]
    [InlineData(PlanetProduct.FuelOre, "meridian", "Buy", true)]
    [InlineData(PlanetProduct.FuelOre, "Meridian", "Deliver", true)]
    [InlineData(PlanetProduct.FuelOre, "Meridian", "None", false)]
    [InlineData(PlanetProduct.FuelOre, "Farm 1", "Buy", false)]
    [InlineData(PlanetProduct.Organics, "Meridian", "Buy", false)]
    public void AFerryLeavesTheFuelThatIsBeingHauled(PlanetProduct product, string source, string stage, bool keeps) =>
        Assert.Equal(keeps, AutonomousTestWorker.KeepsFuelBeingHauled(product, source, "Meridian", stage));

    [Fact]
    public void TheLineBeingAnsweredIsAlwaysShown()
    {
        // Corp-b, 2026-12-27 00:44: asked to answer Vexalax on the corp radio, with only their later public line in sight.
        DateTimeOffset at = new(2026, 12, 27, 0, 39, 2, TimeSpan.Zero);
        var corp = new FedCommLine(at, "Vexalax", "Frosty enough? Liok's scarred but the cold's in my veins.", false, true) { Channel = CommsChannels.Corp };
        var fed = new FedCommLine(at.AddSeconds(88), "Vexalax", "I had the worst food at a port.", false, true);
        var worn = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cold" };

        Assert.Equal([fed], FedBanter.WithoutWorn([corp, fed], ["Vexalax"], worn));
        Assert.Contains(corp, FedBanter.WithoutWorn([corp, fed], ["Vexalax"], worn, replyTo: corp));
    }

    [Theory]
    [InlineData("qwen3:4b", null, false)] // 40 to 140 seconds of thinking for one line of chat, 2026-12-27
    [InlineData("qwen3:4b", true, true)]
    [InlineData("llama3.1", null, null)]
    public void AChatLineIsWrittenWithoutThinkingUnlessAskedFor(string model, bool? configured, bool? thinks) =>
        Assert.Equal(thinks, OllamaFedBanterProvider.Thinks(new ModelConfiguration("Ollama", model, new Uri("http://127.0.0.1:1")) { Think = configured }));

    [Theory]
    [InlineData("I'm MirisBrenix, part of the Meridian Collective. I'm gruff, terse, and I say 'Credits are king.' Let's get to know each other better.",
        "Let's get to know each other better.")]
    [InlineData("I'm MirisBrenix, gruff and terse-spoken, part of Meridian Collective. Let's talk about the worst food we've had at a port.",
        "Let's talk about the worst food we've had at a port.")]
    [InlineData("Hey there! I'm MirisBrenix.", "Hey there!")]
    [InlineData("I'm MirisBrenix, part of the Meridian Collective.", null)]
    [InlineData("That alien was gruff. I'm out of coffee.", "That alien was gruff. I'm out of coffee.")]
    [InlineData("I'm with XENONEX on this one.", "I'm with XENONEX on this one.")]
    public void NobodyReadsOutTheirOwnCharacterSheet(string line, string? said) =>
        Assert.Equal(said, FedBanter.WithoutIntroduction(line, "MirisBrenix", "gruff, terse-spoken"));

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
