using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using Core = TWXProxy.Core;

namespace MTC;

internal sealed class MtcFreshAdjacentSectorProvider(
    Func<Core.ModDatabase?> getDatabase) :
    IAutonomousMoveTargetProvider,
    IAutonomousGameWorldProvider,
    IAutonomousPortTradeOpportunityProvider,
    ITacticalMarketSource,
    IAutonomousPortCimFreshnessProvider,
    IAutonomousFedSpaceFastStartProvider
{
    private static readonly TimeSpan MaximumSectorDataAge = TimeSpan.FromMinutes(15);
    private const int MaximumPortPairTradeHops = 3;

    public bool RequiresCurrentSectorDisplayBeforeMovement => true;
    public BuyerObservation? LastBuyer { get; private set; }
    public IReadOnlyList<int>? LastClearDirectRoute { get; private set; }

    public bool IsPortCimFresh()
    {
        Core.ModDatabase? database = getDatabase();
        return database is not null && IsFresh(database.DBHeader.LastPortCIM);
    }

    public Task<int?> GetStarDockSectorAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        int sector = database?.DBHeader.StarDock ?? 0;
        return Task.FromResult<int?>(
            sector > 0 && database is not null && sector <= database.SectorCount
                ? sector
                : null);
    }

    public Task<IReadOnlyDictionary<int, string>> GetClassZeroPortsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        var ports = new Dictionary<int, string>();
        if (database is not null)
        {
            void Add(int sector, string name)
            {
                if (sector > 0 && sector != ushort.MaxValue && sector <= database.SectorCount)
                {
                    ports[sector] = name;
                }
            }
            Add(database.DBHeader.Rylos, "Rylos");
            Add(database.DBHeader.AlphaCentauri, "Alpha Centauri");
        }
        return Task.FromResult<IReadOnlyDictionary<int, string>>(ports);
    }

    public Task<int?> GetNextSectorTowardStarDockAsync(
        int currentSector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        int starDockSector = database?.DBHeader.StarDock ?? 0;
        return GetNextSectorTowardSectorAsync(currentSector, starDockSector, cancellationToken);
    }

    public Task<int?> GetNextSectorTowardSectorAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null ||
            currentSector < 1 ||
            currentSector > database.SectorCount ||
            targetSector < 1 ||
            targetSector > database.SectorCount ||
            currentSector == targetSector)
        {
            return Task.FromResult<int?>(null);
        }

        IReadOnlyList<int> path = database.CalculateShortestPath(currentSector, targetSector);
        return Task.FromResult<int?>(path.Count > 1 ? path[1] : null);
    }

    public Task<IReadOnlyList<int>> GetOwnedFighterSectorsNextToAsync(int sector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SectorData? target = sector > 0 && database is not null && sector <= database.SectorCount
            ? database.GetSector(sector)
            : null;
        if (target is null)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }
        // Sectors that warp into it, and its own warps (lanes are mostly two-way) when the map has no incoming list.
        IEnumerable<int> around = target.WarpsIn.Select(warp => (int)warp)
            .Concat(target.Warp.Where(warp => warp > 0).Select(warp => (int)warp))
            .Distinct()
            .Where(candidate => candidate > 0 && candidate != sector && candidate <= database!.SectorCount);
        int[] owned = around
            .Where(candidate => database!.GetSector(candidate)?.Fighters is { Quantity: > 0 } fighters &&
                                IsOurs(fighters.Owner))
            .ToArray();
        return Task.FromResult<IReadOnlyList<int>>(owned);
    }

    public Task<int?> GetOwnedFighterCountAsync(int sector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SpaceObject? fighters = sector > 0 && database is not null && sector <= database.SectorCount
            ? database.GetSector(sector)?.Fighters
            : null;
        int? owned = fighters is { Quantity: > 0 } &&
                     IsOurs(fighters.Owner)
            ? (int)Math.Min(int.MaxValue, fighters.Quantity)
            : null;
        return Task.FromResult(owned);
    }

    public Task<bool> HasFreshOwnedFighterInSectorAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SectorData? sectorData = sector > 0 && database is not null && sector <= database.SectorCount
            ? database.GetSector(sector)
            : null;
        Core.SpaceObject? fighters = sectorData?.Fighters;
        bool hasOwnedFighter =
            IsFresh(sectorData) &&
            fighters is { Quantity: > 0 } &&
            IsOurs(fighters.Owner);
        return Task.FromResult(hasOwnedFighter);
    }

    public Task<bool?> IsFederationSpaceAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SectorData? sectorData =
            sector > 0 && database is not null && sector <= database.SectorCount
                ? database.GetSector(sector)
                : null;
        if (!IsFresh(sectorData))
        {
            return Task.FromResult<bool?>(null);
        }

        string constellation = sectorData!.Constellation.Trim();
        string beacon = sectorData.Beacon.Trim();
        if (string.IsNullOrWhiteSpace(constellation) &&
            string.IsNullOrWhiteSpace(beacon))
        {
            return Task.FromResult<bool?>(null);
        }

        bool isFederationSpace =
            constellation.Contains("Federation", StringComparison.OrdinalIgnoreCase) ||
            beacon.Contains("FedSpace", StringComparison.OrdinalIgnoreCase) ||
            beacon.Contains("FedLaw Enforced", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult<bool?>(isFederationSpace);
    }

    public Task<int?> GetPortClassAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount)
        {
            return Task.FromResult<int?>(null);
        }

        Core.SectorData? sectorData = database.GetSector(sector);
        return Task.FromResult<int?>(
            sectorData?.SectorPort is { Dead: false, ClassIndex: >= 1 and <= 8 } port ? port.ClassIndex : null);
    }

    public Task<int?> GetCurrentRefurbPortClassAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount)
        {
            return Task.FromResult<int?>(null);
        }

        if (database.DBHeader.StarDock == sector)
        {
            return Task.FromResult<int?>(9);
        }

        Core.SectorData? sectorData = database.GetSector(sector);
        return Task.FromResult<int?>(
            IsFresh(sectorData) &&
            sectorData?.SectorPort is { Dead: false, ClassIndex: 0 }
                ? 0
                : null);
    }

    public Task<IReadOnlyList<int>> GetRouteAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default) =>
        GetRouteAvoidingAsync(currentSector, targetSector, new HashSet<int>(), cancellationToken);

    public Task<IReadOnlyList<int>> GetRouteAvoidingAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null ||
            currentSector < 1 ||
            currentSector > database.SectorCount ||
            targetSector < 1 ||
            targetSector > database.SectorCount)
        {
            return Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        }

        if (currentSector == targetSector)
        {
            return Task.FromResult<IReadOnlyList<int>>([currentSector]);
        }

        var avoids = new HashSet<int>(avoidSectors);
        bool targetFresh = false;
        // Recorded hostile fighters or mines (Ferrengi toll sectors, enemy grids) are routed around too; the travel
        // routine refused such a hop only after the route was already chosen through it.
        for (int sector = 1; sector <= database.SectorCount; sector++)
        {
            var data = database.GetSector(sector);
            if (sector == targetSector)
                targetFresh = IsFresh(data);
            if (IsHostileSector(data))
            {
                avoids.Add(sector);
            }
        }
        // The route planner permits a hostile endpoint. An observed economic alternative must not.
        bool clearEndpoint = targetFresh && !avoids.Contains(targetSector);
        avoids.Remove(currentSector);
        avoids.Remove(targetSector);
        IReadOnlyList<int> path = database.CalculateShortestPath(currentSector, targetSector, avoids);
        int[] result = path.Count > 1 ? path.ToArray() : [];
        LastClearDirectRoute = clearEndpoint && result.Length == 2 ? result : null;
        return Task.FromResult<IReadOnlyList<int>>(result);
    }

    public async Task<IReadOnlyList<int>> GetRoutePayingTollsAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<int> clear = await GetRouteAvoidingAsync(currentSector, targetSector, avoidSectors, cancellationToken).ConfigureAwait(false);
        Core.ModDatabase? database = getDatabase();
        // A way round of up to this many hops is no longer than one toll.
        if (clear.Count is > 0 and <= TollRoute.TollHops + 1 || database is null ||
            currentSector < 1 || currentSector > database.SectorCount || targetSector < 1 || targetSector > database.SectorCount)
        {
            return clear;
        }
        IReadOnlyList<int> way = TollRoute.Find(currentSector, targetSector,
            sector => database.GetSector(sector)?.Warp.Where(warp => warp > 0 && warp <= database.SectorCount).Select(warp => (int)warp) ?? [],
            sector => avoidSectors.Contains(sector) ? null
                : !IsHostileSector(database, sector) ? 1
                : IsSmallTollSector(database.GetSector(sector)) ? TollRoute.TollHops
                : null);
        // No toll on it: the clear way itself, which others know by reference.
        return way.Count == 0 || way.Skip(1).SkipLast(1).All(sector => !IsHostileSector(database, sector)) && clear.Count > 0 ? clear : way;
    }

    public Task<IReadOnlyList<int>> GetRouteThroughHostilesAsync(
        int currentSector,
        int targetSector,
        IReadOnlySet<int> avoidSectors,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null ||
            currentSector < 1 ||
            currentSector > database.SectorCount ||
            targetSector < 1 ||
            targetSector > database.SectorCount ||
            currentSector == targetSector)
        {
            return Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        }

        var avoids = new HashSet<int>(avoidSectors);
        avoids.Remove(currentSector);
        avoids.Remove(targetSector);
        IReadOnlyList<int> path = database.CalculateShortestPath(currentSector, targetSector, avoids);
        return Task.FromResult<IReadOnlyList<int>>(
            path.Count > 1 ? path.ToArray() : Array.Empty<int>());
    }

    private const int TerraSector = 1;
    private const int FederationSpaceLastSector = 10;
    private const int MinimumHomeBubbleSize = 5;
    private const int MaximumHomeBubbleSize = 150;
    // A young map shows few large pockets: rather than farm planets in the open, take a small one (user, 2026-12-17).
    private const int MinimumEarlyHomeBubbleSize = 2;
    private const int UnknownHomeHops = 20;

    public Task<IReadOnlyList<AutonomousHomeCandidate>> GetHomeCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null)
        {
            return Task.FromResult<IReadOnlyList<AutonomousHomeCandidate>>([]);
        }

        int starDockSector = database.DBHeader.StarDock;
        var candidates = new List<AutonomousHomeCandidate>();
        IReadOnlyList<Core.BubbleInfo> bubbles = Core.ProxyGameOperations.GetBubbles(database, MaximumHomeBubbleSize);
        int minimumSize = MinimumHomeBubbleSize;
        foreach (Core.BubbleInfo bubble in bubbles.OrderByDescending(bubble => bubble.Size))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bubble.Gapped ||
                bubble.GateCount != 1 ||
                bubble.Size < minimumSize && (candidates.Count > 0 || bubble.Size < MinimumEarlyHomeBubbleSize) ||
                bubble.Sectors.Any(sector =>
                    sector <= FederationSpaceLastSector ||
                    sector == starDockSector ||
                    IsHostileSector(database, sector) ||
                    database.GetPlanetsInSector(sector).Any(planet => !IsFriendlyOwner(planet.Owner))))
            {
                continue;
            }

            int home = bubble.Deepest;
            IReadOnlyList<int> fromTerra = database.CalculateShortestPath(TerraSector, home);
            IReadOnlyList<int> fromDock = starDockSector > 0
                ? database.CalculateShortestPath(starDockSector, home)
                : [];
            int portsInside = bubble.Sectors.Count(sector =>
                database.GetSector(sector)?.SectorPort is { Dead: false, ClassIndex: > 0 });
            // Planet-farm markets (user guidance): SBB ports first (sell planet Organics and Equipment, buy out Fuel
            // Ore for the planets), then SxB (SSB) and BBB.
            int sbbPorts = bubble.Sectors.Count(sector =>
                database.GetSector(sector)?.SectorPort is { Dead: false, ClassIndex: 3 });
            int goodPorts = bubble.Sectors.Count(sector =>
                database.GetSector(sector)?.SectorPort is { Dead: false, ClassIndex: 4 or 8 });
            // A partial map often records no path in; the game plots the course itself, so an unknown distance only costs
            // score (2026-12-17: an 11-sector pocket with corp fighters in it was rejected for it).
            int terraHops = fromTerra.Count > 1 ? fromTerra.Count - 1 : UnknownHomeHops;
            int dockHops = fromDock.Count > 1 ? fromDock.Count - 1 : starDockSector > 0 ? UnknownHomeHops : 0;
            // Deeper and larger bubbles are harder to reach for raiders; every hop to Terra is paid twice per
            // colonist run, the StarDock trip only per Genesis restock.
            double score =
                bubble.MaxDepth * 3.0 +
                Math.Min((int)bubble.Size, 40) * 0.5 +
                Math.Min(portsInside, 3) * 4.0 +
                Math.Min(sbbPorts, 2) * 15.0 +
                Math.Min(goodPorts, 2) * 6.0 -
                terraHops * 2.0 -
                dockHops * 1.0;
            // Farm sites (user, 2026-11-27): every sector behind the single gate can hold planets; the deeper, the
            // safer. Depth is the hop count from the gate.
            int[] deepestFirst = bubble.Sectors
                .Where(sector => sector != bubble.Gate)
                .Select(sector => (Sector: sector, Hops: database.CalculateShortestPath(bubble.Gate, sector).Count))
                .Where(entry => entry.Hops >= 2)
                .OrderByDescending(entry => entry.Hops)
                .ThenBy(entry => entry.Sector)
                .Select(entry => (int)entry.Sector)
                .ToArray();
            candidates.Add(new AutonomousHomeCandidate(
                home,
                bubble.Gate,
                bubble.Size,
                bubble.MaxDepth,
                terraHops,
                dockHops,
                portsInside,
                Math.Round(score, 1))
            {
                SectorsDeepestFirst = deepestFirst
            });
        }

        return Task.FromResult<IReadOnlyList<AutonomousHomeCandidate>>(
            candidates.OrderByDescending(candidate => candidate.Score).Take(10).ToArray());

        static bool IsFriendlyOwner(string? owner) =>
            string.IsNullOrWhiteSpace(owner) ||
            owner.Contains("yours", StringComparison.OrdinalIgnoreCase) ||
            owner.Contains("your Corp", StringComparison.OrdinalIgnoreCase);
    }

    public Task<IReadOnlyList<AutonomousNearbyPort>> GetPortsWithinHopsAsync(
        int sector,
        int maxHops,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount || maxHops < 0)
        {
            return Task.FromResult<IReadOnlyList<AutonomousNearbyPort>>([]);
        }
        // Breadth-first over the recorded outgoing warps, so the hops are the warps a ship flies from the sector.
        var hops = new Dictionary<int, int> { [sector] = 0 };
        var frontier = new Queue<int>();
        frontier.Enqueue(sector);
        var ports = new List<AutonomousNearbyPort>();
        while (frontier.Count > 0)
        {
            int current = frontier.Dequeue();
            Core.SectorData? data = database.GetSector(current);
            if (data is null)
            {
                continue;
            }
            if (data.SectorPort is { Dead: false, ClassIndex: >= 1 and <= 8 } port)
            {
                ports.Add(new AutonomousNearbyPort(current, port.ClassIndex, hops[current],
                    Amount(port, Core.ProductType.FuelOre), Amount(port, Core.ProductType.Organics), Amount(port, Core.ProductType.Equipment)));
            }
            if (hops[current] >= maxHops)
            {
                continue;
            }
            foreach (ushort warp in data.Warp)
            {
                if (warp > 0 && warp <= database.SectorCount && hops.TryAdd(warp, hops[current] + 1))
                {
                    frontier.Enqueue(warp);
                }
            }
        }
        return Task.FromResult<IReadOnlyList<AutonomousNearbyPort>>(ports);

        // A zero amount with no percentage is a port report never seen, not an empty port.
        static int? Amount(Core.Port port, Core.ProductType product) =>
            port.ProductAmount.TryGetValue(product, out ushort amount) &&
            (amount > 0 || port.ProductPercent.TryGetValue(product, out byte percent) && percent > 0)
                ? amount
                : null;
    }

    public Task<IReadOnlyList<int>> GetEmptyDeadEndsAsync(int sector, int maxHops, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount || maxHops < 0)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }
        var hops = new Dictionary<int, int> { [sector] = 0 };
        var frontier = new Queue<int>();
        frontier.Enqueue(sector);
        var found = new List<int>();
        while (frontier.Count > 0)
        {
            int current = frontier.Dequeue();
            if (database.GetSector(current) is not { } data)
            {
                continue;
            }
            if (current > 10 && current != sector && data.WarpCount <= 1 && data.Warp.Count(warp => warp > 0) == 1 &&
                data.SectorPort is null or { Dead: true } && data.PlanetNames.Count == 0 && data.Fighters.Quantity == 0 &&
                !data.Constellation.Contains("Federation", StringComparison.OrdinalIgnoreCase))
            {
                found.Add(current);
            }
            if (hops[current] >= maxHops)
            {
                continue;
            }
            foreach (ushort warp in data.Warp)
            {
                if (warp > 0 && warp <= database.SectorCount && hops.TryAdd(warp, hops[current] + 1))
                {
                    frontier.Enqueue(warp);
                }
            }
        }
        return Task.FromResult<IReadOnlyList<int>>(found);
    }

    public Task<IReadOnlyList<int>> GetBubbleSectorsDeepestFirstAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }
        foreach (Core.BubbleInfo bubble in Core.ProxyGameOperations.GetBubbles(database, MaximumHomeBubbleSize))
        {
            if (bubble.Gapped || bubble.GateCount != 1 || !bubble.Sectors.Any(member => member == sector))
            {
                continue;
            }
            int[] deepestFirst = bubble.Sectors
                .Where(member => member != bubble.Gate)
                .Select(member => (Sector: (int)member, Hops: database.CalculateShortestPath(bubble.Gate, member).Count))
                .OrderByDescending(entry => entry.Hops)
                .ThenBy(entry => entry.Sector)
                .Select(entry => entry.Sector)
                .ToArray();
            return Task.FromResult<IReadOnlyList<int>>(deepestFirst);
        }
        return Task.FromResult<IReadOnlyList<int>>([]);
    }

    public Task<bool> IsSmallTollSectorAsync(int sector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SectorData? data = sector > 0 && database is not null && sector <= database.SectorCount ? database.GetSector(sector) : null;
        return Task.FromResult(IsSmallTollSector(data));
    }

    public Task<bool> IsSmallRaceGuardSectorAsync(int sector, long ourFighters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        Core.SectorData? data = sector > 0 && database is not null && sector <= database.SectorCount ? database.GetSector(sector) : null;
        return Task.FromResult(data is not null && SectorOwners.IsSmallRaceGuard(data.Fighters.Owner, data.Fighters.Quantity, ourFighters,
            data.MinesArmid.Quantity > 0 && !IsOurs(data.MinesArmid.Owner)));
    }

    private static bool IsSmallTollSector(Core.SectorData? data) => data is not null && SectorOwners.IsSmallToll(
        data.Fighters.Quantity, data.Fighters.FigType == Core.FighterType.Toll,
        data.MinesArmid.Quantity > 0 && !IsOurs(data.MinesArmid.Owner));

    public Task<bool> IsSectorHazardousAsync(
        int sector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || sector < 1 || sector > database.SectorCount)
        {
            return Task.FromResult(false);
        }

        Core.SectorData? sectorData = database.GetSector(sector);
        bool hazardous =
            IsHostile(sectorData?.Fighters) ||
            IsHostile(sectorData?.MinesArmid);
        return Task.FromResult(hazardous);

        static bool IsHostile(Core.SpaceObject? spaceObject) =>
            spaceObject is { Quantity: > 0 } &&
            !IsOurs(spaceObject.Owner);
    }

    public async Task<int?> GetNextSectorTowardNearestRefurbPortAsync(
        int currentSector,
        CancellationToken cancellationToken = default)
    {
        int? target = await GetNearestRefurbPortSectorAsync(currentSector, cancellationToken)
            .ConfigureAwait(false);
        if (target is not { } refurbSector)
        {
            return null;
        }

        IReadOnlyList<int> route = await GetRouteAsync(currentSector, refurbSector, cancellationToken)
            .ConfigureAwait(false);
        return route.Count > 1 ? route[1] : null;
    }

    public Task<int?> GetNearestRefurbPortSectorAsync(
        int currentSector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null ||
            currentSector < 1 ||
            currentSector > database.SectorCount)
        {
            return Task.FromResult<int?>(null);
        }

        int starDockSector = database.DBHeader.StarDock;
        int? bestTarget = starDockSector > 0 && starDockSector <= database.SectorCount
            ? starDockSector
            : null;
        int bestDistance = int.MaxValue;
        if (bestTarget is { } knownDock && knownDock != currentSector)
        {
            IReadOnlyList<int> dockPath = database.CalculateShortestPath(currentSector, knownDock);
            if (dockPath.Count > 1)
            {
                bestDistance = dockPath.Count - 1;
            }
            else
            {
                bestTarget = null;
            }
        }

        for (int candidate = 1; candidate <= database.SectorCount; candidate++)
        {
            if (candidate == currentSector ||
                candidate == starDockSector)
            {
                continue;
            }

            Core.SectorData? sectorData = database.GetSector(candidate);
            if (!IsFresh(sectorData) ||
                sectorData?.SectorPort is not { Dead: false, ClassIndex: 0 })
            {
                continue;
            }

            IReadOnlyList<int> path = database.CalculateShortestPath(currentSector, candidate);
            if (path.Count <= 1)
            {
                continue;
            }

            int distance = path.Count - 1;
            if (distance < bestDistance ||
                (distance == bestDistance &&
                 (bestTarget is null || candidate < bestTarget.Value)))
            {
                bestTarget = candidate;
                bestDistance = distance;
            }
        }

        return Task.FromResult<int?>(
            bestTarget is { } target && target != currentSector
                ? target
                : null);
    }

    public Task<AutonomousPortTradeOpportunity?> GetOpportunityAsync(
        int currentSector,
        int? previousSector,
        int? nextSector,
        GameSnapshot snapshot,
        CancellationToken cancellationToken = default,
        IReadOnlySet<int>? excludedTradeSectors = null,
        TradeProduct? preferredProduct = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (!GameSnapshotValidation.IsValid(snapshot) ||
            snapshot.CurrentSector != currentSector)
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        Core.ModDatabase? database = getDatabase();
        if (database is null)
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        // Nearly broke: Fuel Ore is the cheapest cargo, so it can still be bought (one unit at a time if need be) to
        // rebuild credits.
        if (preferredProduct is null &&
            snapshot.SynchronizedCredits is { } lowCredits &&
            lowCredits < AutonomousTradePolicy.LowCreditFuelOreThreshold)
        {
            preferredProduct = TradeProduct.FuelOre;
        }

        Core.SectorData? current = database.GetSector(currentSector);
        Core.Port? currentPort = current?.SectorPort;
        if (!IsFresh(current))
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        int sectorCount = database.SectorCount;
        if (IsRegularPort(currentPort) &&
            excludedTradeSectors?.Contains(currentSector) != true &&
            PortTradeCompatibility.FindSellableCargo(currentPort!.ClassIndex, snapshot) is { } carriedProduct)
        {
            (TradeProduct? followUpProduct, int? followUpPartnerSector) =
                FindFollowUpBuyPlan(
                    database,
                    current!,
                    nextSector,
                    excludedTradeSectors,
                    preferredProduct,
                    snapshot,
                    carriedProduct);
            var sale = new AutonomousPortTradeOpportunity(currentSector, carriedProduct, SellingExistingCargo: true)
            {
                FollowUpBuyProduct = followUpProduct,
                FollowUpPartnerSector = followUpPartnerSector
            };
            var productType = carriedProduct switch
            {
                TradeProduct.FuelOre => Core.ProductType.FuelOre,
                TradeProduct.Organics => Core.ProductType.Organics,
                _ => Core.ProductType.Equipment
            };
            // A fresh zero is an exhausted buyer, not a missing observation.
            LastBuyer = IsFresh(currentPort.Update) &&
                currentPort.ProductAmount.TryGetValue(productType, out ushort demand)
                ? new BuyerObservation(sale, demand, new DateTimeOffset(currentPort.Update.ToUniversalTime()))
                : null;
            return Task.FromResult<AutonomousPortTradeOpportunity?>(sale);
        }

        if (HasCarriedCargo(snapshot))
        {
            if (previousSector is > 0)
            {
                Core.SectorData? previous = database.GetSector(previousSector.Value);
                Core.Port? previousPort = previous?.SectorPort;
                // Only cargo actually aboard can be sold here; a product merely compatible with the port pair is not.
                TradeProduct? product =
                    excludedTradeSectors?.Contains(previousSector.Value) != true &&
                    IsFresh(previous) &&
                    IsRegularPort(previousPort) &&
                    IsRegularPort(currentPort)
                    ? FindCarriedPairProduct(snapshot, previousPort!.ClassIndex, currentPort!.ClassIndex)
                    : null;
                if (product is { } sellProduct)
                {
                    return Task.FromResult<AutonomousPortTradeOpportunity?>(
                        new AutonomousPortTradeOpportunity(
                            previousSector.Value,
                            sellProduct,
                            SellingExistingCargo: true));
                }
            }

            return Task.FromResult(
                FindNearestCargoBuyerPlan(
                    database,
                    currentSector,
                    nextSector,
                    snapshot,
                    excludedTradeSectors));
        }

        if (snapshot.HoldsEmpty is > 0 &&
            snapshot.SynchronizedCredits is > 0)
        {
            // The Dock Shopper needs holds full of Fuel Ore at StarDock, so any port selling it will do; StarDock is
            // the "partner" the cargo is carried to.
            if (preferredProduct == TradeProduct.FuelOre &&
                snapshot.HoldsEmpty == snapshot.HoldsTotal &&
                IsRegularPort(currentPort) &&
                excludedTradeSectors?.Contains(currentSector) != true &&
                PortTradeCompatibility.SellsProduct(currentPort!.ClassIndex, TradeProduct.FuelOre) &&
                database.DBHeader.StarDock is > 0 and var dockShopperSector &&
                dockShopperSector != currentSector)
            {
                return Task.FromResult<AutonomousPortTradeOpportunity?>(
                    new AutonomousPortTradeOpportunity(
                        dockShopperSector,
                        TradeProduct.FuelOre,
                        SellingExistingCargo: false));
            }

            IReadOnlyList<int> adjacentSectors = current!.Warp
                .Where(destination =>
                    destination > 0 &&
                    destination <= sectorCount &&
                    destination != currentSector)
                .Select(destination => (int)destination)
                .Distinct()
                .OrderBy(destination => destination == nextSector ? 0 : 1)
                .ThenBy(destination => destination)
                .ToArray();

            if (IsRegularPort(currentPort))
            {
                foreach (TradeProduct productPriority in GetTradeProductPriority(preferredProduct, snapshot.SynchronizedCredits, snapshot.HoldsEmpty))
                {
                    foreach (int buyerSector in adjacentSectors)
                    {
                        Core.Port? buyerPort = database.GetSector(buyerSector)?.SectorPort;
                        TradeProduct? product = IsRegularPort(buyerPort)
                            ? PortTradeCompatibility.FindTradeProduct(
                                currentPort!.ClassIndex,
                                buyerPort!.ClassIndex,
                                productPriority)
                            : null;
                        if (product == productPriority)
                        {
                            return Task.FromResult<AutonomousPortTradeOpportunity?>(
                                new AutonomousPortTradeOpportunity(
                                    buyerSector,
                                    productPriority,
                                    SellingExistingCargo: false));
                        }
                    }
                }
            }

            foreach (int sellerSector in adjacentSectors)
            {
                if (excludedTradeSectors?.Contains(sellerSector) == true)
                {
                    continue;
                }

                Core.Port? sellerPort = database.GetSector(sellerSector)?.SectorPort;
                TradeProduct? product = null;
                if (IsRegularPort(sellerPort) && IsRegularPort(currentPort))
                {
                    foreach (TradeProduct productPriority in GetTradeProductPriority(preferredProduct, snapshot.SynchronizedCredits, snapshot.HoldsEmpty))
                    {
                        if (PortTradeCompatibility.FindTradeProduct(
                                sellerPort!.ClassIndex,
                                currentPort!.ClassIndex,
                                productPriority) == productPriority)
                        {
                            product = productPriority;
                            break;
                        }
                    }
                }
                if (product is { } tradeProduct)
                {
                    return Task.FromResult<AutonomousPortTradeOpportunity?>(
                        new AutonomousPortTradeOpportunity(
                            currentSector,
                            tradeProduct,
                            SellingExistingCargo: false)
                        {
                            TradeSector = sellerSector,
                            RouteSector = sellerSector
                        });
                }
            }

            // Before the scanner, a funded agent heads to StarDock instead of starting distant trades; once a scanner is
            // installed, multi-hop pairs are how it keeps earning (adjacent pairs alone are rare).
            bool scannerInstalled = snapshot.DensityScannerInstalled is true || snapshot.HoloScannerInstalled is true;
            if (snapshot.SynchronizedCredits is { } credits &&
                (credits < AutonomousTradePolicy.MinimumScannerUpgradeCredits ||
                 preferredProduct is not null ||
                 scannerInstalled))
            {
                AutonomousPortTradeOpportunity? knownPair = FindNearestTradePlan(
                    database,
                    currentSector,
                    nextSector,
                    excludedTradeSectors,
                    preferredProduct,
                    scannerless: !scannerInstalled,
                    availableCredits: credits,
                    emptyHolds: snapshot.HoldsEmpty);
                if (knownPair is not null)
                {
                    return Task.FromResult<AutonomousPortTradeOpportunity?>(knownPair);
                }
            }
        }

        return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
    }

    public Task<int?> GetNextFedSpaceSweepSectorAsync(
        int currentSector,
        IReadOnlySet<int> visitedSectors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(visitedSectors);
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null || currentSector is < 1 or > 10)
        {
            return Task.FromResult<int?>(null);
        }

        var candidates = Enumerable.Range(1, 10)
            .Where(sector => !visitedSectors.Contains(sector))
            .Select(sector => (Sector: sector, Path: FindFedSpacePath(database, currentSector, sector, 1)))
            .Where(candidate => candidate.Path.Count > 1)
            .OrderBy(candidate => candidate.Path.Count)
            .ThenBy(candidate => candidate.Sector)
            .FirstOrDefault();
        return Task.FromResult<int?>(
            candidates.Path is { Count: > 1 } ? candidates.Path[1] : null);
    }

    public Task<AutonomousPortTradeOpportunity?> GetFedSpaceTradeOpportunityAsync(
        int currentSector,
        int? nextSector,
        GameSnapshot snapshot,
        IReadOnlySet<int> excludedTradeSectors,
        TradeProduct? preferredProduct = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(excludedTradeSectors);
        cancellationToken.ThrowIfCancellationRequested();
        if (currentSector is < 1 or > 10 ||
            snapshot.CurrentSector != currentSector ||
            !GameSnapshotValidation.IsValid(snapshot))
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        Core.ModDatabase? database = getDatabase();
        if (database is null || !IsPortCimFresh())
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        Core.SectorData? current = database.GetSector(currentSector);
        if (!IsFresh(current))
        {
            return Task.FromResult<AutonomousPortTradeOpportunity?>(null);
        }

        if (HasCarriedCargo(snapshot))
        {
            if (excludedTradeSectors.Contains(currentSector) != true &&
                IsRegularPort(current!.SectorPort) &&
                PortTradeCompatibility.FindSellableCargo(current.SectorPort!.ClassIndex, snapshot)
                    is { } carriedProduct)
            {
                (TradeProduct? followUpProduct, int? followUpPartnerSector) =
                    FindFedSpaceFollowUpBuyPlan(
                        database,
                        current,
                        excludedTradeSectors,
                        preferredProduct);
                return Task.FromResult<AutonomousPortTradeOpportunity?>(
                    new AutonomousPortTradeOpportunity(
                        currentSector,
                        carriedProduct,
                        SellingExistingCargo: true)
                    {
                        FollowUpBuyProduct = followUpProduct,
                        FollowUpPartnerSector = followUpPartnerSector
                    });
            }

            AutonomousPortTradeOpportunity? cargoPlan = FindFedSpaceCargoBuyerPlan(
                database,
                currentSector,
                nextSector,
                snapshot,
                excludedTradeSectors);
            return Task.FromResult(cargoPlan);
        }

        AutonomousPortTradeOpportunity? bestPlan = null;
        int bestRouteLength = int.MaxValue;
        int bestPairLength = int.MaxValue;
        int bestProductPriority = int.MaxValue;
        int bestRoutePriority = int.MaxValue;
        int bestSellerSector = int.MaxValue;
        int bestBuyerSector = int.MaxValue;
        for (int sellerSector = 2; sellerSector <= 10; sellerSector++)
        {
            if (excludedTradeSectors.Contains(sellerSector))
            {
                continue;
            }

            Core.SectorData? seller = database.GetSector(sellerSector);
            if (!IsFresh(seller) || !IsRegularPort(seller?.SectorPort))
            {
                continue;
            }

            IReadOnlyList<int> route = FindFedSpacePath(database, currentSector, sellerSector, 1);
            if (route.Count == 0)
            {
                continue;
            }

            for (int buyerSector = 2; buyerSector <= 10; buyerSector++)
            {
                if (buyerSector == sellerSector || excludedTradeSectors.Contains(buyerSector))
                {
                    continue;
                }

                Core.SectorData? buyer = database.GetSector(buyerSector);
                if (!IsFresh(buyer) || !IsRegularPort(buyer?.SectorPort))
                {
                    continue;
                }

                IReadOnlyList<int> pairPath = FindFedSpacePath(database, sellerSector, buyerSector, 2);
                if (pairPath.Count is < 2 or > 4)
                {
                    continue;
                }

                TradeProduct? product = PortTradeCompatibility.FindMostProfitableProduct(
                    seller!.SectorPort!.ClassIndex,
                    buyer!.SectorPort!.ClassIndex,
                    preferredProduct,
                    snapshot.SynchronizedCredits,
                    snapshot.HoldsEmpty);
                if (product is not { } tradeProduct ||
                    !HasTradeStock(seller.SectorPort, tradeProduct, snapshot.HoldsEmpty) ||
                    !HasTradeStock(buyer.SectorPort, tradeProduct, snapshot.HoldsEmpty))
                {
                    continue;
                }

                int routeLength = route.Count - 1;
                int pairLength = pairPath.Count - 1;
                int productPriority =
                    preferredProduct is { } preferred && tradeProduct != preferred ? 1 : 0;
                int routePriority = route.Count > 1 && route[1] == nextSector ? 0 : 1;
                if (productPriority > bestProductPriority ||
                    productPriority == bestProductPriority &&
                    (routeLength > bestRouteLength ||
                     routeLength == bestRouteLength &&
                     (pairLength > bestPairLength ||
                      pairLength == bestPairLength &&
                      (routePriority > bestRoutePriority ||
                       routePriority == bestRoutePriority &&
                       (sellerSector > bestSellerSector ||
                        sellerSector == bestSellerSector &&
                        buyerSector >= bestBuyerSector)))))
                {
                    continue;
                }

                bestProductPriority = productPriority;
                bestRouteLength = routeLength;
                bestPairLength = pairLength;
                bestRoutePriority = routePriority;
                bestSellerSector = sellerSector;
                bestBuyerSector = buyerSector;
                bestPlan = new AutonomousPortTradeOpportunity(
                    buyerSector,
                    tradeProduct,
                    SellingExistingCargo: false)
                {
                    TradeSector = sellerSector == currentSector ? null : sellerSector,
                    RouteSector = sellerSector == currentSector ? null : route[1]
                };
            }
        }

        return Task.FromResult(bestPlan);
    }

    public Task<int?> GetNextSectorTowardFedSpaceTradeTargetAsync(
        int currentSector,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (database is null ||
            currentSector is < 1 or > 10 ||
            targetSector is < 2 or > 10)
        {
            return Task.FromResult<int?>(null);
        }

        IReadOnlyList<int> path = FindFedSpacePath(database, currentSector, targetSector, 1);
        return Task.FromResult<int?>(path.Count > 1 ? path[1] : null);
    }

    public Task<IReadOnlyList<int>> GetFreshAdjacentSectorIdsAsync(
        int? currentSector,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();
        if (currentSector is not > 0 ||
            database is null ||
            currentSector > database.SectorCount)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }

        Core.SectorData? sector = database.GetSector(currentSector.Value);
        if (!IsFresh(sector))
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }

        IReadOnlyList<int> adjacentSectors = sector!.Warp
            .Where(destination =>
                destination > 0 &&
                destination <= database.SectorCount &&
                destination != currentSector.Value)
            .Select(destination => (int)destination)
            .Distinct()
            .Order()
            .ToArray();
        return Task.FromResult(adjacentSectors);
    }

    public Task<IReadOnlyList<AdjacentSectorKnowledge>> GetSectorKnowledgeAsync(
        IReadOnlyList<int> sectorIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sectorIds);
        cancellationToken.ThrowIfCancellationRequested();
        Core.ModDatabase? database = getDatabase();

        IReadOnlyList<AdjacentSectorKnowledge> knowledge = sectorIds
            .Distinct()
            .Select(sectorId =>
            {
                Core.SectorData? sector = database?.GetSector(sectorId);
                if (!IsFresh(sector))
                {
                    return new AdjacentSectorKnowledge(
                        sectorId,
                        ExplorationStatus.Unknown,
                        false,
                        false);
                }

                ExplorationStatus exploration = sector!.Explored switch
                {
                    Core.ExploreType.Yes => ExplorationStatus.Explored,
                    Core.ExploreType.Calc or Core.ExploreType.Density => ExplorationStatus.WarpOnly,
                    _ => ExplorationStatus.Unknown
                };
                return new AdjacentSectorKnowledge(
                    sector.Number,
                    exploration,
                    sector.Warp.Any(destination => destination > 0),
                    sector.SectorPort is not null);
            })
            .ToArray();
        return Task.FromResult(knowledge);
    }

    private static bool IsFresh(Core.SectorData? sector)
    {
        return sector is not null && IsFresh(sector.Update);
    }

    private static bool IsRegularPort(Core.Port? port) =>
        port is { Dead: false, ClassIndex: >= 1 and <= 8 };

    private static IReadOnlyList<int> FindFedSpacePath(
        Core.ModDatabase database,
        int fromSector,
        int toSector,
        int minimumSector)
    {
        if (fromSector < minimumSector || fromSector > 10 ||
            toSector < minimumSector || toSector > 10)
        {
            return [];
        }
        if (fromSector == toSector)
        {
            return [fromSector];
        }

        var queue = new Queue<int>();
        var previous = new Dictionary<int, int>();
        var visited = new HashSet<int> { fromSector };
        queue.Enqueue(fromSector);
        while (queue.TryDequeue(out int current))
        {
            Core.SectorData? sector = database.GetSector(current);
            if (!IsFresh(sector))
            {
                continue;
            }

            foreach (ushort destinationValue in sector!.Warp.Order())
            {
                int destination = destinationValue;
                if (destination < minimumSector ||
                    destination > 10 ||
                    !visited.Add(destination))
                {
                    continue;
                }

                previous[destination] = current;
                if (destination == toSector)
                {
                    var path = new List<int> { toSector };
                    int cursor = toSector;
                    while (cursor != fromSector)
                    {
                        cursor = previous[cursor];
                        path.Add(cursor);
                    }
                    path.Reverse();
                    return path;
                }

                if (!IsFresh(database.GetSector(destination)))
                {
                    continue;
                }

                queue.Enqueue(destination);
            }
        }

        return [];
    }

    private static AutonomousPortTradeOpportunity? FindFedSpaceCargoBuyerPlan(
        Core.ModDatabase database,
        int currentSector,
        int? preferredRouteSector,
        GameSnapshot snapshot,
        IReadOnlySet<int> excludedTradeSectors)
    {
        AutonomousPortTradeOpportunity? bestPlan = null;
        int bestDistance = int.MaxValue;
        int bestRoutePriority = int.MaxValue;
        for (int buyerSector = 2; buyerSector <= 10; buyerSector++)
        {
            if (excludedTradeSectors.Contains(buyerSector))
            {
                continue;
            }

            Core.SectorData? buyer = database.GetSector(buyerSector);
            TradeProduct? product = IsFresh(buyer) && IsRegularPort(buyer?.SectorPort)
                ? PortTradeCompatibility.FindSellableCargo(buyer!.SectorPort!.ClassIndex, snapshot)
                : null;
            if (product is not { } carriedProduct)
            {
                continue;
            }

            IReadOnlyList<int> path = FindFedSpacePath(database, currentSector, buyerSector, 1);
            if (path.Count <= 1)
            {
                continue;
            }

            int distance = path.Count - 1;
            int routePriority = path[1] == preferredRouteSector ? 0 : 1;
            if (distance > bestDistance ||
                distance == bestDistance && routePriority >= bestRoutePriority)
            {
                continue;
            }

            bestDistance = distance;
            bestRoutePriority = routePriority;
            bestPlan = new AutonomousPortTradeOpportunity(
                buyerSector,
                carriedProduct,
                SellingExistingCargo: true)
            {
                TradeSector = buyerSector,
                RouteSector = path[1]
            };
        }

        return bestPlan;
    }

    private static (TradeProduct? Product, int? PartnerSector) FindFedSpaceFollowUpBuyPlan(
        Core.ModDatabase database,
        Core.SectorData seller,
        IReadOnlySet<int> excludedTradeSectors,
        TradeProduct? preferredProduct)
    {
        if (!IsRegularPort(seller.SectorPort))
        {
            return (null, null);
        }

        for (int buyerSector = 2; buyerSector <= 10; buyerSector++)
        {
            if (buyerSector == seller.Number || excludedTradeSectors.Contains(buyerSector))
            {
                continue;
            }

            Core.SectorData? buyer = database.GetSector(buyerSector);
            if (!IsFresh(buyer) || !IsRegularPort(buyer?.SectorPort))
            {
                continue;
            }

            IReadOnlyList<int> pairPath = FindFedSpacePath(database, seller.Number, buyerSector, 2);
            if (pairPath.Count is < 2 or > 4)
            {
                continue;
            }

            TradeProduct? product = PortTradeCompatibility.FindTradeProduct(
                seller.SectorPort!.ClassIndex,
                buyer!.SectorPort!.ClassIndex,
                preferredProduct);
            if (product is { } followUpProduct)
            {
                return (followUpProduct, buyerSector);
            }
        }

        return (null, null);
    }

    private static TradeProduct? FindCarriedPairProduct(GameSnapshot snapshot, int sellerClass, int buyerClass) =>
        PortTradeCompatibility.ValueOrder
            .Where(product =>
                CarriedUnits(snapshot, product) > 0 &&
                PortTradeCompatibility.SellsProduct(sellerClass, product) &&
                PortTradeCompatibility.BuysProduct(buyerClass, product))
            .Cast<TradeProduct?>()
            .FirstOrDefault();

    private static int CarriedUnits(GameSnapshot snapshot, TradeProduct product) => product switch
    {
        TradeProduct.FuelOre => snapshot.FuelOre ?? 0,
        TradeProduct.Organics => snapshot.Organics ?? 0,
        _ => snapshot.Equipment ?? 0
    };

    private static bool HasCarriedCargo(GameSnapshot snapshot) =>
        snapshot.FuelOre is > 0 ||
        snapshot.Organics is > 0 ||
        snapshot.Equipment is > 0;

    /// <summary>
    /// True when the port's last reported quantity of the product (stock for a seller, remaining demand for a buyer)
    /// is enough for a worthwhile load, or when the port has never reported quantities.
    /// </summary>
    internal static bool HasTradeStock(Core.Port port, TradeProduct product, int? emptyHolds)
    {
        if (port.Update == default)
        {
            return true;
        }

        Core.ProductType type = product switch
        {
            TradeProduct.FuelOre => Core.ProductType.FuelOre,
            TradeProduct.Organics => Core.ProductType.Organics,
            _ => Core.ProductType.Equipment
        };
        int minimum = Math.Max(MinimumTradeStock, (emptyHolds ?? 0) / 3);
        return port.ProductAmount.TryGetValue(type, out ushort amount) && amount >= minimum;
    }

    private const int MinimumTradeStock = 10;

    // Shared by the process, like the map: one MTC flies one trader.
    private static volatile IReadOnlyCollection<string> s_mates = [];

    public void SetFriendlyTraders(IReadOnlyCollection<string> traderNames) => s_mates = traderNames.ToArray();

    private static bool IsOurs(string? owner) => SectorOwners.IsFriendly(owner, s_mates);

    /// <summary>A sector holding another player's or an alien's fighters or mines (toll, combat, or damage).</summary>
    private static bool IsHostileSector(Core.ModDatabase database, int sector) =>
        IsHostileSector(database.GetSector(sector));

    private static bool IsHostileSector(Core.SectorData? data)
    {
        return IsHostileObject(data?.Fighters) || IsHostileObject(data?.MinesArmid);

        static bool IsHostileObject(Core.SpaceObject? spaceObject) =>
            spaceObject is { Quantity: > 0 } &&
            !IsOurs(spaceObject.Owner);
    }

    private static AutonomousPortTradeOpportunity? FindNearestTradePlan(
        Core.ModDatabase database,
        int currentSector,
        int? preferredRouteSector,
        IReadOnlySet<int>? excludedTradeSectors,
        TradeProduct? preferredProduct,
        bool scannerless,
        long? availableCredits = null,
        int? emptyHolds = null)
    {
        int starDockSector = database.DBHeader.StarDock;
        var ports = new Dictionary<int, Core.Port>();
        for (int sector = 1; sector <= database.SectorCount; sector++)
        {
            Core.SectorData? sectorData = database.GetSector(sector);
            if (IsFresh(sectorData) &&
                IsRegularPort(sectorData?.SectorPort) &&
                (!scannerless || IsScannerlessSectorAllowed(sector, sectorData, starDockSector)))
            {
                ports[sector] = sectorData!.SectorPort!;
            }
        }

        var fromHere = new ShortestPathTree(database, currentSector);
        AutonomousPortTradeOpportunity? bestPlan = null;
        int bestProductPriority = int.MaxValue;
        double bestProfitPerHop = double.MinValue;
        int bestDistance = int.MaxValue;
        int bestPairDistance = int.MaxValue;
        int bestRoutePriority = int.MaxValue;
        // Nearest seller first: once even the best cargo both ways could not pay as much per hop from there, no farther seller can win. Trying
        // them all took 2 s with 15,000 known ports, and up to 15 s on a busy computer (2026-12-28), before each hop with empty holds.
        long bestTrip = new[] { TradeProduct.FuelOre, TradeProduct.Organics, TradeProduct.Equipment }
            .Max(product => PortTradeCompatibility.EstimateTripProfit(product, availableCredits, emptyHolds));
        foreach ((int sellerSector, Core.Port sellerPort) in ports.OrderBy(port => fromHere.HopsTo(port.Key) ?? int.MaxValue).ThenBy(port => port.Key))
        {
            if (fromHere.HopsTo(sellerSector) is not { } hopsToSeller ||
                bestProductPriority == 0 && 2.0 * bestTrip / (hopsToSeller + 2) < bestProfitPerHop)
            {
                break;
            }
            if (excludedTradeSectors?.Contains(sellerSector) == true)
            {
                continue;
            }

            IReadOnlyDictionary<int, int> reachableBuyers = FindReachablePortDistances(
                database,
                sellerSector,
                ports,
                MaximumPortPairTradeHops,
                scannerless,
                starDockSector);
            if (reachableBuyers.Count == 0)
            {
                continue;
            }

            IReadOnlyList<int> path = fromHere.PathTo(sellerSector);
            if (path.Count == 0 ||
                (sellerSector != currentSector && path.Count <= 1) ||
                path.Skip(1).Any(sector => IsHostileSector(database, sector)) ||
                (scannerless && !IsScannerlessRouteAllowed(database, path, starDockSector)))
            {
                continue;
            }
            int? routeSector = sellerSector == currentSector ? null : path[1];
            int distance = path.Count - 1;
            int routePriority = routeSector == preferredRouteSector ? 0 : 1;

            var fromSeller = new ShortestPathTree(database, sellerSector, MaximumPortPairTradeHops);
            foreach ((int buyerSector, int pairDistance) in reachableBuyers)
            {
                // The attempted set only stops another trade *at* a port; the port just traded at is often the best
                // partner (the other half of a bidirectional pair), so it is not excluded as a buyer.
                if (buyerSector == sellerSector)
                {
                    continue;
                }

                Core.Port buyerPort = ports[buyerSector];
                IReadOnlyList<int> pairPath = fromSeller.PathTo(buyerSector);
                if (pairPath.Count is < 2 or > MaximumPortPairTradeHops + 1 ||
                    pairPath.Any(sector => IsHostileSector(database, sector)) ||
                    (scannerless &&
                     !IsScannerlessRouteAllowed(database, pairPath, starDockSector)))
                {
                    continue;
                }
                TradeProduct? product = PortTradeCompatibility.FindMostProfitableProduct(
                    sellerPort.ClassIndex,
                    buyerPort.ClassIndex,
                    preferredProduct,
                    availableCredits,
                    emptyHolds);
                if (product is not { } tradeProduct ||
                    !HasTradeStock(sellerPort, tradeProduct, emptyHolds) ||
                    !HasTradeStock(buyerPort, tradeProduct, emptyHolds))
                {
                    // A drained seller (or a buyer that has filled its demand) makes the pair worthless even though
                    // the port classes still match; observed: Fuel Ore stock 67 -> 6 -> 1 -> 0 while the loop went on.
                    continue;
                }
                int productPriority =
                    preferredProduct is { } preferred && tradeProduct != preferred ? 1 : 0;
                // Round-trip profit per hop: the cargo carried to the buyer plus the best cargo carried back. A pair
                // that trades Organics one way and Equipment the other earns on both legs and ranks highest.
                long returnProfit = PortTradeCompatibility.FindMostProfitableProduct(
                        buyerPort.ClassIndex,
                        sellerPort.ClassIndex,
                        null,
                        availableCredits,
                        emptyHolds) is { } returnProduct &&
                    HasTradeStock(buyerPort, returnProduct, emptyHolds) &&
                    HasTradeStock(sellerPort, returnProduct, emptyHolds)
                    ? PortTradeCompatibility.EstimateTripProfit(returnProduct, availableCredits, emptyHolds)
                    : 0;
                double profitPerHop =
                    (PortTradeCompatibility.EstimateTripProfit(tradeProduct, availableCredits, emptyHolds) + returnProfit) /
                    (double)Math.Max(1, distance + 2 * pairDistance);

                if (productPriority > bestProductPriority ||
                    (productPriority == bestProductPriority &&
                     (profitPerHop < bestProfitPerHop ||
                      (profitPerHop == bestProfitPerHop &&
                       (distance > bestDistance ||
                        (distance == bestDistance &&
                         (pairDistance > bestPairDistance ||
                          (pairDistance == bestPairDistance && routePriority >= bestRoutePriority))))))))
                {
                    continue;
                }

                bestProductPriority = productPriority;
                bestProfitPerHop = profitPerHop;
                bestDistance = distance;
                bestPairDistance = pairDistance;
                bestRoutePriority = routePriority;
                bestPlan = new AutonomousPortTradeOpportunity(
                    buyerSector,
                    tradeProduct,
                    SellingExistingCargo: false)
                {
                    TradeSector = sellerSector,
                    RouteSector = routeSector
                };
            }
        }

        return bestPlan;
    }

    private static IReadOnlyDictionary<int, int> FindReachablePortDistances(
        Core.ModDatabase database,
        int sellerSector,
        IReadOnlyDictionary<int, Core.Port> ports,
        int maximumHops,
        bool scannerless,
        int starDockSector)
    {
        var distances = new Dictionary<int, int>();
        var visited = new HashSet<int> { sellerSector };
        var pending = new Queue<(int Sector, int Distance)>();
        pending.Enqueue((sellerSector, 0));

        while (pending.TryDequeue(out (int Sector, int Distance) current) &&
               current.Distance < maximumHops)
        {
            Core.SectorData? currentData = database.GetSector(current.Sector);
            if (!IsFresh(currentData))
            {
                continue;
            }

            foreach (ushort destination in currentData!.Warp)
            {
                int nextSector = destination;
                if (nextSector < 1 ||
                    nextSector > database.SectorCount ||
                    !visited.Add(nextSector))
                {
                    continue;
                }
                Core.SectorData? nextData = database.GetSector(nextSector);
                if (scannerless && !IsScannerlessSectorAllowed(nextSector, nextData, starDockSector))
                {
                    continue;
                }

                int nextDistance = current.Distance + 1;
                if (ports.ContainsKey(nextSector))
                {
                    distances[nextSector] = nextDistance;
                }

                if (nextDistance < maximumHops && IsFresh(nextData))
                {
                    pending.Enqueue((nextSector, nextDistance));
                }
            }
        }

        return distances;
    }

    private static bool IsScannerlessRouteAllowed(
        Core.ModDatabase database,
        IReadOnlyList<int> route,
        int starDockSector) =>
        route.All(sector =>
            IsScannerlessSectorAllowed(sector, database.GetSector(sector), starDockSector));

    private static bool IsScannerlessSectorAllowed(
        int sector,
        Core.SectorData? sectorData,
        int starDockSector) =>
        sector != 99 &&
        (sector is >= 1 and <= 10 ||
         sector == starDockSector ||
         IsFresh(sectorData) && sectorData!.Explored == Core.ExploreType.Yes);

    private static AutonomousPortTradeOpportunity? FindNearestCargoBuyerPlan(
        Core.ModDatabase database,
        int currentSector,
        int? preferredRouteSector,
        GameSnapshot snapshot,
        IReadOnlySet<int>? excludedTradeSectors)
    {
        var fromHere = new ShortestPathTree(database, currentSector);
        AutonomousPortTradeOpportunity? bestPlan = null;
        int bestDistance = int.MaxValue;
        int bestRoutePriority = int.MaxValue;
        for (int buyerSector = 1; buyerSector <= database.SectorCount; buyerSector++)
        {
            if (buyerSector == currentSector ||
                excludedTradeSectors?.Contains(buyerSector) == true)
            {
                continue;
            }

            Core.SectorData? buyerData = database.GetSector(buyerSector);
            Core.Port? buyerPort = buyerData?.SectorPort;
            TradeProduct? product = IsFresh(buyerData) && IsRegularPort(buyerPort)
                ? PortTradeCompatibility.FindSellableCargo(buyerPort!.ClassIndex, snapshot)
                : null;
            if (product is not { } carriedProduct)
            {
                continue;
            }

            IReadOnlyList<int> path = fromHere.PathTo(buyerSector);
            if (path.Count <= 1)
            {
                continue;
            }

            int routeSector = path[1];
            int distance = path.Count - 1;
            int routePriority = routeSector == preferredRouteSector ? 0 : 1;
            if (distance > bestDistance ||
                (distance == bestDistance && routePriority >= bestRoutePriority))
            {
                continue;
            }

            bestDistance = distance;
            bestRoutePriority = routePriority;
            bestPlan = new AutonomousPortTradeOpportunity(
                buyerSector,
                carriedProduct,
                SellingExistingCargo: true)
            {
                TradeSector = buyerSector,
                RouteSector = routeSector
            };
        }

        return bestPlan;
    }

    private static (TradeProduct? Product, int? PartnerSector) FindFollowUpBuyPlan(
        Core.ModDatabase database,
        Core.SectorData currentSector,
        int? preferredPartnerSector,
        IReadOnlySet<int>? excludedTradeSectors,
        TradeProduct? preferredProduct,
        GameSnapshot snapshot,
        TradeProduct soldProduct)
    {
        Core.Port? sellerPort = currentSector.SectorPort;
        if (!IsRegularPort(sellerPort))
        {
            return (null, null);
        }

        // Credits and holds once the carried cargo is sold, so the follow-up product is chosen for what the ship can
        // actually buy here (a sale usually makes Equipment or Organics affordable).
        int soldUnits = soldProduct switch
        {
            TradeProduct.FuelOre => snapshot.FuelOre ?? 0,
            TradeProduct.Organics => snapshot.Organics ?? 0,
            _ => snapshot.Equipment ?? 0
        };
        (int soldUnitCost, int soldUnitMargin) = PortTradeCompatibility.TypicalEconomics(soldProduct);
        long? creditsAfterSale = snapshot.SynchronizedCredits is { } credits
            ? credits + (long)soldUnits * (soldUnitCost + soldUnitMargin)
            : null;
        int? emptyHoldsAfterSale = snapshot.HoldsEmpty is { } empty ? empty + soldUnits : null;

        bool scannerless = snapshot.DensityScannerInstalled is not true && snapshot.HoloScannerInstalled is not true;
        int starDockSector = database.DBHeader.StarDock;
        var ports = new Dictionary<int, Core.Port>();
        for (int sector = 1; sector <= database.SectorCount; sector++)
        {
            Core.SectorData? sectorData = database.GetSector(sector);
            if (sector != currentSector.Number &&
                IsFresh(sectorData) &&
                IsRegularPort(sectorData?.SectorPort) &&
                (!scannerless || IsScannerlessSectorAllowed(sector, sectorData, starDockSector)))
            {
                ports[sector] = sectorData!.SectorPort!;
            }
        }

        IReadOnlyDictionary<int, int> partners = FindReachablePortDistances(
            database,
            currentSector.Number,
            ports,
            MaximumPortPairTradeHops,
            scannerless,
            starDockSector);
        TradeProduct? bestProduct = null;
        int? bestPartner = null;
        int bestProductPriority = int.MaxValue;
        double bestProfitPerHop = double.MinValue;
        int bestPartnerPriority = int.MaxValue;
        int bestDistance = int.MaxValue;
        foreach ((int partnerSector, int distance) in partners.OrderBy(pair => pair.Key))
        {
            TradeProduct? product = PortTradeCompatibility.FindMostProfitableProduct(
                sellerPort!.ClassIndex,
                ports[partnerSector].ClassIndex,
                preferredProduct,
                creditsAfterSale,
                emptyHoldsAfterSale);
            if (product is not { } tradeProduct ||
                !HasTradeStock(sellerPort, tradeProduct, emptyHoldsAfterSale) ||
                !HasTradeStock(ports[partnerSector], tradeProduct, emptyHoldsAfterSale))
            {
                continue;
            }

            int productPriority = preferredProduct is { } preferred && tradeProduct != preferred ? 1 : 0;
            // Round trip: also count what the partner sells that this port buys, so a two-way pair wins.
            long returnProfit = PortTradeCompatibility.FindMostProfitableProduct(
                    ports[partnerSector].ClassIndex,
                    sellerPort.ClassIndex,
                    null,
                    creditsAfterSale,
                    emptyHoldsAfterSale) is { } returnProduct
                ? PortTradeCompatibility.EstimateTripProfit(returnProduct, creditsAfterSale, emptyHoldsAfterSale)
                : 0;
            double profitPerHop =
                (PortTradeCompatibility.EstimateTripProfit(tradeProduct, creditsAfterSale, emptyHoldsAfterSale) + returnProfit) /
                (double)Math.Max(1, 2 * distance);
            int partnerPriority = partnerSector == preferredPartnerSector ? 0 : 1;
            if (productPriority > bestProductPriority ||
                productPriority == bestProductPriority &&
                (profitPerHop < bestProfitPerHop ||
                 profitPerHop == bestProfitPerHop &&
                 (partnerPriority > bestPartnerPriority ||
                  partnerPriority == bestPartnerPriority && distance >= bestDistance)))
            {
                continue;
            }

            bestProductPriority = productPriority;
            bestProfitPerHop = profitPerHop;
            bestPartnerPriority = partnerPriority;
            bestDistance = distance;
            bestProduct = tradeProduct;
            bestPartner = partnerSector;
        }

        return (bestProduct, bestPartner);
    }

    private static IReadOnlyList<TradeProduct> GetTradeProductPriority(
        TradeProduct? preferredProduct,
        long? availableCredits = null,
        int? emptyHolds = null) =>
        PortTradeCompatibility.RankByProfit(preferredProduct, availableCredits, emptyHolds);

    private static bool IsFresh(DateTime observedAt)
    {
        if (observedAt == DateTime.MinValue)
        {
            return false;
        }

        DateTimeOffset observedAtUtc = new(observedAt.ToUniversalTime());
        TimeSpan age = DateTimeOffset.UtcNow - observedAtUtc;
        return age >= TimeSpan.Zero && age <= MaximumSectorDataAge;
    }

}
