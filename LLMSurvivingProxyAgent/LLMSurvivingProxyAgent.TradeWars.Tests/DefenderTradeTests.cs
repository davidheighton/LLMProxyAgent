using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class DefenderTradeTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static AgentTeamMessage Post(string from, string kind, string body, int minutes) =>
        new(1, "corp", from, null, kind, body, Started.AddMinutes(minutes));

    [Theory]
    [InlineData("strike", "m5|10|11|Tan|Scout|500|m3|100", 1, "a strike call")]
    [InlineData("strike", "m5|10|11|Tan|Scout|500|m4|100", 1, null)]
    [InlineData("distress", "stuck", 1, "a corp mate's distress call")]
    [InlineData("distress", "stuck", -1, null)]
    [InlineData("prize", "5654|Kro'dirak|Klingon Vor'Cha Attack Cruiser", 1, "an emptied alien ship held for us")]
    [InlineData("status", "trading", 1, null)]
    public void OnlyAFreshCallForTheDefenderStopsItsTrading(string kind, string body, int minutes, string? expected) =>
        Assert.Equal(expected, AutonomousTestWorker.DefenderCall([Post("m5", kind, body, minutes)], "m3", Started));
}
