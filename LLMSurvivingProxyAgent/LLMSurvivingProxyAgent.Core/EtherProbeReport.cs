using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// What an ether probe saw in one sector (2026-12-07). Fighters, Mines and PortClass are null when the display did not
/// print that line, which is different from zero.
/// </summary>
public sealed record ProbedSector(
    int Sector,
    string? PortName,
    int? PortClass,
    string? PortType,
    int? Fighters,
    string? FighterOwner,
    string? FighterMode,
    int? Mines,
    IReadOnlyList<string> Planets,
    IReadOnlyList<string> Occupants);

/// <summary>A probe's whole trip: every sector it reported, and how it ended.</summary>
public sealed record EtherProbeReport(
    int Target,
    IReadOnlyList<ProbedSector> Sectors,
    bool ReachedTarget,
    bool Destroyed,
    string? DestroyedNote);

/// <summary>
/// Reads the lines the game prints while a probe flies. Confirmed live on 2026-12-06 (one adjacent sector):
/// "Probe entering sector : N", then the usual sector display (Ports, Planets, Fighters, and the ships present),
/// then "Probe Self Destructs". A longer route repeats the entering line and display for each sector; a probe stopped
/// by fighters or mines is detected by the word "destroyed" next to "probe" (its exact text is not confirmed yet).
/// </summary>
public static class EtherProbeParser
{
    private static readonly Regex Entering = new(@"^\s*Probe entering sector\s*:\s*(?<sector>\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PortLine = new(@"^\s*Ports\s*:\s*(?<name>.+?),\s*Class\s*(?<class>\d+)\s*(?:\((?<type>[^)]*)\))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FighterLine = new(@"^\s*Fighters\s*:\s*(?<count>[\d,]+)\s*(?:\((?<owner>[^)]*)\))?\s*(?:\[(?<mode>[^\]]+)\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MineLine = new(@"^\s*(?:Armid\s+)?Mines\s*:\s*(?<count>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PlanetLine = new(@"^\s*(?:Planets\s*:\s*)?\((?<class>[A-Z])\)\s*(?<name>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex ShipFighters = new(@"w/\s*(?<count>[\d,]+)\s*ftrs", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Destroyed = new(@"probe.*(destroyed|blown up|lost)|(destroyed|blown up).*probe", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static EtherProbeReport Parse(int target, IEnumerable<string> lines)
    {
        var sectors = new List<ProbedSector>();
        Builder? current = null;
        bool selfDestructed = false;
        bool destroyed = false;
        string? destroyedNote = null;

        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (Entering.Match(line) is { Success: true } entering)
            {
                if (current is not null)
                {
                    sectors.Add(current.Build());
                }
                current = new Builder(int.Parse(entering.Groups["sector"].Value, CultureInfo.InvariantCulture));
                continue;
            }
            if (line.Contains("Probe Self Destructs", StringComparison.OrdinalIgnoreCase))
            {
                selfDestructed = true;
                continue;
            }
            if (Destroyed.IsMatch(line) && !line.Contains("Probe Self Destructs", StringComparison.OrdinalIgnoreCase))
            {
                destroyed = true;
                destroyedNote ??= line.Trim();
                continue;
            }
            current?.Read(line);
        }
        if (current is not null)
        {
            sectors.Add(current.Build());
        }
        bool reached = selfDestructed && !destroyed && sectors.Count > 0 && sectors[^1].Sector == target;
        return new EtherProbeReport(target, sectors, reached, destroyed, destroyedNote);
    }

    private static int? Number(string text) =>
        int.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    private sealed class Builder(int sector)
    {
        private string? _portName;
        private int? _portClass;
        private string? _portType;
        private int? _fighters;
        private string? _owner;
        private string? _mode;
        private int? _mines;
        private readonly List<string> _planets = [];
        private readonly List<string> _occupants = [];

        public void Read(string line)
        {
            if (PortLine.Match(line) is { Success: true } port)
            {
                _portName = port.Groups["name"].Value.Trim();
                _portClass = Number(port.Groups["class"].Value);
                _portType = port.Groups["type"].Success ? port.Groups["type"].Value.Trim() : null;
            }
            else if (FighterLine.Match(line) is { Success: true } fighters)
            {
                _fighters = Number(fighters.Groups["count"].Value);
                _owner = fighters.Groups["owner"].Success ? fighters.Groups["owner"].Value.Trim() : null;
                _mode = fighters.Groups["mode"].Success ? fighters.Groups["mode"].Value.Trim() : null;
            }
            else if (MineLine.Match(line) is { Success: true } mines)
            {
                _mines = Number(mines.Groups["count"].Value);
            }
            else if (PlanetLine.Match(line) is { Success: true } planet)
            {
                _planets.Add($"({planet.Groups["class"].Value}) {planet.Groups["name"].Value}");
            }
            else if (ShipFighters.IsMatch(line))
            {
                _occupants.Add(line.Trim());
            }
        }

        public ProbedSector Build() =>
            new(sector, _portName, _portClass, _portType, _fighters, _owner, _mode, _mines, _planets, _occupants);
    }

    /// <summary>One sector on the corp bus: "sector,portClass,portType,fighters,owner,mode,mines" (blank when unknown).</summary>
    public static string Encode(ProbedSector sector) => string.Join(',',
        sector.Sector.ToString(CultureInfo.InvariantCulture),
        sector.PortClass?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Clean(sector.PortType),
        sector.Fighters?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        Clean(sector.FighterOwner),
        Clean(sector.FighterMode),
        sector.Mines?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    public static ProbedSector? Decode(string text)
    {
        string[] parts = text.Split(',');
        if (parts.Length != 7 || Number(parts[0]) is not { } sector)
        {
            return null;
        }
        return new ProbedSector(sector, null, Number(parts[1]), parts[2].Length > 0 ? parts[2] : null, Number(parts[3]),
            parts[4].Length > 0 ? parts[4] : null, parts[5].Length > 0 ? parts[5] : null, Number(parts[6]), [], []);
    }

    private static string Clean(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Replace(',', ' ').Replace(';', ' ').Replace('|', ' ').Trim();
}
