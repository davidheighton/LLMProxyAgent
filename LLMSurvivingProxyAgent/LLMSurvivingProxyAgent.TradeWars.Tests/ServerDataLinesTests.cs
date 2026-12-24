using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ServerDataLinesTests
{
    [Theory]
    [InlineData("Traders : Captain VORTEXCLIMB [1]")] // 17 holo scans, 2026-11-30
    [InlineData("Breen   :")]
    [InlineData("Active Combat Control system detected:")] // planet trade landings, 2026-12-24
    [InlineData("Deployed Fighters Report Sector 19848:")] // Farm 22199-2 landing, 16:09
    [InlineData("Fighters: 1,200 (belong to your Corp) [Defensive]")]
    [InlineData("---   (9M)")]
    [InlineData("MC Colonial 02 [Owned by]")]
    [InlineData("Dominion:")]
    [InlineData("Warps to Sector(s)")]
    [InlineData("Cardassi:")]
    [InlineData("Total Holds    :")]
    [InlineData("Corporate command [TL=00:00:00]")]
    public void DisplayLinesAreNotQuestions(string text) => Assert.True(ServerDataLines.MistakenForPrompt(text));

    [Theory]
    [InlineData("Command [TL=00:00:00]:[2072] (?=Help)? :")]
    [InlineData("Planet command (?=help) [D] ")]
    [InlineData("Select (H)olo Scan or (D)ensity Scan or (Q)uit? [D]")]
    [InlineData("How many groups of Colonists do you want to take ([0] empty)?")]
    [InlineData("Enter your choice:")]
    [InlineData("Choose which ship to beam to (Q=Quit)")]
    public void RealPromptsAreStillAnswered(string text) => Assert.False(ServerDataLines.MistakenForPrompt(text));
}
