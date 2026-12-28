using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

// ------------------------------------------------------------------------------------------------------------
// Planetary trading (user, 2026-12-05: "TWAP planets can warp to SBB ports, upgrade them enough to sell off their
// inventory, then upgrade the Fuel Ore and dump the fuel to the planet and move on. There should be multiple scripts
// with similar planetary trading"). The CEO's citadel planet TransWarps to a port (its citadel's Planetary TransWarp,
// located by one of our fighters there), trades its surplus Organics and Equipment through the planetary trade
// agreement, buys Fuel Ore for itself, and TransWarps home. Ports that buy too little are invested in first.
// The ship lays the locating beam, and goes where the planet is. A run pauses whenever an escort, swap, distress call or
// strike takes the ship, and picks up where it left off.
// ------------------------------------------------------------------------------------------------------------

public sealed partial class AutonomousTestWorker
{
    private enum PlanetTradeStage { None, ShipToPort, PlanetToPort, AtPort, BuyFuel, DumpFuel, NextPort, PlanetHome }

    private static readonly TimeSpan PlanetTradeInterval = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan PlanetTradeIdleInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan PlanetTradeGiveUpAfter = TimeSpan.FromMinutes(120);
    private static readonly TimeSpan PlanetTradeNoDriveHold = TimeSpan.FromHours(24);
    private static readonly TimeSpan PlanetTradePortHold = TimeSpan.FromHours(6);
    private const long PlanetTradeWorkingFundsMinimum = 2_000_000;
    private const long PlanetTradeWorkingFunds = 5_000_000;
    private const long PlanetTradeTreasuryReserve = 20_000_000;
    private DateTimeOffset _nextTradeFundsAt = DateTimeOffset.MinValue;
    /// <summary>Port upgrade units (ten Fuel Ore each) bought to fuel a planet stranded at an emptied port.</summary>
    private const int PlanetTradeRescueUpgradeUnits = 300;
    private bool _planetTradeRescueUpgraded;
    /// <summary>How old a deployed-fighter scan (G) may be and still tell where our grid fighters are laid.</summary>
    private static readonly TimeSpan DeployedGridScanMaxAge = TimeSpan.FromHours(2);
    private const int PlanetTradeMaximumAttempts = 3;
    /// <summary>Hold loads of Fuel Ore bought and left on the planet in one run, at most.</summary>
    // User, 2026-12-08: a fully upgraded Sxx port is emptied onto the planet, load after load (10 times the trading range).
    private const int PlanetTradeMaximumFuelLoads = 200;

    /// <summary>
    /// A port is visited once a day (user, 2026-12-08): it needs the time to restock its goods and reset its buying power, so the planet
    /// works down a list of targets instead of returning to the best one. Shared by the corp through a file, kept across restarts.
    /// </summary>
    private static readonly TimeSpan PlanetTradePortRest = TimeSpan.FromHours(24);

