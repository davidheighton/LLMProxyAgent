using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class BustClearingTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(28, 12, 29, 6, true)]  // busted at noon: still standing just before the reset
    [InlineData(28, 12, 29, 7, false)] // and gone at it
    [InlineData(29, 6, 29, 6, true)]   // busted an hour before the reset
    [InlineData(29, 8, 30, 6, true)]   // busted after it: stands until the next one
    [InlineData(29, 8, 30, 7, false)]
    public void ABustClearsAtTheDailyReset(int bustDay, int bustHour, int nowDay, int nowHour, bool stands) =>
        Assert.Equal(stands, CorpPlaystyle.BustStands(At(bustDay, bustHour).AddDays(1), At(nowDay, nowHour, bustDay == nowDay ? 30 : 0)));
}
