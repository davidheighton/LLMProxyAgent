using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ServerDataLinesTests
{
    [Fact]
    public void NoFightersArePlacedInFederationSpace()
    {
        string[] lines = ["Sector  : 19446 in uncharted space.", "Sector  : 6423 in The Federation.", "Warps to Sector(s) :  6493 - 12314"];
        Assert.True(ServerDataLines.FederationSpace(6423, lines));
        Assert.True(ServerDataLines.FederationSpace(7, []));
        Assert.False(ServerDataLines.FederationSpace(19446, lines));
        Assert.False(ServerDataLines.FederationSpace(642, lines));
        Assert.False(ServerDataLines.FederationSpace(null, lines));
    }

    [Theory]
    [InlineData("Traders : Captain VORTEXCLIMB [1]")] // 17 holo scans, 2026-11-30
    [InlineData("Breen   :")]
    [InlineData("Active Combat Control system detected:")] // planet trade landings, 2026-12-24
    [InlineData("Deployed Fighters Report Sector 19848:")] // Farm 22199-2 landing, 16:09
    [InlineData("Fighters: 1,200 (belong to your Corp) [Defensive]")]
    [InlineData("---   (9M)")]
    [InlineData("MC Colonial 02 [Owned by]")]
    [InlineData("Dominion:")]
    [InlineData("\u00ba The Emporium Daily Specials:")]
    [InlineData("Created by:")] // half of "Created by: Vexalax", 2026-12-26 18:42
    [InlineData("Warps to Sector(s)")]
    [InlineData("Cardassi:")]
    [InlineData("Total Holds    :")]
    [InlineData("Corporate command [TL=00:00:00]")]
    [InlineData("(Breen Scout)")]
    [InlineData("           in MC Negh'Var R1 (Klingon Negh'Var FlagShip)")]
    public void DisplayLinesAreNotQuestions(string text) => Assert.True(ServerDataLines.MistakenForPrompt(text));

    [Theory]
    [InlineData("Vexalax destroyed 1 of your fighters in sector 23447", true)]
    [InlineData("Klingon Koz'ket destroyed 1,000 of your fighters in sector 88", true)]
    [InlineData("STELLARNAV paid the toll of 5 credits to your fighters in sector 5799", true)]
    [InlineData("> Vexalax paid the toll of 5 credits to your fighters in sector 1969", true)]
    [InlineData("Deployed Fighters Report Sector 25: Vexalax's Galaxy StarShip entered sector.", true)]
    [InlineData("Blasting off from Farm 1", false)]
    [InlineData("<Jettison Cargo>", false)]
    [InlineData("You have 75,001 fighters available.", false)]
    public void NewsFromTheFightersIsNoAnswerToAKey(string line, bool news) => Assert.Equal(news, ServerDataLines.IsFighterReport(line));

    [Fact]
    public void ARefusalStaysReadableWhenARivalCrossesTheCorpsFighters()
    {
        string[] lines =
        [
            "Do you wish to launch one (Y/N) [N]? Yes", "WARNING! It is potentially hazardous to place more than", "5 planets in one sector.",
            "Do you wish to abort? Yes", "Deployed Fighters Report Sector 4964: VorixEonVark's Enterprise StarShip entered sector.",
            "VorixEonVark paid the toll of 5 credits to your fighters in sector 4964", " "
        ];

        string message = "The Genesis torpedo was not launched: " + string.Join(" / ", ServerDataLines.LastOfReply(lines, 4));

        Assert.True(LLMSurvivingProxyAgent.Runtime.AutonomousTestWorker.GenesisRefusedForRoom(message));
        Assert.EndsWith("abort? Yes", message);
    }

    [Theory]
    [InlineData("Command [TL=00:00:00]:[2072] (?=Help)? :")]
    [InlineData("Planet command (?=help) [D] ")]
    [InlineData("Select (H)olo Scan or (D)ensity Scan or (Q)uit? [D]")]
    [InlineData("How many groups of Colonists do you want to take ([0] empty)?")]
    [InlineData("Enter your choice:")]
    [InlineData("Choose which ship to beam to (Q=Quit)")]
    [InlineData("(Y/N)")]
    [InlineData("Jump in now? (Y/N)")]
    public void RealPromptsAreStillAnswered(string text) => Assert.False(ServerDataLines.MistakenForPrompt(text));
}