    private static string PlanetTradeVisitsPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "planet-trade-port-visits.txt");

    private static Dictionary<int, DateTimeOffset> ReadPlanetTradeVisits()
    {
        var visits = new Dictionary<int, DateTimeOffset>();
        try
        {
            if (System.IO.File.Exists(PlanetTradeVisitsPath))
            {
                foreach (string line in System.IO.File.ReadAllLines(PlanetTradeVisitsPath))
                {
                    string[] parts = line.Split('|');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int port) &&
                        DateTimeOffset.TryParse(parts[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset at) &&
                        DateTimeOffset.UtcNow - at < PlanetTradePortRest)
                    {
                        visits[port] = at;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return visits;
    }

    private static IEnumerable<int> PortsRestingFromPlanetTrade() => ReadPlanetTradeVisits().Keys;

    /// <summary>
    /// A failed port stays held for <see cref="PlanetTradePortHold"/> across restarts (01 flew to port 14175 at 03:00, lost the route at 03:18, and after
    /// the restart planned the same port again at 03:35, 2026-12-09): it is recorded as a visit that has 6 hours of its 24-hour rest left.
    /// </summary>
    private static void HoldPlanetTradePortAcrossRestarts(int port)
    {
        try
        {
            Dictionary<int, DateTimeOffset> visits = ReadPlanetTradeVisits();
            DateTimeOffset heldVisit = DateTimeOffset.UtcNow - (PlanetTradePortRest - PlanetTradePortHold);
            if (visits.TryGetValue(port, out DateTimeOffset existing) && existing >= heldVisit)
            {
                return;
            }
            visits[port] = heldVisit;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlanetTradeVisitsPath)!);
            System.IO.File.WriteAllLines(PlanetTradeVisitsPath, visits.Select(pair => $"{pair.Key}|{pair.Value:O}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void MarkPlanetTradePortVisited(int port)
    {
        try
        {
            Dictionary<int, DateTimeOffset> visits = ReadPlanetTradeVisits();
            visits[port] = DateTimeOffset.UtcNow;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlanetTradeVisitsPath)!);
            System.IO.File.WriteAllLines(PlanetTradeVisitsPath, visits.Select(pair => $"{pair.Key}|{pair.Value:O}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The planet walks from port to port (user, 2026-12-08: "10-15 ports in a row that count as a 24 hour trade route"): each port rests 24 hours,
    // so a walk uses the nearest ports that still hold something to sell or buy for the planet, and ends when none is left or the chain is long enough.
    private const int PlanetTradeMaximumChain = 15;
    private int _planetTradeFrom;
    private int _planetTradeChain;
    private DateTimeOffset _nextTradeRouteNoteAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPlanetAwayCheckAt = DateTimeOffset.MinValue;

    private static string PlanetAwayPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "planet-trade-away.txt");

    private static void WritePlanetAway(string planet, int number, int port)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlanetAwayPath)!);
            System.IO.File.WriteAllText(PlanetAwayPath, $"{planet}|{number}|{port}|{DateTimeOffset.UtcNow:O}");
            _planetAwayCachedAt = DateTimeOffset.MinValue;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // the run still returns the planet; only restart recovery is lost
        }
    }

    // Where the planet last was before a warp whose dialog ended unreadable: when it is not at the sector the marker names, it
    // never left (Farm 5, 2026-12-10 02:49-03:03: the marker named the next port, the planet still sat at the last one, and the
    // neighbour search drifted 9 sectors away on each recovery).
    private static string PlanetAltPath => System.IO.Path.ChangeExtension(PlanetAwayPath, ".alt.txt");

    private static void WritePlanetAlt(int sector)
    {
        try
        {
            System.IO.File.WriteAllText(PlanetAltPath, sector.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int? ReadPlanetAlt()
    {
        try
        {
            return System.IO.File.Exists(PlanetAltPath) && int.TryParse(System.IO.File.ReadAllText(PlanetAltPath).Trim(), out int alt) ? alt : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The TransWarp reserve parked on the planet for the buy-and-dump loop: held only in memory, a restart left it on the planet and
    // the ship without the fuel to jump.
    private static string PlanetReservePath => System.IO.Path.ChangeExtension(PlanetAwayPath, ".reserve.txt");

    private static void WritePlanetReserve(int parked)
    {
        try
        {
            if (parked > 0)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlanetReservePath)!);
                System.IO.File.WriteAllText(PlanetReservePath, parked.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                System.IO.File.Delete(PlanetReservePath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int ReadPlanetReserve()
    {
        try
        {
            return System.IO.File.Exists(PlanetReservePath) &&
                   int.TryParse(System.IO.File.ReadAllText(PlanetReservePath).Trim(), out int parked) ? parked : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void ClearPlanetAway()
    {
        try
        {
            System.IO.File.Delete(PlanetAltPath);
            System.IO.File.Delete(PlanetReservePath);
            System.IO.File.Delete(PlanetAwayPath);
            _planetAwayCachedAt = DateTimeOffset.MinValue;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static (string Planet, int Number, int Port)? _planetAwayCached;
    private static DateTimeOffset _planetAwayFileAt = DateTimeOffset.MinValue;
    private bool _planetWarpUncertain;

    /// <summary>
    /// A planet out longer than this no longer moves the corp's home to it: the CEO's yard, parked ships and treasury errands stay at the base
    /// (Farm 3 sat out at 14114 from 09:04, and Farm 2 for 25 minutes at 22817 from 11:41 and the CEO shuttled between StarDock and the planet's sector for over an hour, never reaching
    /// its parked ships, so no recovery ran and 05's treasury errand found no lander).
    /// </summary>
    private static readonly TimeSpan PlanetAwayHomeMaximumAge = TimeSpan.FromMinutes(12);

    /// <summary>Where the home planet waits while it is out and the corp still follows it: null once the planet has been out too long.</summary>
    private static (string Planet, int Number, int Port)? CurrentPlanetAwayForHome()
    {
        var away = CurrentPlanetAway();
        return away is not null && DateTimeOffset.UtcNow - _planetAwayFileAt <= PlanetAwayHomeMaximumAge ? away : null;
    }
    private static DateTimeOffset _planetAwayCachedAt = DateTimeOffset.MinValue;

    /// <summary>Where the home planet waits while it is out, read at most every two seconds (home is asked for many times a cycle).</summary>
    private static (string Planet, int Number, int Port)? CurrentPlanetAway()
    {
        if (DateTimeOffset.UtcNow - _planetAwayCachedAt > TimeSpan.FromSeconds(2))
        {
            _planetAwayCached = ReadPlanetAway();
            _planetAwayCachedAt = DateTimeOffset.UtcNow;
            _planetAwayFileAt = _planetAwayCached is null ? DateTimeOffset.MinValue : new DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(PlanetAwayPath), TimeSpan.Zero);
        }
        return _planetAwayCached;
    }

    private static (string Planet, int Number, int Port)? ReadPlanetAway()
    {
        try
        {
            if (!System.IO.File.Exists(PlanetAwayPath))
            {
                return null;
            }
            string[] parts = System.IO.File.ReadAllText(PlanetAwayPath).Trim().Split('|');
            return parts.Length >= 3 && int.TryParse(parts[1], out int number) && int.TryParse(parts[2], out int port)
                ? (parts[0], number, port)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private PlanetTradeStage _planetTradeStage = PlanetTradeStage.None;
    private PlanetTradePlan? _planetTrade;
    private DateTimeOffset _planetTradeStartedAt;
    private DateTimeOffset _nextPlanetTradeAt;
    private int _planetTradeAt;
    private int _planetTradeAttempts;
    private readonly Dictionary<string, DateTimeOffset> _planetTradeNoDriveUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, DateTimeOffset> _planetTradePortSkippedUntil = [];
    private readonly List<string> _planetTradeNotes = [];
    private DateTimeOffset _nextPlanetTradeHomeTripAt = DateTimeOffset.MinValue;

    // Fuel Ore the ship buys at the port and leaves on the planet, one hold load at a time.
    private int _planetTradeFuelLeft;
    private int _planetTradeFuelAboard;
    private int _planetTradeFuelDelivered;
    private int _planetTradeFuelLoads;
    // Our grid fighters as the last deployed-fighter scan (G) saw them, and when it ran.
    private HashSet<int> _deployedGridSectors = [];
    private DateTimeOffset _deployedGridScanAt = DateTimeOffset.MinValue;

    /// <summary>Records a deployed-fighter scan: the sectors that hold our grid fighters, as of now.</summary>
    internal void RecordDeployedGridScan(IEnumerable<int> sectors)
    {
        _deployedGridSectors = sectors.ToHashSet();
        _deployedGridScanAt = DateTimeOffset.UtcNow;
        if (_deployedGridSectors.Count > 0)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(GridFighterSectorsPath)!);
                System.IO.File.WriteAllLines(GridFighterSectorsPath, _deployedGridSectors.Select(sector => sector.ToString()));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string GridFighterSectorsPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "grid-fighter-sectors.txt");

    private HashSet<int>? _sharedFighterSectors;
    private DateTimeOffset _sharedFighterSectorsReadAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Sectors that hold the corp's fighters: this ship's own scan plus the last scan any member wrote (the strike members scan; the CEO does
    /// not, since the full dump drops its session).
    /// </summary>
    private IReadOnlySet<int> KnownFighterSectors()
    {
        if (_sharedFighterSectors is null || DateTimeOffset.UtcNow - _sharedFighterSectorsReadAt > TimeSpan.FromMinutes(10))
        {
            var sectors = new HashSet<int>();
            try
            {
                if (System.IO.File.Exists(GridFighterSectorsPath))
                {
                    foreach (string line in System.IO.File.ReadLines(GridFighterSectorsPath))
                    {
                        if (int.TryParse(line, out int sector))
                        {
                            sectors.Add(sector);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            _sharedFighterSectors = sectors;
            _sharedFighterSectorsReadAt = DateTimeOffset.UtcNow;
        }
        if (_deployedGridSectors.Count == 0)
        {
            return _sharedFighterSectors;
        }
        var all = new HashSet<int>(_sharedFighterSectors);
        all.UnionWith(_deployedGridSectors);
        return all;
    }

    private async Task<AutonomousTestActionResult?> TryRunPlanetTradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (_fuelDepotStage != "None" && allowGameActions && !TowActive && _team.CaughtUp &&
            currentSector is { } depotSector && (_team.BaseHomeSector ?? _home?.HomeSector) is { } depotHome &&
            situation.Snapshot is { } depotSnapshot && IsCommandPromptEligible(situation) &&
            await TryStockColonisingFuelAsync(currentAgentId, sessionState, situation, depotSnapshot, depotSector, depotHome, cancellationToken)
                .ConfigureAwait(false) is { } depotResult)
        {
            return depotResult;
        }
        if (!allowGameActions ||
            !CeoFreeToHunt ||
            !_team.CaughtUp ||
            TowActive ||
            _flyingInterdictorHunter ||
            currentSector is not { } sector ||
            (_team.BaseHomeSector ?? _home?.HomeSector) is not { } home ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null ||
            !IsCommandPromptEligible(situation) ||
            // The sell-off carries the same holds and runs its own planet moves: one planet routine at a time.
            _sellOffStage != SellOffStage.None ||
            _fuelDepotStage != "None")
        {
            GateBlocked("RunPlanetTrade",
                _sellOffStage != SellOffStage.None ? "sell-off in progress"
                : _fuelDepotStage != "None" ? "fuel depot run in progress"
                : PlanetRoutineGate(currentAgentId, currentSector, situation));
            return null;
        }
        if (_planetTradeStage != PlanetTradeStage.None && _planetTrade is { } running &&
            DateTimeOffset.UtcNow - _planetTradeStartedAt > PlanetTradeGiveUpAfter)
        {
            _planetTradeNotes.Add($"gave up after {PlanetTradeGiveUpAfter.TotalMinutes:N0} min");
            _planetTradePortSkippedUntil[running.Port.Sector] = DateTimeOffset.UtcNow + PlanetTradePortHold;
            HoldPlanetTradePortAcrossRestarts(running.Port.Sector);
            if (_planetTradeAt == home)
            {
                return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            _planetTradeStage = PlanetTradeStage.PlanetHome;
        }

        try
        {
            return _planetTradeStage switch
            {
                PlanetTradeStage.None => await StartPlanetTradeAsync(currentAgentId, sessionState, situation, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.ShipToPort => await ShipToPlanetTradePortAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.PlanetToPort => await PlanetTradeWarpToPortAsync(currentAgentId, sessionState, situation, sector, _planetTradeFrom, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.AtPort => await TradeAtPlanetTradePortAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.BuyFuel => await BuyPlanetTradeFuelAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.DumpFuel => await DumpPlanetTradeFuelAsync(currentAgentId, sessionState, situation, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.NextPort => await PlanetTradeNextPortAsync(currentAgentId, sessionState, situation, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false),
                _ => await PlanetTradeWarpHomeAsync(currentAgentId, sessionState, situation, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false)
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Planet trade ({Stage}) failed for agent {AgentId}.", _planetTradeStage, currentAgentId);
            _planetTradeNotes.Add($"{_planetTradeStage} failed: {exception.Message}");
            if (_planetTrade is { } failed)
            {
                _planetTradePortSkippedUntil[failed.Port.Sector] = DateTimeOffset.UtcNow + PlanetTradePortHold;
                HoldPlanetTradePortAcrossRestarts(failed.Port.Sector);
            }
            _planetTradeAttempts++;
            // A planet that already left home is brought back (up to a few tries); before that, nothing is undone.
            if (_planetTradeStage is PlanetTradeStage.AtPort or PlanetTradeStage.BuyFuel or PlanetTradeStage.DumpFuel or PlanetTradeStage.PlanetHome &&
                _planetTradeAttempts < PlanetTradeMaximumAttempts && _planetTrade is not null && _planetTradeAt != home)
            {
                _planetTradeStage = PlanetTradeStage.PlanetHome;
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AutonomousTestActionResult?> StartPlanetTradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        // A restart while the planet sat at a port loses the run (the planet stayed out, 2026-12-08): the file written when it left says
        // where it waits, and the run resumes at the stage that brings it home.
        if (DateTimeOffset.UtcNow >= _nextPlanetAwayCheckAt)
        {
            // Checked every half minute, not once: a run that ends with the planet still out (a failed leg of a walk) leaves the marker too.
            _nextPlanetAwayCheckAt = DateTimeOffset.UtcNow.AddSeconds(30);
            if (ReadPlanetAway() is { } away && away.Port != home)
            {
                _planetTrade = new PlanetTradePlan(away.Planet, away.Number, new AutonomousNearbyPort(away.Port, 0, 0),
                    new Dictionary<PlanetProduct, int>(), 0, $"{away.Planet} brought home from port {away.Port} after a restart");
                _planetTradeStartedAt = DateTimeOffset.UtcNow;
                _planetTradeAt = away.Port;
                _planetTradeStage = PlanetTradeStage.PlanetHome;
                _planetTradeReserveParked = ReadPlanetReserve();
                _planetTradeNotes.Add($"found {away.Planet} waiting at port {away.Port} after a restart");
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            ClearPlanetAway();
        }
        // The CEO was away from home 73% of the hour (ledger, 2026-12-07 23:53: 270 of 371 cycles blocked), so the run seldom
        // started. Like the sell-off, a due trade pulls the CEO home, at most every 30 minutes.
        if (DateTimeOffset.UtcNow >= _nextPlanetTradeAt &&
            sector != home &&
            DateTimeOffset.UtcNow >= _nextPlanetTradeHomeTripAt &&
            sessionState.Travel is null &&
            Tunable("sell_off.go_home") > 0 &&
            // Not from Terra, as the sell-off: corp-b's CEO was sent home from its colonist trip (2026-12-22 18:27).
            sector != 1 &&
            DateTimeOffset.UtcNow >= _colonistFetchUntil)
        {
            _nextPlanetTradeHomeTripAt = DateTimeOffset.UtcNow.AddMinutes(10);
            if (await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                    "The planet trade is due: go home to start it.", cancellationToken).ConfigureAwait(false) is { } homeTrip)
            {
                return homeTrip;
            }
        }
        if (DateTimeOffset.UtcNow < _nextPlanetTradeAt || sector != home)
        {
            NotePlanetTradeGate(currentAgentId, sector, home, sector != home ? "CEO not in the home sector" : $"waiting for the next trade interval (due {_nextPlanetTradeAt:HH:mm:ss}Z)");
            GateBlocked("RunPlanetTrade", sector != home ? "CEO not in the home sector" : _planetTradeFoundNothing ? RuleLedger.FoundNothing : "waiting for the next trade interval");
            return null;
        }
        // The CEO's hourly survey of the citadel planets plans the run; without a fresh one, no run.
        var citadels = new List<(string Planet, int PlanetNumber, PlanetReport Report)>();
        var missingSurveys = new List<string>();
        var withoutDrive = new List<string>();
        foreach (string planetName in CitadelPlanetNames)
        {
            if (!_planetSurvey.TryGetValue(planetName, out var seen) ||
                seen.Report.Production.Count == 0 ||
                DateTimeOffset.UtcNow - seen.At > TimeSpan.FromHours(Tunable("sell_off.survey_max_age_hours")))
            {
                // One planet without a fresh survey (Farm 3, 2026-12-08 17:19) no longer holds back the others.
                missingSurveys.Add(planetName);
                continue;
            }
            if (!CorpPlanetTrade.HasTransWarp(seen.Report))
            {
                withoutDrive.Add(planetName);
                continue;
            }
            citadels.Add((planetName, seen.Report.PlanetNumber, seen.Report));
        }
        if (citadels.Count == 0)
        {
            // Both reasons: "no fresh survey" alone hid that no surveyed planet had a drive (corp-b, 2026-12-26: 370 times in an hour).
            string missing = string.Join("; ", new[]
            {
                withoutDrive.Count > 0 ? $"no TransWarp drive on {string.Join(", ", withoutDrive)}" : null,
                missingSurveys.Count > 0 ? $"no fresh survey of {string.Join(", ", missingSurveys)}" : null
            }.OfType<string>());
            NotePlanetTradeGate(currentAgentId, sector, home, missing);
            GateBlocked("RunPlanetTrade", missing);
            return null;
        }
        // Where our grid fighters are laid comes from the deployed-fighter scan (G). It needs the fighter inventory loaded
        // (the status is in hand) and a recent scan; a stale scan is refreshed here, then the run is planned next time.
        // The G listing is not scanned for the trade: the grid now holds fighters in ~24,000 sectors, TWGS sends them as one unpaged dump,
        // and it dropped the session after about four minutes without input (01, 2026-12-08 00:37 and 01:25), so no run ever got past the scan.
        // An empty scan makes the planner lay a beacon at the port, which tops up any fighter already there.
        const bool ScanGridFightersForTrade = false;
        bool inventoryLoaded = situation.Snapshot?.Ship?.Fighters is not null;
        if (ScanGridFightersForTrade && inventoryLoaded && DateTimeOffset.UtcNow - _deployedGridScanAt > DeployedGridScanMaxAge &&
            gameScriptRunner is IAutonomousCombatOperations combat)
        {
            IReadOnlyList<int> listed;
            try
            {
                listed = await combat.ReadDeployedFighterSectorsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // An unreadable display counts as an empty scan: the planner then lays a beacon rather than trust old records.
                logger.LogWarning(exception, "Deployed-fighter scan failed for agent {AgentId}.", currentAgentId);
                listed = [];
            }
            RecordDeployedGridScan(listed);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        IReadOnlySet<int> laidBeams = inventoryLoaded && DateTimeOffset.UtcNow - _deployedGridScanAt <= DeployedGridScanMaxAge
            ? _deployedGridSectors
            : new HashSet<int>();
        _nextPlanetTradeAt = DateTimeOffset.UtcNow + Minutes(Tunable("planet_trade.interval_minutes"));
        _planetTradeFoundNothing = false;
        foreach (int expired in _planetTradePortSkippedUntil.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
        {
            _planetTradePortSkippedUntil.Remove(expired);
        }
        foreach (string expired in _planetTradeNoDriveUntil.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
        {
            _planetTradeNoDriveUntil.Remove(expired);
        }
        IReadOnlyList<AutonomousNearbyPort> ports = await gameWorldProvider!
            .GetPortsWithinHopsAsync(home, CorpPlanetTrade.MaximumHops, cancellationToken).ConfigureAwait(false);
        // The corp's team routes (SBS/SSB pairs and chains) over the ports that are not resting, written down once an hour for the developers.
        if (DateTimeOffset.UtcNow >= _nextTradeRouteNoteAt && situation.Snapshot?.HoldsTotal is > 0 and int ceoHolds &&
            CorpTradeRoutes.BestRoute(currentAgentId, ceoHolds,
                // Chains of ports are searched in cubic time: only the near ports (the 12-hop list holds thousands, and the search froze the CEO, 2026-12-08 17:45).
                ports.Where(port => port.Hops <= CorpPlanetSellOff.MaximumHops).ToList(), PortsRestingFromPlanetTrade().ToHashSet()) is { } candidate)
        {
            _nextTradeRouteNoteAt = DateTimeOffset.UtcNow.AddHours(1);
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, currentAgentId, "diagnostic", "trade-route-candidate",
                $"Best corp trade route for {ceoHolds} holds: {candidate.Why} (profit about {candidate.Profit:N0} over {candidate.Legs} legs).", "corp trade routes"));
        }
        PlanetTradePlan? plan = CorpPlanetTrade.Plan(citadels, ports,
            _planetTradeNoDriveUntil.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            _planetTradePortSkippedUntil.Keys.Concat(PortsRestingFromPlanetTrade()).Concat(_rivalSites.Keys.Where(RivalHoldsSite)).ToHashSet(),
            laidBeams, HomeAsksFor);
        // A port the ship has no safe route to is dropped at planning time, not after the CEO has set out for it (port 14175 was planned
        // and dropped at 21:20, 21:36 and 00:28: "no safe route"; the hold is lost at each restart).
        for (int tries = 0; plan is not null && tries < 8; tries++)
        {
            if (await TryCreateTravelDestinationAsync(home, plan.Port.Sector, $"port {plan.Port.Sector}", sessionState, cancellationToken).ConfigureAwait(false) is not null)
            {
                break;
            }
            _planetTradePortSkippedUntil[plan.Port.Sector] = DateTimeOffset.UtcNow + PlanetTradePortHold;
            HoldPlanetTradePortAcrossRestarts(plan.Port.Sector);
            plan = CorpPlanetTrade.Plan(citadels, ports,
                _planetTradeNoDriveUntil.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                _planetTradePortSkippedUntil.Keys.Concat(PortsRestingFromPlanetTrade()).Concat(_rivalSites.Keys.Where(RivalHoldsSite)).ToHashSet(),
                laidBeams, HomeAsksFor);
        }
        if (plan is null && DateTimeOffset.UtcNow >= _nextPlanetRefuelAt && DateTimeOffset.UtcNow >= _fuelDepotBlockedUntil &&
            citadels.Any(item => item.Planet == FuelDepotPlanetName && item.Report.Row(PlanetProduct.FuelOre) is { } depotFuel && depotFuel.PlanetAmount < 8_000))
        {
            // A planet drained of Fuel Ore cannot warp (Farm 2 held 420 = 1 hop, 2026-12-08 22:34, with the planner finding nothing in reach).
            // The existing fuel-depot run buys at the nearest fuel port and drops it on the depot planet. (The Gather script cannot do this
            // from home: with no port in the home sector it searched the planets there and waited for 15 minutes, 2026-12-08 22:49.)
            _nextPlanetRefuelAt = DateTimeOffset.UtcNow.AddMinutes(45);
            _fuelDepotStage = "Buy";
            _fuelDepotLoadsLeft = 40; // about 8,000 Fuel Ore, roughly 19 hops of TransWarp
            _planetSurvey.Remove(FuelDepotPlanetName);
            return RecordPlanetStep(currentAgentId, situation, "CEO planet refuel", "BuyFuelOre",
                $"{FuelDepotPlanetName} is too low on Fuel Ore to warp; stocking it from the nearest fuel port.");
        }
        if (plan is null)
        {
            _nextPlanetTradeAt = DateTimeOffset.UtcNow + Minutes(Tunable("planet_trade.idle_interval_minutes"));
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, currentAgentId, "diagnostic", "planet-trade-no-plan",
                $"No planet trade planned: {citadels.Count} surveyed planet(s), {ports.Count} port(s) within {CorpPlanetTrade.MaximumHops} hops of home, " +
                $"{PortsRestingFromPlanetTrade().Count()} resting from the last 24 hours, {_planetTradePortSkippedUntil.Count} held after a failure. " +
                string.Join("; ", citadels.Select(item => $"{item.Planet}: power {item.Report.PowerHops?.ToString() ?? "?"} hops, fuel {item.Report.Row(PlanetProduct.FuelOre)?.PlanetAmount:N0}, sellable Equipment {(item.Report.Row(PlanetProduct.Equipment) is { } eq ? CorpPlanetTrade.Sellable(eq) : 0):N0} / Organics {(item.Report.Row(PlanetProduct.Organics) is { } og ? CorpPlanetTrade.Sellable(og) : 0):N0}")), "planet trade"));
            _planetTradeFoundNothing = true;
            GateBlocked("RunPlanetTrade", RuleLedger.FoundNothing);
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        // The run buys Fuel Ore and port upgrades with the ship's own credits: 01 left on a trade with 18 aboard while Farm 2's citadel held 40 million.
        // Draw working funds from the treasury first (home, where the planet is).
        if (situation.Snapshot?.SynchronizedCredits is < PlanetTradeWorkingFundsMinimum && DateTimeOffset.UtcNow >= _nextTradeFundsAt)
        {
            _nextTradeFundsAt = DateTimeOffset.UtcNow.AddMinutes(10);
            bool landedForTradeFunds = false;
            string fundsNote;
            try
            {
                await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
                landedForTradeFunds = true;
                IReadOnlyList<string> drawn = await planets.WithdrawCitadelTreasuryAsync(currentAgentId, PlanetTradeWorkingFunds,
                    PlanetTradeTreasuryReserve, cancellationToken).ConfigureAwait(false);
                await ShareTreasuryBalanceAsync(currentAgentId, drawn, cancellationToken).ConfigureAwait(false);
                fundsNote = $"Drew working funds (up to {PlanetTradeWorkingFunds:N0}) from the {TreasuryPlanetName} treasury for the planet trade, " +
                            $"{situation.Snapshot.SynchronizedCredits:N0} aboard: " +
                            string.Join(" | ", drawn.Where(line => line.Contains("Treasury has", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
            }
            catch (InvalidDataException exception) when (exception.Message.Contains("no citadel", StringComparison.OrdinalIgnoreCase))
            {
                // No treasury on that planet: corp-a's CEO landed on its citadel-less Farm 1 for funds every minute (2026-12-22
                // 06:24-10:39). Wait as the treasury deposit does; the trade goes on with the ship's own credits meanwhile.
                _nextTradeFundsAt = DateTimeOffset.UtcNow.AddHours(3);
                _nextPlanetTradeAt = DateTimeOffset.UtcNow;
                GateBlocked("RunPlanetTrade", "treasury planet has no citadel");
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or TimeoutException)
            {
                // A fighter report scrambling the citadel dialog (01, 2026-12-11 14:51 and 21:24) cost a 10-minute wait before the next draw: retry in one.
                _nextTradeFundsAt = DateTimeOffset.UtcNow.AddMinutes(1);
                _nextPlanetTradeAt = _nextTradeFundsAt; // without this the run waited the whole interval, 45 minutes at home (2026-12-12 15:29)
                throw;
            }
            finally
            {
                if (landedForTradeFunds)
                {
                    await planets.LeavePlanetAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
            }
            if (agentStore is not null)
            {
                await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "Colonize", fundsNote), cancellationToken)
                    .ConfigureAwait(false);
            }
            _nextPlanetTradeAt = DateTimeOffset.UtcNow;
            RecordPlanetStep(currentAgentId, situation, "Treasury funds for the planet trade", "WithdrawTreasury", fundsNote);
            return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
        }

        _planetTrade = plan;
        _planetTradeStartedAt = DateTimeOffset.UtcNow;
        _planetTradeAt = home;
        _planetTradeFrom = home;
        _planetTradeChain = 1;
        _planetTradeAttempts = 0;
        _planetTradeNotes.Clear();
        _planetTradeNotes.Add(plan.Why);
        ResetPlanetTradeFuel();
        // A beacon already laid at the port (fresh scan) means the planet can go straight from home; otherwise the ship goes
        // ahead to lay one.
        _planetTradeStage = plan.BeaconLaid ? PlanetTradeStage.PlanetToPort : PlanetTradeStage.ShipToPort;
        return RecordPlanetStep(currentAgentId, situation, "CEO planet trade", "PlanetTrade", $"CEO planet trade planned: {plan.Why}.");
    }

    /// <summary>The ship goes ahead to the port and lays the locating beam (one fighter) the planet's TransWarp needs.</summary>
    private int _planetTradeNoRoute;
    private DateTimeOffset _nextPlanetRefuelAt = DateTimeOffset.MinValue;

    private async Task<AutonomousTestActionResult?> ShipToPlanetTradePortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        int port = _planetTrade!.Port.Sector;
        if (sector != port)
        {
            AutonomousTestActionResult? trip = await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, port, $"port {port}",
                "Planet trade: the ship goes ahead to lay the locating beam for the planet's TransWarp.", cancellationToken).ConfigureAwait(false);
            if (trip is not null)
            {
                _planetTradeNoRoute = 0;
                return trip;
            }
            // No safe route (01, 2026-12-08 20:34: hostile fighters on the way to port 14175) left the run parked in this stage while
            // the pilot wandered; the port is dropped and the planner picks another next time. The planet has not left home yet.
            // A null while the trip to this port is under way is normal (the travel routine moves the ship); only a trip that
            // never started means there is no route.
            if (sessionState.Travel is { } underway && underway.Destination.Sector == port)
            {
                return null;
            }
            if (++_planetTradeNoRoute >= 3)
            {
                _planetTradeNoRoute = 0;
                _planetTradePortSkippedUntil[port] = DateTimeOffset.UtcNow + PlanetTradePortHold;
                HoldPlanetTradePortAcrossRestarts(port);
                _planetTradeNotes.Add($"no safe route to port {port}; dropped it");
                AutonomousTestActionResult ended = await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                // Nothing was sold: try another port in minutes, not after the full interval.
                _nextPlanetTradeAt = DateTimeOffset.UtcNow.AddMinutes(5);
                return ended;
            }
            return null;
        }
        if (snapshot.Ship?.Fighters is not > 0)
        {
            throw new InvalidOperationException("the ship has no fighter to lay as the locating beam");
        }
        if (RivalHoldsSite(port))
        {
            // Two corps' fighters cannot share a sector, so no beam can be laid beside a rival's toll fighter. The refusal went
            // unread and corp-a's CEO flew home for a warp that then found no beam, three trips of five on 2026-12-26.
            _planetTradePortSkippedUntil[port] = DateTimeOffset.UtcNow + PlanetTradePortHold;
            HoldPlanetTradePortAcrossRestarts(port);
            _planetTradeNotes.Add($"a rival's fighters hold port {port}, so no locating beam can be laid; dropped it");
            AutonomousTestActionResult ended = await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            _nextPlanetTradeAt = DateTimeOffset.UtcNow.AddMinutes(5);
            return ended;
        }
        await planets.DeployFightersAsync(currentAgentId, 1, cancellationToken).ConfigureAwait(false);
        _planetTradeNotes.Add($"laid a locating beam at port {port}");
        _planetTradeStage = PlanetTradeStage.PlanetToPort;
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>The ship at home lands on the planet and the planet TransWarps to the port.</summary>
    private async Task<AutonomousTestActionResult?> PlanetTradeWarpToPortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan plan = _planetTrade!;
        int port = plan.Port.Sector;
        if (sector != home)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, home, "home",
                "Planet trade: the ship goes home to land the planet.", cancellationToken).ConfigureAwait(false);
        }
        PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        if (report.PlanetNumber != plan.PlanetNumber)
        {
            _planetSurvey.Remove(plan.Planet); // the survey was wrong: survey it again
            throw new InvalidOperationException($"{plan.Planet} is planet #{report.PlanetNumber}, not #{plan.PlanetNumber}");
        }
        // PGrid rules (pgrid2, ram-pgrid-driver): never jump where the planet cannot afford the hops there and back.
        if (report.PowerHops is { } power && gameWorldProvider is not null)
        {
            IReadOnlyList<int> route = await gameWorldProvider.GetRouteAsync(sector, port, cancellationToken).ConfigureAwait(false);
            if (route.Count > 1)
            {
                int hops = route.Count - 1;
                PGridMap gridMap = new(sector, power, new HashSet<int> { port }, new HashSet<int>(), new Dictionary<int, int>(),
                    (from, to) => from == to ? 0 : hops, protectedSector => protectedSector <= 10 || protectedSector == _lastKnownStarDockSector);
                PGridJump check = PGridPlanner.Evaluate(gridMap, port, home, new PGridSettings(FuelReserveShare: 0.15, RequireReturn: true));
                if (check.Verdict is PGridVerdict.TooFar or PGridVerdict.Forbidden)
                {
                    await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
                    _planetTradePortSkippedUntil[port] = DateTimeOffset.UtcNow + PlanetTradePortHold;
                    HoldPlanetTradePortAcrossRestarts(port);
                    _planetTradeNotes.Add($"{plan.Planet} stays home: PGrid check for sector {port}: {check.Why}");
                    return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        TransWarpOutcome outcome;
        // A warp whose dialog ends unreadable may still have moved the planet (Farm 2, 2026-12-09 14:41: "stopped at an unrecognized prompt" at the port, and the
        // planet was not where the file said): the file names the target until the outcome says the planet stayed.
        if (!plan.Port.Sector.Equals(sector))
        {
            WritePlanetAlt(sector);
            WritePlanetAway(plan.Planet, plan.PlanetNumber, port);
        }
        _planetWarpUncertain = !plan.Port.Sector.Equals(sector);
        try
        {
            outcome = await planets.PlanetaryTransWarpAsync(currentAgentId, port, cancellationToken).ConfigureAwait(false);
            _planetWarpUncertain = false;
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        }

        if (outcome == TransWarpOutcome.Arrived)
        {
            _planetSurvey.Remove(plan.Planet);
            _planetTradeAt = port;
            WritePlanetAway(plan.Planet, plan.PlanetNumber, port);
            MarkPlanetTradePortVisited(port);
            _planetTradeStage = PlanetTradeStage.AtPort;
            _planetTradeNotes.Add($"{plan.Planet} TransWarped to sector {port}");
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        WritePlanetAway(plan.Planet, plan.PlanetNumber, home); // the planet stayed where it was
        if (outcome == TransWarpOutcome.NoDrive)
        {
            _planetTradeNoDriveUntil[plan.Planet] = DateTimeOffset.UtcNow + PlanetTradeNoDriveHold;
        }
        else
        {
            _planetTradePortSkippedUntil[port] = DateTimeOffset.UtcNow + PlanetTradePortHold;
            HoldPlanetTradePortAcrossRestarts(port);
        }
        _planetTradeNotes.Add($"{plan.Planet}'s TransWarp to sector {port} gave {outcome}");
        return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// At the port, with the planet beside it: the planet sells its surplus, and buys the Fuel Ore it has room for. Ports
    /// that buy less than the planet offers, or sell less Fuel Ore than it needs, are invested in, then asked once more.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TradeAtPlanetTradePortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan plan = _planetTrade!;
        int port = plan.Port.Sector;
        if (sector != port)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, port, $"port {port}",
                "Planet trade: the ship returns to the port where the planet waits.", cancellationToken).ConfigureAwait(false);
        }

        // The planet sells its surplus through the agreement; the ship buys the Fuel Ore itself in the stages that follow.
        PlanetPortTradeResult first = await planets.NegotiatePlanetTradeAsync(currentAgentId, plan.PlanetNumber, plan.Sell,
            new Dictionary<PlanetProduct, int>(), cancellationToken).ConfigureAwait(false);
        _planetTradeNotes.Add(DescribePlanetTrade($"at port {port}", first));

        var retrySell = new Dictionary<PlanetProduct, int>();
        foreach ((PlanetProduct product, int requested) in plan.Sell)
        {
            int unsold = requested - first.Sold.GetValueOrDefault(product);
            if (unsold > 0)
            {
                retrySell[product] = unsold;
            }
        }

        // One visit invests in all three: the sales' buying share, and the Fuel Ore the ship buys here next. Investing in
        // Fuel Ore adds to what the port sells, so the stock short of the run's need is what gets invested in.
        long credits = snapshot.SynchronizedCredits ?? 0;
        bool soldUpgraded = false;
        foreach (PlanetProduct product in new[] { PlanetProduct.Equipment, PlanetProduct.Organics, PlanetProduct.FuelOre })
        {
            int shortfall = product == PlanetProduct.FuelOre
                ? Math.Max(0, plan.FuelUnits - (plan.Port.FuelOreAmount ?? 0))
                : retrySell.GetValueOrDefault(product);
            // User, 2026-12-08: every visit also grows the port a little (Fuel Ore it sells extends the walk, what it buys sells more
            // after its 24 hours rest): a standing slice of units even when nothing was left unsold.
            bool portUsesProduct = product == PlanetProduct.FuelOre ? (plan.Port.FuelOreAmount ?? 0) > 0 : plan.Sell.ContainsKey(product);
            if (portUsesProduct)
            {
                shortfall = Math.Max(shortfall, product == PlanetProduct.FuelOre
                    ? CorpPlanetTrade.FuelUpgradeUnits(plan, PortFuelFullUpgradeUnits, PortSlowGrowthUnits)
                    : PortSlowGrowthUnits);
            }
            if (shortfall <= 0)
            {
                continue;
            }
            (bool invested, long spent) = await InvestInPortAsync(currentAgentId, port, product, shortfall, credits, planets, cancellationToken)
                .ConfigureAwait(false);
            credits -= spent;
            soldUpgraded |= invested && product != PlanetProduct.FuelOre;
        }
        if (soldUpgraded && retrySell.Count > 0)
        {
            PlanetPortTradeResult second = await planets.NegotiatePlanetTradeAsync(currentAgentId, plan.PlanetNumber, retrySell,
                new Dictionary<PlanetProduct, int>(), cancellationToken).ConfigureAwait(false);
            _planetTradeNotes.Add(DescribePlanetTrade("after the port upgrade", second));
        }

        ResetPlanetTradeFuel();
        _planetTradeFuelLeft = plan.FuelUnits;
        _planetTradeStage = plan.FuelUnits > 0 ? PlanetTradeStage.BuyFuel : PlanetTradeStage.NextPort;
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>
    /// The ship, at the port, buys Fuel Ore up to what the planet still needs. A port that sells none is invested in once
    /// (its Fuel Ore), then asked again; if it still sells none, the run goes home.
    /// </summary>
    private async Task<AutonomousTestActionResult?> BuyPlanetTradeFuelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan plan = _planetTrade!;
        int port = plan.Port.Sector;
        if (sector != port)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, port, $"port {port}",
                "Planet trade: the ship returns to the port to buy Fuel Ore for the planet.", cancellationToken).ConfigureAwait(false);
        }
        if (_planetTradeFuelLeft <= 0 || _planetTradeFuelLoads >= PlanetTradeMaximumFuelLoads)
        {
            _planetTradeStage = PlanetTradeStage.NextPort;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        // A ship whose holds are already full of Fuel Ore (the CEO's 200 TransWarp holds, 2026-12-08 02:48: "0 empty cargo holds", the port sold
        // it nothing) leaves that load on the planet first; the holds are then empty for the next purchase.
        if (snapshot.HoldsEmpty is 0 && snapshot.FuelOre is > 0 && snapshot.FuelOre.Value >= (snapshot.HoldsTotal ?? int.MaxValue) - 20)
        {
            _planetTradeFuelAboard = snapshot.FuelOre.Value;
            _planetTradeNotes.Add($"the ship's holds were full of Fuel Ore ({_planetTradeFuelAboard:N0}); it goes to the planet first");
            _planetTradeStage = PlanetTradeStage.DumpFuel;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        // User, 2026-12-09: no Gather script; "record the first loop of keystrokes into a macro, then pound the hotkey till the port is empty". The loop
        // is the same here: buy a load at the port, land, leave it on the planet, lift off, and again, in one go without a decision cycle between
        // loads, until the port has no more, the planet is full, or the planet's Fuel Ore need is met.
        // The ship's TransWarp reserve fills its holds (01: 200 holds, 176 Fuel Ore, 24 empty, so every load was 24 units and the trade ended with 216 moved,
        // 2026-12-09 11:33). The reserve above what the way home needs goes on the planet first, and comes back aboard when the loop is done.
        int keepAboard = Math.Max(PlanetTradeKeepFuelAboard, 4 * (plan.Port.Hops + 2));
        if (!_planetTradeParkTried && snapshot.FuelOre is { } aboardNow && aboardNow > keepAboard + 50 && (_planetTradeParkTried = true))
        {
            PlanetReport parkLanding = await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
            try
            {
                if (parkLanding.PlanetNumber == plan.PlanetNumber)
                {
                    _planetTradeReserveParked = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, aboardNow - keepAboard, cancellationToken)
                        .ConfigureAwait(false);
                    WritePlanetReserve(_planetTradeReserveParked);
                }
            }
            finally
            {
                await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
            }
            // The buy after a landing needs a fresh verified Command prompt ("Buying Fuel Ore requires a verified Command prompt", 01, 11:50): refresh first.
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        int reserveParked = _planetTradeReserveParked;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int bought = 0;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    bought = await planets.BuyFuelOreAsync(currentAgentId, _planetTradeFuelLeft, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (InvalidOperationException exception) when (exception.Message.Contains("verified Command prompt", StringComparison.OrdinalIgnoreCase))
                {
                    if (attempt >= 6)
                    {
                        // The loads already left on the planet stand: end the loop here, and the reserve still comes back aboard.
                        _planetTradeNotes.Add($"no Command prompt for the next Fuel Ore purchase after {_planetTradeFuelLoads} loads ({_planetTradeFuelDelivered:N0} Fuel Ore left on {plan.Planet})");
                        bought = 0;
                        break;
                    }
                    // The prompt after a landing or a port upgrade is not verified yet (01, 11:50 and 12:21: "Buying Fuel Ore requires a verified Command prompt" ended the trade's fuel step): wait for it.
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                }
            }
            if (bought <= 0 && _planetTradeRescueTried && !_planetTradeRescueUpgraded)
            {
                // A planet stranded for lack of fuel at an emptied port stays there for good: upgrading the port puts new stock on it
                // (01 and Farm 2 at port 4304, 2026-12-12 17:31, asked the same empty port again after every resume).
                _planetTradeRescueUpgraded = true;
                try
                {
                    PortUpgradeResult upgrade = await planets.UpgradePortAsync(currentAgentId, 1, PlanetTradeRescueUpgradeUnits, cancellationToken)
                        .ConfigureAwait(false);
                    _planetTradeNotes.Add($"upgraded port {port}'s Fuel Ore by {upgrade.UnitsInvested:N0} units to free {plan.Planet}");
                    if (upgrade.UnitsInvested > 0)
                    {
                        continue;
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or TimeoutException)
                {
                    _planetTradeNotes.Add($"port {port} Fuel Ore upgrade failed: {exception.Message}");
                }
            }
            if (bought <= 0)
            {
                _planetTradeNotes.Add($"port {port} sold the ship no more Fuel Ore ({_planetTradeFuelDelivered:N0} left on {plan.Planet} in {_planetTradeFuelLoads} loads)");
                break;
            }
            _planetTradeFuelAboard = bought;
            PlanetReport landed = await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
            int moved = 0;
            try
            {
                if (landed.PlanetNumber != plan.PlanetNumber)
                {
                    throw new InvalidOperationException($"{plan.Planet} is planet #{landed.PlanetNumber}, not #{plan.PlanetNumber}");
                }
                moved = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, bought, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
            }
            _planetTradeFuelAboard = Math.Max(0, bought - moved);
            _planetTradeFuelLeft = Math.Max(0, _planetTradeFuelLeft - moved);
            _planetTradeFuelDelivered += moved;
            _planetTradeFuelLoads++;
            if (moved < bought)
            {
                _planetTradeNotes.Add($"the planet is full: {_planetTradeFuelDelivered:N0} Fuel Ore left on {plan.Planet} in {_planetTradeFuelLoads} loads");
                break;
            }
            if (_planetTradeFuelLeft <= 0 || _planetTradeFuelLoads >= PlanetTradeMaximumFuelLoads)
            {
                _planetTradeNotes.Add($"left {_planetTradeFuelDelivered:N0} Fuel Ore on {plan.Planet} in {_planetTradeFuelLoads} loads");
                break;
            }
        }
        if (reserveParked > 0)
        {
            try
            {
                PlanetReport backLanding = await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (backLanding.PlanetNumber == plan.PlanetNumber)
                    {
                        int back = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: true, reserveParked, cancellationToken)
                            .ConfigureAwait(false);
                        WritePlanetReserve(0);
                        _planetTradeNotes.Add($"the TransWarp reserve ({back:N0} Fuel Ore) is back aboard");
                    }
                }
                finally
                {
                    await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not take the TransWarp reserve back from {Planet} for agent {AgentId}.", plan.Planet, currentAgentId);
            }
        }
        _planetTradeReserveParked = 0;
        _planetTradeParkTried = false;
        _planetTradeRescueTried = false;
        _planetSurvey.Remove(plan.Planet);
        _planetTradeStage = PlanetTradeStage.NextPort;
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>Fuel Ore the ship keeps aboard through a planet trade's buy-and-dump loop (the way home, 3 or so a sector).</summary>
    private const int PlanetTradeKeepFuelAboard = 60;

    private int _planetTradeReserveParked;

    private bool _planetTradeParkTried;

    private bool _planetTradeRescueTried;

    private readonly HashSet<int> _planetSearchTried = [];
    private bool _planetLocateTried;
    private int _planetLocateFailures;

    /// <summary>Resolve a numbered corporate planet without treating production figures or duplicate names as sectors.</summary>
    public static int? ParsePlanetSector(IEnumerable<string> lines, string planet, int planetNumber)
    {
        if (planetNumber <= 0 || string.IsNullOrWhiteSpace(planet))
            return null;
        int? numbered = null;
        int? legacy = null;
        bool numberedList = false;
        bool conflictingLegacy = false;
        string legacyPattern = $@"^\s*{planetNumber}\s+{System.Text.RegularExpressions.Regex.Escape(planet.Trim())}\s+(\d{{1,5}}|\d{{1,2}},\d{{3}})(?=\s|$)";
        foreach (string line in lines)
        {
            // TWGS includes a T flag on some rows: "29497 T #80 Farm 1".
            var row = System.Text.RegularExpressions.Regex.Match(line, @"^\s*(\d{1,5})\s+(?:T\s+)?#(\d+)(?=\s|$)");
            if (row.Success)
            {
                numberedList = true;
                if (int.TryParse(row.Groups[2].Value, out int id) && id == planetNumber &&
                    int.TryParse(row.Groups[1].Value, out int sector) && sector > 0)
                {
                    if (numbered.HasValue && numbered != sector)
                        return null;
                    numbered = sector;
                }
                continue;
            }
            if (numberedList)
                continue;
            var oldRow = System.Text.RegularExpressions.Regex.Match(line, legacyPattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (oldRow.Success && int.TryParse(oldRow.Groups[1].Value.Replace(",", ""), out int oldSector) && oldSector > 0)
            {
                conflictingLegacy |= legacy.HasValue && legacy != oldSector;
                legacy = oldSector;
            }
        }
        return numberedList ? numbered : conflictingLegacy ? null : legacy;
    }

    /// <summary>
    /// The planet is beside the port: the ship lands on it and leaves the Fuel Ore aboard. The run goes back for another load
    /// until the planet is full, the Fuel Ore it needs is bought, or the load cap is reached.
    /// </summary>
    private async Task<AutonomousTestActionResult?> DumpPlanetTradeFuelAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan plan = _planetTrade!;
        int port = plan.Port.Sector;
        if (sector != port)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, port, $"port {port}",
                "Planet trade: the ship returns to the port to leave its Fuel Ore on the planet.", cancellationToken).ConfigureAwait(false);
        }
        int aboard = _planetTradeFuelAboard;
        PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        int moved = 0;
        try
        {
            if (report.PlanetNumber != plan.PlanetNumber)
            {
                _planetSurvey.Remove(plan.Planet); // the survey was wrong: survey it again
            throw new InvalidOperationException($"{plan.Planet} is planet #{report.PlanetNumber}, not #{plan.PlanetNumber}");
            }
            moved = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, aboard, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        }

        _planetTradeFuelAboard = 0;
        _planetTradeFuelLeft = Math.Max(0, _planetTradeFuelLeft - moved);
        _planetTradeFuelDelivered += moved;
        _planetTradeFuelLoads++;
        // Less than the load went in: the planet is full (the rest of the Fuel Ore stays aboard the ship).
        bool planetFull = moved < aboard;
        _planetTradeNotes.Add($"left {moved:N0} Fuel Ore on {plan.Planet} ({_planetTradeFuelDelivered:N0} of {plan.FuelUnits:N0})" +
                              (planetFull ? "; the planet is full" : string.Empty));
        // A ship that carries under 100 Fuel Ore a load (33 holds, 2026-12-08) cannot fill a planet: one load is the courtesy, not twelve.
        int maximumLoads = PlanetTradeMaximumFuelLoads;
        _planetTradeStage = _planetTradeFuelLeft <= 0 || planetFull || _planetTradeFuelLoads >= maximumLoads
            ? PlanetTradeStage.NextPort
            : PlanetTradeStage.BuyFuel;
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>
    /// Invests in a port's product for a shortfall (its buying share, or Fuel Ore), within the budget and only once per
    /// product a run. Returns whether units were invested and the credits spent.
    /// </summary>
    private async Task<(bool Invested, long Spent)> InvestInPortAsync(
        string currentAgentId,
        int port,
        PlanetProduct product,
        int shortfall,
        long credits,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        int productNumber = (int)product;
        if (shortfall <= 0 || _portProductsMaxed.Contains((port, productNumber)) || credits < PortUpgradeMinimumCredits)
        {
            return (false, 0);
        }
        long budget = Math.Min(product == PlanetProduct.FuelOre ? 2_000_000 : PortUpgradeMaximumBudget, credits - PortUpgradeReserveCredits);
        int units = CorpPlanetSellOff.UpgradeUnitsForUnsold(shortfall, budget, PortUnitCost[productNumber]);
        if (units <= 0)
        {
            return (false, 0);
        }
        PortUpgradeResult upgrade = await planets.UpgradePortAsync(currentAgentId, productNumber, units, cancellationToken)
            .ConfigureAwait(false);
        if (upgrade.MaximumUnits is 0 || upgrade.UnitsInvested >= upgrade.MaximumUnits)
        {
            _portProductsMaxed.Add((port, productNumber));
        }
        _planetTradeNotes.Add($"upgraded port {port}'s {PlanetProductLabel(product)} by {upgrade.UnitsInvested} units for {shortfall:N0} shortfall");
        return (upgrade.UnitsInvested > 0, upgrade.UnitsInvested * (long)PortUnitCost[productNumber]);
    }

    /// <summary>Cargo units (10 per upgrade unit) a visit adds to a port's capacity for a product it trades with the planet.</summary>
    private const int PortSlowGrowthUnits = 1_000;

    /// <summary>A port that sells Fuel Ore is upgraded to its maximum (the game clamps to the room left) before the planet empties it.</summary>
    private const int PortFuelFullUpgradeUnits = 1_000_000;

    private int _planetTradeGatherPort;

    private DateTimeOffset _nextPlanetTradeGateNoteAt;

    /// <summary>Hourly, says in the developer feedback file why the planet trade did not start (the ledger only counts reasons).</summary>
    private void NotePlanetTradeGate(string agentId, int sector, int home, string reason)
    {
        if (DateTimeOffset.UtcNow < _nextPlanetTradeGateNoteAt || sector != home)
        {
            return;
        }
        _nextPlanetTradeGateNoteAt = DateTimeOffset.UtcNow.AddMinutes(30);
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "diagnostic", "planet-trade-gate",
            $"The CEO is home in sector {home} and the planet trade did not start: {reason}.", "planet trade"));
    }

    private void ResetPlanetTradeFuel()
    {
        _planetTradeFuelLeft = 0;
        _planetTradeFuelAboard = 0;
        _planetTradeFuelDelivered = 0;
        _planetTradeFuelLoads = 0;
        _planetTradeReserveParked = 0;
        _planetTradeParkTried = false;
        _planetTradeRescueTried = false;
    }

    /// <summary>The planet TransWarps home from the port, once the trade is done.</summary>
    private async Task<AutonomousTestActionResult?> PlanetTradeWarpHomeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan plan = _planetTrade!;
        // A run resumed after a restart trusts only the game's list for the planet's sector: ask it first, from a settled prompt.
        // Asked right after a failed landing it never had a verified prompt (four failures, 2026-12-12 10:01), and a guessed
        // sector may have no safe route at all.
        if (!_planetLocateTried && plan.Why.Contains("after a restart", StringComparison.Ordinal) && IsCommandPromptEligible(situation))
        {
            try
            {
                IReadOnlyList<string> corporate = await planets.ReadCorporatePlanetsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                _planetLocateTried = true;
                if (ParsePlanetSector(corporate, plan.Planet, plan.PlanetNumber) is { } listedAt && listedAt != _planetTradeAt)
                {
                    _planetTradeAt = listedAt;
                    WritePlanetAway(plan.Planet, plan.PlanetNumber, listedAt);
                    _planetTradeNotes.Add($"the corporate planet list puts {plan.Planet} in sector {listedAt}");
                }
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _planetTradeNotes.Add($"corporate planet list failed: {exception.Message}");
                _planetLocateTried = ++_planetLocateFailures >= 4;
                return AutonomousTestActionResult.StatusRefreshPending;
            }
        }
        int here = _planetTradeAt;
        if (sector != here)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, here, $"sector {here}",
                "Planet trade: the ship returns to the planet's sector.", cancellationToken).ConfigureAwait(false);
        }
        try
        {
            PlanetReport landed = await planets.LandOnListedPlanetAsync(currentAgentId, plan.Planet, plan.PlanetNumber, cancellationToken).ConfigureAwait(false);
            // A sector with one planet lands on it without asking: 01 sat on "Farm 20520-1" for an hour trying to warp it home as Farm 2 (2026-12-12).
            if (landed.PlanetNumber != plan.PlanetNumber)
            {
                await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
                throw new InvalidDataException($"{plan.Planet} (#{plan.PlanetNumber}) is not in sector {here}: landed on planet #{landed.PlanetNumber}");
            }
        }
        catch (InvalidDataException) when (moveTargetProvider is not null && _planetSearchTried.Count < 8)
        {
            // The planet is not in this sector (the file named a sector it left after an unreadable warp dialog: Farm 2, 2026-12-09 14:41-15:36, looked for
            // at 13413 every minute): look in the sectors next door, one at a time.
            _planetSearchTried.Add(here);
            // The game's own list of corporate planets names the sector: ask it once before wandering (Farm 5 was lost for hours).
            if (!_planetLocateTried)
            {
                _planetLocateTried = true;
                try
                {
                    IReadOnlyList<string> listed = await planets.ReadCorporatePlanetsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                    DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, currentAgentId, "diagnostic", "corporate-planets",
                        string.Join(" / ", listed.Take(40)), "planet trade"));
                    if (ParsePlanetSector(listed, plan.Planet, plan.PlanetNumber) is { } found && found != here)
                    {
                        _planetTradeAt = found;
                        WritePlanetAway(plan.Planet, plan.PlanetNumber, found);
                        _planetTradeNotes.Add($"the corporate planet list puts {plan.Planet} in sector {found}");
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _planetTradeNotes.Add($"corporate planet list failed: {exception.Message}");
                    // Without the list the search guesses and overwrites the marker (Farm 2 drifted through nine sectors, 2026-12-12 09:00):
                    // the prompt is usually only unverified for a cycle, so ask again.
                    if (++_planetLocateFailures < 4)
                    {
                        _planetLocateTried = false;
                        return AutonomousTestActionResult.StatusRefreshPending;
                    }
                }
            }
            IReadOnlyList<int> neighbours = await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(here, cancellationToken).ConfigureAwait(false);
            // The sector the planet left comes first: an unreadable warp dialog often means it never moved.
            int? previous = ReadPlanetAlt() is { } alt && !_planetSearchTried.Contains(alt) ? alt : null;
            if ((previous ?? neighbours.Where(next => next > 10 && !_planetSearchTried.Contains(next)).Cast<int?>().FirstOrDefault()) is { } nextSector)
            {
                _planetTradeAt = nextSector;
                WritePlanetAway(plan.Planet, plan.PlanetNumber, nextSector);
                _planetTradeNotes.Add($"{plan.Planet} is not in sector {here}; looking in {nextSector}");
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            throw;
        }
        TransWarpOutcome outcome;
        try
        {
            if (_planetTradeReserveParked > 0)
            {
                // The ship's TransWarp reserve parked on the planet for the buy-and-dump loop goes back aboard before the planet leaves; an aborted run
                // had left the CEO at a port with 60 Fuel Ore and "NotEnoughFuel" for every jump (2026-12-09 14:28).
                int parked = _planetTradeReserveParked;
                _planetTradeReserveParked = 0;
                try
                {
                    int back = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: true, parked, cancellationToken).ConfigureAwait(false);
                    WritePlanetReserve(0);
                    _planetTradeNotes.Add($"the TransWarp reserve ({back:N0} Fuel Ore) is back aboard");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Could not take the parked reserve back from {Planet} for agent {AgentId}.", plan.Planet, currentAgentId);
                }
            }
            outcome = await planets.PlanetaryTransWarpAsync(currentAgentId, home, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        }
        if (outcome == TransWarpOutcome.Arrived)
        {
            _planetSurvey.Remove(plan.Planet);
            _planetTradeAt = home;
            _planetTradeNotes.Add($"{plan.Planet} TransWarped home");
            return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        if (outcome == TransWarpOutcome.NotEnoughFuel && !_planetTradeRescueTried)
        {
            // The planet is out of Fuel Ore at the port (Farm 2, the depot the ships draw 200 at a time from, sat at port 22061 and every TransWarp home gave
            // NotEnoughFuel even with 180 left on it, 2026-12-09 13:35-14:06): the ship runs the buy-and-dump loop for a real load, then the warp is tried again.
            _planetTradeRescueTried = true;
                _planetTradeRescueUpgraded = false;
            _planetTradeFuelLeft = 3_000;
            _planetTradeFuelAboard = 0;
            _planetTradeParkTried = false;
            _planetTradeNotes.Add($"{plan.Planet} cannot warp home on its Fuel Ore; the ship loads it from the port");
            _planetTradeStage = PlanetTradeStage.BuyFuel;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        _planetTradeAttempts++;
        _planetTradeNotes.Add($"the TransWarp home gave {outcome}");
        if (_planetTradeAttempts >= PlanetTradeMaximumAttempts)
        {
            return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>
    /// Whether holds full of other cargo leave no room for jump fuel. A hull with fewer holds than the 200 wanted is full of fuel at its
    /// hold count: corp-a's CEO (175 holds) bought 175 Fuel Ore, threw it all overboard six seconds later as "too little" and flew home
    /// sector by sector (2026-12-26 12:17). Nor within two minutes of a purchase, which the status can lag.
    /// </summary>
    internal static bool HoldsBlockJumpFuel(int? holdsEmpty, int? holdsTotal, int? fuelOre, TimeSpan sinceFuelBought) =>
        holdsEmpty == 0 &&
        (fuelOre ?? 0) < Math.Min(MinimumTransWarpFuelAboard, holdsTotal ?? MinimumTransWarpFuelAboard) &&
        sinceFuelBought >= TimeSpan.FromMinutes(2);

    private async Task<AutonomousTestActionResult?> TravelForPlanetTradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int target,
        string label,
        string reason,
        CancellationToken cancellationToken)
    {
        if (sessionState.Travel is { } trip && trip.Destination.Sector == target)
        {
            return null;
        }
        sessionState.Travel = null;
        // Holds full of colonists leave no room for jump fuel, and the route on foot may be avoided: 01 held at 22199 for Farm 2 in 7691
        // with 0 Fuel Ore and 200 colonists (2026-12-12 08:00). Colonists are free at Terra: drop them.
        if (HoldsBlockJumpFuel(situation.Snapshot?.HoldsEmpty, situation.Snapshot?.HoldsTotal, situation.Snapshot?.FuelOre,
                DateTimeOffset.UtcNow - _transWarpFuelBoughtAt) &&
            gameScriptRunner is IAutonomousPlanetOperations holds && IsCommandPromptEligible(situation) &&
            DateTimeOffset.UtcNow >= _nextFuelCargoClearAt)
        {
            _nextFuelCargoClearAt = DateTimeOffset.UtcNow.AddMinutes(2);
            IReadOnlyList<string> dropped = await holds.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken)
                .ConfigureAwait(false);
            return RecordPlanetStep(currentAgentId, situation, "Holds cleared for fuel", "ClearCargoHolds",
                "Dropped the cargo for jump fuel to reach the planet: " + string.Join(" | ", dropped.TakeLast(2)));
        }
        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, target, label, reason, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Journals the run's notes, resets the run, and returns the status refresh.</summary>
    private async Task<AutonomousTestActionResult> EndPlanetTradeAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        string summary = $"CEO planet trade ({_planetTrade?.Why ?? "no plan"}): " + string.Join("; ", _planetTradeNotes);
        if (summary.Length > 1800)
        {
            // The end of a long walk says how it ended: keep the start and the last 700 characters.
            summary = summary[..1000] + " ... " + summary[^700..];
        }
        // Eight runs on 2026-12-07 ended "PlanetToPort failed" and only the journal showed it: say so where the developers read.
        if (summary.Contains("failed", StringComparison.OrdinalIgnoreCase) || summary.Contains("gave up", StringComparison.OrdinalIgnoreCase))
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, currentAgentId, "diagnostic", "planet-trade-failed",
                summary, "planet trade"));
        }
        // A warp that threw (Farm 2, 2026-12-11 19:21: the dialog ended at the Command prompt of the port) may have moved the planet: its marker stays so
        // the next run finds it. Clearing it left Farm 2 at 17349 with every later landing at home failing.
        if (_planetTradeAt == (_team.BaseHomeSector ?? _home?.HomeSector) && !_planetWarpUncertain)
        {
            ClearPlanetAway();
        }
        _planetWarpUncertain = false;
        _planetSearchTried.Clear();
        _planetLocateTried = false;
        _planetLocateFailures = 0;
        _planetTradeStage = PlanetTradeStage.None;
        _planetTrade = null;
        _planetTradeAt = 0;
        _planetTradeAttempts = 0;
        _planetTradeNotes.Clear();
        ResetPlanetTradeFuel();
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo", summary), cancellationToken).ConfigureAwait(false);
        }
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    /// <summary>
    /// The planet's work at this port is done: the next closest port that has something to sell to the planet or buy from it takes the
    /// planet on, in any port combination; the chain ends when no port is left, the planet lacks the Fuel Ore to warp, or it is long enough.
    /// </summary>
    private async Task<AutonomousTestActionResult?> PlanetTradeNextPortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        PlanetTradePlan current = _planetTrade!;
        int at = _planetTradeAt;
        if (sector != at)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, at, $"sector {at}",
                "Planet trade: the ship stays with the planet to plan its next port.", cancellationToken).ConfigureAwait(false);
        }
        if (_callHomeSince != DateTimeOffset.MinValue || _planetTradeChain >= PlanetTradeMaximumChain || gameWorldProvider is null)
        {
            _planetTradeStage = PlanetTradeStage.PlanetHome;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        PlanetReport report = await planets.LandOnPlanetAsync(currentAgentId, current.Planet, cancellationToken).ConfigureAwait(false);
        try
        {
            if (report.PlanetNumber != current.PlanetNumber)
            {
                throw new InvalidOperationException($"{current.Planet} is planet #{report.PlanetNumber}, not #{current.PlanetNumber}");
            }
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, current.Planet, cancellationToken).ConfigureAwait(false);
        }
        IReadOnlyList<AutonomousNearbyPort> ports = await gameWorldProvider
            .GetPortsWithinHopsAsync(at, CorpPlanetTrade.MaximumHops, cancellationToken).ConfigureAwait(false);
        PlanetTradePlan? next = CorpPlanetTrade.Plan(
            [(current.Planet, current.PlanetNumber, report)],
            ports.Where(port => port.Sector != at).ToList(),
            _planetTradeNoDriveUntil.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            _planetTradePortSkippedUntil.Keys.Concat(PortsRestingFromPlanetTrade()).Concat(_rivalSites.Keys.Where(RivalHoldsSite)).ToHashSet(),
            new HashSet<int>(), HomeAsksFor);
        if (next is null)
        {
            _planetTradeNotes.Add($"the walk ends after {_planetTradeChain} port(s): no port nearby has anything left to trade with {current.Planet}");
            _planetTradeStage = PlanetTradeStage.PlanetHome;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        _planetTrade = next;
        _planetTradeFrom = at;
        _planetTradeChain++;
        _planetTradeStartedAt = DateTimeOffset.UtcNow;
        _planetTradeAttempts = 0;
        ResetPlanetTradeFuel();
        _planetTradeNotes.Add($"next port {next.Port.Sector} ({_planetTradeChain} of at most {PlanetTradeMaximumChain})");
        _planetTradeStage = PlanetTradeStage.ShipToPort;
        return AutonomousTestActionResult.StatusRefreshPending;
    }

    private static string DescribePlanetTrade(string label, PlanetPortTradeResult result)
    {
        string sold = result.Sold.Count == 0 ? "nothing" : string.Join(", ", result.Sold.Select(pair => $"{pair.Value:N0} {PlanetProductLabel(pair.Key)}"));
        string bought = result.Bought.Count == 0 ? "nothing" : string.Join(", ", result.Bought.Select(pair => $"{pair.Value:N0} {PlanetProductLabel(pair.Key)}"));
        string buying = result.BuyingPercent.Count == 0
            ? string.Empty
            : " (port buying " + string.Join(", ", result.BuyingPercent.Select(pair => $"{PlanetProductLabel(pair.Key)} {pair.Value}%")) + ")";
        return $"{label}: sold {sold}, bought {bought}{buying}";
    }

    private static string PlanetProductLabel(PlanetProduct product) => product switch
    {
        PlanetProduct.FuelOre => "Fuel Ore",
        PlanetProduct.Organics => "Organics",
        _ => "Equipment"
    };
}
