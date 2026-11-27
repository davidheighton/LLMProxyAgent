using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpChatTests
{
    private static string Name(string member) => member switch
    {
        "learner-e109e0-02" => "VORTEXCLIMB",
        _ => member
    };

    [Fact]
    public void CorpPostsBecomeChatInTheMembersVoice()
    {
        Assert.Equal("VORTEXCLIMB, your ship is the Nebula StarShip: 120,890 experience qualifies for the Nebula StarShip (100,000 fighters, 200 holds).",
            CorpChat.Line("fleet", "learner-e109e0-02|Nebula StarShip|120,890 experience qualifies for the Nebula StarShip (100,000 fighters, 200 holds): defends home and destroys threats", Name)?.Replace(": defends home and destroys threats", string.Empty));
        Assert.Equal("VORTEXCLIMB, you're on defense: guard home and destroy threats.",
            CorpChat.Line("role", "learner-e109e0-02|defender", Name));
        // Observed threat post, 2026-11-27.
        Assert.Equal("Heads up: Klingon Pirate Bo'ket (Klingon K'Vort Bird of Prey, 75,000 fighters) in sector 26127. Keep clear unless you outgun it.",
            CorpChat.Line("threat", "26127|Klingon Pirate Bo'ket (Klingon K'Vort Bird of Prey, 75,000 fighters)", Name));
        Assert.Equal("Fought a Maquis Defiant Escort: 44,317 of its fighters down, its defense works out to 1.523:1.",
            CorpChat.Line("ship-odds", "Maquis Defiant Escort;1.523;44317", Name));
    }

    [Fact]
    public void TheEscortServiceTalksOnTheCorpChannel()
    {
        Assert.Equal("Need an escort: beacon down in sector 15792, bound for StarDock 23005. Holding position.",
            CorpChat.Line("escort-need", "learner-e109e0-05|15792|23005|StarDock|Vorathion|Meridian Colonial", Name));
        Assert.Equal("On my way to you, VORTEXCLIMB. Hold at your beacon.", CorpChat.Line("escort-ack", "learner-e109e0-02", Name));
        Assert.Equal("VORTEXCLIMB delivered to sector 20784. Releasing the tow.", CorpChat.Line("escort-done", "learner-e109e0-02|20784", Name));
    }

    [Fact]
    public void BookkeepingPostsStaySilent()
    {
        Assert.Null(CorpChat.Line("trader", "VORTEXCLIMB", Name));
        Assert.Null(CorpChat.Line("fleet-specs", "Nova StarShip;1326000;180;75000;6000;4;1;2.6;0", Name));
        Assert.Null(CorpChat.Line("need", "learner-e109e0-03|23005|1000000", Name));
        // A "keep your ship" order is not news.
        Assert.Null(CorpChat.Line("fleet", "learner-e109e0-02||operations center at home", Name));
    }

    [Fact]
    public void ChatIsPlainOneLineTextUnderTheLimit()
    {
        string cleaned = CorpChat.Clean("Home | defense³ " + new string('x', 300));
        Assert.True(cleaned.Length <= CorpChat.MaximumLength);
        Assert.DoesNotContain('|', cleaned);
        Assert.All(cleaned, character => Assert.InRange(character, ' ', '~'));

        // Queued lines go out together while they fit.
        (string message, int used) = CorpChat.Combine(["Taking a colonist run out for the home farms.", "Heads up: a pirate at 2105."]);
        Assert.Equal(("Taking a colonist run out for the home farms. / Heads up: a pirate at 2105.", 2), (message, used));
    }
}

public sealed class AgentPersonalityTests
{
    [Fact]
    public void APersonalityIsDrawnFromTheTraitsAndSurvivesItsProfile()
    {
        AgentPersonality drawn = AgentPersonality.Draw(new Random(7));
        Assert.Contains(drawn.Temperament, AgentPersonality.Temperaments);
        Assert.Contains(drawn.Speech, AgentPersonality.Speeches);
        Assert.Contains(drawn.Catchphrase, AgentPersonality.Catchphrases);
        Assert.Equal(drawn, AgentPersonality.Parse(drawn.Serialize()));
        Assert.Null(AgentPersonality.Parse("sleepy|formal|Hi."));
    }

    [Fact]
    public void TraitsChangeTheVoiceButNotTheNews()
    {
        const string line = "Heads up: Maquis Pirate Hovar Smith (Maquis Defiant Escort, 70,000 fighters) in sector 2105. Keep clear unless you outgun it.";
        string terse = new AgentPersonality("gruff", "terse", "Stay frosty.").Flavor(line);
        string salty = new AgentPersonality("brash", "salty", "Figs up!").Flavor(line);
        string formal = new AgentPersonality("calm", "formal", "Steady as she goes.").Flavor(line);

        Assert.StartsWith("Maquis Pirate Hovar Smith", terse); // terse drops the preamble and the advice
        Assert.DoesNotContain("Keep clear", terse);
        Assert.Contains("70,000 figs", salty);
        Assert.Contains("Advisory:", formal);
        // The facts survive every voice, and every voice stays a valid chat line.
        Assert.All(new[] { terse, salty, formal }, said =>
        {
            Assert.Contains("2105", said);
            Assert.True(said.Length <= CorpChat.MaximumLength);
        });
        // The same agent says the same news the same way.
        Assert.Equal(salty, new AgentPersonality("brash", "salty", "Figs up!").Flavor(line));
    }
}
