using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ScriptWaitTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static Task<AutonomousTestWorker.ScriptRunEnd> Wait(
        FakeRunner runner, TimeSpan runLimit, TimeSpan stalledAfter, CancellationTokenSource? cycle = null) =>
        AutonomousTestWorker.WaitForScriptAsync(runner, "pilot", "script.ts", (_, _) => Task.FromResult(runner.Running), runLimit, cycle, Poll,
            stalledAfter, cycle?.Token ?? CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task ACutOffCycleStopsTheScriptItWasWaitingFor()
    {
        using var cycle = new CancellationTokenSource();
        var runner = new FakeRunner();
        Task wait = Wait(runner, Long, Long, cycle);
        cycle.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(["script.ts"], runner.Stopped);
    }

    [Fact]
    public async Task TheCycleLimitMakesRoomForTheScriptsOwnLimit()
    {
        using var cycle = new CancellationTokenSource(TimeSpan.FromMilliseconds(1_500)); // a busy computer takes over 200 ms to get to the wait
        var runner = new FakeRunner();

        Assert.Equal(AutonomousTestWorker.ScriptRunEnd.TimeLimit, await Wait(runner, TimeSpan.FromMilliseconds(2_500), Long, cycle));
        Assert.False(cycle.IsCancellationRequested);
        Assert.Equal(["script.ts"], runner.Stopped);
    }

    [Fact]
    public async Task AScriptWithNoGameActivityIsStopped()
    {
        // corp-a's CEO, 2026-12-25 13:31: the script waited at a Command prompt for 14 minutes while fighter reports came in.
        var runner = new FakeRunner
        {
            Lines = () => [(DateTimeOffset.UtcNow.AddMinutes(-5), "Blasting off from Farm 1"), (DateTimeOffset.UtcNow, "Command [TL=00:00:00]:[26575] (?=Help)? :")]
        };

        Assert.Equal(AutonomousTestWorker.ScriptRunEnd.Stalled, await Wait(runner, Long, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(["script.ts"], runner.Stopped);
    }

    [Fact]
    public async Task AWorkingScriptRunsUntilItFinishes()
    {
        var runner = new FakeRunner { Lines = () => [(DateTimeOffset.UtcNow, "Auto Warping to sector 8077")] };
        Task<AutonomousTestWorker.ScriptRunEnd> wait = Wait(runner, Long, TimeSpan.FromMilliseconds(100));
        await Task.Delay(400);
        Assert.False(wait.IsCompleted);
        runner.Running = false;

        Assert.Equal(AutonomousTestWorker.ScriptRunEnd.Finished, await wait);
        Assert.Empty(runner.Stopped);
    }

    [Fact]
    public async Task AScriptThatSpendsDownToTheTollMoneyIsStopped()
    {
        DateTimeOffset before = DateTimeOffset.UtcNow.AddMinutes(-1);
        int looks = 0;
        var runner = new FakeRunner
        {
            // The report from before the run does not count.
            Lines = () => ++looks < 3
                ? [(before, "You have 13 credits and 14 empty cargo holds.")]
                : [(before, "You have 13 credits and 14 empty cargo holds."), (DateTimeOffset.UtcNow, "You have 10,866 credits and 175 empty cargo holds.")]
        };

        Assert.Equal(AutonomousTestWorker.ScriptRunEnd.ShortOfMoney, await AutonomousTestWorker.WaitForScriptAsync(
            runner, "pilot", "script.ts", (_, _) => Task.FromResult(runner.Running), Long, null, Poll, Long, CancellationToken.None,
            keep: AutonomousTestWorker.MassUpgradeKeeps).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(looks >= 3);
        Assert.Equal(["script.ts"], runner.Stopped);
    }

    [Fact]
    public async Task ACallHomeStopsAWorkingScript()
    {
        var runner = new FakeRunner { Lines = () => [(DateTimeOffset.UtcNow, "Auto Warping to sector 8077")] };
        int looks = 0;

        Assert.Equal(AutonomousTestWorker.ScriptRunEnd.CalledHome, await AutonomousTestWorker.WaitForScriptAsync(
            runner, "pilot", "script.ts", (_, _) => Task.FromResult(runner.Running), Long, null, Poll, Long, CancellationToken.None,
            _ => Task.FromResult(++looks == 3)).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["script.ts"], runner.Stopped);
    }

    private sealed class FakeRunner : IAutonomousGameScriptRunner, IAutonomousCombatOperations
    {
        public volatile bool Running = true;
        public List<string> Stopped { get; } = [];
        public Func<IReadOnlyList<(DateTimeOffset At, string Text)>> Lines { get; init; } = () => [];

        public IReadOnlyList<(DateTimeOffset At, string Text)> ReadRecentServerLines(string agentId) => Lines();

        public Task StopScriptByNameAsync(string agentId, string scriptFileName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stopped.Add(scriptFileName);
            return Task.CompletedTask;
        }

        public CombatEncounterState ReadCombatEncounter(string agentId) => new(null, null, null, null, false);
        public Task<CombatRoundResult> AttackAlienAsync(string agentId, int fighters, CancellationToken cancellationToken = default,
            string? targetName = null, int? expectedEnemyFighters = null) => throw new NotSupportedException();
        public Task<AutonomousRefurbQuote> OpenRefurbMenuAsync(string agentId, int currentSector, int portClass, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ExecuteRefurbUpgradeAsync(string agentId, AutonomousRefurbUpgrade upgrade, AutonomousRefurbQuote quote, long availableCredits, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseRefurbMenuAsync(string agentId, int portClass, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartWorldTradeModeAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopWorldTradeModeAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsWorldTradeModeRunningAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartStarDockShopperAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsStarDockShopperRunningAsync(string agentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendStarDockShopperInputAsync(string agentId, char input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
