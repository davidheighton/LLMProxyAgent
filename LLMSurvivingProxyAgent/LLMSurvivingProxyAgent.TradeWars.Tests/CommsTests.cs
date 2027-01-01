using LLMSurvivingProxyAgent.Agent;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CommsTests
{
    [Theory]
    [InlineData("Check. No guts, no glory. Meridians? We hold the line.", true)]
    [InlineData("Halcyon's stars checked. Meridians? Just a memory.", true)]
    [InlineData("STELLARNAV, that Romulan cruiser flies like a brick. Who gets to paint it?", false)]
    [InlineData("Anyone else hear Quatton begging for his dreadnaught back?", false)]
    public void ALineMadeOfWornWordsIsNotSaidAgain(string line, bool worn)
    {
        // What corp-b's three said to each other, 2026-12-26 14:48-15:42.
        string[] said =
        [
            "Sverdlov's heat? Halcyon's stars checked. Now on track.", "Heat on. Stars cold. Meridians checking?",
            "Heat coming. Stars cold. Meridians check.", "Meridians check the box. Halcyon stays frosty.",
            "Vex, frosty's the new standard. Heat's coming.", "Figs up! Meridians? We checked them.",
            "Halcyon's stars checked. Meridians? Just a memory.", "Meridians? Halcyon's stars checked. No guts, no glory.",
            "Lokis down! Meridians? We check now. No guts, no glory.", "Heat's on. Meridians? We check. No guts, no glory.",
            "STELLARNAV, frosty's the standard. Heat? I'll stay frosty.", "Oh, no guts, no glory, Vex."
        ];
        Assert.Equal(worn, FedBanter.IsWorn(line, FedBanter.WornWords(said, ["STELLARNAV", "Vexalax", "OryorSoleth"])));
    }

    [Fact]
    public void OneJokeInManyWordsWearsOut()
    {
        // Both corps, 2026-12-27 02:29-02:55.
        string[] said =
        [
            "Your bridge's cold enough to freeze the stars.", "Stay frosty, Stellar.", "Must've been a lot of ice in there.",
            "You froze Vavtak? That's a chilly one."
        ];
        IReadOnlySet<string> worn = FedBanter.WornWords(said, []);
        Assert.Contains("cold", worn);
        Assert.True(FedBanter.HasWorn("Now it's your turn to chill.", worn));
        Assert.False(FedBanter.HasWorn("Who taught you to dock, Vorix?", worn));
    }

    [Fact]
    public void EachNewConversationGetsASubjectNotUsedLately()
    {
        var used = new Queue<string>();
        string[] subjects = Enumerable.Range(0, 40).Select(_ => FedBanter.NextSubject(used, new Random(7))).ToArray();
        Assert.All(Enumerable.Range(0, 32), start => Assert.Equal(8, subjects.Skip(start).Take(8).Distinct().Count()));
        // The safety filter would refuse an answer about a place or a plan, so no subject may ask for one.
        Assert.DoesNotContain(subjects, subject => subject.Contains("sector", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WornLinesAndNotesAreNoLongerRemembered()
    {
        var memory = new CommsMemory();
        string[] said = ["The heat is on, Varken.", "Heat it up.", "Feel the heat yet?", "Heat again tonight.", "Who left the galley open?"];
        memory.Add(said.Select((text, index) => Line(index + 1, 5 - index * 0.1, CommsChannels.Corp, "XenonVark", text)));
        memory.Add(new CommsNote("XenonVark", "Brings the heat.", Now.AddHours(-3)));

        CommsAcquaintance mate = memory.People("01", "VarkenShiver", Mates, CommsChannels.Corp, Now.AddHours(-2), Now).Single(person => person.Name == "XenonVark");
        Assert.EndsWith("Who left the galley open?", Assert.Single(mate.Earlier));
        Assert.Null(mate.YourNote);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Mates = ["XenonVark", "VorixEonVark"];

    [Fact]
    public void ReadsTheMembersOwnSettingsFromTheGame()
    {
        string[] menu =
        [
            "(4) Sub-space radio channel  - 3577", "(5) Federation comm-link     - On ", "(6) Receive private hails    - Yes",
            "(7) Silence ALL messages     - No ", "(8) Change Password"
        ];
        CommsSettings settings = CommsAwareness.Observe(new CommsSettings(), menu);
        Assert.Equal(new CommsSettings(false, true, true, 3577), settings);

        // Whoever pressed the key, and although no menu followed: the way five ships were left silenced without knowing.
        settings = CommsAwareness.Observe(settings, ["Settings command (?=Help) [Q] ", "Silencing all messages."]);
        Assert.True(settings.Silenced);
        Assert.Contains("you hear nobody", settings.Describe());
        Assert.False(CommsAwareness.Observe(settings, ["Displaying all messages."]).Silenced);
        // Another player cannot fake it by saying it.
        Assert.True(CommsAwareness.Observe(settings, ["F Nyrael Displaying all messages."]).Silenced);
    }

    [Fact]
    public void OpensEverySilenceThatHasNoReason()
    {
        (bool Silence, string)? Decide(bool? silenced, bool flood = false, bool quiet = false, int? minutesLeft = null) =>
            CommsAwareness.Decide(new CommsSettings(silenced), flood, quiet, minutesLeft is { } left ? Now.AddMinutes(left) : null, Now);

        Assert.False(Decide(true)!.Value.Silence);
        Assert.False(Decide(null)!.Value.Silence);
        Assert.False(Decide(true, minutesLeft: -1)!.Value.Silence);
        Assert.Null(Decide(true, minutesLeft: 5));
        Assert.Null(Decide(false));
        Assert.True(Decide(false, flood: true)!.Value.Silence);
        Assert.True(Decide(false, quiet: true)!.Value.Silence);
        // The capture pilot between jobs hears the fighters out, also one that went silent while it was flying.
        Assert.Null(CommsAwareness.Decide(new CommsSettings(false), flood: true, wantsQuiet: false, null, Now, listens: true));
        Assert.False(CommsAwareness.Decide(new CommsSettings(true), flood: true, wantsQuiet: false, Now.AddMinutes(15), Now, listens: true)!.Value.Silence);
        Assert.True(CommsAwareness.Decide(new CommsSettings(false), flood: false, wantsQuiet: true, null, Now, listens: true)!.Value.Silence);
        Assert.True(AutonomousTestWorker.ListensForTheCorp(AutonomousTestWorker.RoleCapturer, false, false, false));
        Assert.False(AutonomousTestWorker.ListensForTheCorp(AutonomousTestWorker.RoleCapturer, travelling: true, false, false));
        Assert.False(AutonomousTestWorker.ListensForTheCorp(AutonomousTestWorker.RoleOps, false, false, false));
        Assert.True(CommsAwareness.IsStale(Now.AddMinutes(-61), Now));
        Assert.False(CommsAwareness.IsStale(Now.AddMinutes(-30), Now));
    }

    private static CommsLine Line(long id, double hoursAgo, string channel, string speaker, string text, string heardBy = "01") =>
        new(id, Now.AddHours(-hoursAgo), channel, speaker, text, heardBy);

    [Fact]
    public void AJokeThatRanForHoursStaysOutOfTheNotesOnceTheTalkMovedOn()
    {
        string[] topics = ["asteroid", "whiskey", "gambling", "tractor", "mutiny", "comet", "tavern", "smuggler", "nebula", "poker"];
        CommsLine Line(int id, string text) => new(id, Now.AddMinutes(id - 200), "fed", "Nyrael", text, "01");
        var memory = new CommsMemory();
        memory.Add(Enumerable.Range(1, 30).Select(id => Line(id, $"That fridge beats a {topics[id % 10]} number {(char)('a' + id % 26)}{id}")));
        memory.Add(Enumerable.Range(31, 45).Select(id => Line(id, $"Seen a {topics[id % 10]}{(char)('a' + id % 26)} lately {id}?")));
        memory.Add(new CommsNote("Nyrael", "Nyrael's fridge jokes are a running gag.", Now));
        Assert.Null(Assert.Single(memory.People("01", "Vorix", [], "fed", Now.AddMinutes(-10), Now)).YourNote);
        memory.Add(new CommsNote("Nyrael", "Owes me a drink after the race.", Now));
        Assert.NotNull(Assert.Single(memory.People("01", "Vorix", [], "fed", Now.AddMinutes(-10), Now)).YourNote);
    }

    [Fact]
    public void ASayingThatKeepsComingBackIsOldThoughItsWordsAreFew()
    {
        string[] lines = ["I named a gang 'The Bold Ones'!", "The Bold Ones? Only I am bold enough.", "Your 'Bold Ones' got too bold, Tanion.",
            "What is your take on the Bold Ones?", "Tanion flies well.", "Hey, Tanion flies again.", "Tanion flies low.", "Look, Tanion flies!"];
        IReadOnlySet<string> sayings = FedBanter.OldSayings(lines, ["TanionDraion"]);
        Assert.True(FedBanter.HasSaying("Another phrase: 'The Bold Ones' get caught.", sayings));
        Assert.False(FedBanter.HasSaying("Be bold, only once.", sayings));
        Assert.False(FedBanter.HasSaying("Tanion flies home.", sayings)); // names may come back
        Assert.False(FedBanter.HasSaying(lines[0], FedBanter.OldSayings(lines.Take(3), [])));
    }

    private static CommsMemory Memory()
    {
        var memory = new CommsMemory();
        memory.Add(
        [
            Line(1, 72, CommsChannels.Federation, "Nyrael", "Rematch when you learn to aim."),
            Line(2, 71, CommsChannels.Federation, "VarkenShiver", "Any day, Nyrael. Bring a bigger ship."),
            Line(3, 50, CommsChannels.Corp, "XenonVark", "My farm girl grew up fast."),
            Line(4, 1, CommsChannels.Federation, "Nyrael", "Still scared, Varken?"),
            Line(5, 0.5, CommsChannels.Hail, "Zed", "Psst, want to trade?", "02")
        ]);
        return memory;
    }

    [Fact]
    public void RemembersPeopleAndWhatWasSaidBefore()
    {
        CommsMemory memory = Memory();
        memory.Add(new CommsNote("Nyrael", "Wants a rematch.", Now.AddDays(-2)));

        var people = memory.People("01", "VarkenShiver", Mates, CommsChannels.Federation, Now.AddHours(-2), Now);

        CommsAcquaintance rival = people[0];
        Assert.Equal(("Nyrael", "not in your corp", "3 days ago", 2, "Wants a rematch."),
            (rival.Name, rival.Relation, rival.FirstSpoke, rival.LinesRemembered, rival.YourNote));
        Assert.Equal(["3 days ago, Nyrael: Rematch when you learn to aim.", "3 days ago, you: Any day, Nyrael. Bring a bigger ship."], rival.Earlier);
        Assert.DoesNotContain(people, person => person.Name is "Zed" or "VarkenShiver");
        // Corp radio talk is not put before a model that speaks in public, and is there when it speaks to the corp.
        Assert.Empty(people.Single(person => person.Name == "XenonVark").Earlier);
        Assert.Single(memory.People("01", "VarkenShiver", Mates, CommsChannels.Corp, Now.AddHours(-2), Now)
            .Single(person => person.Name == "XenonVark").Earlier);
    }

    /// <summary>What went round between the six members until 2026-12-26 10:26.</summary>
    [Fact]
    public void ALoopAndInstructionsReadAloudAreNotShownToTheModelAgain()
    {
        var memory = new CommsMemory();
        memory.Add([
            Line(1, 0.5, CommsChannels.Federation, "STELLA", "Hail the Meridians! Vexalax, OryorSoleth, we've got the skills! [keep a light tone and add a joke about"),
            Line(2, 0.4, CommsChannels.Federation, "XenonVark", "Hail the Meridians! We've got the skills to keep things on track!"),
            Line(3, 0.3, CommsChannels.Federation, "Nyrael", "Who scratched my hull at the last port?"),
            Line(4, 0.2, CommsChannels.Federation, "VorixEonVark", "Hail the Meridians! We've got the skills, let's keep things light and on track!")
        ]);

        Assert.Equal(["Who scratched my hull at the last port?", "Hail the Meridians! We've got the skills, let's keep things light and on track!"],
            memory.Recent("01", "VarkenShiver", Mates, Now.AddHours(-2), 14).Select(line => line.Text));
        Assert.DoesNotContain(memory.People("01", "VarkenShiver", Mates, CommsChannels.Federation, Now, Now).SelectMany(person => person.Earlier),
            line => line.Contains('['));
    }

    [Theory]
    [InlineData("Hail the Meridians! We've got the skills, but let's keep things light and on track!", true)]
    [InlineData("Light and on the edge of a smile, Vorix! Who taught you to dock?", false)]
    [InlineData("Nice one, Vorix.", false)]
    public void ALineThatSaysTheSameAgainIsAnEcho(string line, bool expected)
    {
        Assert.Equal(expected, FedBanter.Echoes(line, ["Hail the Meridians! We've got the skills to keep things on track!", "Nice shot, Vorix."]));
    }

    [Theory]
    [InlineData("Vexalax, your precision jokes are colder than my last meal. Who docks first?", true)]
    [InlineData("OryorSoleth, your bridge is quiet. Time to see who\u2019s actually burning tonight?", true)]
    [InlineData("Vexala, your last meal was colder than Rylos. Fly safe tonight.", false)]
    [InlineData("Nice one.", false)]
    public void ALineBuiltOnSomebodyElsesPhraseIsNotSaid(string line, bool expected)
    {
        Assert.Equal(expected, FedBanter.BorrowsPhrase(line,
            ["By the Federation! Vexala, your bridge jokes are colder than my last meal. Time to see who's actually burning tonight?"]));
    }

    [Fact]
    public void ARivalOnItsTradeRouteIsReportedOncePerMinute()
    {
        Assert.False(AutonomousTestWorker.RivalSightingDue(Now, Now.AddSeconds(20)));
        Assert.True(AutonomousTestWorker.RivalSightingDue(Now, Now.AddMinutes(1)));
    }

    [Fact]
    public void ColonistsShownBeforeTheDropAreNotAboardAnyMore()
    {
        var info = new PlanetCargoCounts(4, 2, 51, Now); // corp-b 01's Info before it landed, 2026-12-26 10:12:22
        Assert.Null(AutonomousTestWorker.ColonistsSeenSince(info, Now.AddSeconds(9)));
        Assert.Equal(51, AutonomousTestWorker.ColonistsSeenSince(info, Now.AddMinutes(-5)));
        Assert.Null(AutonomousTestWorker.ColonistsSeenSince(info with { ObservedAt = null }, Now));
    }

    [Fact]
    public void AHailIsOnlyRememberedByWhoeverHeardIt()
    {
        CommsMemory memory = Memory();
        Assert.DoesNotContain(memory.Recent("01", "VarkenShiver", Mates, Now.AddHours(-2), 14), line => line.Sender == "Zed");
        Assert.Contains(memory.Recent("02", "XenonVark", ["VarkenShiver"], Now.AddHours(-2), 14), line => line.Sender == "Zed");
    }

    [Fact]
    public void ANoteThatStandsForEveryoneTellsOfNoOne()
    {
        var memory = new CommsMemory();
        memory.Add([Line(1, 3, "fed", "XenonV", "Watch your six."), Line(2, 3, "fed", "MirisB", "Good trading today."), Line(3, 3, "fed", "Tanion", "Docked at last.")]);
        IReadOnlyList<CommsAcquaintance> People() => memory.People("01", "OryonQuoeth", [], "fed", Now.AddMinutes(-10), Now);
        string? NoteOn(string name) => People().Single(person => person.Name == name).YourNote;

        memory.Add(new CommsNote("XenonV", "XenonV's Saber was the key to survival.", Now));
        Assert.NotNull(NoteOn("XenonV"));
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "MirisB", "MirisB's Saber was the key to survival."), People(), Now));
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "MirisB", "XenonV flies a big ship."), People(), Now)); // tells of someone else
        Assert.NotNull(memory.NoteFrom(new FedBanterAnswer(null, "MirisB", "MirisB raced XenonV and won."), People(), Now));

        memory.Add(new CommsNote("MirisB", "MirisB's Saber was the key to survival.", Now)); // kept before the check was there
        Assert.Null(NoteOn("XenonV"));
        Assert.Null(NoteOn("MirisB"));
        memory.Add(new CommsNote("Tanion", "Owes me a drink after the race.", Now));
        Assert.NotNull(NoteOn("Tanion"));
    }

    [Fact]
    public void KeepsANoteOnlyAboutSomeoneItWasShown()
    {
        CommsMemory memory = Memory();
        var people = memory.People("01", "VarkenShiver", Mates, CommsChannels.Federation, Now.AddHours(-2), Now);

        CommsNote note = Assert.IsType<CommsNote>(memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "Likes\nto brag."), people, Now));
        Assert.Equal(("Nyrael", "Likes to brag."), (note.About, note.Note));
        memory.Add(note);
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "Likes to brag."), people, Now));
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "Nobody", "Made up."), people, Now));
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "earlier today"), people, Now)); // copied from firstSpoke
        Assert.Null(memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "Nyrael: I gave you 250,000 credits."), people, Now)); // a line, not a note
        Assert.NotNull(memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "Nyrael: a humorist with a knack for puns."), people, Now));
        Assert.Null(memory.NoteFrom(new FedBanterAnswer("Hi."), people, Now));
        Assert.Equal(CommsMemory.MaximumNote, memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", "Brags " + new string('x', 500)), people, Now)!.Note.Length);
    }

    [Theory]
    [InlineData("Nice work on the home farms, Xenon.", "Nice work on the home farms, Xenon.")]
    [InlineData("Meet me in sector 4643.", null)]
    [InlineData("I'm just a bot.", null)]
    public void CorpRadioMayTalkAboutHomeButNotInNumbers(string said, string? expected) =>
        Assert.Equal(expected, FedBanter.SafeForCorp(said));

    [Fact]
    public async Task TheCorpRemembersOneLineOnceAcrossRestarts()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "agents.db"), Pooling = false
            }.ToString();
            var store = new SqliteAgentTeamStore(connection);
            await store.InitializeAsync();
            CommsLine said = new(0, Now, CommsChannels.Federation, "XenonVark", "Fly smart, rivals.", "02");

            Assert.True(await store.RecordCommsLineAsync("corp-a", said));
            // Heard seconds later by another member, under the game's short name.
            Assert.False(await store.RecordCommsLineAsync("corp-a", said with { At = Now.AddSeconds(4), Speaker = "XenonV", HeardBy = "01" }));
            Assert.True(await store.RecordCommsLineAsync("corp-a", said with { At = Now.AddMinutes(30) }));
            Assert.True(await store.RecordCommsLineAsync("corp-a", said with { At = Now.AddSeconds(5), Speaker = "Nyrael" }));
            Assert.True(await store.RecordCommsLineAsync("corp-b", said));
            await store.SaveCommsNoteAsync("corp-a", "01", new CommsNote("Nyrael", "Old.", Now));
            await store.SaveCommsNoteAsync("corp-a", "01", new CommsNote("nyrael", "New.", Now.AddHours(1)));

            var reopened = new SqliteAgentTeamStore(connection);
            await reopened.InitializeAsync();
            IReadOnlyList<CommsLine> lines = await reopened.GetCommsLinesAsync("corp-a", 0, 100);
            Assert.Equal(3, lines.Count);
            Assert.Equal(said with { Id = lines[0].Id }, lines[0]);
            Assert.Equal(lines[2], Assert.Single(await reopened.GetCommsLinesAsync("corp-a", 0, 1)));
            Assert.Empty(await reopened.GetCommsLinesAsync("corp-a", lines[2].Id, 100));
            Assert.Equal("New.", Assert.Single(await reopened.GetCommsNotesAsync("corp-a", "01")).Note);
            Assert.Empty(await reopened.GetCommsNotesAsync("corp-a", "02"));
        }
        finally
        {
            TestDirectoryCleanup.Delete(directory);
        }
    }

    /// <summary>The prompt must name the fields that are really sent, and the answer fields that are really read.</summary>
    [Fact]
    public void ThePromptMatchesTheFactsSentWithIt()
    {
        string context = System.Text.Json.JsonSerializer.Serialize(
            new FedBanterContext("Varken", "calm", null, null, null, [], [], [], "now", CommsChannels.Corp, "messages are on",
                [new CommsAcquaintance("Nyrael", "not in your corp", null, 0, [], "note")], true, ["just now: you beat the alien Serad in a fight"]),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        foreach (string field in new[] { "channel", "people", "yourNote", "yourMessageSettings", "mayAskForQuiet", "news" })
        {
            Assert.Contains($"\"{field}\":", context);
            Assert.Contains(field, OllamaFedBanterProvider.SystemPrompt);
        }
        foreach (string channel in new[] { CommsChannels.Federation, CommsChannels.Corp, CommsChannels.Hail })
        {
            Assert.Contains($"\"{channel}\"", OllamaFedBanterProvider.SystemPrompt);
        }
    }

    [Fact]
    public void AStockPhraseIsShownOnceWhateverTheChannelAndAOneWordNoteIsNotShown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var memory = new CommsMemory();
        memory.Add(
        [
            new CommsLine(1, now.AddHours(-9), CommsChannels.Corp, "XenonVark", "Keep it light! Meridians have the skills to keep things on track!", "x"),
            new CommsLine(2, now.AddHours(-8), CommsChannels.Federation, "XenonVark", "Keep things light! Meridians have the skills to keep things on track!", "x"),
            new CommsLine(3, now.AddHours(-1), CommsChannels.Federation, "XenonVark", "Halcyon's stars? Checkin' the wrong box. Our team's still afloat!", "x"),
            new CommsLine(4, now.AddMinutes(-30), CommsChannels.Corp, "XenonVark", "Halcyon's stars? Checkin' the wrong box. Defiant's still afloat!", "x")
        ]);
        memory.Add(new CommsNote("XenonVark", "Vexala", now));

        Assert.Equal(["Halcyon's stars? Checkin' the wrong box. Defiant's still afloat!"],
            memory.Recent("a", "VarkenShiver", ["XenonVark"], now.AddHours(-2), 14).Select(line => line.Text));
        CommsAcquaintance xenon = Assert.Single(memory.People("a", "VarkenShiver", ["XenonVark"], CommsChannels.Corp, now.AddHours(-2), now));
        Assert.Single(xenon.Earlier);
        Assert.Null(xenon.YourNote);
        Assert.Null(memory.NoteFrom(new FedBanterAnswer("hi", "XenonVark", "Vexala"), [xenon], now));
    }

    [Theory]
    [InlineData(40, "within the hour")]
    [InlineData(82, "an hour or two ago")] // corp-b, 2026-12-26 16:57: Lokis, beaten at 15:35, was news "within the hour"
    [InlineData(300, "earlier today")]
    public void AnAgeInWordsIsTrue(int minutes, string words) => Assert.Equal(words, CommsMemory.Ago(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void OnlyRecentCorpNewsIsTalkedAbout()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(["within the hour: OryorSoleth beat the alien Serad in a fight"], AutonomousTestWorker.FreshNews(
            [(now.AddHours(-7), "old"), (now.AddMinutes(-40), "OryorSoleth beat the alien Serad in a fight")], now));
    }
}
