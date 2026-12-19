using System.Text.Json;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// A member launch the harness hands to the corp console window: the exact MTC arguments the episode would have used, so the
/// console starts the member docked into its one window and the episode settings travel unchanged.
/// </summary>
public sealed record CorpConsoleRequest(string RequestId, string AgentId, IReadOnlyList<string> Arguments);

/// <summary>What the console did with a request: the member's MTC process ID once it is docked, or the reason it failed.</summary>
public sealed record CorpConsoleStatus(string RequestId, bool Started, int? ProcessId, string? Error);

/// <summary>
/// The file hand-off between the harness and the corp console window (MTC run with --corp-console). The harness writes a
/// request under requests/, the console answers under status/, and ready.json says the console is listening.
/// </summary>
public static class CorpConsoleQueue
{
    /// <summary>
    /// The hand-off folder. A corp run with a team id (LLMCONTROL_TEAM_ID) has a folder of its own, so two corps each have
    /// their own console and never take each other's launch requests.
    /// </summary>
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LLMSurvivingProxyAgent", "console",
        TeamFolder(Environment.GetEnvironmentVariable("LLMCONTROL_TEAM_ID")));

    private static string TeamFolder(string? teamId) =>
        string.IsNullOrWhiteSpace(teamId) ? string.Empty
            : new string(teamId.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    public static string RequestDirectory => Path.Combine(Root, "requests");
    public static string StatusDirectory => Path.Combine(Root, "status");
    public static string ReadyFile => Path.Combine(Root, "ready.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>Writes a request atomically, so the console never reads a half-written file.</summary>
    public static void Submit(CorpConsoleRequest request)
    {
        Directory.CreateDirectory(RequestDirectory);
        WriteAtomically(Path.Combine(RequestDirectory, request.RequestId + ".json"), JsonSerializer.Serialize(request, Options));
    }

    /// <summary>Requests not yet answered, oldest first.</summary>
    public static IReadOnlyList<CorpConsoleRequest> Pending()
    {
        if (!Directory.Exists(RequestDirectory))
        {
            return [];
        }
        var requests = new List<CorpConsoleRequest>();
        foreach (string file in Directory.GetFiles(RequestDirectory, "*.json").OrderBy(File.GetCreationTimeUtc))
        {
            try
            {
                if (JsonSerializer.Deserialize<CorpConsoleRequest>(File.ReadAllText(file), Options) is { } request)
                {
                    requests.Add(request);
                }
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                // A request still being written, or damaged: left for the next look.
            }
        }
        return requests;
    }

    public static void Answer(CorpConsoleStatus status)
    {
        Directory.CreateDirectory(StatusDirectory);
        WriteAtomically(Path.Combine(StatusDirectory, status.RequestId + ".json"), JsonSerializer.Serialize(status, Options));
        File.Delete(Path.Combine(RequestDirectory, status.RequestId + ".json"));
    }

    public static CorpConsoleStatus? TryReadStatus(string requestId)
    {
        string file = Path.Combine(StatusDirectory, requestId + ".json");
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<CorpConsoleStatus>(File.ReadAllText(file), Options);
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>True when a console is listening: its ready file exists and names a process that is still running.</summary>
    public static bool IsConsoleReady()
    {
        if (!File.Exists(ReadyFile))
        {
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(ReadyFile));
            int pid = document.RootElement.GetProperty("processId").GetInt32();
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is JsonException or IOException or ArgumentException or KeyNotFoundException
            or InvalidOperationException or System.ComponentModel.Win32Exception or InvalidCastException)
        {
            return false;
        }
    }

    public static void MarkReady(int processId)
    {
        Directory.CreateDirectory(Root);
        WriteAtomically(ReadyFile, JsonSerializer.Serialize(new { processId, at = DateTimeOffset.UtcNow }, Options));
    }

    public static void ClearReady()
    {
        if (File.Exists(ReadyFile))
        {
            File.Delete(ReadyFile);
        }
    }

    private static void WriteAtomically(string path, string content)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}
