using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Ether probes, step 1 (user, 2026-12-06): a one-time live capture. A member at StarDock buys a few probes and launches
/// one to a neighbouring sector, and every line the game prints goes to the developer feedback file, so the destination
/// prompt, the per-sector report (fighters, ports, warps) and the destroyed-probe message can be read before any parser
/// or scouting rule is written. The marker file stops a second capture; delete it to run the capture again.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private static string EtherProbeMarkerPath => System.IO.Path.Combine(
        AgentStatePaths.Feedback, "ether-probe-captured.flag");

    private async Task<AutonomousTestActionResult?> TryCaptureEtherProbeAsync(
        string agentId,
        GameSituationReport situation,
        int dock,
        IAutonomousPlanetOperations shipyard,
        CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < _etherProbeAttemptAt || System.IO.File.Exists(EtherProbeMarkerPath))
        {
            return null;
        }
        _etherProbeAttemptAt = DateTimeOffset.UtcNow.AddMinutes(30);
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(EtherProbeMarkerPath)!);
            System.IO.File.WriteAllText(EtherProbeMarkerPath, $"{agentId} {DateTimeOffset.UtcNow:O}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null; // without the marker every member would buy probes
        }

        IReadOnlyList<string> bought = [];
        IReadOnlyList<string> launched = [];
        string failure = string.Empty;
        int? target = null;
        try
        {
            bought = await shipyard.BuyEmporiumEquipmentAsync(agentId, 'E', cancellationToken).ConfigureAwait(false);
            IReadOnlyList<int> exits = moveTargetProvider is null
                ? []
                : await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(dock, cancellationToken).ConfigureAwait(false);
            target = exits.Where(exit => exit != dock).OrderByDescending(exit => exit).Cast<int?>().FirstOrDefault();
            if (target is { } probeTarget)
            {
                launched = (await ProbeSectorAsync(agentId, probeTarget, shipyard, cancellationToken).ConfigureAwait(false)).Lines;
            }
            else
            {
                failure = "No adjacent sector known to probe.";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = $"{exception.GetType().Name}: {exception.Message}";
        }

        string text = $"Ether probe capture. Purchase lines: {string.Join(" | ", bought)}. " +
                      $"Launch to sector {target?.ToString() ?? "none"}: {string.Join(" | ", launched)}. " +
                      (failure.Length > 0 ? $"Stopped: {failure}" : "Launch finished.");
        DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(
            DateTimeOffset.UtcNow, agentId, "capture", "ether-probe-capture", text.Length <= 6_000 ? text : text[..6_000],
            $"StarDock sector {dock}"));
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(agentId,
                new AgentJournalEntry(DateTimeOffset.UtcNow, "ShipUpgrade", text.Length <= 1_800 ? text : text[..1_800]),
                cancellationToken).ConfigureAwait(false);
        }
        return RecordPlanetStep(agentId, situation, "Captured an ether probe launch", "CaptureEtherProbe", text.Length <= 400 ? text : text[..400]);
    }

    private DateTimeOffset _etherProbeAttemptAt = DateTimeOffset.MinValue;

    /// <summary>The longest a probe's finding about a sector is trusted: guards move, so it is an hour, not a day.</summary>
    private static readonly TimeSpan ProbeIntelMaxAge = TimeSpan.FromHours(1);

    /// <summary>
    /// The ether probe tool (step 2): launches one probe to a sector, reads what it reports, stores each sector's finding
    /// for the corp (bus kind "probe") and returns the parsed report with the raw lines. The launch needs a probe aboard;
    /// without one the game's refusal comes back as lines and the report has no sectors.
    /// </summary>
    private async Task<(EtherProbeReport Report, IReadOnlyList<string> Lines)> ProbeSectorAsync(
        string agentId,
        int target,
        IAutonomousPlanetOperations operations,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines = await operations.LaunchEtherProbeAsync(agentId, target, cancellationToken).ConfigureAwait(false);
        EtherProbeReport report = EtherProbeParser.Parse(target, lines);
        // "SubSpace Ether Probe loaded in launch tube, 3 remaining." says how many are left; no such line means none was fired.
        foreach (string line in lines)
        {
            if (ProbesRemaining.Match(line) is { Success: true } left)
            {
                _probesAboard = int.Parse(left.Groups["left"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        if (!lines.Any(line => line.Contains("loaded in launch tube", StringComparison.OrdinalIgnoreCase)))
        {
            _probesAboard = 0;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (ProbeVetting.LostIn(report) is { } lostIn)
        {
            _probeLostIn[lostIn] = now;
            if (!string.IsNullOrWhiteSpace(teamId))
            {
                await PostTeamAsync(agentId, "probe-lost", lostIn.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (ProbedSector sector in report.Sectors)
        {
            _team.ProbeIntel[sector.Sector] = (now, sector);
        }
        if (report.Sectors.Count > 0 && !string.IsNullOrWhiteSpace(teamId))
        {
            string body = string.Join(';', report.Sectors.Take(12).Select(EtherProbeParser.Encode));
            await PostTeamAsync(agentId, "probe", body, cancellationToken).ConfigureAwait(false);
        }
        // Until the long-route and destroyed-probe screens have been seen, every such flight is kept whole for the developers.
        // "You do not have any Ether Probes." is the confirmed refusal (2026-12-07 04:18, member 05): known, so not logged again.
        bool refusedNoProbes = lines.Any(line => line.Contains("do not have any Ether Probes", StringComparison.OrdinalIgnoreCase));
        if (!refusedNoProbes && (report.Destroyed || report.Sectors.Count != 1 || !report.ReachedTarget))
        {
            string raw = string.Join(" | ", lines.Where(line => line.Trim().Length > 0));
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(now, agentId, "capture", "ether-probe-flight",
                raw.Length <= 6_000 ? raw : raw[..6_000],
                $"target {target}; {report.Sectors.Count} sector(s) read; reached {report.ReachedTarget}; destroyed {report.Destroyed}"));
        }
        return (report, lines);
    }

    private static readonly Regex ProbesRemaining = new(@"(?<left>\d+)\s+remaining", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Probes aboard as the game last said ("N remaining"); null until one has been fired or bought this run.</summary>
    private int? _probesAboard;
    private DateTimeOffset _probeBlockedUntil;
    private DateTimeOffset _probeRestockAt;

    /// <summary>
    /// Sends a probe to a strike target and reads what it found. Returns the target sector's finding, or null when no probe
    /// could look (none aboard, a failed launch, or the probe was lost before it got there: <paramref name="lost"/> says
    /// which). Never throws: vetting is an extra look, and a failure leaves the older figure in charge.
    /// </summary>
    /// <summary>Points the prompt audit at the developer feedback file when the first worker is created.</summary>
    private static readonly bool PromptAuditSinkSet = RegisterPromptAuditSink();

    private static bool RegisterPromptAuditSink()
    {
        PromptFactAudit.Sink = entry => DeveloperFeedbackLog.Append(entry);
        return true;
    }

    /// <summary>
    /// How long probing rests after a failed launch. One refused before a key was sent (a fighter report had just overprinted the
    /// Command prompt) is tried again in seconds: ten minutes without probes sent corp-a's capture pilot blind after three reports, the
    /// last of them a 51,393-fighter Vor'Cha (2026-12-26 20:42-20:45, ten probes aboard).
    /// </summary>
    internal static TimeSpan ProbeRetryDelay(Exception failure) =>
        failure is InvalidOperationException && failure.Message.Contains("requires a verified Command prompt", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(5)
            : TimeSpan.FromMinutes(10);

    /// <summary>Whether a hunt waits for its probe: some are aboard and the next launch is seconds away.</summary>
    internal static bool ProbeRetriesSoon(int? aboard, DateTimeOffset blockedUntil, DateTimeOffset now) =>
        aboard is not 0 && blockedUntil > now && blockedUntil - now <= TimeSpan.FromSeconds(30);

    private async Task<ProbedSector?> TryProbeTargetAsync(
        string agentId,
        int target,
        IAutonomousPlanetOperations operations,
        Action<bool> lost,
        CancellationToken cancellationToken)
    {
        lost(false);
        if (_probesAboard is 0 || DateTimeOffset.UtcNow < _probeBlockedUntil || Tunable("probe.vet_targets") <= 0)
        {
            return null;
        }
        try
        {
            var (report, _) = await ProbeSectorAsync(agentId, target, operations, cancellationToken).ConfigureAwait(false);
            if (ProbeVetting.LostIn(report) is { } lostIn)
            {
                if (lostIn == target)
                {
                    lost(true);
                }
                else
                {
                    statusStore?.SetActivity(agentId, $"The probe to {target} was destroyed on its way, in {lostIn}; the target is not vetted");
                }
            }
            if (report.Sectors.Count == 0)
            {
                _probeBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(20); // none aboard, or the launch gave nothing to read
            }
            return report.Sectors.FirstOrDefault(sector => sector.Sector == target);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _probeBlockedUntil = DateTimeOffset.UtcNow + ProbeRetryDelay(exception);
            logger.LogInformation("Ether probe to sector {Target} failed for agent {AgentId}: {Message}", target, agentId, exception.Message);
            return null;
        }
    }

    /// <summary>
    /// At StarDock the capture pilot keeps probes for target vetting: ten more when it is known to hold two or fewer
    /// (6,000 credits each). Returns a step when it bought.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryRestockEtherProbesAsync(
        string agentId,
        GameSituationReport situation,
        long credits,
        IAutonomousPlanetOperations shipyard,
        CancellationToken cancellationToken)
    {
        if (!_flyingInterdictorHunter || _probesAboard > (int)Tunable("probe.restock_below") || credits < Tunable("probe.restock_min_credits") ||
            DateTimeOffset.UtcNow < _probeRestockAt || Tunable("probe.vet_targets") <= 0)
        {
            return null;
        }
        _probeRestockAt = DateTimeOffset.UtcNow.AddMinutes(30);
        int count = (int)Tunable("probe.restock_count");
        IReadOnlyList<string> bought = await shipyard.BuyEmporiumEquipmentAsync(agentId, 'E', cancellationToken, count).ConfigureAwait(false);
        _probesAboard = (_probesAboard ?? 0) + count;
        _probeBlockedUntil = DateTimeOffset.MinValue;
        return RecordPlanetStep(agentId, situation, "Ether probes bought", "BuyEtherProbes",
            "Bought ether probes to vet strike targets: " + string.Join(" | ", bought.TakeLast(3)));
    }

    private DateTimeOffset _nextScoutAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Where probes were destroyed, and when. Scouting forgot it after an hour and sent the next 6,000-credit probe into the same
    /// guarded sectors beside StarDock (6493, 19446, 12314 and 21515 twice each by 2026-12-26).
    /// </summary>
    private readonly Dictionary<int, DateTimeOffset> _probeLostIn = [];

    internal static bool ProbeRecentlyLost(IReadOnlyDictionary<int, DateTimeOffset> lostIn, int sector, DateTimeOffset now) =>
        lostIn.TryGetValue(sector, out DateTimeOffset at) && now - at < TimeSpan.FromHours(24);

    /// <summary>
    /// Step 3 (user, 2026-12-07: probes sent to unexplored sectors tell you what is there and expose more ports). With
    /// spare probes aboard (more than <c>probe.keep_for_vetting</c>), probes the exits of the current sector the member has
    /// not explored and nobody has probed within the hour, at most <c>probe.scout_batch</c> per visit. Returns a step when
    /// it flew any. Never throws.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryScoutUnexploredAsync(
        string agentId,
        GameSituationReport situation,
        int? sector,
        IAutonomousPlanetOperations operations,
        CancellationToken cancellationToken)
    {
        int keep = (int)Tunable("probe.keep_for_vetting");
        if (sector is not { } here || moveTargetProvider is null || Tunable("probe.scout") <= 0 ||
            // A restart forgets the count: the capture pilot, the only buyer, tries anyway (the game says if none are aboard).
            (_probesAboard ?? (_flyingInterdictorHunter ? keep + 1 : 0)) <= keep || DateTimeOffset.UtcNow < _nextScoutAt ||
            DateTimeOffset.UtcNow < _probeBlockedUntil)
        {
            return null;
        }
        _nextScoutAt = DateTimeOffset.UtcNow.AddMinutes(Tunable("probe.scout_interval_minutes"));
        try
        {
            IReadOnlyList<int> exits = await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(here, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AdjacentSectorKnowledge> knowledge = await moveTargetProvider.GetSectorKnowledgeAsync(exits, cancellationToken).ConfigureAwait(false);
            int[] targets = exits
                .Where(exit => exit > 0 && exit != here && FreshProbeIntel(exit) is null &&
                               !ProbeRecentlyLost(_probeLostIn, exit, DateTimeOffset.UtcNow) &&
                               !knowledge.Any(item => item.SectorId == exit && item.Exploration == ExplorationStatus.Explored))
                .Distinct().Take(Math.Min((int)Tunable("probe.scout_batch"), (_probesAboard ?? keep + 1) - keep)).ToArray();
            if (targets.Length == 0)
            {
                return null;
            }
            List<string> found = [];
            foreach (int target in targets)
            {
                var (report, _) = await ProbeSectorAsync(agentId, target, operations, cancellationToken).ConfigureAwait(false);
                if (report.Sectors.Count == 0)
                {
                    _probeBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(20);
                    break;
                }
                foreach (ProbedSector probed in report.Sectors.Where(item => item.Sector == target))
                {
                    found.Add($"{probed.Sector}: " + (probed.PortClass is { } portClass ? $"port class {portClass} ({probed.PortType})" : "no port") +
                              (probed.Fighters is > 0 ? $", {probed.Fighters:N0} fighters ({probed.FighterOwner})" : string.Empty));
                }
                if (_probesAboard is { } left && left <= keep)
                {
                    break;
                }
            }
            if (found.Count == 0)
            {
                return null;
            }
            return RecordPlanetStep(agentId, situation, "Scouted unexplored sectors", "ScoutWithProbes",
                "Ether probes read: " + string.Join("; ", found));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _probeBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            logger.LogInformation("Probe scouting from sector {Sector} failed for agent {AgentId}: {Message}", here, agentId, exception.Message);
            return null;
        }
    }

    /// <summary>A probe's finding about a sector, when it is recent enough to trust (null: never probed, or too old).</summary>
    private ProbedSector? FreshProbeIntel(int sector) =>
        _team.ProbeIntel.TryGetValue(sector, out var known) && DateTimeOffset.UtcNow - known.At <= ProbeIntelMaxAge
            ? known.Sector
            : null;
}
