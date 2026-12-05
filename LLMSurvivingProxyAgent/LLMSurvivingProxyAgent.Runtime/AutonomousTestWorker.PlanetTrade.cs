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
    private enum PlanetTradeStage { None, ShipToPort, PlanetToPort, AtPort, BuyFuel, DumpFuel, PlanetHome }

    private static readonly TimeSpan PlanetTradeInterval = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan PlanetTradeIdleInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan PlanetTradeGiveUpAfter = TimeSpan.FromMinutes(120);
    private static readonly TimeSpan PlanetTradeNoDriveHold = TimeSpan.FromHours(24);
    private static readonly TimeSpan PlanetTradePortHold = TimeSpan.FromHours(6);
    /// <summary>How old a deployed-fighter scan (G) may be and still tell where our grid fighters are laid.</summary>
    private static readonly TimeSpan DeployedGridScanMaxAge = TimeSpan.FromHours(2);
    private const int PlanetTradeMaximumAttempts = 3;
    /// <summary>Hold loads of Fuel Ore bought and left on the planet in one run, at most.</summary>
    private const int PlanetTradeMaximumFuelLoads = 12;

    private PlanetTradeStage _planetTradeStage = PlanetTradeStage.None;
    private PlanetTradePlan? _planetTrade;
    private DateTimeOffset _planetTradeStartedAt;
    private DateTimeOffset _nextPlanetTradeAt;
    private int _planetTradeAt;
    private int _planetTradeAttempts;
    private readonly Dictionary<string, DateTimeOffset> _planetTradeNoDriveUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, DateTimeOffset> _planetTradePortSkippedUntil = [];
    private readonly List<string> _planetTradeNotes = [];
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
    }

    private async Task<AutonomousTestActionResult?> TryRunPlanetTradeAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            !CeoFreeToHunt ||
            !_team.CaughtUp ||
            TowActive ||
            _flyingInterdictorHunter ||
            currentSector is not { } sector ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home ||
            situation.Snapshot is not { } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            gameWorldProvider is null ||
            !IsCommandPromptEligible(situation) ||
            // The sell-off carries the same holds and runs its own planet moves: one planet routine at a time.
            _sellOffStage != SellOffStage.None ||
            _fuelDepotStage != "None")
        {
            return null;
        }
        if (_planetTradeStage != PlanetTradeStage.None && _planetTrade is { } running &&
            DateTimeOffset.UtcNow - _planetTradeStartedAt > PlanetTradeGiveUpAfter)
        {
            _planetTradeNotes.Add($"gave up after {PlanetTradeGiveUpAfter.TotalMinutes:N0} min");
            _planetTradePortSkippedUntil[running.Port.Sector] = DateTimeOffset.UtcNow + PlanetTradePortHold;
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
                PlanetTradeStage.PlanetToPort => await PlanetTradeWarpToPortAsync(currentAgentId, sessionState, situation, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.AtPort => await TradeAtPlanetTradePortAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.BuyFuel => await BuyPlanetTradeFuelAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                PlanetTradeStage.DumpFuel => await DumpPlanetTradeFuelAsync(currentAgentId, sessionState, situation, sector, planets, cancellationToken)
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
        if (DateTimeOffset.UtcNow < _nextPlanetTradeAt || sector != home)
        {
            return null;
        }
        // The CEO's hourly survey of the citadel planets plans the run; without a fresh one, no run.
        var citadels = new List<(string Planet, int PlanetNumber, PlanetReport Report)>();
        foreach (string planetName in CitadelPlanetNames)
        {
            if (!_planetSurvey.TryGetValue(planetName, out var seen) ||
                seen.Report.Production.Count == 0 ||
                DateTimeOffset.UtcNow - seen.At > SellOffSurveyMaxAge)
            {
                return null;
            }
            citadels.Add((planetName, seen.Report.PlanetNumber, seen.Report));
        }
        // Where our grid fighters are laid comes from the deployed-fighter scan (G). It needs the fighter inventory loaded
        // (the status is in hand) and a recent scan; a stale scan is refreshed here, then the run is planned next time.
        bool inventoryLoaded = situation.Snapshot?.Ship?.Fighters is not null;
        if (inventoryLoaded && DateTimeOffset.UtcNow - _deployedGridScanAt > DeployedGridScanMaxAge &&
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
        _nextPlanetTradeAt = DateTimeOffset.UtcNow + PlanetTradeInterval;
        foreach (int expired in _planetTradePortSkippedUntil.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
        {
            _planetTradePortSkippedUntil.Remove(expired);
        }
        foreach (string expired in _planetTradeNoDriveUntil.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
        {
            _planetTradeNoDriveUntil.Remove(expired);
        }
        IReadOnlyList<AutonomousNearbyPort> ports = await gameWorldProvider!
            .GetPortsWithinHopsAsync(home, CorpPlanetSellOff.MaximumHops, cancellationToken).ConfigureAwait(false);
        PlanetTradePlan? plan = CorpPlanetTrade.Plan(citadels, ports,
            _planetTradeNoDriveUntil.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            _planetTradePortSkippedUntil.Keys.ToHashSet(),
            laidBeams);
        if (plan is null)
        {
            _nextPlanetTradeAt = DateTimeOffset.UtcNow + PlanetTradeIdleInterval;
            return null;
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        _planetTrade = plan;
        _planetTradeStartedAt = DateTimeOffset.UtcNow;
        _planetTradeAt = home;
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
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, port, $"port {port}",
                "Planet trade: the ship goes ahead to lay the locating beam for the planet's TransWarp.", cancellationToken).ConfigureAwait(false);
        }
        if (snapshot.Ship?.Fighters is not > 0)
        {
            throw new InvalidOperationException("the ship has no fighter to lay as the locating beam");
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
            throw new InvalidOperationException($"{plan.Planet} is planet #{report.PlanetNumber}, not #{plan.PlanetNumber}");
        }
        TransWarpOutcome outcome;
        try
        {
            outcome = await planets.PlanetaryTransWarpAsync(currentAgentId, port, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        }

        if (outcome == TransWarpOutcome.Arrived)
        {
            _planetSurvey.Remove(plan.Planet);
            _planetTradeAt = port;
            _planetTradeStage = PlanetTradeStage.AtPort;
            _planetTradeNotes.Add($"{plan.Planet} TransWarped to sector {port}");
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        if (outcome == TransWarpOutcome.NoDrive)
        {
            _planetTradeNoDriveUntil[plan.Planet] = DateTimeOffset.UtcNow + PlanetTradeNoDriveHold;
        }
        else
        {
            _planetTradePortSkippedUntil[port] = DateTimeOffset.UtcNow + PlanetTradePortHold;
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
            if (shortfall <= 0)
            {
                continue;
            }
            (bool invested, long spent) = await InvestInPortAsync(currentAgentId, port, product, shortfall, credits, planets, cancellationToken)
                .ConfigureAwait(false);
            credits -= spent;
            soldUpgraded |= invested && product != PlanetProduct.FuelOre;
        }
        if (soldUpgraded)
        {
            PlanetPortTradeResult second = await planets.NegotiatePlanetTradeAsync(currentAgentId, plan.PlanetNumber, retrySell,
                new Dictionary<PlanetProduct, int>(), cancellationToken).ConfigureAwait(false);
            _planetTradeNotes.Add(DescribePlanetTrade("after the port upgrade", second));
        }

        ResetPlanetTradeFuel();
        _planetTradeFuelLeft = plan.FuelUnits;
        _planetTradeStage = plan.FuelUnits > 0 ? PlanetTradeStage.BuyFuel : PlanetTradeStage.PlanetHome;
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
            _planetTradeStage = PlanetTradeStage.PlanetHome;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        int bought = await planets.BuyFuelOreAsync(currentAgentId, _planetTradeFuelLeft, cancellationToken).ConfigureAwait(false);
        if (bought <= 0)
        {
            _planetTradeNotes.Add($"port {port} sold the ship no Fuel Ore");
            _planetTradeStage = PlanetTradeStage.PlanetHome;
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        _planetTradeFuelAboard = bought;
        _planetTradeNotes.Add($"bought {bought:N0} Fuel Ore at port {port}");
        _planetTradeStage = PlanetTradeStage.DumpFuel;
        return AutonomousTestActionResult.StatusRefreshPending;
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
        _planetTradeStage = _planetTradeFuelLeft <= 0 || planetFull || _planetTradeFuelLoads >= PlanetTradeMaximumFuelLoads
            ? PlanetTradeStage.PlanetHome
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
        long budget = Math.Min(PortUpgradeMaximumBudget, credits - PortUpgradeReserveCredits);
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

    private void ResetPlanetTradeFuel()
    {
        _planetTradeFuelLeft = 0;
        _planetTradeFuelAboard = 0;
        _planetTradeFuelDelivered = 0;
        _planetTradeFuelLoads = 0;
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
        int here = _planetTradeAt;
        if (sector != here)
        {
            return await TravelForPlanetTradeAsync(currentAgentId, sessionState, situation, sector, here, $"sector {here}",
                "Planet trade: the ship returns to the planet's sector.", cancellationToken).ConfigureAwait(false);
        }
        await planets.LandOnPlanetAsync(currentAgentId, plan.Planet, cancellationToken).ConfigureAwait(false);
        TransWarpOutcome outcome;
        try
        {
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
        _planetTradeAttempts++;
        _planetTradeNotes.Add($"the TransWarp home gave {outcome}");
        if (_planetTradeAttempts >= PlanetTradeMaximumAttempts)
        {
            return await EndPlanetTradeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        return AutonomousTestActionResult.StatusRefreshPending;
    }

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
        return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, target, label, reason, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Journals the run's notes, resets the run, and returns the status refresh.</summary>
    private async Task<AutonomousTestActionResult> EndPlanetTradeAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        string summary = $"CEO planet trade ({_planetTrade?.Why ?? "no plan"}): " + string.Join("; ", _planetTradeNotes);
        if (summary.Length > 900)
        {
            summary = summary[..900];
        }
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
