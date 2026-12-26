using LLMSurvivingProxyAgent.Agent;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CommsTests
{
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
        Assert.True(CommsAwareness.IsStale(Now.AddMinutes(-61), Now));
        Assert.False(CommsAwareness.IsStale(Now.AddMinutes(-30), Now));
    }

    private static CommsLine Line(long id, double hoursAgo, string channel, string speaker, string text, string heardBy = "01") =>
        new(id, Now.AddHours(-hoursAgo), channel, speaker, text, heardBy);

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

    [Fact]
    public void AHailIsOnlyRememberedByWhoeverHeardIt()
    {
        CommsMemory memory = Memory();
        Assert.DoesNotContain(memory.Recent("01", "VarkenShiver", Mates, Now.AddHours(-2), 14), line => line.Sender == "Zed");
        Assert.Contains(memory.Recent("02", "XenonVark", ["VarkenShiver"], Now.AddHours(-2), 14), line => line.Sender == "Zed");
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
        Assert.Null(memory.NoteFrom(new FedBanterAnswer("Hi."), people, Now));
        Assert.Equal(CommsMemory.MaximumNote, memory.NoteFrom(new FedBanterAnswer(null, "Nyrael", new string('x', 500)), people, Now)!.Note.Length);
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
                [new CommsAcquaintance("Nyrael", "not in your corp", null, 0, [], "note")], true),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        foreach (string field in new[] { "channel", "people", "yourNote", "yourMessageSettings", "mayAskForQuiet" })
        {
            Assert.Contains($"\"{field}\":", context);
            Assert.Contains(field, OllamaFedBanterProvider.SystemPrompt);
        }
        foreach (string channel in new[] { CommsChannels.Federation, CommsChannels.Corp, CommsChannels.Hail })
        {
            Assert.Contains($"\"{channel}\"", OllamaFedBanterProvider.SystemPrompt);
        }
    }
}
