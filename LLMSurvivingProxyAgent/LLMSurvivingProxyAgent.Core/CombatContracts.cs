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

/// <summary>
/// A player's ship listed under "Traders" in the sector display ("Traders : Captain Zed [4], w/ 3,000 ftrs," then
/// "in Starbird (Merchant Cruiser)"). <paramref name="CorpNumber"/> is the "[n]" corporation tag, null for a player in none.
/// </summary>
public sealed record SectorRival(string Name, int? CorpNumber, int Fighters, string? ShipType);

/// <summary>
/// Fighters another player left in the sector ("Fighters : 12,500 (belong to Zed) [Defensive]"); <paramref name="Owner"/> is the
/// text inside the parentheses after "belong to". Aliens' and our own corp's fighters are not reported here.
/// </summary>
public sealed record SectorRivalGuard(int Fighters, string Owner, string? Mode);

/// <summary>What an assault on a rival's planet did: whether the ship landed, retreated, and the fighter counts it saw.</summary>
public sealed record PlanetAssaultResult(
    bool Landed, bool Retreated, int FightersSent, int? OurFightersLeft, int? TheirFightersLast, IReadOnlyList<string> Lines);

/// <summary>The latest sector display's aliens.</summary>
public sealed record SectorAlienScan(int? Sector, bool FederationSpace, DateTimeOffset SeenAt, IReadOnlyList<SectorAlien> Aliens)
{
    /// <summary>The sector's warps from the same display.</summary>
    public IReadOnlyList<int> Warps { get; init; } = [];

    /// <summary>The players' ships ("Traders") in the same display, ours and our corp's included.</summary>
    public IReadOnlyList<SectorRival> Rivals { get; init; } = [];

    /// <summary>Another player's fighters holding the sector, when the display shows them.</summary>
    public SectorRivalGuard? RivalGuard { get; init; }

    /// <summary>The planets listed in the display ("Planets : (M) Name"), whoever owns them.</summary>
    public IReadOnlyList<string> PlanetNames { get; init; } = [];

