using System.Text.Json;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// One catalog line: a ship the corp learned about, from the game's computer catalog (<c>stardock</c>), from its own computer
/// scan ("C" then ";", <c>captured</c>), or from a sighting of an alien ship in a sector (<c>alien</c>, fighters and type only).
/// User, 2026-12-05: "shouldn't the alien ship specs be cataloged in the same database as the stardock ships?"
/// </summary>
public sealed record CatalogEntry(
    DateTimeOffset At,
    string AgentId,
    string Source,
    string ShipType,
    string? ShipName,
    ShipSpec? Spec,
    IReadOnlyList<string>? Sheet,
    int? FightersSeen);

/// <summary>
/// The corp's one ship database: a JSON line per entry in <c>%LOCALAPPDATA%\LLMSurvivingProxyAgent\catalog\ship-specs.jsonl</c>.
/// Read back at startup, so the spec sheets survive a restart without depending on the corp channel's history.
/// </summary>
public static class ShipCatalog
{
    public const string StarDock = "stardock";
    public const string Captured = "captured";
    public const string Alien = "alien";

    private static readonly object Gate = new();

    /// <summary>The catalog file: beside the activity logs, under the local application data folder.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LLMSurvivingProxyAgent", "catalog", "ship-specs.jsonl");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>Appends one entry. Throws on I/O failure; the caller logs it.</summary>
    public static void Append(string path, CatalogEntry entry)
    {
        string line = JsonSerializer.Serialize(entry, Options);
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Several members share this file: open for append with shared reads so no writer blocks another for long.
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
        }
    }

    /// <summary>Every readable entry, oldest first. A damaged line is skipped rather than failing the whole catalog.</summary>
    public static IReadOnlyList<CatalogEntry> Load(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }
        var entries = new List<CatalogEntry>();
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                if (JsonSerializer.Deserialize<CatalogEntry>(line, Options) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // A line cut short by a crash: the rest of the catalog still counts.
            }
        }
        return entries;
    }

    /// <summary>The latest spec sheet per hull name, from the stardock and captured entries (aliens carry no sheet).</summary>
    public static IReadOnlyList<ShipSpec> LatestSpecs(string path) =>
        Load(path)
            .Where(entry => entry.Spec is not null && entry.Source is StarDock or Captured)
            .GroupBy(entry => entry.Spec!.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last().Spec!)
            .ToArray();

    /// <summary>
    /// After a transport back to our own ship, its status is read again before any re-arm or top-up decision: a status read
    /// aboard a captured hull describes that hull (observed 2026-12-05 04:06: 02 held its Galaxy, 113,413 fighters, back
    /// from a scan of an empty Keldon, to re-arm "the ship has almost no fighters"). Trusted once the status is newer than
    /// the return, or after two minutes whatever the status says.
    /// </summary>
    public static bool OwnStatusTrusted(DateTimeOffset statusObservedAt, DateTimeOffset? returnedAt, DateTimeOffset now) =>
        returnedAt is not { } returned || statusObservedAt > returned || now - returned >= TimeSpan.FromMinutes(2);
}
