using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>Developer feedback (2026-12-06): the brains' notes and rule overrides are kept for the developers.</summary>
public sealed class DeveloperFeedbackTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "dev-feedback-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void NotesAreAppendedAndReadBackInOrder()
    {
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, "learner-e109e0-02", "pilot",
            "brain-note", "I need the drive state to escape.", "chose None"), folder);
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, "learner-e109e0-02", "rules",
            "rule-override", "The pilot wanted a warp; the trade plan refused it.", null), folder);

        IReadOnlyList<DeveloperFeedbackEntry> notes = DeveloperFeedbackLog.Read(folder);

        Assert.Equal(2, notes.Count);
        Assert.Equal("brain-note", notes[0].Kind);
        Assert.Equal("rule-override", notes[1].Kind);
        Assert.Equal("I need the drive state to escape.", notes[0].Text);
    }

    [Fact]
    public void BlankNotesAreNotWritten()
    {
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, "a", "pilot", "brain-note", "   ", null), folder);

        Assert.Empty(DeveloperFeedbackLog.Read(folder));
    }

    [Fact]
    public void LongNotesAreCutSoTheFileStaysReadable()
    {
        string longText = new('x', 2_000);
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, "a", "pilot", "brain-note", longText, null), folder);

        DeveloperFeedbackEntry note = Assert.Single(DeveloperFeedbackLog.Read(folder));
        Assert.Equal(600, note.Text.Length);
    }

    [Fact]
    public void StrategistNoteIsParsedFromItsAnswer()
    {
        const string answer = """
            {"assessment":"Quiet hour.","priority":"outfit","huntBudgetShare":0.03,"colonizing":true,
             "treasuryReserve":2000000,"lessons":[],"corpMessage":null,"roleRecommendations":[],
             "developerFeedback":"The treasury cannot fund the drive, and I cannot see the balance."}
            """;

        CorpStrategyDirectives directives = OllamaCorpStrategyProvider.Parse(answer);

        Assert.Equal("The treasury cannot fund the drive, and I cannot see the balance.", directives.DeveloperFeedback);
    }

    [Fact]
    public void StrategistAnswerWithoutANoteHasNoFeedback()
    {
        const string answer = """
            {"assessment":"Fine.","priority":"economy","huntBudgetShare":0.03,"colonizing":true,
             "treasuryReserve":2000000,"lessons":[],"corpMessage":null,"roleRecommendations":[]}
            """;

        CorpStrategyDirectives directives = OllamaCorpStrategyProvider.Parse(answer);

        Assert.Null(directives.DeveloperFeedback);
    }
}