    /// <summary>Those of <see cref="PlanetNames"/> shown as shielded.</summary>
    public IReadOnlyList<string> ShieldedPlanetNames { get; init; } = [];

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
    /// <param name="expectedEnemyFighters">
    /// The enemy fighters a capture wave was sized for. When the attack prompt shows fewer, the wave is scaled down
    /// to match (see <see cref="CombatWaveSizing.ScaleToShownFighters"/>), so a capture shot does not destroy the prize.
    /// </param>
    Task<CombatRoundResult> AttackAlienAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default,
        string? targetName = null,
        int? expectedEnemyFighters = null);

    /// <summary>
    /// Furbing: attacks only the empty <paramref name="hull"/> that <paramref name="owner"/> brought (see <see cref="FurbTarget"/>), for the
    /// holds it gives back. Every other ship offered is refused, our own corporation's included.
    /// </summary>
    Task<CombatRoundResult> AttackUnmannedAsync(string agentId, string owner, string hull, int fighters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Attacking an empty ship is not supported here.");

    /// <summary>Reads the aliens listed in the most recent sector display.</summary>
    SectorAlienScan ReadSectorAliens(string agentId) => new(null, false, DateTimeOffset.MinValue, []);

    /// <summary>
    /// Sectors shown in the last few minutes that are alien territory to stay out of: displayed with another
    /// race's "[Defensive]" fighters, or entered while space mines detonated.
    /// </summary>
    IReadOnlyList<int> ReadHostileTerritorySectors(string agentId) => [];

    /// <summary>
    /// The same sectors as <see cref="ReadHostileTerritorySectors"/>, with what made each one hostile: race space, mines,
    /// or a race's fighters (the largest count shown), so the corp can rank how long to keep avoiding it.
    /// </summary>
    IReadOnlyList<HostileTerritoryEvidence> ReadHostileTerritoryEvidence(string agentId) =>
        ReadHostileTerritorySectors(agentId).Select(sector => new HostileTerritoryEvidence(sector, AvoidKind.Legacy, 0)).ToArray();

    /// <summary>
    /// The server lines the session still holds (several hundred, more than the snapshot's last few), oldest first:
    /// enough to read the login's "Hazardous Sectors you have marked to Avoid" list after it scrolled past.
    /// </summary>
    IReadOnlyList<(DateTimeOffset At, string Text)> ReadRecentServerLines(string agentId) => [];

    /// <summary>
    /// At a Command prompt: the game's deployed-fighter display (G), every sector holding our or our corp's fighters.
    /// Empty when the display could not be read.
    /// </summary>
    Task<IReadOnlyList<int>> ReadDeployedFighterSectorsAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// Orders the next fighter encounter (another player's fighters guarding a sector) to be fought instead of paid or fled:
    /// waves up to <paramref name="maxWave"/> while our fighters stay at least <paramref name="minRatio"/> times theirs. The
    /// order lapses after <paramref name="validFor"/>.
    /// </summary>
    void ArmSectorAssault(string agentId, int sector, int maxWave, double minRatio, TimeSpan validFor) { }

    /// <summary>
    /// From a Command prompt in a sector holding a rival's planet: lands on it by name and fights its defenders with waves up to
    /// <paramref name="maxWave"/>, retreating when our fighters fall under <paramref name="minRatio"/> times theirs; leaves the
    /// planet again if the landing succeeds.
    /// </summary>
    Task<PlanetAssaultResult> AssaultPlanetAsync(
        string agentId, string planetName, int maxWave, double minRatio, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This game session cannot assault a planet.");

    /// <summary>
    /// At "Do you really want to warp there? (Y/N)" after "You have marked sector N to be avoided!": answers yes, only when
    /// the warning names <paramref name="sector"/>. Returns whether the warp was confirmed.
    /// </summary>
    Task<bool> AcceptAvoidedWarpAsync(string agentId, int sector, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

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

    /// <summary>
    /// At a Command prompt in <paramref name="sector"/>: a fighter surround (see <see cref="FighterSurround"/>). Holo scans
    /// first and refuses when any neighbour holds a threatening alien; then, for each other exit, moves in, stops if the
    /// sector display there shows a threat or no warp back, drops <paramref name="fightersPerExit"/> corporate offensive
    /// fighters, and moves back. Returns the exits covered; ends at Command, back in <paramref name="sector"/> when it can.
    /// </summary>
    Task<FighterSurroundResult> SurroundSectorAsync(
        string agentId,
        int sector,
        int fightersPerExit,
        int ourFighters,
        IReadOnlyCollection<int> excludedSectors,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(FighterSurroundResult.Refused("Fighter surrounds are not supported by this session."));

    /// <summary>Adds a sector to the ship computer's avoid list (C, V, sector), so the game's course plots skip it.</summary>
    Task<IReadOnlyList<string>> SetAvoidSectorAsync(string agentId, int sector, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Adds several sectors to the ship computer's avoid list in one Computer visit (C, then V and a sector for each);
    /// ends at Command. A list rebuild re-adds dozens of sectors, one cycle each without this.
    /// </summary>
    async Task<IReadOnlyList<string>> SetAvoidSectorsAsync(string agentId, IReadOnlyList<int> sectors, CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        foreach (int sector in sectors)
        {
            lines.AddRange(await SetAvoidSectorAsync(agentId, sector, cancellationToken).ConfigureAwait(false));
        }
        return lines;
    }
}

/// <summary>Sizing a wave against what the attack prompt shows.</summary>
public static class CombatWaveSizing
{
    /// <summary>
    /// An alien down to its last few thousand fighters is finished with less than half as many of ours. At that size the odds no longer hold:
    /// 1,966 sent at Vannak's 1,881 lost 9 and left debris (2026-12-27 01:05), as did 3,822 at Liok's 3,909 (2026-12-26 23:55), while 1,626 at
    /// 3,611, 1,350 at 2,998 and 31 at 52 each took the ship. Its fire is weak by then, so another round costs little. A TWX script
    /// (combat-defense/capture.ts) goes further and never sends more than a third.
    /// </summary>
    public const int FinishingFleet = 5_000;
    public const double FinishingShare = 0.45;

    /// <summary>
    /// A capture wave sized for <paramref name="expected"/> enemy fighters, scaled to the <paramref name="shown"/> count
    /// in "Attack X's ship (ours-theirs)" when that is fewer: the enemy loses fighters firing back between waves (observed
    /// 2026-12-02 10:10: a Ferengi Marauder went from 17,156 to 11,400 before the second wave, the 15,000 sent for 17,156
    /// destroyed it instead of capturing it). A fleet found down to its last fighters gets the finishing share only: Vannak's shot was sized
    /// for 13,467, and in proportion still outnumbered the 1,881 left.
    /// </summary>
    public static int ScaleToShownFighters(int sent, int? expected, int? shown) =>
        expected is > 0 and { } wanted && shown is >= 0 and { } seen && seen < wanted
            ? Math.Max(1, (int)Math.Ceiling(Math.Min(sent * (double)seen / wanted, seen <= FinishingFleet ? seen * FinishingShare : double.MaxValue)))
            : sent;
}

/// <summary>Why the corp avoids a sector; ranks how long the avoid lasts without a fresh sighting.</summary>
public enum AvoidKind
{
    /// <summary>Posted before avoids carried a kind ("alien territory (defensive fighters or mines)").</summary>
    Legacy,
    /// <summary>"Sector : N in Vulcans Space": a race's home space. Never expires.</summary>
    RaceSpace,
    /// <summary>Space mines detonated on entry.</summary>
    Mines,
    /// <summary>A race's deployed fighters; how long it lasts depends on how many.</summary>
    RaceFighters,
    /// <summary>A ship retreated from the sector's fighters.</summary>
    Retreat
}

/// <summary>A sector a scan showed as hostile, and why.</summary>
public sealed record HostileTerritoryEvidence(int Sector, AvoidKind Kind, long Fighters);

/// <summary>What a fighter surround did: the exits it left offensive fighters in, and why it stopped early, if it did.</summary>
public sealed record FighterSurroundResult(IReadOnlyList<int> CoveredExits, string? StoppedReason, IReadOnlyList<string> Lines)
{
    public static FighterSurroundResult Refused(string reason) => new([], reason, []);
}

/// <summary>The exits a surround visits, or the alien next door that rules it out.</summary>
public sealed record FighterSurroundPlan(IReadOnlyList<int> Exits, int? ThreatSector, SectorAlien? Threat);

/// <summary>
/// A lone hunter's fighter surround (Rincrast's rin-surround: for each warp out of the sector, skipping StarDock and sectors
/// 1-10, move in, drop offensive fighters with "F n C O", move back). The prey's escape routes then cost it fighters, so a
/// hunter without an interdictor can finish it.
/// </summary>
public static class FighterSurround
{
    /// <summary>
    /// The exits to cover, from the sector display's warps. Any exit whose holo scan shows an alien with at least half our
    /// fighters rules the whole surround out: walking into it, or leaving the hunter's back to it, risks the flagship for
    /// small prey. Exits holding a weaker alien are skipped rather than fought (only the prey is attacked).
    /// </summary>
    public static FighterSurroundPlan PlanExits(
        int sector,
        IReadOnlyList<int> warps,
        IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> holo,
        int ourFighters,
        IReadOnlyCollection<int> excludedSectors)
    {
        foreach ((int neighbour, IReadOnlyList<SectorAlien> aliens) in holo)
        {
            if (neighbour == sector)
            {
                continue;
            }
            if (aliens.Where(alien => IsThreat(alien, ourFighters)).OrderByDescending(alien => alien.Fighters).FirstOrDefault() is { } threat)
            {
                return new FighterSurroundPlan([], neighbour, threat);
            }
        }
        int[] exits = warps
            .Distinct()
            .Where(exit => exit > 10 && exit != sector && !excludedSectors.Contains(exit))
            .Where(exit => !holo.TryGetValue(exit, out IReadOnlyList<SectorAlien>? aliens) || aliens.Count == 0)
            .ToArray();
        return new FighterSurroundPlan(exits, null, null);
    }

    /// <summary>An alien that can do real harm to the hunter: half its fighters or more.</summary>
    public static bool IsThreat(SectorAlien alien, int ourFighters) =>
        (long)alien.Fighters * 2 >= Math.Max(ourFighters, 1);

    /// <summary>
    /// Whether the fighter menu's reply refused the drop: another player's or race's fighters hold the sector, or the ship
    /// has none to leave.
    /// </summary>
    public static bool DeploymentRefused(IEnumerable<string> lines) =>
        lines.Any(line =>
            line.Contains("do not have any fighters", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("don't have that many", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("You can't", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("You cannot", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("already deployed fighters", StringComparison.OrdinalIgnoreCase));
}
