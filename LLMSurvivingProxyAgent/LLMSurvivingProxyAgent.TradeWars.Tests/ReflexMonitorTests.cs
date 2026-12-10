using LLMSurvivingProxyAgent.Core;
using Xunit;
using Monitor = LLMSurvivingProxyAgent.Core.ReflexMonitor;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>The reflex monitor (2026-12-06): reflex outcomes are scored, never acted on.</summary>
public sealed class ReflexMonitorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RecordSurvivesTheBusRoundTrip()
    {
        var record = new ReflexRecord(Now, "learner-e109e0-03", ReflexKind.PursuitStep, 2105, true, "Breen Interdictor");

        ReflexRecord? decoded = Monitor.Decode("learner-e109e0-03", Now, Monitor.Encode(record));

        Assert.NotNull(decoded);
        Assert.Equal(ReflexKind.PursuitStep, decoded!.Kind);
        Assert.Equal(2105, decoded.Sector);
        Assert.True(decoded.Succeeded);
        Assert.Equal("Breen Interdictor", decoded.Threat);
    }

    [Fact]
    public void AThreatWithABarInItDoesNotBreakTheRecord()
    {
        var record = new ReflexRecord(Now, "a", ReflexKind.NoEscape, 9, false, "Ferengi|Marauder");

        ReflexRecord? decoded = Monitor.Decode("a", Now, Monitor.Encode(record));

        Assert.NotNull(decoded);
        Assert.Equal(ReflexKind.NoEscape, decoded!.Kind);
        Assert.False(decoded.Succeeded);
    }

    [Fact]
    public void AnUnknownKindIsNotAReflex()
    {
        Assert.Null(Monitor.Decode("a", Now, "Dance|9|1|none"));
    }

    [Fact]
    public void SummaryCountsWhatHappenedInTheLastHour()
    {
        ReflexRecord[] records =
        [
            new(Now.AddMinutes(-5), "a", ReflexKind.TransWarpEscape, 1, true, "x"),
            new(Now.AddMinutes(-10), "b", ReflexKind.WarpEscape, 2, true, "x"),
            new(Now.AddMinutes(-20), "c", ReflexKind.NoEscape, 3, false, "x")
        ];

        ReflexSummary summary = Monitor.Summarize(records, Now);

        Assert.Equal(3, summary.Total);
        Assert.Equal(2, summary.Succeeded);
        Assert.Empty(summary.Patterns);
    }

    [Fact]
    public void OldRecordsFallOutOfTheWindow()
    {
        ReflexRecord[] records =
        [
            new(Now.AddHours(-2), "a", ReflexKind.NoEscape, 3, false, "x")
        ];

        ReflexSummary summary = Monitor.Summarize(records, Now);

        Assert.Equal(0, summary.Total);
        Assert.Contains("none", summary.Lines[0]);
    }

    [Fact]
    public void RepeatedFailuresFromOneSectorBecomeAPattern()
    {
        ReflexRecord[] records =
        [
            new(Now.AddMinutes(-1), "a", ReflexKind.NoEscape, 2105, false, "Breen Interdictor"),
            new(Now.AddMinutes(-2), "b", ReflexKind.EscapeRefused, 2105, false, "Breen Interdictor"),
            new(Now.AddMinutes(-3), "c", ReflexKind.NoEscape, 2105, false, "Breen Interdictor"),
            new(Now.AddMinutes(-4), "a", ReflexKind.NoEscape, 77, false, "x")
        ];

        ReflexSummary summary = Monitor.Summarize(records, Now);

        string pattern = Assert.Single(summary.Patterns);
        Assert.Contains("sector 2105", pattern);
        Assert.Contains("Breen Interdictor", pattern);
    }
}
