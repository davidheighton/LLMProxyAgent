using MTC;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>A radio line typed into the ship's computer destroyed corp-b 03's Galaxy (2026-12-25 13:07).</summary>
public sealed class GameKeySafetyTests
{
    [Theory]
    [InlineData("Computer command [TL=00:00:00]:[9950] (?=Help)? ", "Bold words, tiny convoy.\r")]       // a chat line that chooses B and answers Y
    [InlineData("Computer command [TL=00:00:00]:[9950] (?=Help)? T", "by")]
    [InlineData("\u2588\u2588 ARE YOU SURE CAPTAIN? (Y/N) [N]", "Y")]
    [InlineData("ARE YOU SURE CAPTAIN? (Y/N) [N]", "yes\r")]
    [InlineData("Command [TL=00:00:00]:[9950] (?=Help)? : ", "cby")]
    public void KeysThatCouldDestroyTheShipAreRefused(string prompt, string keys) =>
        Assert.NotNull(GameKeySafety.SelfDestructRefusal(prompt, keys));

    [Theory]
    [InlineData("ARE YOU SURE CAPTAIN? (Y/N) [N]", "N")]
    [InlineData("Computer command [TL=00:00:00]:[9950] (?=Help)? ", "Q")]
    [InlineData("Computer command [TL=00:00:00]:[9950] (?=Help)? ", "F123\r")]
    [InlineData("Computer command [TL=00:00:00]:[9950] (?=Help)? ", "B")]                                  // a list choice typed ahead; its "Y" would be refused
    [InlineData("Command [TL=00:00:00]:[9950] (?=Help)? : ", "cv0\ryyq")]                           // clears the avoided sectors
    [InlineData("Command [TL=00:00:00]:[9950] (?=Help)? : ", "`Bold words, tiny convoy.\r")]
    [InlineData("Do you want to engage the TransWarp drive?", "Y")]
    [InlineData(null, "Y")]
    public void OrdinaryKeysStillPass(string? prompt, string keys) => Assert.Null(GameKeySafety.SelfDestructRefusal(prompt, keys));

    [Fact]
    public void TheRadioWaitsForScriptsAndSendsItsLineInOneWrite()
    {
        Assert.Contains("2-worldtrade", GameKeySafety.RadioRefusal(["2-worldtrade"]));
        Assert.Null(GameKeySafety.RadioRefusal([]));
        Assert.Equal("`Hello out there", GameKeySafety.RadioKeys('`', "Hello out there"));
    }
}
