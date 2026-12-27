using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class StalledPromptsTests
{
    [Theory]
    [InlineData("Which would you like? (1/2/U/Quit) ", "Q", false)]
    [InlineData("Which would you like? (H/D/Quit) ", "Q", false)]
    [InlineData("Choose which ship to beam to (Q=Quit) ", "Q", false)]
    [InlineData("Do you wish to (L)eave or (T)ake Colonists? [T] (Q to leave) ", "Q", false)]
    [InlineData("Select (H)olo Scan or (D)ensity Scan or (Q)uit? [D] ", "Q", false)]
    [InlineData("Land on which planet <Q to abort> ? ", "Q", true)]
    [InlineData("Land on which planet <Q to abort> ? QQQQ", "Q", true)]
    [InlineData("Are you sure you want to surrender? ", "N", false)]
    [InlineData("Do you wish to clear some avoids? (Y/N) [N] ", "N", false)]
    [InlineData("Are you sure you want to jettison all cargo? (Y/N) ", "N", false)] // corp-a 03, 2026-12-26 17:32
    [InlineData("How many credits do you want to deposit? (0) ", "0", true)]
    [InlineData("Should this be a (C)orporate planet or (P)ersonal planet? ", "C", false)]
    public void AQuestionLeftOpenIsLeftWithoutAgreeingToAnything(string prompt, string key, bool enter) =>
        Assert.Equal((key, enter), StalledPrompts.WayOut(prompt));

    [Fact]
    public void AnOpenFighterQuestionKeepsTheCountTheSectorShowed()
    {
        string[] home =
        [
            "Sector  : 5024 in uncharted space.", "Fighters: 1 (belong to your Corp) [Toll]",
            "Sector  : 25959 in uncharted space.", "Fighters: 75,001 (belong to your Corp) [Defensive]",
            "You have 75,001 fighters available."
        ];
        Assert.Equal(75_001, StalledPrompts.FightersToLeave(home, 75_001));
        Assert.Equal(60_000, StalledPrompts.FightersToLeave(home, 60_000)); // never more than there are
        Assert.Equal(0, StalledPrompts.FightersToLeave([.. home, "Sector  : 6423 in The Federation."], 500)); // none stood there
        Assert.Equal(1, StalledPrompts.FightersToLeave([], 500));
    }

    [Theory]
    [InlineData("Command [TL=00:00:00]:[6423] (?=Help)? : ")]
    [InlineData("Please enter your name (ENTER for none): ")]
    [InlineData("Which would you like? ")]
    [InlineData("Are you sure you want to jettison all cargo? (Y/N) Yes")] // answered already
    [InlineData("Do you want to pay it? (Y/N) [Y] ")]
    public void NothingIsSentWhereNoHarmlessAnswerIsKnown(string prompt) => Assert.Null(StalledPrompts.WayOut(prompt));
}
