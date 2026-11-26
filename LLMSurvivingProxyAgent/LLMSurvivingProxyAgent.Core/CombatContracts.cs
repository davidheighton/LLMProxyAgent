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

/// <summary>An alien pilot listed in the sector display ("Bajoran : Robber Alenis Opren, w/ 3,000 ftrs," then
/// "in Jalanda (Bajoran Freighter)"). Players are listed under "Traders" and are never reported here.</summary>
public sealed record SectorAlien(string Race, string Rank, string Name, int Fighters, string? ShipType);

/// <summary>The latest sector display's aliens.</summary>
public sealed record SectorAlienScan(int? Sector, bool FederationSpace, DateTimeOffset SeenAt, IReadOnlyList<SectorAlien> Aliens)
{
    /// <summary>The sector's warps from the same display.</summary>
    public IReadOnlyList<int> Warps { get; init; } = [];

    /// <summary>When an alien last announced "powering up weapons systems" in the recent text, if it did.</summary>
    public DateTimeOffset? WeaponsWarningAt { get; init; }
}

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
        CancellationToken cancellationToken = default,
        string? targetName = null);

    /// <summary>Reads the aliens listed in the most recent sector display.</summary>
    SectorAlienScan ReadSectorAliens(string agentId) => new(null, false, DateTimeOffset.MinValue, []);

    /// <summary>
    /// Sectors shown in the last few minutes that are alien territory to stay out of: displayed with another
    /// race's "[Defensive]" fighters, or entered while space mines detonated.
    /// </summary>
    IReadOnlyList<int> ReadHostileTerritorySectors(string agentId) => [];

    /// <summary>
    /// Holographic long-range scan (S, H): the aliens in each adjacent sector, keyed by sector. Empty when the ship
    /// has no holo scanner or the scan could not be read.
    /// </summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>>> HoloScanAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>>>(new Dictionary<int, IReadOnlyList<SectorAlien>>());

    /// <summary>
    /// At a Command prompt: switches the ship's Interdictor Generator on or off (B, then Y/N to change). Returns the
    /// state the game reports afterwards, or null when the ship has no interdictor; ends at Command.
    /// </summary>
    Task<bool?> SetInterdictorAsync(string agentId, bool on, CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);

    /// <summary>At a Command prompt: clears the ship computer's whole avoid list (C, V, 0, confirm); ends at Command.</summary>
    Task<IReadOnlyList<string>> ClearAvoidedSectorsAsync(string agentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Clearing avoided sectors is not supported by this session.");

    /// <summary>Adds a sector to the ship computer's avoid list (C, V, sector), so the game's course plots skip it.</summary>
    Task<IReadOnlyList<string>> SetAvoidSectorAsync(string agentId, int sector, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}
