using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Planet shield depot (user, 2026-12-07: a planet or a pair of planets can become a mobile command centre; 2026-12-12: planets
/// become re-arm locations). A member home with more shields than it needs stores the surplus ("T") - members leave StarDock
/// full - and a member home short of shields takes them back ("F"). The depot is Farm 3, which stays home (Farm 2 leaves on
/// planet trades: two refills found it away on 2026-12-12). The Rin
/// reloader scripts ("g f&lt;N&gt; *" at the citadel) refill a ship's shields from the planet's Shield Generator, 10 ship shields
/// per planetary shield. A member home with its shields below the refill level lands on the treasury planet and takes what it
/// lacks instead of buying shields at a port. A planet with nothing stored simply gives nothing; the attempt is repeated
/// after the interval. The first attempts are written to the developer feedback file so the generator's real prompts show.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private string ShieldDepotPlanetName => HomeFarm(PlanetProduct.FuelOre, "Farm 3");
    private DateTimeOffset _nextShieldStockAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextShieldGateReportAt = DateTimeOffset.MinValue;
    private int _shieldDepositsLogged;

    /// <summary>
    /// Planetary shields the depot held when any member last read it; 0 until read. Members run in separate processes, so the
    /// file is read every time: a copy kept from startup stayed at 710 while the depot held 889 (2026-12-13).
    /// </summary>
    private static int ShieldDepotStock => ReadShieldDepotStock();

    private static string ShieldDepotStockPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(ShieldStoreEmptyPath)!, "planet-shield-stock.txt");

    private static int ReadShieldDepotStock()
    {
        try
        {
            return System.IO.File.Exists(ShieldDepotStockPath) &&
                   int.TryParse(System.IO.File.ReadAllText(ShieldDepotStockPath).Trim(), out int stock) ? stock : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The generator's own count, the latest one printed: "... the Planetary Shielding System has 1,200".</summary>
    public static int? ShieldDepotStockIn(IEnumerable<string> lines)
    {
        int? stock = null;
        foreach (string line in lines)
        {
            System.Text.RegularExpressions.Match match =
                System.Text.RegularExpressions.Regex.Match(line, @"Shield(?:ing)? System has (?<stock>[\d,]+)");
            if (match.Success)
            {
                stock = int.Parse(match.Groups["stock"].Value.Replace(",", string.Empty), System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return stock;
    }

    /// <summary>Planetary shields to store: what the ship has above its keep level, up to what the depot still wants.</summary>
    public static int ShieldDepositAmount(int shields, int maximum, double keep, int stock, int target)
    {
        int surplus = (shields - (int)Math.Ceiling(maximum * keep)) / 10;
        int wanted = Math.Min(surplus, target - stock);
        return wanted >= MinimumShieldDeposit ? wanted : 0;
    }

    private const int MinimumShieldDeposit = 50;

    private void RememberShieldDepotStock(IReadOnlyList<string> lines)
    {
        if (ShieldDepotStockIn(lines) is not { } stock)
        {
            return;
        }
        DateTimeOffset emptyUntil = stock > 0 ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow.AddHours(3);
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ShieldDepotStockPath)!);
            System.IO.File.WriteAllText(ShieldDepotStockPath, stock.ToString(System.Globalization.CultureInfo.InvariantCulture));
            System.IO.File.WriteAllText(ShieldStoreEmptyPath, emptyUntil.ToString("O"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Shield depot state not written: {Message}", exception.Message);
        }
    }

    /// <summary>Stores a home member's surplus shields on the depot. The defender and the capture ship keep theirs.</summary>
    private async Task<AutonomousTestActionResult?> TryStockPlanetShieldsAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions || Tunable("planet.shield_stock") <= 0 ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            DateTimeOffset.UtcNow < _nextShieldStockAt || DateTimeOffset.UtcNow < _noCitadelUntil || sessionState.Travel is not null || sessionState.WorldTradeModeStarted ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home || currentSector != home ||
            situation.Snapshot is not { Shields: { } shields } snapshot ||
            string.Equals(CorpEscort(), agentId, StringComparison.OrdinalIgnoreCase) ||
            IsCaptureShip(snapshot.Ship?.ShipType) ||
            GameplayRewardCalculator.IsEscapePod(snapshot) || !IsCommandPromptEligible(situation))
        {
            return null;
        }
        ShipSpec? spec = _ownShipSpec ?? CorpFleetPlanner.SpecFor(OwnShipType(snapshot.Ship?.ShipType) ?? string.Empty, _team.ShipSpecs);
        int amount = ShieldDepositAmount(shields, spec?.MaxShields ?? 0, Tunable("planet.shield_stock_keep"),
            ShieldDepotStock, (int)Tunable("planet.shield_depot_target"));
        if (amount <= 0 || (spec?.MaxShields ?? 0) <= 0)
        {
            // Said now and then: the first build stored nothing and nothing showed why (2026-12-13).
            if (DateTimeOffset.UtcNow >= _nextShieldGateReportAt)
            {
                _nextShieldGateReportAt = DateTimeOffset.UtcNow.AddMinutes(30);
                DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "diagnostic", "planet-shield-gate",
                    $"Home and storing no shields: ship {snapshot.Ship?.ShipType} has {shields:N0} of {spec?.MaxShields.ToString("N0") ?? "unknown"}; " +
                    $"depot {ShieldDepotStock:N0} of {(int)Tunable("planet.shield_depot_target"):N0}.", $"{ShieldDepotPlanetName} in sector {home}"));
            }
            return null;
        }
        _nextShieldStockAt = DateTimeOffset.UtcNow.AddMinutes(Tunable("planet.shield_refill_minutes"));
        (IReadOnlyList<string> lines, string failure) =
            await MoveDepotShieldsAsync(planets, agentId, toPlanet: true, amount, cancellationToken).ConfigureAwait(false);
        if (failure.Contains("has no citadel", StringComparison.Ordinal))
        {
            // No shield generator without a citadel: wait as the treasury does rather than land again every refill interval.
            _nextShieldStockAt = DateTimeOffset.UtcNow.AddHours(3);
        }
        string text = $"Stored {amount:N0} planetary shields on {ShieldDepotPlanetName} (ship had {shields:N0}/{spec!.MaxShields:N0}; " +
                      $"depot now {ShieldDepotStock:N0}): " + string.Join(" | ", lines.TakeLast(8)) +
                      (failure.Length > 0 ? " Stopped: " + failure : string.Empty);
        if (_shieldDepositsLogged++ < 5)
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "capture", "planet-shield-stock",
                text.Length <= 4_000 ? text : text[..4_000], $"{ShieldDepotPlanetName} in sector {home}"));
        }
        RecordPlanetStep(agentId, situation, "Stored ship shields on the planet", "StockPlanetShields",
            text.Length <= 400 ? text : text[..400]);
        return await RefreshAfterBankAsync(agentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<string> Lines, string Failure)> MoveDepotShieldsAsync(
        IAutonomousPlanetOperations planets, string agentId, bool toPlanet, int planetaryShields, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = [];
        string failure = string.Empty;
        bool landed = false;
        try
        {
            await planets.LandOnPlanetAsync(agentId, ShieldDepotPlanetName, cancellationToken).ConfigureAwait(false);
            landed = true;
            lines = await planets.MovePlanetShieldsAsync(agentId, toPlanet, planetaryShields, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = $"{exception.GetType().Name}: {exception.Message}";
        }
        finally
        {
            if (landed)
            {
                try
                {
                    await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or InvalidDataException)
                {
                    failure += (failure.Length > 0 ? " " : string.Empty) + $"Leaving: {exception.Message}";
                }
                // Corp-b members were left at "Planet command (?=help) [D]" after storing shields and sat there 10-30 minutes
                // (2026-12-20 22:52, 23:18; 2026-12-21 08:31): the back-out lifts off from a planet prompt and sends nothing at Command.
                try
                {
                    await commandSender.SendAsync(agentId, new GameCommandRequest(GameCommand.BackOutOfStalledMenu), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
                {
                    logger.LogWarning(exception, "Agent {AgentId}: could not lift off after storing shields.", agentId);
                }
            }
        }
        RememberShieldDepotStock(lines);
        return (lines, failure);
    }

    private DateTimeOffset _nextShieldRefillAt = DateTimeOffset.MinValue;
    private int _shieldRefillsLogged;

    /// <summary>Shared by the corp: the depot planet held no shields when last asked (the first captures, 2026-12-07 09:19-09:51, were all empty).</summary>
    private static DateTimeOffset ShieldStoreEmptyUntil => ReadShieldStoreEmptyUntil();

    private static string ShieldStoreEmptyPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "planet-shield-empty-until.txt");

    /// <summary>Kept across restarts: the loop restarts the corp every half hour, which forgot an empty depot each time.</summary>
    private static DateTimeOffset ReadShieldStoreEmptyUntil()
    {
        try
        {
            return System.IO.File.Exists(ShieldStoreEmptyPath) &&
                   DateTimeOffset.TryParse(System.IO.File.ReadAllText(ShieldStoreEmptyPath).Trim(), null,
                       System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset until)
                ? until
                : DateTimeOffset.MinValue;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private async Task<AutonomousTestActionResult?> TryRefillShieldsFromPlanetAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions || Tunable("planet.shield_refill") <= 0 ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            DateTimeOffset.UtcNow < ShieldStoreEmptyUntil || DateTimeOffset.UtcNow < _nextShieldRefillAt || sessionState.Travel is not null ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home || currentSector != home ||
            situation.Snapshot is not { Shields: { } shields } snapshot ||
            // The capture ship cannot land (the Soyuz asked for shields 92 times and never got on the planet).
            IsCaptureShip(snapshot.Ship?.ShipType) ||
            GameplayRewardCalculator.IsEscapePod(snapshot) || !IsCommandPromptEligible(situation))
        {
            return null;
        }
        ShipSpec? spec = _ownShipSpec ?? CorpFleetPlanner.SpecFor(OwnShipType(snapshot.Ship?.ShipType) ?? string.Empty, _team.ShipSpecs);
        int maximum = spec?.MaxShields ?? 0;
        if (maximum <= 0 || shields >= maximum * Tunable("planet.shield_refill_below"))
        {
            return null;
        }
        _nextShieldRefillAt = DateTimeOffset.UtcNow.AddMinutes(Tunable("planet.shield_refill_minutes"));
        int planetaryShields = Math.Max(1, (maximum - shields) / 10);
        (IReadOnlyList<string> lines, string failure) =
            await MoveDepotShieldsAsync(planets, agentId, toPlanet: false, planetaryShields, cancellationToken).ConfigureAwait(false);
        string text = $"Asked {ShieldDepotPlanetName} for {planetaryShields:N0} planetary shields (ship {shields:N0}/{maximum:N0}): " +
                      string.Join(" | ", lines.TakeLast(12)) + (failure.Length > 0 ? " Stopped: " + failure : string.Empty);
        if (_shieldRefillsLogged++ < 5)
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "capture", "planet-shield-refill",
                text.Length <= 4_000 ? text : text[..4_000], $"{ShieldDepotPlanetName} in sector {home}"));
        }
        return RecordPlanetStep(agentId, situation, "Refilled ship shields from the planet", "RefillShieldsFromPlanet",
            text.Length <= 400 ? text : text[..400]);
    }
}
