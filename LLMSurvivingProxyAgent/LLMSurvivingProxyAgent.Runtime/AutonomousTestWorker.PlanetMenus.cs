using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Planet shielding and weapons, step 1 (user, 2026-12-07: planetary shielding is available on several planets; learn to
/// shield, arm and move planets as the TWX scripts do). The citadel's Shield Generator Control (G), Interdictor Control (N)
/// and Planetary TransWarp (P) screens have never been read live. The CEO reads them once at the treasury planet, answering
/// every question with its default so nothing changes, and the lines go to the developer feedback file. The shield routine
/// is written from that text. The marker file stops a second capture; delete it to capture again.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static string PlanetMenuMarkerPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LLMSurvivingProxyAgent", "feedback", "planet-menus-captured.flag");

    private DateTimeOffset _nextPlanetMenuCaptureAt = DateTimeOffset.MinValue;

    private async Task<AutonomousTestActionResult?> TryCapturePlanetMenusAsync(
        string agentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        CancellationToken cancellationToken)
    {
        if (!allowGameActions || !IsCorpCeo(agentId) || gameScriptRunner is not IAutonomousPlanetOperations planets ||
            DateTimeOffset.UtcNow < _nextPlanetMenuCaptureAt || sessionState.Travel is not null ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home || currentSector != home ||
            !IsCommandPromptEligible(situation) || System.IO.File.Exists(PlanetMenuMarkerPath))
        {
            return null;
        }
        _nextPlanetMenuCaptureAt = DateTimeOffset.UtcNow.AddMinutes(20);

        var captured = new List<string>();
        bool landed = false;
        try
        {
            await planets.LandOnPlanetAsync(agentId, TreasuryPlanetName, cancellationToken).ConfigureAwait(false);
            landed = true;
            foreach (char key in new[] { 'G', 'N', 'P' })
            {
                IReadOnlyList<string> lines = await planets.ReadCitadelMenuAsync(agentId, key, cancellationToken).ConfigureAwait(false);
                captured.Add($"[{key}] " + string.Join(" | ", lines.TakeLast(25)));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            captured.Add($"Stopped: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (landed)
            {
                await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            }
        }

        string text = "Citadel menu capture at " + TreasuryPlanetName + ": " + string.Join(" ## ", captured);
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(
            DateTimeOffset.UtcNow, agentId, "capture", "planet-menu-capture", text.Length <= 6_000 ? text : text[..6_000],
            $"{TreasuryPlanetName} in sector {home}"));
        // The marker is written only once the result is logged: a restart in the middle of the capture (the loop restarts the
        // corp every half hour) left the marker without a result and blocked every retry (2026-12-07 09:01).
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlanetMenuMarkerPath)!);
            System.IO.File.WriteAllText(PlanetMenuMarkerPath, $"{agentId} {DateTimeOffset.UtcNow:O}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // the next capture simply repeats
        }
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(agentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "Planet", text.Length <= 1_800 ? text : text[..1_800]),
                cancellationToken).ConfigureAwait(false);
        }
        return RecordPlanetStep(agentId, situation, "Captured the citadel shield and interdictor screens", "CapturePlanetMenus",
            text.Length <= 400 ? text : text[..400]);
    }
}
