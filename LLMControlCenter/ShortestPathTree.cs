using Core = TWXProxy.Core;

namespace MTC;

/// <summary>
/// Every shortest path from one sector, found in a single pass. <see cref="Core.ModDatabase.CalculateShortestPath"/> searches the
/// map again for each destination: a trade plan over a 30,000 sector map with 14,000 known ports ran it for every port and every
/// port pair, and the ships sat 13-30 s at a good Command prompt before each hop (2026-12-25, both corps).
/// The paths are the same ones it returns: sectors are taken level by level, lowest number first, and the first to reach a
/// sector stays its parent.
/// </summary>
internal sealed class ShortestPathTree
{
    private readonly Dictionary<int, (int Parent, int Hops)> _reached = [];
    private readonly int _origin;

    public ShortestPathTree(Core.ModDatabase database, int origin, int maximumHops = int.MaxValue)
    {
        _origin = origin;
        int sectorCount = database.SectorCount;
        if (origin < 1 || origin > sectorCount)
        {
            return;
        }

        _reached[origin] = (0, 0);
        List<int> level = [origin];
        for (int hops = 1; level.Count > 0 && hops <= maximumHops; hops++)
        {
            var next = new List<int>();
            foreach (int sector in level)
            {
                if (database.GetSector(sector) is not { } data)
                {
                    continue;
                }
                foreach (ushort warp in data.Warp)
                {
                    if (warp > 0 && warp <= sectorCount && _reached.TryAdd(warp, (sector, hops)))
                    {
                        next.Add(warp);
                    }
                }
            }
            next.Sort();
            level = next;
        }
    }

    /// <summary>Hops to a sector, or null when it was not reached.</summary>
    public int? HopsTo(int sector) => _reached.TryGetValue(sector, out var entry) ? entry.Hops : null;

    /// <summary>The path including both ends, or empty when the sector was not reached.</summary>
    public IReadOnlyList<int> PathTo(int sector)
    {
        if (!_reached.TryGetValue(sector, out var entry))
        {
            return [];
        }

        int[] path = new int[entry.Hops + 1];
        for (int index = entry.Hops; index > 0; index--)
        {
            path[index] = sector;
            sector = _reached[sector].Parent;
        }
        path[0] = _origin;
        return path;
    }
}