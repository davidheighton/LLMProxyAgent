using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Harness;

public sealed record EpisodeReplay(
    string EpisodeId,
    int Steps,
    int VerifiedSteps,
    double Reward,
    double? CreditsPerHour,
    double? SecondsToScanner,
    bool ShipLost)
{
    public static async Task<EpisodeReplay> EvaluateAsync(
        ITrajectoryStore store, string episodeId, CancellationToken cancellationToken = default)
    {
        var episode = await store.GetEpisodeAsync(episodeId, cancellationToken)
            ?? throw new ArgumentException($"Episode '{episodeId}' was not found.");
        if (!episode.IsTerminal)
            throw new InvalidOperationException("Replay requires a finished episode.");

        var steps = await store.GetStepsAsync(episodeId, cancellationToken);
        var milestones = await store.GetMilestonesAsync(episodeId, cancellationToken);
        int verified = 0;
        bool lost = episode.ShipLost || episode.Status == EpisodeStatus.ShipLost;
        double score = milestones.Sum(item => GameplayRewardWeights.Default.GetMilestoneBonus(item.Milestone));
        GameSnapshot? first = null;
        GameSnapshot? last = null;
        DateTimeOffset? scanner = null;
        foreach (var step in steps.OrderBy(step => step.StepIndex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (step.AgentId != episode.AgentId || step.EpisodeId != episodeId)
                throw new InvalidOperationException("Replay contains a step from a different episode or agent.");
            if (step.Before is not { } before || step.After is not { } after)
                continue;
            var reward = GameplayRewardCalculator.Compute(before, after, step.Reward?.NewSector == true);
            if (!reward.Verified)
                continue;
            verified++;
            score += reward.Total;
            lost |= reward.ShipLost;
            first ??= before;
            last = after;
            if ((before.DensityScannerInstalled == false && after.DensityScannerInstalled == true) ||
                (before.HoloScannerInstalled == false && after.HoloScannerInstalled == true))
                scanner ??= after.ObservedAt;
        }
        if (first is null || last is null || last.ObservedAt <= first.ObservedAt)
            throw new InvalidOperationException("No ordered, verified observations to replay.");

        var elapsed = last.ObservedAt - first.ObservedAt;
        long? credits = last.SynchronizedCredits - first.SynchronizedCredits;
        return new EpisodeReplay(episodeId, steps.Count, verified, Math.Round(score, 4),
            credits.HasValue ? Math.Round(credits.Value / elapsed.TotalHours, 2) : null,
            (scanner - first.ObservedAt)?.TotalSeconds, lost);
    }
}
