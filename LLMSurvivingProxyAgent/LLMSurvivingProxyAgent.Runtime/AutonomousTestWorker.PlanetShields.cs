using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Planet shield depot (user, 2026-12-07: a planet or a pair of planets can become a mobile command centre; 2026-12-12: planets
/// become re-arm locations). A member home with more shields than it needs stores the surplus ("T") - members leave StarDock
/// full - and a member home short of shields takes them back ("F"). Every home planet with a citadel's shield generator is a
/// depot (user, 2026-12-22: not just one planet); planets that show no citadel are skipped for six hours. The Rin
/// reloader scripts ("g f&lt;N&gt; *" at the citadel) refill a ship's shields from the planet's Shield Generator, 10 ship shields
/// per planetary shield. A member home with its shields below the refill level lands on a depot holding shields and takes what
/// it lacks instead of buying shields at a port. A planet with nothing stored simply gives nothing; the attempt is repeated
/// after the interval. The first attempts are written to the developer feedback file so the generator's real prompts show.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private DateTimeOffset _nextShieldStockAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextShieldGateReportAt = DateTimeOffset.MinValue;
    private int _shieldDepositsLogged;

    /// <summary>
    /// Planetary shields the depots held when any member last read them, summed; 0 until read. Members run in separate
    /// processes, so the file is read every time: a copy kept from startup stayed at 710 while the depot held 889 (2026-12-13).
    /// </summary>
    private int ShieldDepotStock => ReadShieldDepots().Values.Sum(depot => depot.Stock);

    /// <summary>One file per corp: two corps run on this machine, and both have a "Farm 1" (2026-12-22).</summary>
    private string ShieldDepotsPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(ShieldStoreEmptyPath)!,
        $"planet-shield-depots-{(string.IsNullOrWhiteSpace(teamId) ? "solo" : string.Concat(teamId.Where(char.IsLetterOrDigit)))}.txt");

    /// <summary>One home planet as a shield depot: its last read stock, and until when it is known to have no citadel.</summary>
    private sealed record ShieldDepotState(int Stock, DateTimeOffset NoCitadelUntil);

    /// <summary>Every planet with a shield generator is a depot (user, 2026-12-22): "name|stock|no-citadel-until" lines.</summary>
    private Dictionary<string, ShieldDepotState> ReadShieldDepots()
    {
        var depots = new Dictionary<string, ShieldDepotState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!System.IO.File.Exists(ShieldDepotsPath))
            {
                return depots;
            }
            foreach (string line in System.IO.File.ReadAllLines(ShieldDepotsPath))
            {
                string[] parts = line.Split('|');
                if (parts.Length == 3 && parts[0].Length > 0 &&
                    int.TryParse(parts[1], out int stock) &&
                    DateTimeOffset.TryParse(parts[2], null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset until))
                {
                    depots[parts[0]] = new ShieldDepotState(stock, until);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return depots;
    }

    private void WriteShieldDepot(string planet, Func<ShieldDepotState, ShieldDepotState> update)
    {
        try
        {
            Dictionary<string, ShieldDepotState> depots = ReadShieldDepots();
            depots[planet] = update(depots.GetValueOrDefault(planet) ?? new ShieldDepotState(0, DateTimeOffset.MinValue));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ShieldDepotsPath)!);
            System.IO.File.WriteAllLines(ShieldDepotsPath, depots.Select(depot =>
                $"{depot.Key}|{depot.Value.Stock.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{depot.Value.NoCitadelUntil:O}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Shield depot state not written: {Message}", exception.Message);
        }
    }

    /// <summary>
    /// The home planets to try, best first: those holding shields, then the corp's citadel planets, then every other planet seen
    /// in the sector. A planet that showed no citadel is skipped for six hours.
    /// </summary>
    private IReadOnlyList<string> ShieldDepotCandidates(IAutonomousPlanetOperations planets, string agentId, int home)
    {
        Dictionary<string, ShieldDepotState> depots = ReadShieldDepots();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return depots.Where(depot => depot.Value.Stock > 0).OrderByDescending(depot => depot.Value.Stock).Select(depot => depot.Key)
            .Concat(CitadelPlanetNames)
            .Concat(planets.GetPlanetsInCurrentSector(agentId, home))
            .Select(name => name.Trim())
            .Where(name => name.Length > 0 && !(depots.TryGetValue(name, out ShieldDepotState? state) && state.NoCitadelUntil > now))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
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

    /// <summary>
    /// Why a landing showed a planet cannot be a depot: no citadel, or not in the sector at all (corp-b's CEO tried to land on
    /// "Halcyon 03-1328-2", absent from its home's landing list, about 80 times on 2026-12-21), or a citadel too low for a
    /// Planetary Shielding System (corp-a's level 3, 2026-12-22). Each is skipped for six hours.
    /// </summary>
    private static string? DepotUnusable(string failure) =>
        failure.Contains("has no citadel", StringComparison.Ordinal) ? "has no citadel" :
        failure.Contains("no Planetary Shielding System", StringComparison.Ordinal) ? "has a citadel without a shield generator" :
        failure.Contains("Planets listed:", StringComparison.Ordinal) ? "is not in the sector" : null;

    private void RememberShieldDepotStock(string planet, IReadOnlyList<string> lines)
    {
        if (ShieldDepotStockIn(lines) is not { } stock)
        {
            return;
        }
        WriteShieldDepot(planet, depot => depot with { Stock = stock });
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
            DateTimeOffset.UtcNow < _nextShieldStockAt || sessionState.Travel is not null || sessionState.WorldTradeModeStarted ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home || currentSector != home ||
            situation.Snapshot is not { Shields: { } shields } snapshot ||
            string.Equals(CorpEscort(), agentId, StringComparison.OrdinalIgnoreCase) ||
            IsCaptureShip(snapshot.Ship?.ShipType) ||
            GameplayRewardCalculator.IsEscapePod(snapshot) || !IsCommandPromptEligible(situation))
        {
            return null;
        }
        ShipSpec? spec = _ownShipSpec ?? CorpFleetPlanner.SpecFor(OwnShipType(snapshot.Ship?.ShipType) ?? string.Empty, _team.ShipSpecs);
        int maximum = spec?.MaxShields ?? 0;
        int target = (int)Tunable("planet.shield_depot_target");
        Dictionary<string, ShieldDepotState> depots = ReadShieldDepots();
        // Every home planet with a shield generator takes shields, each up to the depot target (user, 2026-12-22).
        var plan = ShieldDepotCandidates(planets, agentId, home)
            .Select(planet => (Planet: planet, Amount: ShieldDepositAmount(shields, maximum, Tunable("planet.shield_stock_keep"),
                depots.GetValueOrDefault(planet)?.Stock ?? 0, target)))
            .Where(entry => entry.Amount > 0)
            .ToList();
        if (plan.Count == 0 || maximum <= 0)
        {
            // Said now and then: the first build stored nothing and nothing showed why (2026-12-13).
            if (DateTimeOffset.UtcNow >= _nextShieldGateReportAt)
            {
                _nextShieldGateReportAt = DateTimeOffset.UtcNow.AddMinutes(30);
                DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "diagnostic", "planet-shield-gate",
                    $"Home and storing no shields: ship {snapshot.Ship?.ShipType} has {shields:N0} of {spec?.MaxShields.ToString("N0") ?? "unknown"}; " +
                    $"depots hold {ShieldDepotStock:N0}, each up to {target:N0}.", $"home planets in sector {home}"));
            }
            return null;
        }
        _nextShieldStockAt = DateTimeOffset.UtcNow.AddMinutes(Tunable("planet.shield_refill_minutes"));
        var notes = new List<string>();
        IReadOnlyList<string> lines = [];
        string failure = string.Empty;
        string? storedOn = null;
        int stored = 0;
        // At most three landings a visit: a sector of citadel-less planets is learned over a few visits, not in one.
        foreach ((string planet, int amount) in plan.Take(3))
        {
            (lines, failure) = await MoveDepotShieldsAsync(planets, agentId, planet, toPlanet: true, amount, cancellationToken)
                .ConfigureAwait(false);
            if (DepotUnusable(failure) is { } reason)
            {
                WriteShieldDepot(planet, depot => depot with { NoCitadelUntil = DateTimeOffset.UtcNow.AddHours(6) });
                notes.Add($"{planet} {reason}");
                continue;
            }
            storedOn = planet;
            stored = amount;
            break;
        }
        if (storedOn is null && notes.Count > 0 && notes.Count == plan.Take(3).Count())
        {
            // No home planet has a shield generator yet: wait as the treasury does rather than land again every interval.
            _nextShieldStockAt = DateTimeOffset.UtcNow.AddHours(3);
        }
        string text = (storedOn is null
                          ? $"Stored no planetary shields ({string.Join("; ", notes)})"
                          : $"Stored {stored:N0} planetary shields on {storedOn}") +
                      $" (ship had {shields:N0}/{maximum:N0}; depots now hold {ShieldDepotStock:N0}): " +
                      string.Join(" | ", lines.TakeLast(8)) +
                      (failure.Length > 0 ? " Stopped: " + failure : string.Empty);
        if (_shieldDepositsLogged++ < 5)
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "capture", "planet-shield-stock",
                text.Length <= 4_000 ? text : text[..4_000], $"{storedOn ?? "home planets"} in sector {home}"));
        }
        RecordPlanetStep(agentId, situation, "Stored ship shields on the planet", "StockPlanetShields",
            text.Length <= 400 ? text : text[..400]);
        return await RefreshAfterBankAsync(agentId, sessionState, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<string> Lines, string Failure)> MoveDepotShieldsAsync(
        IAutonomousPlanetOperations planets, string agentId, string planet, bool toPlanet, int planetaryShields,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = [];
        string failure = string.Empty;
        bool landed = false;
        try
        {
            await planets.LandOnPlanetAsync(agentId, planet, cancellationToken).ConfigureAwait(false);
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
        RememberShieldDepotStock(planet, lines);
        return (lines, failure);
    }

    private DateTimeOffset _nextShieldRefillAt = DateTimeOffset.MinValue;
    private int _shieldRefillsLogged;

    /// <summary>Where the depot files live (the old shared "empty until" file there is no longer read: it crossed corps).</summary>
    private static string ShieldStoreEmptyPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "planet-shield-empty-until.txt");

    private async Task<AutonomousTestActionResult?> TryRefillShieldsFromPlanetAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions || Tunable("planet.shield_refill") <= 0 ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            DateTimeOffset.UtcNow < _nextShieldRefillAt || sessionState.Travel is not null ||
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
        Dictionary<string, ShieldDepotState> depots = ReadShieldDepots();
        // Any home planet with shields stored can refill the ship; one known to be empty is not landed on.
        string[] sources = ShieldDepotCandidates(planets, agentId, home)
            .Where(planet => !depots.TryGetValue(planet, out ShieldDepotState? state) || state.Stock > 0)
            .Take(3)
            .ToArray();
        IReadOnlyList<string> lines = [];
        string failure = string.Empty;
        string? source = null;
        var notes = new List<string>();
        foreach (string planet in sources)
        {
            (lines, failure) = await MoveDepotShieldsAsync(planets, agentId, planet, toPlanet: false, planetaryShields, cancellationToken)
                .ConfigureAwait(false);
            if (DepotUnusable(failure) is { } reason)
            {
                WriteShieldDepot(planet, depot => depot with { NoCitadelUntil = DateTimeOffset.UtcNow.AddHours(6) });
                notes.Add($"{planet} {reason}");
                continue;
            }
            source = planet;
            break;
        }
        string text = $"Asked {source ?? (sources.Length == 0 ? "no home planet" : string.Join(", ", sources))} for {planetaryShields:N0} " +
                      $"planetary shields (ship {shields:N0}/{maximum:N0}{(notes.Count > 0 ? "; " + string.Join("; ", notes) : string.Empty)}): " +
                      string.Join(" | ", lines.TakeLast(12)) + (failure.Length > 0 ? " Stopped: " + failure : string.Empty);
        if (_shieldRefillsLogged++ < 5)
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "capture", "planet-shield-refill",
                text.Length <= 4_000 ? text : text[..4_000], $"{source ?? "home planets"} in sector {home}"));
        }
        return RecordPlanetStep(agentId, situation, "Refilled ship shields from the planet", "RefillShieldsFromPlanet",
            text.Length <= 400 ? text : text[..400]);
    }
}
