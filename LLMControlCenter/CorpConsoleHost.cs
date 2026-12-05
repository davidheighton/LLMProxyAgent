using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using LLMSurvivingProxyAgent.Runtime;

namespace MTC;

/// <summary>
/// The corp console: an MTC window started with --corp-console. The harness hands it each member's launch as a request file;
/// this starts the member's MTC docked into this window (the same arguments the harness would have used, plus
/// --docked-session) and answers with the member's process ID. Closing the console restores the member windows so the
/// members keep playing.
/// </summary>
internal static class CorpConsoleHost
{
    private static DispatcherTimer? _timer;

    /// <summary>True when this MTC window was started as the corp console.</summary>
    public static bool IsCorpConsole =>
        string.Equals(Environment.GetEnvironmentVariable("LLMCONTROL_CORP_CONSOLE"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The console's own local meridian session: it is not a corp member and stays out of the console's tabs.</summary>
    public static bool HidesSession(string agentId) =>
        IsCorpConsole && string.Equals(agentId, "meridian", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts answering the harness's requests in this window, and marks the console ready for it.</summary>
    public static void Attach(MtcSessionWindowHost host, Window window)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(window);
        CorpConsoleQueue.MarkReady(Environment.ProcessId);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => AnswerPending(host);
        _timer.Start();
        // Closing: put the member windows back as their own windows before this one is destroyed, so the members keep playing.
        window.Closing += (_, _) =>
        {
            _timer?.Stop();
            CorpConsoleQueue.ClearReady();
            host.RestoreAll();
        };
    }

    private static void AnswerPending(MtcSessionWindowHost host)
    {
        foreach (CorpConsoleRequest request in CorpConsoleQueue.Pending())
        {
            try
            {
                int processId = StartDocked(request.Arguments);
                host.Register(request.AgentId, request.AgentId, processId);
                CorpConsoleQueue.Answer(new CorpConsoleStatus(request.RequestId, true, processId, null));
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                CorpConsoleQueue.Answer(new CorpConsoleStatus(request.RequestId, false, null, exception.Message));
            }
        }
    }

    /// <summary>Starts the member's MTC with the harness's arguments, docked into this console.</summary>
    private static int StartDocked(IReadOnlyList<string> arguments)
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The corp console's own executable path is unavailable.");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location
                ?? throw new InvalidOperationException("The corp console's entry assembly path is unavailable."));
        }
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        startInfo.ArgumentList.Add("--docked-session");
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows did not start the member's MTC process.");
        return process.Id;
    }
}
