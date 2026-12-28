using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using MTC;
using TWXProxy.Core;

/// <summary>The trade search must answer in well under a second on a full map: it held ships at a good Command prompt for 13-30 s a hop.</summary>
public sealed class TradeSearchSpeedTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("trade-search-").FullName;
    private ModDatabase? _database;

    public void Dispose()
    {
        _database?.CloseDatabase();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void PathTreeReturnsTheSamePathsAsTheDatabaseSearch()
    {
        // Sparse one-way warps, so some sectors are out of reach and many have several equally short paths.
        ModDatabase database = Map(400, seed: 5, warpsPerSector: 2);
        int reached = 0;
        for (int from = 1; from <= 400; from += 37)
        {
            var tree = new ShortestPathTree(database, from);
            for (int to = 1; to <= 400; to++)
            {
                List<int> expected = database.CalculateShortestPath(from, to);
                Assert.Equal(expected, tree.PathTo(to));
                Assert.Equal(expected.Count == 0 ? null : expected.Count - 1, tree.HopsTo(to));
                reached += expected.Count > 0 ? 1 : 0;
            }
        }
        Assert.InRange(reached, 1000, 11 * 400 - 1);
    }

    [Fact]
    public void PathTreeStopsAtTheHopLimitAndToleratesABadOrigin()
    {
        ModDatabase database = Map(400, seed: 5, warpsPerSector: 2);
        var near = new ShortestPathTree(database, 1, maximumHops: 3);
        for (int to = 1; to <= 400; to++)
        {
            List<int> expected = database.CalculateShortestPath(1, to);
            Assert.Equal(expected.Count > 4 ? [] : expected, near.PathTo(to));
        }
        Assert.Empty(new ShortestPathTree(database, 0).PathTo(1));
        Assert.Empty(new ShortestPathTree(database, 401).PathTo(401));
    }

    [Fact]
    public async Task TradeSearchOnAFullMapDoesNotHoldTheShip()
    {
        ModDatabase database = Map(30_000, seed: 9, warpsPerSector: 4);
        for (int sector = 2; sector <= 30_000; sector += 2)
        {
            database.GetSector(sector)!.SectorPort = new TWXProxy.Core.Port { Name = $"Port {sector}", ClassIndex = (byte)(sector / 2 % 8 + 1) };
        }
        var provider = new MtcFreshAdjacentSectorProvider(() => database);
        // Searching the map again for each port takes minutes here; one pass takes a fraction of a second.
        foreach (bool carryingCargo in new[] { true, false })
        {
            var snapshot = new GameSnapshot(1, 5_000_000, 1_000, null, DateTimeOffset.UtcNow)
            {
                HoldsTotal = 175, HoldsEmpty = carryingCargo ? 20 : 175, FuelOre = carryingCargo ? 155 : 0, Organics = 0, Equipment = 0,
                HoloScannerInstalled = true, DensityScannerInstalled = true
            };
            AutonomousPortTradeOpportunity? plan = await Task.Run(() => provider.GetOpportunityAsync(1, null, null, snapshot))
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.NotNull(plan);
            Assert.Equal(carryingCargo, plan.SellingExistingCargo);
            List<int> route = database.CalculateShortestPath(1, plan.TradeSector!.Value);
            Assert.Equal(route[1], plan.RouteSector);
        }
    }

    [Fact]
    public void ASmallTollIsPaidRatherThanWalkedRoundForLong()
    {
        // 1-2-3-9 with a toll in 2 and 3, or round by 11..20; 30 is closed.
        var warps = new Dictionary<int, int[]> { [1] = [2, 11, 30], [2] = [3], [3] = [9], [30] = [9], [20] = [9] };
        for (int sector = 11; sector < 20; sector++)
        {
            warps[sector] = [sector + 1];
        }
        IReadOnlyList<int> Way(int toll) => TollRoute.Find(1, 9, sector => warps.GetValueOrDefault(sector) ?? [],
            sector => sector == 30 ? null : sector is 2 or 3 ? toll : 1);
        Assert.Equal([1, 2, 3, 9], Way(TollRoute.TollHops)); // 9 against 11
        Assert.Equal(12, Way(6).Count);
        Assert.Equal([9], TollRoute.Find(9, 9, _ => [], _ => 1));
        Assert.Empty(TollRoute.Find(9, 1, sector => warps.GetValueOrDefault(sector) ?? [], _ => 1));
    }

    [Fact]
    public async Task OnAMapWithoutTollsTheRouteIsTheClearOne()
    {
        ModDatabase database = Map(2_000, seed: 5, warpsPerSector: 3);
        var provider = new MtcFreshAdjacentSectorProvider(() => database);
        foreach (int to in new[] { 40, 400, 1_234 })
        {
            IReadOnlyList<int> clear = await provider.GetRouteAvoidingAsync(1, to, new HashSet<int>());
            Assert.Equal(clear, await provider.GetRoutePayingTollsAsync(1, to, new HashSet<int>()));
            Assert.NotEmpty(clear);
        }
        // A rival's one toll fighter on the clear way: closed to the one, a price to the other.
        IReadOnlyList<int> way = await provider.GetRouteAvoidingAsync(1, 1_234, new HashSet<int>());
        foreach (int hop in way.Skip(1).SkipLast(1))
        {
            database.GetSector(hop)!.Fighters = new SpaceObject { Quantity = 1, Owner = "MirisBrenix", FigType = FighterType.Toll };
        }
        IReadOnlyList<int> paying = await provider.GetRoutePayingTollsAsync(1, 1_234, new HashSet<int>());
        IReadOnlyList<int> round = await provider.GetRouteAvoidingAsync(1, 1_234, new HashSet<int>());
        Assert.NotEmpty(paying);
        Assert.True(round.Count == 0 || paying.Count <= round.Count);
        Assert.Empty(paying.Intersect([way[1]]).Where(_ => round.Count > 0 && round.Count <= way.Count)); // a way round as short is taken
        // A sector to stay out of is not entered for any price.
        Assert.DoesNotContain(way[1], await provider.GetRoutePayingTollsAsync(1, 1_234, new HashSet<int> { way[1] }));
    }

    [Fact]
    public void TheFirstCitadelsGoodsAreBoughtWithLess()
    {
        Assert.True(349_040 >= AutonomousTestWorker.MassUpgradePurse(firstCitadel: true));
        Assert.True(349_040 < AutonomousTestWorker.MassUpgradePurse(firstCitadel: false));
    }

    [Fact]
    public void APromptWaitCountsFromItsStartWhileItIsStillSeen()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        Assert.Equal(start, AutonomousTestWorker.FreshPromptWaitStart(null, DateTimeOffset.MinValue, start));
        Assert.Equal(start, AutonomousTestWorker.FreshPromptWaitStart(start, start.AddMinutes(4), start.AddMinutes(4).AddSeconds(5)));
    }

    [Fact]
    public void TwoShortPromptWaitsMinutesApartAreNotOneLongWait()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        DateTimeOffset later = start.AddMinutes(6);
        Assert.Equal(later, AutonomousTestWorker.FreshPromptWaitStart(start, start.AddSeconds(1), later));
    }

    private ModDatabase Map(int sectors, int seed, int warpsPerSector)
    {
        var random = new Random(seed);
        var database = new ModDatabase();
        // Created whole: saving 30,000 sectors one at a time takes half a minute.
        database.CreateDatabase(Path.Combine(_folder, "map.xdb"), new DataHeader { Sectors = sectors });
        _database = database;
        for (int number = 1; number <= sectors; number++)
        {
            SectorData sector = database.GetSector(number)!;
            sector.Explored = ExploreType.Yes;
            sector.Update = DateTime.Now;
            for (int index = 0; index < warpsPerSector; index++)
            {
                sector.Warp[index] = (ushort)random.Next(1, sectors + 1);
            }
        }
        return database;
    }
}