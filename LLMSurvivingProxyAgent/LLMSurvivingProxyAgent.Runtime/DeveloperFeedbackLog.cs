using System.Text.Json;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Appends the brains' feedback for the developers to one JSON-lines file (2026-12-06). One line per note; the file is
/// never rewritten, so a restart or a new build keeps the history. Writes are serialized within the process.
/// </summary>
public static class DeveloperFeedbackLog
{
    private static readonly object WriteLock = new();

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    /// <summary>The folder the feedback file lives in (see <see cref="AgentStatePaths"/>).</summary>
    public static string DefaultFolder => AgentStatePaths.Feedback;

    public static string FileName => "developer-feedback.jsonl";

    /// <summary>Appends one note. Blank text is ignored; long text is cut to keep the file readable.</summary>
    public static void Append(DeveloperFeedbackEntry entry, string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Text))
        {
            return;
        }
        var clean = entry with
        {
            Text = entry.Text.Length <= 600 ? entry.Text.Trim() : entry.Text[..600],
            Context = entry.Context is { Length: > 400 } context ? context[..400] : entry.Context
        };
        string directory = folder ?? DefaultFolder;
        string line = JsonSerializer.Serialize(clean, Options);
        lock (WriteLock)
        {
            Directory.CreateDirectory(directory);
            // Each pilot is its own process: two notes at once found the file in use and failed a pilot's action (2026-12-29).
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    File.AppendAllText(Path.Combine(directory, FileName), line + Environment.NewLine);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(50); // a note is never worth failing for: after a second it is dropped
                }
            }
        }
    }

    /// <summary>Reads the notes back, oldest first (for tests and for a developer's summary).</summary>
    public static IReadOnlyList<DeveloperFeedbackEntry> Read(string? folder = null)
    {
        string path = Path.Combine(folder ?? DefaultFolder, FileName);
        if (!File.Exists(path))
        {
            return [];
        }
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonSerializer.Deserialize<DeveloperFeedbackEntry>(line, Options))
            .OfType<DeveloperFeedbackEntry>()
            .ToArray();
    }
}
