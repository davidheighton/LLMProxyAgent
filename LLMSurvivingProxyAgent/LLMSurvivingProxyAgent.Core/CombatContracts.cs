namespace LLMSurvivingProxyAgent.Core;

/// <summary>What the encounter text shows before acting: "Your fighters: 7,000 vs. theirs: 1,265" and the enemy.</summary>
public sealed record CombatEncounterState(
    int? OurFighters,
    int? TheirFighters,
    string? EnemyName,
    string? EnemyShipType,
    bool EnemyIsAlien);

/// <summary>The server's report after one attack wave.</summary>
public sealed record CombatRoundResult(
    int? ShieldPercentBefore,
    int FightersSent,
    int? MaximumWave,
    int? FightersLost,
    int? FightersRemaining,
    int? EnemyFightersKilled,
    int? EnemyFightersRemaining,
    long BountyCredits,
    int ExperienceGained,
    int AlignmentChange,
    bool EnemyWarpedOut,
    bool EnemyDestroyed,
    bool Captured,
    bool StillInCombat,
    IReadOnlyList<string> Lines);

/// <summary>
/// Alien combat steps. Only Ferrengi and other alien ships are ever attacked; a target list that offers anything
/// else is answered No.
/// </summary>
public interface IAutonomousCombatOperations
{
    /// <summary>Reads the current encounter from the recent server text.</summary>
    CombatEncounterState ReadCombatEncounter(string agentId);

    /// <summary>
    /// From the "Choose your action, Captain" prompt (or the Command prompt with an alien present), attacks once
    /// with up to the given number of fighters (capped by the game's per-wave maximum) and reports the result.
    /// </summary>
    Task<CombatRoundResult> AttackAlienAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default);
}
