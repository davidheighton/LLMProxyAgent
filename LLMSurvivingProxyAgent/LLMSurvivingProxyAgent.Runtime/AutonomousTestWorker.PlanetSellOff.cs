using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

// ------------------------------------------------------------------------------------------------------------
// Planet product sell-off (user, 2026-11-30): the CEO carries the home farms' spare Equipment and Organics to a nearby
// port that buys them, buys Fuel Ore there when that port sells it and leaves it on the farm with the most room, and
// banks the proceeds in the Farm 2 treasury. A port that would not take the whole load gets a port upgrade for that
// product. Runs only while the CEO's flagship is not wanted for an escort, swap, distress call or strike; a run pauses
// (cargo aboard) whenever one comes up and picks up where it left off.
// ------------------------------------------------------------------------------------------------------------

public sealed partial class AutonomousTestWorker
{
    private enum SellOffStage { None, Sell, AfterSale, Deliver }

    private static readonly TimeSpan SellOffInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SellOffIdleInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan SellOffSurveyMaxAge = TimeSpan.FromHours(2);
    private static readonly TimeSpan SellOffGiveUpAfter = TimeSpan.FromMinutes(90);

    private SellOffStage _sellOffStage = SellOffStage.None;
    private SellOffPlan? _sellOff;
    private DateTimeOffset _sellOffStartedAt;
    private DateTimeOffset _nextSellOffAt;
    private DateTimeOffset _nextSellOffNoteAt;
    private DateTimeOffset _nextSellOffHomeTripAt;

    private static string StoreFill(PlanetReport report, PlanetProduct product) =>
        report.Row(product) is { PlanetMaximum: > 0 } row ? $"{row.PlanetAmount:N0}/{row.PlanetMaximum:N0}" : "?";
    private long _sellOffCreditsBefore;
    private int _sellOffFuelAboard;
    private DateTimeOffset _sellOffSoldAt;
    private readonly Dictionary<int, DateTimeOffset> _sellOffPortSkippedUntil = [];
    private readonly List<string> _sellOffNotes = [];

