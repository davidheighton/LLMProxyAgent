using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Planet shield depot, step 2 (user, 2026-12-07: a planet or a pair of planets can become a mobile command centre). The Rin
/// reloader scripts ("g f&lt;N&gt; *" at the citadel) refill a ship's shields from the planet's Shield Generator, 10 ship shields
/// per planetary shield. A member home with its shields below the refill level lands on the treasury planet and takes what it
/// lacks instead of buying shields at a port. A planet with nothing stored simply gives nothing; the attempt is repeated
/// after the interval. The first attempts are written to the developer feedback file so the generator's real prompts show.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private DateTimeOffset _nextShieldRefillAt = DateTimeOffset.MinValue;
    private int _shieldRefillsLogged;

    /// <summary>Shared by the corp: the depot planet held no shields when last asked (the first captures, 2026-12-07 09:19-09:51, were all empty).</summary>
    private static DateTimeOffset _shieldStoreEmptyUntil = ReadShieldStoreEmptyUntil();

    private static string ShieldStoreEmptyPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LLMSurvivingProxyAgent", "feedback", "planet-shield-empty-until.txt");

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
            DateTimeOffset.UtcNow < _shieldStoreEmptyUntil || DateTimeOffset.UtcNow < _nextShieldRefillAt || sessionState.Travel is not null ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home || currentSector != home ||
            situation.Snapshot is not { Shields: { } shields } snapshot ||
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
        IReadOnlyList<string> lines = [];
        string failure = string.Empty;
        bool landed = false;
        try
        {
            await planets.LandOnPlanetAsync(agentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
            landed = true;
            lines = await planets.MovePlanetShieldsAsync(agentId, false, planetaryShields, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = $"{exception.GetType().Name}: {exception.Message}";
        }
        finally
        {
            if (landed)
            {
                await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            }
        }
        string text = $"Asked {TreasuryPlanetName} for {planetaryShields:N0} planetary shields (ship {shields:N0}/{maximum:N0}): " +
                      string.Join(" | ", lines.TakeLast(12)) + (failure.Length > 0 ? " Stopped: " + failure : string.Empty);
        if (string.Join(" ", lines).Contains("System has 0", StringComparison.OrdinalIgnoreCase))
        {
            _shieldStoreEmptyUntil = DateTimeOffset.UtcNow.AddHours(3);
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ShieldStoreEmptyPath)!);
                System.IO.File.WriteAllText(ShieldStoreEmptyPath, _shieldStoreEmptyUntil.ToString("O"));
            }
            catch (Exception exception)
            {
                // the in-memory back-off still holds for this run
                text += $" (back-off file not written: {exception.GetType().Name}: {exception.Message})";
            }
        }
        if (_shieldRefillsLogged++ < 5)
        {
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, agentId, "capture", "planet-shield-refill",
                text.Length <= 4_000 ? text : text[..4_000], $"{TreasuryPlanetName} in sector {home}"));
        }
        return RecordPlanetStep(agentId, situation, "Refilled ship shields from the planet", "RefillShieldsFromPlanet",
            text.Length <= 400 ? text : text[..400]);
    }
}
