using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class StealPortsDescriptionTests
{
    [Fact]
    public async Task CountsTheBuyingPortsAndTheBlockedOnes()
    {
        IReadOnlyList<AutonomousNearbyPort> ports =
        [
            new(100, 2, 1, null, null, null), new(200, 3, 2, null, null, null),
            new(300, 1, 2, null, null, null), // sells Equipment: not one to steal at
            new(5, 2, 1, null, null, null)    // FedSpace
        ];

        string text = await CorpPlaystyle.DescribeStealPortsAsync((_, _) => Task.FromResult(ports), 100, 12, port => port == 200);

        Assert.Equal("2 buying ports known, 1 of them busted or set aside", text);
    }
}
