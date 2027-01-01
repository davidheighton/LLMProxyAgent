using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FledAlienTests
{
    [Theory]
    [InlineData("Ferengi Merchant Prince Monoik (Ferengi Marauder, 58,151 fighters)", 17, true)]
    [InlineData("Ferengi Merchant Prince Monoik (Ferengi Marauder, 58,151 fighters)", 61, false)]
    [InlineData("Ferengi Robber Sereb (Ferengi Marauder, 21,584 fighters)", 17, false)]
    public void AnAlienFledFromIsNotHuntedForAnHour(string sighting, int minutesAgo, bool expected)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var fled = new Dictionary<string, DateTimeOffset> { ["Monoik"] = now.AddMinutes(-minutesAgo) };
        Assert.Equal(expected, AutonomousTestWorker.FledLately(sighting, fled, now));
    }
}
