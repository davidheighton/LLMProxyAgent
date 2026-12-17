using System.Text;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class LoginMenuReconnectTests
{
    [Fact]
    public async Task AMenuMetFirstAfterAReconnectIsAnsweredNotRefused()
    {
        var sequence = new TradeWarsLoginPromptSequence("X");
        sequence.SetLoginName("Meridian5");
        sequence.SetExistingGamePassword("Secret");
        var sent = new List<string>();
        Task Send(ReadOnlyMemory<byte> input, CancellationToken token)
        {
            sent.Add(Encoding.ASCII.GetString(input.Span));
            return Task.CompletedTask;
        }

        await sequence.HandlePromptAsync("Pause", Send, CancellationToken.None);
        LoginPromptResult result = await sequence.HandlePromptAsync("Menu", Send, CancellationToken.None);

        Assert.Equal(LoginPromptResult.InputSent, result);
        Assert.Equal(2, sent.Count);
        Assert.StartsWith("T", sent[1]);
    }
}
