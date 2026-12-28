using System.Globalization;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>One home planet as a shield depot: its last read stock, and until when it is known to have no citadel.</summary>
public sealed record ShieldDepotState(int Stock, DateTimeOffset NoCitadelUntil);

/// <summary>
/// The corp's shield depots, "name|stock|no-citadel-until" lines in one file that every member's process reads and writes. An update
/// holds a lock file across its read and write, and replaces the file whole, so members cannot lose each other's planets.
/// </summary>
public static class ShieldDepotFile
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(3);

    /// <summary>The depots, empty when there is no file. Throws an IOException when the file is there but cannot be read.</summary>
    public static Dictionary<string, ShieldDepotState> Read(string path)
    {
        var depots = new Dictionary<string, ShieldDepotState>(StringComparer.OrdinalIgnoreCase);
        string text;
        try
        {
            // Shared for delete, so a member reading does not stop another from replacing the file.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return depots;
        }
        foreach (string line in text.Split('\n'))
        {
            string[] parts = line.TrimEnd('\r').Split('|');
            if (parts.Length == 3 && parts[0].Length > 0 &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int stock) &&
                DateTimeOffset.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset until))
            {
                depots[parts[0]] = new ShieldDepotState(stock, until);
            }
        }
        return depots;
    }

    /// <summary>Changes one planet's entry and keeps the others. Throws an IOException, with the file unchanged, when it cannot.</summary>
    public static void Update(string path, string planet, Func<ShieldDepotState, ShieldDepotState> update)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + LockWait;
        // The lock file stays: deleting it would let two members lock two different files.
        using FileStream held = Retry(() => new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), deadline);
        Dictionary<string, ShieldDepotState> depots = Retry(() => Read(path), deadline);
        depots[planet] = update(depots.GetValueOrDefault(planet) ?? new ShieldDepotState(0, DateTimeOffset.MinValue));
        string temporary = path + ".tmp";
        File.WriteAllLines(temporary, depots.Select(depot =>
            $"{depot.Key}|{depot.Value.Stock.ToString(CultureInfo.InvariantCulture)}|{depot.Value.NoCitadelUntil:O}"));
        Retry(() => { File.Move(temporary, path, overwrite: true); return true; }, deadline);
    }

    private static T Retry<T>(Func<T> attempt, DateTimeOffset deadline)
    {
        while (true)
        {
            try
            {
                return attempt();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && DateTimeOffset.UtcNow < deadline)
            {
                Thread.Sleep(15);
            }
        }
    }
}