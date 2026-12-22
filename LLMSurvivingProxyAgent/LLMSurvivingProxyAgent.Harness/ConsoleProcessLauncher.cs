using System.Diagnostics;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.Harness;

/// <summary>
/// Runs a member's episode in the corp console window (MTC run with --corp-console): the harness hands the console the same
/// arguments it would have passed to MTC, the console starts the member docked into its one window, and this launcher follows
/// the member's process to its exit. The member keeps playing when the console closes (the console restores its windows).
/// </summary>
public sealed class ConsoleProcessLauncher : IEpisodeProcessLauncher
{
    /// <summary>How long the console has to start a docked member before the launch is reported failed. It starts members one
    /// after another, about 45 s each: corp-a's third member reported in at 2 min 13 s (2026-12-22 12:33), after the harness had
    /// given up on all three and exited, leaving them playing unsupervised.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(6);

    public async Task<EpisodeProcessOutcome> RunAsync(EpisodeLaunch launch, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!CorpConsoleQueue.IsConsoleReady())
        {
            return new EpisodeProcessOutcome(null, false,
                "The corp console window is not running. Start the corp with Corp.ps1 (it opens the console first).");
        }

        string requestId = $"{launch.Episode.AgentId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        CorpConsoleQueue.Submit(new CorpConsoleRequest(requestId, launch.Episode.AgentId, launch.Arguments));

        CorpConsoleStatus? status = null;
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StartTimeout;
        while (status is null && DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status = CorpConsoleQueue.TryReadStatus(requestId);
            if (status is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }
        if (status is null)
        {
            return new EpisodeProcessOutcome(null, false,
                $"The corp console did not start {launch.Episode.AgentId} within {StartTimeout.TotalMinutes:0} minutes.");
        }
        if (!status.Started || status.ProcessId is not { } processId)
        {
            return new EpisodeProcessOutcome(null, false, status.Error ?? "The corp console could not start the member.");
        }

        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            // It ended before the harness could follow it: the episode result file says how it went.
            return new EpisodeProcessOutcome(null, false, null);
        }
        using (process)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
                return new EpisodeProcessOutcome(process.ExitCode, false, null);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return new EpisodeProcessOutcome(null, false, "The harness was cancelled; MTC was stopped.");
                }
                return new EpisodeProcessOutcome(null, true, $"MTC did not exit within {timeout.TotalMinutes:N0} minutes.");
            }
        }
    }
}
