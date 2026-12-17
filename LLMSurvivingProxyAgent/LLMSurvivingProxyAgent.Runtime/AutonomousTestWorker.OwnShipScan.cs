using System.Globalization;
using Microsoft.Extensions.Logging;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The pilot's own-ship scan (2026-12-06, user: "an agent should always know the stats of its own ship"). Every pilot runs the
/// computer's "Scan Current Ship" on the ship it flies before any routine uses it, and again after any change of ship.
/// The scanned stats go into the pilot's ship facts, so the brain and the routines work from the real numbers.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private const int OwnShipScanRetryMinutes = 5;

    private string? _ownScanShipName;
    private string? _ownScanShipType;
    private ShipSpec? _ownShipSpec;
    private DateTimeOffset _ownScanRetryAt = DateTimeOffset.MinValue;

    /// <summary>Whether the hull flown right now is the type this pilot has scanned (the stats belong to the hull type).</summary>
    private bool OwnShipScanned(GameSnapshot snapshot) =>
        _ownShipSpec is not null &&
        string.Equals(HullName(snapshot.Ship?.ShipType), _ownScanShipType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The hull's name without the status line's trailing counters: a captured hull reads "Cardassian Keldon Ported=391
    /// Kills=0", and the counters change every few minutes (observed 2026-12-06 11:22 and 11:27: the Keldon rescanned each time).
    /// </summary>
    public static string HullName(string? shipType)
    {
        if (string.IsNullOrWhiteSpace(shipType))
        {
            return string.Empty;
        }
        int counters = shipType.IndexOf(" Ported=", StringComparison.OrdinalIgnoreCase);
        return (counters >= 0 ? shipType[..counters] : shipType).Trim();
    }

    /// <summary>
    /// True when the ship flown is a hull whose spec says it cannot carry a TransWarp drive: it moves by warp routes only.
    /// The interdictor tactic for such a hull (docs/INTERDICTOR_TACTICS.md) is keyed on this, not on a hull name, so any
    /// interdictor hull discovered later gets the same treatment (user, 2026-12-06).
    /// </summary>
    private bool WalksOnly(GameSnapshot? snapshot) =>
        !(_transWarpOwned && string.Equals(_transWarpOwnedShip, snapshot?.Ship?.Name, StringComparison.OrdinalIgnoreCase)) &&
        snapshot?.Ship?.ShipType is { Length: > 0 } type &&
        CorpFleetPlanner.SpecFor(HullName(type), _team.ShipSpecs) is { TransWarp: false };

    /// <summary>The hull type last seen printing an "Interdictor ON" line, not yet shared with the corp.</summary>
    private string? _interdictorHullSeen;
    private readonly HashSet<string> _interdictorHullsShared = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A hull whose own screen prints "Interdictor ON" carries a generator, whatever the computer sheet says (the sheet has no
    /// such line). The spec is marked and shared, so the CEO's fleet plan treats the hull as a capture ship (observed
    /// 2026-12-06: the capture pilot flew a Keldon the plan did not know was an interdictor, and looped for a Soyuz).
    /// </summary>
    private async Task ShareInterdictorHullAsync(string currentAgentId, CancellationToken cancellationToken)
    {
        if (_interdictorHullSeen is not { Length: > 0 } hull || _interdictorHullsShared.Contains(hull))
        {
            return;
        }
        if (CorpFleetPlanner.SpecFor(hull, _team.ShipSpecs) is not { } known)
        {
            return; // the spec is not known yet: tried again once the scan or inventory has read it
        }
        _interdictorHullsShared.Add(hull);
        if (known.Interdictor)
        {
            return;
        }
        ShipSpec marked = known with { Interdictor = true };
        _team.ShipSpecs.RemoveAll(spec => string.Equals(spec.Name, known.Name, StringComparison.OrdinalIgnoreCase));
        _team.ShipSpecs.Add(marked);
        await PostTeamAsync(currentAgentId, "fleet-specs", CorpFleetPlanner.FormatSpecs([marked]), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The scanned stats as one ship-facts line, or the reason they are missing.</summary>
    private string OwnShipStatsFact(GameSnapshot snapshot)
    {
        if (!OwnShipScanned(snapshot) || _ownShipSpec is not { } spec)
        {
            return "Ship stats: not scanned yet (the computer scan is due before this ship's stats are used).";
        }
        return $"Ship stats (computer scan): {spec.MaxHolds} max holds, {spec.MaxFighters:N0} max fighters, {spec.MaxShields:N0} max shields, " +
               $"TransWarp {(spec.TransWarp ? "yes" : "no")}, {spec.TurnsPerWarp} turns a warp, " +
               $"offensive odds {spec.OffensiveOdds.ToString("0.0#", CultureInfo.InvariantCulture)}:1, " +
               $"defensive odds {spec.DefensiveOdds.ToString("0.0#", CultureInfo.InvariantCulture)}:1.";
    }

    /// <summary>
    /// Scans the ship flown when its stats are not known yet. Runs at a Command prompt only, and retries after a short wait
    /// when the sheet cannot be read.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryScanOwnShipAsync(
        string currentAgentId,
        GameSituationReport situation,
        GameSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            !IsCommandPromptEligible(situation) ||
            snapshot.Ship?.ShipType is not { Length: > 0 } type ||
            snapshot.Ship.Name is not { Length: > 0 } name ||
            OwnShipScanned(snapshot) ||
            DateTimeOffset.UtcNow < _ownScanRetryAt)
        {
            return null;
        }
        _ownScanRetryAt = DateTimeOffset.UtcNow.AddMinutes(OwnShipScanRetryMinutes);
        statusStore?.SetActivity(currentAgentId, $"Scanning the ship flown: {name} ({type})", situation);

        IReadOnlyList<string> sheet;
        try
        {
            sheet = await planets.ReadCurrentShipSpecsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Own-ship scan of {Ship} failed for agent {AgentId}.", name, currentAgentId);
            return null;
        }

        string hullName = HullName(type);
        ShipSpec? scanned = CorpFleetPlanner.ParseScannedSheet(hullName, sheet);
        if (scanned is null)
        {
            logger.LogWarning("Own-ship scan of {Ship} returned no readable sheet for agent {AgentId}; retrying.", name, currentAgentId);
            return null;
        }

        _ownScanShipName = name;
        _ownScanShipType = hullName;
        _ownShipSpec = scanned;
        return RecordPlanetStep(currentAgentId, situation, "Scanned the ship flown", "ScanShip",
            $"{name} ({type}): {scanned.MaxHolds} holds, {scanned.MaxFighters:N0} fighters, {scanned.MaxShields:N0} shields, " +
            $"TransWarp {(scanned.TransWarp ? "yes" : "no")}, {scanned.TurnsPerWarp} turns a warp.");
    }
}