    private async Task<AutonomousTestActionResult?> TryRunPlanetSellOffAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        // The first citadel is paid in the goods a sell-off sells. Corp-c's strategist raised it to "fund colonist recruitment", which costs
        // nothing, with 0 Organics on the planet that needed 2,000 (2026-12-27 12:39).
        if (HomeHasNoCitadelYet && _sellOffStage == SellOffStage.None && IsCorpCeo(currentAgentId))
        {
            GateBlocked("RunPlanetSellOff", RuleLedger.WaitingForFirstCitadel);
            return null;
        }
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
            !IsCommandPromptEligible(situation))
        {
            GateBlocked("RunPlanetSellOff", PlanetRoutineGate(currentAgentId, currentSector, situation));
            return null;
        }
        if (_sellOffStage != SellOffStage.None && _sellOff is { } running &&
            DateTimeOffset.UtcNow - _sellOffStartedAt > SellOffGiveUpAfter && _sellOffStage != SellOffStage.Deliver)
        {
            _sellOffNotes.Add($"gave up on the port in sector {running.Port.Sector} after {SellOffGiveUpAfter.TotalMinutes:N0} min");
            _sellOffPortSkippedUntil[running.Port.Sector] = DateTimeOffset.UtcNow.AddHours(6);
            _sellOffStage = SellOffStage.Deliver;
        }
        try
        {
            return _sellOffStage switch
            {
                SellOffStage.None => await StartPlanetSellOffAsync(currentAgentId, sessionState, situation, snapshot, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false),
                SellOffStage.Sell => await SellAtSellOffPortAsync(currentAgentId, sessionState, situation, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                SellOffStage.AfterSale => await FinishSellOffSaleAsync(currentAgentId, sessionState, situation, snapshot, sector, planets, cancellationToken)
                    .ConfigureAwait(false),
                _ => await DeliverSellOffAsync(currentAgentId, sessionState, situation, snapshot, sector, home, planets, cancellationToken)
                    .ConfigureAwait(false)
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Planet sell-off ({Stage}) failed for agent {AgentId}.", _sellOffStage, currentAgentId);
            if (_sellOff is { } failed && _sellOffStage is SellOffStage.Sell or SellOffStage.AfterSale)
            {
                _sellOffPortSkippedUntil[failed.Port.Sector] = DateTimeOffset.UtcNow.AddHours(6);
            }
            _sellOffNotes.Add($"{_sellOffStage} failed: {exception.Message}");
            // Whatever happened, take what is aboard home; a failed delivery ends the run.
            _sellOffStage = _sellOffStage == SellOffStage.Deliver || _sellOff is null ? SellOffStage.None : SellOffStage.Deliver;
            if (_sellOffStage == SellOffStage.None)
            {
                await EndPlanetSellOffAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            }
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }

    private async Task<AutonomousTestActionResult?> StartPlanetSellOffAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        // Nothing took the CEO home: it roams (fleet cleanup, moves) and the run starts only at home with empty holds, so
        // it never started (the strategist's own note, 2026-12-07 00:28: "CEO's absence from home sector prevents critical
        // sell-off/trade rules from running"). When a run is otherwise ready, travel home, at most every 30 minutes.
        if (DateTimeOffset.UtcNow >= _nextSellOffAt &&
            sector != home &&
            DateTimeOffset.UtcNow >= _nextSellOffHomeTripAt &&
            _fuelDepotStage == "None" &&
            snapshot.HoldsTotal is > 0 &&
            snapshot.HoldsEmpty == snapshot.HoldsTotal &&
            sessionState.Travel is null &&
            Tunable("sell_off.go_home") > 0 &&
            // Not from Terra: arriving there with empty holds to fetch colonists looked like an idle CEO, and the sell-off sent it
            // home unloaded, twice in an hour, while every home planet had no colonists (corp-b, 2026-12-22 16:59 and 17:35).
            sector != 1 &&
            DateTimeOffset.UtcNow >= _colonistFetchUntil &&
            // Only when the run could plan at home: there it waited for farm surveys and did nothing ("CEO planet sell-off waiting").
            CitadelPlanetNames.All(planetName => _planetSurvey.TryGetValue(planetName, out var surveyed) &&
                surveyed.Report.Production.Count > 0 &&
                DateTimeOffset.UtcNow - surveyed.At <= TimeSpan.FromHours(Tunable("sell_off.survey_max_age_hours"))))
        {
            _nextSellOffHomeTripAt = DateTimeOffset.UtcNow.AddMinutes(30);
            if (await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                    "The planet sell-off is due: go home to start it.", cancellationToken).ConfigureAwait(false) is { } homeTrip)
            {
                return homeTrip;
            }
        }
        if (DateTimeOffset.UtcNow < _nextSellOffAt ||
            sector != home ||
            // The colonizing fuel run uses the same holds.
            _fuelDepotStage != "None" ||
            snapshot.HoldsTotal is not ({ } holds and > 0) ||
            snapshot.HoldsEmpty != holds ||
            snapshot.SynchronizedCredits is not { } credits)
        {
            GateBlocked("RunPlanetSellOff",
                DateTimeOffset.UtcNow < _nextSellOffAt ? _sellOffFoundNothing ? RuleLedger.FoundNothing : "waiting for the next sell-off interval"
                : sector != home ? "CEO not in the home sector"
                : _fuelDepotStage != "None" ? "fuel depot run in progress"
                : snapshot.HoldsTotal is not > 0 ? "holds unknown"
                : snapshot.HoldsEmpty != snapshot.HoldsTotal ? "holds not empty"
                : "credits unknown");
            return null;
        }
        // The CEO's maintenance surveys the farms (colonist balance, every hour); a run plans from that survey only.
        var farms = new List<(string Planet, PlanetReport Report)>();
        foreach (string planetName in CitadelPlanetNames)
        {
            if (!_planetSurvey.TryGetValue(planetName, out var seen) ||
                seen.Report.Production.Count == 0 ||
                DateTimeOffset.UtcNow - seen.At > TimeSpan.FromHours(Tunable("sell_off.survey_max_age_hours")))
            {
                GateBlocked("RunPlanetSellOff", $"no fresh survey of {planetName}");
                if (DateTimeOffset.UtcNow >= _nextSellOffNoteAt)
                {
                    _nextSellOffNoteAt = DateTimeOffset.UtcNow.AddMinutes(30);
                    return RecordPlanetStep(currentAgentId, situation, "CEO planet sell-off waiting", "MovePlanetProduct",
                        $"CEO sell-off cannot plan: no fresh survey of {planetName} (needs one within {Tunable("sell_off.survey_max_age_hours"):0.#} h).");
                }
                return null;
            }
            farms.Add((planetName, seen.Report));
        }
        _nextSellOffAt = DateTimeOffset.UtcNow + Minutes(Tunable("sell_off.interval_minutes"));
        _sellOffFoundNothing = false;
        foreach (int expired in _sellOffPortSkippedUntil.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
        {
            _sellOffPortSkippedUntil.Remove(expired);
        }
        IReadOnlyList<AutonomousNearbyPort> ports = await gameWorldProvider!
            .GetPortsWithinHopsAsync(home, CorpPlanetSellOff.MaximumHops, cancellationToken).ConfigureAwait(false);
        if (CorpPlanetSellOff.Plan(farms, ports, holds, _sellOffPortSkippedUntil.Keys.ToHashSet(), HomeAsksFor) is not { } plan)
        {
            _nextSellOffAt = DateTimeOffset.UtcNow + Minutes(Tunable("sell_off.idle_interval_minutes"));
            _sellOffFoundNothing = true;
            GateBlocked("RunPlanetSellOff", RuleLedger.FoundNothing);
            string stores = string.Join("; ", farms.Select(farm =>
                $"{farm.Planet} Eq {StoreFill(farm.Report, PlanetProduct.Equipment)} Org {StoreFill(farm.Report, PlanetProduct.Organics)}"));
            return RecordPlanetStep(currentAgentId, situation, "CEO planet sell-off nothing to sell", "MovePlanetProduct",
                $"CEO sell-off: no trip worth making ({holds} holds, {ports.Count} ports within {CorpPlanetSellOff.MaximumHops} hops; " +
                $"sells from stores at {CorpPlanetSellOff.SellFromFill:P0} full, keeps {CorpPlanetSellOff.KeepFill:P0}). Stores: {stores}.");
        }
        if (sessionState.WorldTradeModeStarted && gameScriptRunner is not null)
        {
            await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            sessionState.WorldTradeModeStarted = false;
            sessionState.ActiveScriptObjective = null;
            return AutonomousTestActionResult.StatusRefreshPending;
        }

        _sellOffNotes.Clear();
        _sellOffCreditsBefore = credits;
        _sellOffFuelAboard = 0;
        int taken = 0;
        foreach (var byPlanet in plan.Loads.GroupBy(load => load.Planet, StringComparer.OrdinalIgnoreCase))
        {
            await planets.LandOnPlanetAsync(currentAgentId, byPlanet.Key, cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (SellOffLoad load in byPlanet)
                {
                    int moved = await planets.MovePlanetProductAsync(currentAgentId, load.Product, take: true, load.Units, cancellationToken)
                        .ConfigureAwait(false);
                    taken += Math.Max(0, moved);
                    _sellOffNotes.Add($"took {moved:N0} {load.Product} from {load.Planet}");
                }
            }
            finally
            {
                await LeavePlanetQuietlyAsync(planets, currentAgentId, byPlanet.Key, cancellationToken).ConfigureAwait(false);
            }
            _planetSurvey.Remove(byPlanet.Key);
        }
        if (taken <= 0)
        {
            _nextSellOffAt = DateTimeOffset.UtcNow + Minutes(Tunable("sell_off.idle_interval_minutes"));
            await EndPlanetSellOffAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
        _sellOff = plan;
        _sellOffStartedAt = DateTimeOffset.UtcNow;
        _sellOffStage = SellOffStage.Sell;
        return RecordPlanetStep(currentAgentId, situation, "CEO planet sell-off", "MovePlanetProduct",
            $"CEO sell-off: loaded {taken:N0} units to {plan.Why}.");
    }

    private async Task<AutonomousTestActionResult?> SellAtSellOffPortAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        SellOffPlan plan = _sellOff!;
        int port = plan.Port.Sector;
        if (sector != port)
        {
            if (sessionState.Travel is { } trip && trip.Destination.Sector == port)
            {
                return null;
            }
            sessionState.Travel = null;
            return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, port,
                $"port {port}", "Sell the home farms' Equipment and Organics.", cancellationToken).ConfigureAwait(false);
        }
        IReadOnlyList<string> lines = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: false, cancellationToken)
            .ConfigureAwait(false);
        _sellOffNotes.Add($"sold at {port}: " + string.Join(" | ", lines.Where(line =>
            line.Contains("credits", StringComparison.OrdinalIgnoreCase)).TakeLast(3)));
        _sellOffStage = SellOffStage.AfterSale;
        _sellOffSoldAt = DateTimeOffset.UtcNow;
        // A fresh ship display shows what the port would not take.
        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutonomousTestActionResult?> FinishSellOffSaleAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        SellOffPlan plan = _sellOff!;
        if (sector != plan.Port.Sector)
        {
            // Moved off the port (a flight, say): no fuel this time, take the rest home.
            _sellOffStage = SellOffStage.Deliver;
            return null;
        }
        // Cargo the port would not take: invest in its buying of that product, then sell again. Only from a ship display
        // seen after the sale (a stale one still shows the whole load); after two minutes without one, no upgrade.
        bool freshCargo = snapshot.ObservedAt >= _sellOffSoldAt;
        if (!freshCargo && DateTimeOffset.UtcNow - _sellOffSoldAt < TimeSpan.FromMinutes(2))
        {
            return null;
        }
        long credits = freshCargo ? snapshot.SynchronizedCredits ?? 0 : 0;
        foreach (PlanetProduct product in new[] { PlanetProduct.Equipment, PlanetProduct.Organics })
        {
            int unsold = product == PlanetProduct.Equipment ? snapshot.Equipment ?? 0 : snapshot.Organics ?? 0;
            int productNumber = (int)product;
            if (unsold <= 0 || _portProductsMaxed.Contains((plan.Port.Sector, productNumber)) || credits < PortUpgradeMinimumCredits)
            {
                continue;
            }
            long budget = Math.Min(PortUpgradeMaximumBudget, credits - PortUpgradeReserveCredits);
            int units = CorpPlanetSellOff.UpgradeUnitsForUnsold(unsold, budget, PortUnitCost[productNumber]);
            if (units <= 0)
            {
                continue;
            }
            PortUpgradeResult upgrade = await planets.UpgradePortAsync(currentAgentId, productNumber, units, cancellationToken)
                .ConfigureAwait(false);
            if (upgrade.MaximumUnits is 0 || upgrade.UnitsInvested >= upgrade.MaximumUnits)
            {
                _portProductsMaxed.Add((plan.Port.Sector, productNumber));
            }
            credits -= upgrade.UnitsInvested * (long)PortUnitCost[productNumber];
            _sellOffNotes.Add($"upgraded the port's {product} buying by {upgrade.UnitsInvested} units for {unsold:N0} unsold");
            if (upgrade.UnitsInvested > 0)
            {
                await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: false, cancellationToken).ConfigureAwait(false);
                await PostTeamAsync(currentAgentId, "port",
                    $"{plan.Port.Sector}|{CorpPlanetSellOff.Pattern(plan.Port.PortClass)}|{product}|{upgrade.UnitsInvested}" +
                    (_portProductsMaxed.Contains((plan.Port.Sector, productNumber)) ? "|maxed" : string.Empty), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        if (plan.FuelPlanet is not null && plan.FuelUnits > 0)
        {
            _sellOffFuelAboard = await planets.BuyFuelOreAsync(currentAgentId, plan.FuelUnits, cancellationToken).ConfigureAwait(false);
            _sellOffNotes.Add($"bought {_sellOffFuelAboard:N0} Fuel Ore");
        }
        _sellOffStage = SellOffStage.Deliver;
        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutonomousTestActionResult?> DeliverSellOffAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        GameSnapshot snapshot,
        int sector,
        int home,
        IAutonomousPlanetOperations planets,
        CancellationToken cancellationToken)
    {
        if (sector != home)
        {
            if (sessionState.Travel is { } trip && trip.Destination.Sector == home)
            {
                return null;
            }
            sessionState.Travel = null;
            return await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, home, "home",
                "Bring the sell-off's Fuel Ore and credits home.", cancellationToken).ConfigureAwait(false);
        }
        SellOffPlan? plan = _sellOff;
        // Fuel Ore to the farm with room; product the port would not take back to the treasury farm.
        int fuel = _sellOffFuelAboard;
        if (plan?.FuelPlanet is { } fuelPlanet && fuel > 0 &&
            !string.Equals(fuelPlanet, TreasuryPlanetName, StringComparison.OrdinalIgnoreCase))
        {
            await planets.LandOnPlanetAsync(currentAgentId, fuelPlanet, cancellationToken).ConfigureAwait(false);
            try
            {
                int left = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, fuel, cancellationToken)
                    .ConfigureAwait(false);
                _sellOffNotes.Add($"left {left:N0} Fuel Ore on {fuelPlanet}");
                fuel = 0;
            }
            finally
            {
                await LeavePlanetQuietlyAsync(planets, currentAgentId, fuelPlanet, cancellationToken).ConfigureAwait(false);
            }
            _planetSurvey.Remove(fuelPlanet);
        }

        long proceeds = Math.Max(0, (snapshot.SynchronizedCredits ?? 0) - _sellOffCreditsBefore);
        await planets.LandOnPlanetAsync(currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
        try
        {
            if (fuel > 0)
            {
                int left = await planets.MovePlanetProductAsync(currentAgentId, PlanetProduct.FuelOre, take: false, fuel, cancellationToken)
                    .ConfigureAwait(false);
                _sellOffNotes.Add($"left {left:N0} Fuel Ore on {TreasuryPlanetName}");
            }
            foreach ((PlanetProduct product, int? aboard) in new[] { (PlanetProduct.Equipment, snapshot.Equipment), (PlanetProduct.Organics, snapshot.Organics) })
            {
                if (aboard is > 0 and var units)
                {
                    int left = await planets.MovePlanetProductAsync(currentAgentId, product, take: false, units, cancellationToken)
                        .ConfigureAwait(false);
                    _sellOffNotes.Add($"returned {left:N0} unsold {product} to {TreasuryPlanetName}");
                }
            }
            if (proceeds > 0)
            {
                // User rule: no deposit into an undefended citadel (as the treasury deposit itself).
                int shipFighters = snapshot.Ship?.Fighters ?? 0;
                int defended = await planets.LeavePlanetFightersAsync(currentAgentId, TreasuryPlanetDefence,
                    Math.Max(0, shipFighters - TreasuryShipKeepsFighters), cancellationToken).ConfigureAwait(false);
                if (defended < 0)
                {
                    _sellOffNotes.Add($"kept the {proceeds:N0} proceeds aboard: {TreasuryPlanetName} is short of {TreasuryPlanetDefence:N0} fighters");
                }
                else
                {
                    IReadOnlyList<string> reply = await planets.DepositCitadelTreasuryAsync(currentAgentId, proceeds, cancellationToken)
                        .ConfigureAwait(false);
                    string deposited = $"Sell-off proceeds: deposited {proceeds:N0} credits in the {TreasuryPlanetName} treasury: " +
                        string.Join(" | ", reply.Where(line => line.Contains("Treasury", StringComparison.OrdinalIgnoreCase)).TakeLast(1));
                    _sellOffNotes.Add(deposited);
                    // Members learn the corp's reserve from the treasury line, as from any deposit.
                    await PostTeamAsync(currentAgentId, "treasury", deposited.Length <= 400 ? deposited : deposited[..400], cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await LeavePlanetQuietlyAsync(planets, currentAgentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
        }
        _planetSurvey.Remove(TreasuryPlanetName);
        string summary = await EndPlanetSellOffAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        RecordPlanetStep(currentAgentId, situation, "CEO planet sell-off", "DepositTreasury", summary);
        return await RefreshAfterBankAsync(currentAgentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Journals the run's notes, resets the run, and returns the summary.</summary>
    private async Task<string> EndPlanetSellOffAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        string summary = $"CEO sell-off ({_sellOff?.Why ?? "no plan"}): " + string.Join("; ", _sellOffNotes);
        if (summary.Length > 900)
        {
            summary = summary[..900];
        }
        _sellOffStage = SellOffStage.None;
        _sellOff = null;
        _sellOffFuelAboard = 0;
        _sellOffNotes.Clear();
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Ceo", summary), cancellationToken).ConfigureAwait(false);
        }
        return summary;
    }
}
