using System.Net;
using System.Net.Sockets;
using System.Text;
using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>A server that accepts input but never answers it (corp-d's 02, 2026-12-27 09:03).</summary>
// A client registers itself for the whole process, so nothing else may run beside it.
[Collection(nameof(DeadLinkTests))]
[CollectionDefinition(nameof(DeadLinkTests), DisableParallelization = true)]
public sealed class DeadLinkTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AgentInputWithoutAnyAnswerClosesTheLink(bool serverEchoes, bool dropped)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var game = new GameInstance("dead-link-test", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 0)
        {
            AutoReconnect = false,
            ServerSilenceLimit = TimeSpan.FromSeconds(1)
        };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        game.Disconnected += (_, e) => disconnected.TrySetResult(e.Reason);
        Task<TcpClient> accepting = listener.AcceptTcpClientAsync();
        await game.StartAsync();
        await game.ConnectToServerAsync();
        using TcpClient server = await accepting;
        using var stop = new CancellationTokenSource();
        Task serving = ServeAsync(server, serverEchoes, stop.Token);
        try
        {
            await game.SendToServerAsync(Encoding.ASCII.GetBytes("D"));

            Task first = await Task.WhenAny(disconnected.Task, Task.Delay(TimeSpan.FromSeconds(4)));

            Assert.Equal(dropped, first == disconnected.Task);
            if (dropped)
            {
                Assert.Contains("No server data", await disconnected.Task);
            }
        }
        finally
        {
            stop.Cancel();
            await game.StopAsync();
            await serving;
        }
    }

    private static async Task ServeAsync(TcpClient server, bool echo, CancellationToken stop)
    {
        var buffer = new byte[256];
        try
        {
            NetworkStream stream = server.GetStream();
            while (await stream.ReadAsync(buffer, stop) is > 0 and var read)
            {
                if (echo)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), stop);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}
