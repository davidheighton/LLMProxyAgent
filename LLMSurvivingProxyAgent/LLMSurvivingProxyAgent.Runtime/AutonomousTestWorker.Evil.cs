using System.Globalization;
using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The evil playstyle (user, 2026-12-28). Once the corp is joined, a member loses alignment by dumping Terra colonists outside FedSpace and,
/// once its ship is strong, by attacking ports with one fighter; then it sells and steals Equipment. What each act costs, and what a corp of mixed sides suffers, is
/// not known for this game: every result is journaled under "EvilPlay" with the alignment before and after.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private const int EvilMinimumColonistHolds = 10;

    private long? _evilAlignmentBefore;
    private long? _evilExperienceBefore;
    private DateTimeOffset _evilActedAt;
    private DateTimeOffset _evilAskedFor;
    private string _evilAct = string.Empty;
    private bool _evilColonistsAboard;
    private int _evilDumps;
    private long _evilDumpLoss;

    /// <summary>The one colonist drop that counts was made; a new login may try one more, which also shows whether a login renews it.</summary>
    private bool _evilDropSpent;
    private DateTimeOffset? _evilDropSpentAt;
    private bool _evilWasInCorp;
    private bool _evilTurnedReported;
    private DateTimeOffset _evilTripBlockedUntil;
    private DateTimeOffset _evilRejoinAt;

    /// <summary>World Trade waits while the ship can lose alignment: at most 45 minutes in a row, so the income never stops for good.</summary>
    private bool _evilTurning;
    private DateTimeOffset _evilTurningSince;
    private DateTimeOffset _evilPausedUntil;
    private static readonly TimeSpan EvilTurningSpell = TimeSpan.FromMinutes(45);

    /// <summary>
    /// The game warned that attacks on ports are prohibited. It says so at every port (ten different ones, 2026-12-28) and the attack is called
    /// off, so one warning ends them for this run.
    /// </summary>
    private bool _portAttacksProhibited;

    /// <summary>Port sectors seen to be FedSpace: no stealing and no dumping there.</summary>
    private readonly HashSet<int> _federationPorts = [];

    /// <summary>
    /// A sell-steal-move circuit runs instead of World Trade for 20 minutes an hour, so its income can be compared with World Trade's.
    /// It ends early at a bust or when no port is left.
    /// </summary>
    private DateTimeOffset? _stealCircuitSince;
    private DateTimeOffset _stealCircuitPausedUntil;

    /// <summary>
    /// The money for the contract that turns this member evil is not for other purchases: corp-e's CEO left for the Underground with 314,499
    /// credits and its own Mass Upgrade spent them to 43,900 on the way (2026-12-28 16:20); a re-arm had taken an earlier 250,000.
    /// </summary>
    private DateTimeOffset _contractMoneyHeldUntil;
    private bool HoldsContractMoney => DateTimeOffset.UtcNow < _contractMoneyHeldUntil;
    /// <summary>Credits given to mates since the start, so that a circuit's result does not count them as its loss.</summary>
    private long _givenToMates;
    private long _stealCircuitGiven;
    /// <summary>What the script itself earned on this circuit: the purse also pays for refits and deposits (corp-e's 03: +339,345 read as -3,677,380).</summary>
    private long _stealCircuitEarned;
    /// <summary>No World Trade between two circuits: once started it runs on until the next stop to bank.</summary>
    private DateTimeOffset _betweenCircuitsUntil;
    private (long Credits, long Alignment, long Experience, int Steals, int Busts) _stealCircuitStart;
    private const int StealCircuitMinimumHolds = 10;

    private readonly Dictionary<int, DateTimeOffset> _portCashSeenAt = [];

    /// <summary>
    /// Asks a port for its cash, once in six hours each, and robs it when it holds enough for a mega rob; null when it was only a look. Looking is
    /// answered with 0 and costs nothing, and what each port showed is journaled: nobody has seen yet what Game X's ports hold.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryRobPortCashAsync(string agentId, GameSituationReport situation, IAutonomousPlanetOperations planets,
        int sector, CancellationToken cancellationToken)
    {
        if (_portCashSeenAt.TryGetValue(sector, out DateTimeOffset seenAt) && DateTimeOffset.UtcNow - seenAt < TimeSpan.FromHours(6))
        {
            return null;
        }
        _portCashSeenAt[sector] = DateTimeOffset.UtcNow;
        RobResult rob = await planets.RobPortAsync(agentId, CorpPlaystyle.RobAmount, cancellationToken).ConfigureAwait(false);
        string text = $"Port cash in sector {sector}: {rob.Shown?.ToString("N0", CultureInfo.InvariantCulture) ?? "not shown"}" +
                      (rob.Asked > 0 ? $", robbed {rob.Asked:N0} -> {rob.Outcome}: {string.Join(" | ", rob.Lines.TakeLast(6))}"
                          : rob.Shown is null ? $": {string.Join(" | ", rob.Lines.TakeLast(4))}" : " (looked only)");
        if (rob.Outcome == StealOutcome.Busted)
        {
            _newPlayer.Busts++;
            _newPlayer.BustedPorts[sector] = DateTimeOffset.UtcNow.AddDays(1);
        }
        else if (rob.Outcome == StealOutcome.Success)
        {
            _newPlayer.LastStealSector = sector;
        }
        await SaveNewPlayerGoalAsync(agentId, "EvilPlay", text, cancellationToken).ConfigureAwait(false);
        return rob.Asked > 0 || rob.Outcome == StealOutcome.Busted ? RecordPlanetStep(agentId, situation, "Robbed a port's cash", "RobPort", text) : null;
    }

    /// <summary>
    /// Whether the game still remembers a bust here. Docking again, to trade too, is another: corp-f's 02 stole at 29235, was busted, and the
    /// port-trade plan docked there five seconds later for 1,946 more experience (2026-12-28 18:39).
    /// </summary>
    private bool BustedAt(int port) => _newPlayer.BustedPorts.TryGetValue(port, out DateTimeOffset busted) && CorpPlaystyle.BustStands(busted, DateTimeOffset.UtcNow);

    private string? _bustsMarked;

    /// <summary>Tells the game commands and the scripts of the busted ports, whenever the list has changed.</summary>
    private async Task MarkBustedPortsAsync(string agentId, CancellationToken cancellationToken)
    {
        int[] busted = _newPlayer.BustedPorts.Keys.Where(BustedAt).Order().ToArray();
        string mark = string.Join(',', busted);
        if (gameScriptRunner is not null && mark != _bustsMarked)
        {
            await gameScriptRunner.MarkBustedPortsAsync(agentId, busted, cancellationToken).ConfigureAwait(false);
            _bustsMarked = mark;
        }
    }

    private bool StealBlockedAt(int port) =>
        _newPlayer.StealBlockedUntil.TryGetValue(port, out DateTimeOffset until) && until > DateTimeOffset.UtcNow ||
        BustedAt(port) ||
        StealPortOffLimits(port, _federationPorts, _team.AvoidSectors);

    /// <summary>
    /// Ports never chosen for stealing: the Federation's, and sectors the corp avoids. The game answers a warp into those with a warning, so
    /// the trip failed (corp-e's CEO and steal ship were both sent to 17956, avoided for 732 alien fighters, 2026-12-30 13:09).
    /// </summary>
    public static bool StealPortOffLimits(int port, IEnumerable<int> federationPorts, IEnumerable<int> avoided) =>
        federationPorts.Contains(port) || avoided.Contains(port);

    private bool HasStealLoad(GameSnapshot snapshot) => CorpPlaystyle.HasStealLoad(snapshot.Equipment, CorpPlaystyle.StealHolds(snapshot, NewPlayerStealFactor));

    private async Task<int?> NextStealPortAsync(int sector, bool equipmentAboard, CancellationToken cancellationToken) => gameWorldProvider is null
        ? null
        : CorpPlaystyle.NextStealPort(await gameWorldProvider.GetPortsWithinHopsAsync(sector, 6, cancellationToken).ConfigureAwait(false), sector,
            port => port == _newPlayer.LastStealSector || StealBlockedAt(port), equipmentAboard);

    private async Task<bool> RunsStealCircuitAsync(string agentId, GameSnapshot snapshot, int sector, long credits, long alignment, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long experience = snapshot.Experience ?? 0;
        if (_stealCircuitSince is null)
        {
            if (now < _stealCircuitPausedUntil || alignment > CorpPlaystyle.StealAlignment || CalledHome ||
                _planetFarm.ColonistsAboard > 0 || // delivered first
                WantsHoldsTrip(snapshot, credits) && now >= _outfitBlockedUntil || // a bust takes holds: refitted first
                CorpPlaystyle.HullIsBare(snapshot.Ship?.Fighters, ClassZeroMaximumFighters(snapshot.Ship?.ShipType ?? string.Empty, _team.ShipSpecs)) ||
                Math.Min(snapshot.HoldsTotal ?? 0, experience / NewPlayerStealFactor - 1) < StealCircuitMinimumHolds)
            {
                return false;
            }
            if (await NextStealPortAsync(sector, HasStealLoad(snapshot), cancellationToken).ConfigureAwait(false) is null)
            {
                _stealCircuitPausedUntil = now.AddMinutes(10);
                _betweenCircuitsUntil = default;
                return false;
            }
            _stealCircuitSince = now;
            _stealCircuitGiven = _givenToMates;
            _stealCircuitEarned = 0;
            _stealCircuitStart = (credits, alignment, experience, _newPlayer.Steals, _newPlayer.Busts);
            return true;
        }
        if (now - _stealCircuitSince < TimeSpan.FromMinutes(20) && _newPlayer.Busts == _stealCircuitStart.Busts && !CalledHome)
        {
            return true;
        }
        int hullHolds = Math.Max(snapshot.HoldsTotal ?? 0, CorpFleetPlanner.SpecFor(snapshot.Ship?.ShipType ?? string.Empty, _team.ShipSpecs)?.MaxHolds ?? 0);
        bool stealsOn = !CalledHome && CorpPlaystyle.StealsOn(experience / NewPlayerStealFactor - 1, hullHolds,
            string.Equals(_myRole, RoleEarner, StringComparison.OrdinalIgnoreCase) || IdleDefenderMayTrade);
        await EndStealCircuitAsync(agentId, credits, alignment, experience, stealsOn, cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <summary>The nearest two neighbouring ports for the sell-steal-move script; it starts at the first, never where the last steal was.</summary>
    private async Task<(int First, int Second, int ViaFirst, int ViaSecond)?> NearestStealPairAsync(int sector, IReadOnlySet<int> avoid,
        CancellationToken cancellationToken)
    {
        IAutonomousGameWorldProvider? world = gameWorldProvider;
        if (world is null)
        {
            return null;
        }
        Task<IReadOnlyList<AutonomousNearbyPort>> Within(int from, int hops) => world.GetPortsWithinHopsAsync(from, hops, cancellationToken);
        return await CorpPlaystyle.FindStealPairAsync(Within, sector, StealPairHops, _newPlayer.LastStealSector, StealBlockedAt).ConfigureAwait(false) is { } next
            ? (next.First, next.Second, 0, 0)
            : await CorpPlaystyle.FindStealPairViaAsync(Within, (from, to) => world.GetRouteAvoidingAsync(from, to, avoid, cancellationToken), sector,
                StealPairHops, _newPlayer.LastStealSector, StealBlockedAt).ConfigureAwait(false);
    }

    // Far enough to find a pair on a map with many busted ports: TransWarp makes the trip cheap, and at 12 hops corp-e's 02 found none for half an
    // hour and stole by hand (2026-12-29 13:43).
    private const int StealPairHops = 30;
    private const int StealsPerScriptRun = 40;
    private DateTimeOffset _stealScriptBlockedUntil;

    /// <summary>
    /// Runs the circuit by script, like World Trade (user, 2026-12-28), once the ship stands with Equipment aboard at one of two neighbouring ports;
    /// null when there is no pair near, and the circuit goes on step by step.
    /// </summary>
    private async Task<AutonomousTestActionResult?> TryRunStealScriptAsync(string agentId, AutonomousTestSessionState sessionState, GameSituationReport situation,
        GameSnapshot snapshot, int sector, CancellationToken cancellationToken)
    {
        int holds = CorpPlaystyle.StealHolds(snapshot, NewPlayerStealFactor);
        if (gameScriptRunner is null)
        {
            return null;
        }
        // Each way of going without the script says so: corp-e's 02 stole by hand for 45 minutes, 19 steals against hundreds, and nothing
        // recorded which of these held it back (2026-12-29 06:00).
        string? without = !CorpPlaystyle.HasStealLoad(snapshot.Equipment, holds) ? $"{snapshot.Equipment?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} Equipment aboard of the {holds} a steal takes"
            : holds < StealCircuitMinimumHolds ? $"a steal takes only {holds} holds"
            : DateTimeOffset.UtcNow < _stealScriptBlockedUntil ? $"held back until {_stealScriptBlockedUntil:HH:mm:ss}"
            : null;
        (int First, int Second, int ViaFirst, int ViaSecond)? found = without is null
            ? await NearestStealPairAsync(sector, GetRouteAvoidSectors(sessionState), cancellationToken).ConfigureAwait(false)
            : null;
        if (found is not { } pair)
        {
            if (without is null && gameWorldProvider is { } world)
            {
                without = $"no pair of ports one or two warps apart within {StealPairHops} hops (" + await CorpPlaystyle.DescribeStealPortsAsync(
                    (from, hops) => world.GetPortsWithinHopsAsync(from, hops, cancellationToken), sector, StealPairHops, StealBlockedAt).ConfigureAwait(false) + ")";
            }
            statusStore?.SetActivity(agentId, $"No steal script at {sector}: {without ?? "no map"}", situation);
            return null;
        }
        if (pair.First != sector)
        {
            AutonomousTestActionResult? trip = await TravelPreferTransWarpAsync(agentId, sessionState, situation, sector, pair.First, "steal pair",
                "Sell and steal back Equipment by script between two neighbouring ports.", cancellationToken).ConfigureAwait(false);
            if (trip is null && sessionState.Travel is null)
            {
                _stealScriptBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                statusStore?.SetActivity(agentId, $"No steal script: no way from {sector} to the pair at {pair.First}; held back 10 minutes", situation);
            }
            return trip;
        }
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string text;
        try
        {
            await gameScriptRunner.StartSellStealMoveAsync(agentId, pair.First, pair.Second, holds, StealsPerScriptRun, cancellationToken, pair.ViaFirst, pair.ViaSecond).ConfigureAwait(false);
            statusStore?.SetActivity(agentId, $"Sell-steal-move running between {pair.First} and {pair.Second}", situation);
            _waitingForScript = "Sell-steal-move";
            ScriptRunEnd end = await WaitForScriptAsync(gameScriptRunner, agentId, SellStealMoveScript.FileName(agentId),
                gameScriptRunner.IsSellStealMoveRunningAsync, TimeSpan.FromMinutes(10), _cycleBackstop, ScriptPollInterval, ScriptStalledAfter,
                cancellationToken, HearCallHomeAsync).ConfigureAwait(false);
            SellStealMoveResult result = await gameScriptRunner.ReadSellStealMoveAsync(agentId, cancellationToken).ConfigureAwait(false);
            _newPlayer.Steals += result.Steals;
            _stealCircuitEarned += result.Earned;
            _newPlayer.LastStealSector = result.LastStealSector ?? _newPlayer.LastStealSector;
            if (result.BustedAt is { } busted)
            {
                _newPlayer.Busts++;
                _newPlayer.BustedPorts[busted] = DateTimeOffset.UtcNow.AddDays(1); // Game X: "Clear Busts Every: 1 Days"
            }
            else if (result.End is "short" && result.ShortAt is { } refused)
            {
                _newPlayer.StealBlockedUntil[refused] = DateTimeOffset.UtcNow.AddMinutes(30);
            }
            else if (result.End is not "done" && end == ScriptRunEnd.Finished)
            {
                // A guard, an empty dock or no answer: not this pair again for now, and no script at all where it stole nothing.
                _newPlayer.StealBlockedUntil[pair.Second] = DateTimeOffset.UtcNow.AddMinutes(30);
                if (result.Steals == 0)
                {
                    _stealScriptBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
                }
            }
            text = string.Create(CultureInfo.InvariantCulture,
                $"Sell-steal-move by script between {pair.First} and {pair.Second}: {result.Steals} steals, {result.Holds} holds, {result.Earned:+#,0;-#,0;0} credits in {(DateTimeOffset.UtcNow - startedAt).TotalMinutes:0.0} min, ended: {(result.BustedAt is { } at ? $"busted at {at}" : result.End)}{DescribeScriptEnd(end)}. Began with experience {snapshot.Experience ?? 0}, alignment {snapshot.Alignment ?? 0}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _stealScriptBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            text = $"Sell-steal-move could not run between {pair.First} and {pair.Second}: {exception.Message}";
        }
        await SaveNewPlayerGoalAsync(agentId, "EvilPlay", text, cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(agentId, situation, "Sold and stole Equipment by script", "SellStealMove", text);
    }

    private Task EndStealCircuitAsync(string agentId, long credits, long alignment, long experience, bool stealsOn, CancellationToken cancellationToken)
    {
        double minutes = _stealCircuitSince is { } since ? (DateTimeOffset.UtcNow - since).TotalMinutes : 0;
        _stealCircuitSince = null;
        _stealCircuitPausedUntil = DateTimeOffset.UtcNow + (stealsOn ? TimeSpan.Zero : CorpPlaystyle.StealRest(_stealCircuitStart.Experience - experience));
        _betweenCircuitsUntil = stealsOn ? DateTimeOffset.UtcNow.AddMinutes(5) : default; // a deposit or a refit takes up to 3
        return JournalEvilAsync(agentId, string.Create(CultureInfo.InvariantCulture,
            $"Steal circuit of {minutes:N0} min: {_newPlayer.Steals - _stealCircuitStart.Steals} steals, {_newPlayer.Busts - _stealCircuitStart.Busts} busts, {_stealCircuitEarned:+#,0;-#,0;0} by script, purse {credits + _givenToMates - _stealCircuitGiven - _stealCircuitStart.Credits:+#,0;-#,0;0} ({_givenToMates - _stealCircuitGiven:N0} given to mates not counted), alignment {_stealCircuitStart.Alignment} -> {alignment}, experience {_stealCircuitStart.Experience} -> {experience}."),
            cancellationToken);
    }

    /// <summary>The corp's planet for killing colonists, made by the CEO in a dead end nobody needs.</summary>
    private (int Sector, string Name)? _bustSite;
    private DateTimeOffset _bustSiteAt;
    private bool _bustOver;
    private int? _bustSector;
    private int _bustGenesis;
    private int _bustDetonators;
    private DateTimeOffset _bustBlockedUntil;
    private DateTimeOffset _evilHoldsClearedAt;
    private DateTimeOffset _evilColonistsTakenAt;
    private int _evilContracts;
    private string? _undergroundPassword;
    private readonly HashSet<string> _undergroundFailed = new(StringComparer.OrdinalIgnoreCase);
    private long _evilContractLoss;
    private int _evilContractFailures;
    private DateTimeOffset _evilContractBlockedUntil;
    private int _evilKills;
    private long _evilKillLoss;
    private bool _evilBuiltUp;
    private const long BustReserveCredits = 250_000;

    /// <summary>The CEO buys one Genesis torpedo and makes the corp's planet in an empty dead end near Terra.</summary>
    private async Task<AutonomousTestActionResult?> MakeBustSiteAsync(string agentId, AutonomousTestSessionState sessionState, GameSituationReport situation,
        IAutonomousPlanetOperations planets, GameSnapshot snapshot, int sector, int? starDock, CancellationToken cancellationToken)
    {
        if (planets.GetPlanetCargo(agentId).GenesisTorpedoes is > 0 and var aboard)
        {
            _bustGenesis = Math.Max(_bustGenesis, aboard);
        }
        if (_bustSector is null)
        {
            int? home = _team.BaseHomeSector ?? _home?.HomeSector;
            _bustSector = gameWorldProvider is null ? null : (await gameWorldProvider.GetEmptyDeadEndsAsync(TerraSectorNumber, 20, cancellationToken).ConfigureAwait(false))
                .Where(end => end != home && !_federationPorts.Contains(end) && !_planetCrowdedSectors.Contains(end)).Cast<int?>().FirstOrDefault();
            if (_bustSector is null)
            {
                _bustBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10); // the map holds no dead end yet
                return null;
            }
        }
        int target = _bustGenesis > 0 ? _bustSector.Value : starDock ?? 0;
        if (target <= 0)
        {
            return null;
        }
        if (sector != target)
        {
            return await TravelPreferTransWarpAsync(agentId, sessionState, situation, sector, target, _bustGenesis > 0 ? "dead end" : "StarDock",
                _bustGenesis > 0 ? "Make a planet in an unneeded dead end, for killing colonists." : "Buy a Genesis torpedo for a planet to kill colonists on.",
                cancellationToken).ConfigureAwait(false);
        }
        if (_bustGenesis == 0)
        {
            _bustGenesis = await planets.BuyStarDockHardwareAsync(agentId, StarDockHardware.GenesisTorpedo, 1, cancellationToken).ConfigureAwait(false);
            if (_bustGenesis == 0)
            {
                _bustBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            }
            return RecordPlanetStep(agentId, situation, "Genesis bought to turn evil", "BuyStarDockHardware", $"Bought {_bustGenesis} Genesis torpedo for the corp's planet to kill colonists on.");
        }
        string name = $"{CorpIdentity.PlanetWord} Bust {sector}"; // the other corp may pick the same dead end
        RememberEvilAct("creating a planet", snapshot);
        char? letter = await planets.LaunchGenesisTorpedoAsync(agentId, name, corporate: true, cancellationToken).ConfigureAwait(false);
        _bustGenesis--;
        await PostTeamAsync(agentId, "bustsite", $"{sector}|{name}", cancellationToken).ConfigureAwait(false);
        _bustSite = (sector, name);
        _bustSiteAt = DateTimeOffset.UtcNow;
        string text = $"Made planet '{name}' (Class {letter?.ToString() ?? "?"}) in dead end {sector} for killing colonists.";
        await JournalEvilAsync(agentId, text, cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(agentId, situation, "Planet made to turn evil", "LaunchGenesisTorpedo", text);
    }

    /// <summary>Lands the colonists on the corp's planet, kills them with fighters, and lifts off before anything can blow up.</summary>
    private async Task<AutonomousTestActionResult> KillColonistsAsync(string agentId, GameSituationReport situation, IAutonomousPlanetOperations planets,
        GameSnapshot snapshot, (int Sector, string Name) site, CancellationToken cancellationToken)
    {
        _evilColonistsAboard = false;
        await planets.LandOnPlanetAsync(agentId, site.Name, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> killed;
        try
        {
            await planets.LeaveColonistsAsync(agentId, PlanetProduct.FuelOre, cancellationToken).ConfigureAwait(false);
            killed = await planets.AttackColonistsAsync(agentId, CorpPlaystyle.FightersToTurn(snapshot.Alignment, snapshot.Ship?.Fighters ?? 0), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
        }
        RememberEvilAct("kill", snapshot);
        string text = $"Killed colonists on '{site.Name}' in sector {site.Sector}: {string.Join(" | ", killed.TakeLast(10))}";
        await JournalEvilAsync(agentId, text, cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(agentId, situation, "Killed colonists on a planet to turn evil", "AttackColonists", text);
    }

    /// <summary>The first member after the CEO buys an Atomic Detonator and blows the planet up, with no colonists of ours aboard it.</summary>
    private async Task<AutonomousTestActionResult?> ExplodeBustSiteAsync(string agentId, AutonomousTestSessionState sessionState, GameSituationReport situation,
        IAutonomousPlanetOperations planets, GameSnapshot snapshot, (int Sector, string Name) site, int sector, int? starDock, CancellationToken cancellationToken)
    {
        if (planets.GetPlanetCargo(agentId).AtomicDetonators is > 0 and var aboard)
        {
            _bustDetonators = Math.Max(_bustDetonators, aboard);
        }
        int target = _bustDetonators > 0 ? site.Sector : starDock ?? 0;
        if (target <= 0)
        {
            return null;
        }
        if (sector != target)
        {
            return await TravelPreferTransWarpAsync(agentId, sessionState, situation, sector, target, _bustDetonators > 0 ? "planet to blow up" : "StarDock",
                _bustDetonators > 0 ? "Blow up the planet made for killing colonists." : "Buy an Atomic Detonator.", cancellationToken).ConfigureAwait(false);
        }
        if (_bustDetonators == 0)
        {
            _bustDetonators = await planets.BuyStarDockHardwareAsync(agentId, StarDockHardware.AtomicDetonator, 1, cancellationToken).ConfigureAwait(false);
            if (_bustDetonators == 0)
            {
                _bustBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            }
            return RecordPlanetStep(agentId, situation, "Atomic Detonator bought", "BuyStarDockHardware", $"Bought {_bustDetonators} Atomic Detonator to blow up '{site.Name}'.");
        }
        PlanetReport report = await planets.LandOnPlanetAsync(agentId, site.Name, cancellationToken).ConfigureAwait(false);
        if (report.Production.Any(row => row.ColonistsThousands > 0))
        {
            // Colonists who try to disarm a detonator can blow it up under the ship: they go first.
            try
            {
                await planets.AttackColonistsAsync(agentId, Math.Max(1, (snapshot.Ship?.Fighters ?? 0) / 2), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            }
            RememberEvilAct("kill", snapshot);
            return RecordPlanetStep(agentId, situation, "Killed colonists on a planet to turn evil", "AttackColonists", $"Cleared '{site.Name}' before blowing it up.");
        }
        await planets.DestroyLandedPlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
        _bustDetonators--;
        _bustSite = null;
        _bustOver = true;
        RememberEvilAct("blowing up a planet", snapshot);
        await PostTeamAsync(agentId, "bustgone", site.Name, cancellationToken).ConfigureAwait(false);
        string text = $"Blew up planet '{site.Name}' in sector {site.Sector}.";
        await JournalEvilAsync(agentId, text, cancellationToken).ConfigureAwait(false);
        return RecordPlanetStep(agentId, situation, "Planet blown up", "DestroyPlanet", text);
    }

    private long? _alignmentPosted;
    private readonly Dictionary<string, long> _corpAlignments = new(StringComparer.OrdinalIgnoreCase);

    private void UpdateEvilTurning(bool canTurnNow, DateTimeOffset now)
    {
        if (!canTurnNow || now < _evilPausedUntil)
        {
            _evilTurning = false;
            return;
        }
        if (!_evilTurning)
        {
            _evilTurning = true;
            _evilTurningSince = now;
        }
        else if (now - _evilTurningSince >= EvilTurningSpell)
        {
            _evilTurning = false;
            _evilPausedUntil = now + EvilTurningSpell;
        }
    }

    private Task JournalEvilAsync(string agentId, string text, CancellationToken cancellationToken) => agentStore is null
        ? Task.CompletedTask
        : agentStore.AppendJournalEntryAsync(agentId, new AgentJournalEntry(DateTimeOffset.UtcNow, "EvilPlay", text), cancellationToken);

    /// <summary>Compares the first status read after an evil act with the one before it.</summary>
    private async Task MeasureEvilActAsync(string agentId, GameSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_evilAlignmentBefore is not { } before || snapshot.Alignment is not { } alignment || snapshot.ObservedAt <= _evilActedAt.AddSeconds(3))
        {
            return;
        }
        if (_evilAct == "dump")
        {
            _evilDumps++;
            _evilDumpLoss += Math.Max(0, before - alignment);
            _evilDropSpent |= before != 0;
            if (before != 0)
            {
                _evilDropSpentAt = DateTimeOffset.UtcNow;
            }
        }
        if (_evilAct == "contract")
        {
            _evilContracts++;
            _evilContractLoss += Math.Max(0, before - alignment);
        }
        if (_evilAct == "kill")
        {
            _evilKills++;
            _evilKillLoss += Math.Max(0, before - alignment);
        }
        _evilAlignmentBefore = null;
        await SaveNewPlayerGoalAsync(agentId, "EvilPlay",
            $"Result of {_evilAct}: alignment {before} -> {alignment} ({alignment - before:+0;-0;0}), experience " +
            $"{_evilExperienceBefore?.ToString(CultureInfo.InvariantCulture) ?? "?"} -> {snapshot.Experience?.ToString(CultureInfo.InvariantCulture) ?? "?"}.",
            cancellationToken).ConfigureAwait(false);
    }

    private void RememberEvilAct(string act, GameSnapshot snapshot)
    {
        _evilAct = act;
        _evilAlignmentBefore = snapshot.Alignment;
        _evilExperienceBefore = snapshot.Experience;
        _evilActedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Notes the moment the game puts a member out of the corporation, and lets it ask again once its side is evil.</summary>
    private async Task WatchCorpMembershipAsync(string agentId, GameSnapshot snapshot, CancellationToken cancellationToken)
    {
        bool inCorp = snapshot.CorporationId is > 0;
        if (_evilWasInCorp && !inCorp)
        {
            string text = $"No longer in the corporation at alignment {snapshot.Alignment}: the likely cause is a side opposite the CEO's.";
            await JournalEvilAsync(agentId, text, cancellationToken).ConfigureAwait(false);
            await PostTeamAsync(agentId, "evil", text, cancellationToken).ConfigureAwait(false);
            _evilRejoinAt = DateTimeOffset.UtcNow;
        }
        _evilWasInCorp = inCorp;
        if (!inCorp && snapshot.Alignment is < 0 && _team.CorpNumber is not null && _evilRejoinAt != default && DateTimeOffset.UtcNow >= _evilRejoinAt)
        {
            // The join routine gives up after a few tries; the CEO may turn later than this member.
            _evilRejoinAt = DateTimeOffset.UtcNow.AddMinutes(5);
            _team.CorpAttempts = 0;
        }
    }

    private async Task<AutonomousTestActionResult?> TryPlayEvilAsync(
        string currentAgentId,
        AutonomousTestSessionState sessionState,
        GameSituationReport situation,
        int? currentSector,
        int? starDockSector,
        bool? currentSectorIsFederationSpace,
        bool movementEnabled,
        CancellationToken cancellationToken)
    {
        CorpPlaystyle.GoodMember = CorpPlaystyle.StaysGood(CorpPlaystyle.Mixed, currentAgentId, _team.Leader);
        if (!CorpPlaystyle.Evil ||
            !allowGameActions ||
            !movementEnabled ||
            currentSector is not { } sector ||
            gameScriptRunner is not IAutonomousPlanetOperations planets ||
            situation.Snapshot is not { SynchronizedCredits: { } credits, Alignment: { } alignment } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) ||
            !IsCommandPromptEligible(situation))
        {
            return null;
        }
        if (!CorpPlaystyle.ShipReady(snapshot))
        {
            _evilTurning = false; // the scanner comes first, bought by the usual routine
            return null;
        }
        await MeasureEvilActAsync(currentAgentId, snapshot, cancellationToken).ConfigureAwait(false);
        bool hasTeam = !string.IsNullOrWhiteSpace(teamId);
        if (hasTeam)
        {
            await WatchCorpMembershipAsync(currentAgentId, snapshot, cancellationToken).ConfigureAwait(false);
        }
        if (_evilAlignmentBefore is not null && DateTimeOffset.UtcNow - _evilActedAt < TimeSpan.FromMinutes(1))
        {
            // The act's price is not read yet: ask the game, as the reading at hand can be older than the act.
            if (_evilAskedFor != _evilActedAt)
            {
                _evilAskedFor = _evilActedAt;
                await commandSender.SendAsync(currentAgentId, new GameCommandRequest(GameCommand.RequestShipInformation), cancellationToken).ConfigureAwait(false);
                return AutonomousTestActionResult.StatusRefreshPending;
            }
            return null;
        }

        bool mustTurn = CorpPlaystyle.MustTurn(true, alignment);
        _evilBuiltUp |= CorpPlaystyle.BuiltUp(snapshot.Experience, credits);
        if (_evilColonistsAboard && snapshot.HoldsEmpty is { } emptyNow && emptyNow == snapshot.HoldsTotal &&
            snapshot.ObservedAt > _evilColonistsTakenAt.AddSeconds(5))
        {
            _evilColonistsAboard = false; // another routine put them ashore
        }
        bool mayTurn = _evilBuiltUp &&
                       CorpPlaystyle.MayTurn(hasTeam, snapshot.CorporationId is > 0, DateTimeOffset.UtcNow - _workerStartedAt);
        _corpAlignments[currentAgentId] = alignment;
        if (hasTeam && _alignmentPosted != alignment && (_alignmentPosted is null || Math.Abs(alignment - _alignmentPosted.Value) >= 5))
        {
            _alignmentPosted = alignment;
            await PostTeamAsync(currentAgentId, "alignment", alignment.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }
        bool killingPays = CorpPlaystyle.ColonistsWorthDumping(_evilKills, _evilKillLoss);
        // The ways that risk no ship come first (user, 2026-12-28): colonists overboard (free, a point each), a contract in the Underground,
        // colonists on a planet; ports come last.
        int? load = CorpPlaystyle.ColonistLoad(alignment, snapshot.HoldsTotal ?? 0, _evilDropSpent);
        bool dumpingPays = load is not null && CorpPlaystyle.ColonistsWorthDumping(_evilDumps, _evilDumpLoss);
        string? contractOn = CorpPlaystyle.OwnTrader(_team.OwnTraderName, snapshot.Ship?.Owner);
        long? contract = !dumpingPays && mustTurn && mayTurn && starDockSector is not null && contractOn is not null && _evilContractFailures < 2 &&
                         DateTimeOffset.UtcNow >= _evilContractBlockedUntil && CorpPlaystyle.ColonistsWorthDumping(_evilContracts, _evilContractLoss)
            ? CorpPlaystyle.ContractCredits(alignment, credits, CorpPlaystyle.PasswordToTry(_undergroundPassword, _undergroundFailed) is not null)
            : null;
        _contractMoneyHeldUntil = contract is not null ? DateTimeOffset.UtcNow.AddMinutes(10) : DateTimeOffset.MinValue;
        bool makesSite = !dumpingPays && contract is null && hasTeam && !_bustOver && _bustSite is null && mayTurn && killingPays && IsCorpCeo(currentAgentId) &&
                         credits >= BustReserveCredits && DateTimeOffset.UtcNow >= _bustBlockedUntil;
        bool killsHere = !dumpingPays && _bustSite is not null && killingPays && snapshot.Ship?.Fighters is >= 100;
        bool explodes = _bustSite is not null && credits >= BustReserveCredits && DateTimeOffset.UtcNow >= _bustBlockedUntil &&
                        CorpPlaystyle.ExplodesPlanet(currentAgentId, _team.Leader, _corpAlignments, killingPays, DateTimeOffset.UtcNow - _bustSiteAt);
        UpdateEvilTurning(
            makesSite || explodes || mustTurn && mayTurn &&
            (contract is not null || killsHere || dumpingPays || !_portAttacksProhibited && CorpPlaystyle.MayAttackPorts(snapshot.Ship?.Fighters, snapshot.Shields)),
            DateTimeOffset.UtcNow);
        if (!mustTurn && !_evilTurnedReported)
        {
            _evilTurnedReported = true;
            string turned = $"{contractOn ?? currentAgentId} is evil now: alignment {alignment}.";
            await JournalEvilAsync(currentAgentId, turned, cancellationToken).ConfigureAwait(false);
            if (hasTeam)
            {
                await PostTeamAsync(currentAgentId, "evil", turned, cancellationToken).ConfigureAwait(false);
            }
        }

        if (currentSectorIsFederationSpace is true)
        {
            _federationPorts.Add(sector); // no stealing under the Federation's eyes either
        }
        await LoadNewPlayerGoalAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        await MarkBustedPortsAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
        bool circuit = !mustTurn && await RunsStealCircuitAsync(currentAgentId, snapshot, sector, credits, alignment, cancellationToken).ConfigureAwait(false);

        try
        {
            // Colonists taken on for this go overboard in the first sector outside FedSpace, also in the middle of a trip.
            if (_evilColonistsAboard && !killsHere && sector > 10 && sector != starDockSector && currentSectorIsFederationSpace is false)
            {
                _evilColonistsAboard = false;
                RememberEvilAct("dump", snapshot);
                IReadOnlyList<string> dumped = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken).ConfigureAwait(false);
                string text = $"Dumped the colonists in sector {sector} at alignment {alignment}: {string.Join(" | ", dumped.TakeLast(5))}";
                await JournalEvilAsync(currentAgentId, text, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Dumped colonists in space to turn evil", "JettisonColonists", text);
            }

            if (sessionState.Travel is { } arriving && arriving.Destination.Sector == sector)
            {
                sessionState.Travel = null;
            }
            if (sessionState.Travel is not null)
            {
                return null;
            }
            // One circuit follows the other, so the deposit gets its turn here.
            if (circuit && await TryBankInCitadelAsync(currentAgentId, sessionState, situation, sector, cancellationToken).ConfigureAwait(false) is { } banked)
            {
                return banked;
            }
            if (mustTurn && !mayTurn)
            {
                return null;
            }
            if (sessionState.WorldTradeModeStarted)
            {
                if (!_evilTurning && !circuit)
                {
                    return null; // income goes on; stealing waits until the ship is free
                }
                await gameScriptRunner.StopWorldTradeModeAsync(currentAgentId, cancellationToken).ConfigureAwait(false);
                sessionState.WorldTradeModeStarted = false;
                sessionState.ActiveScriptObjective = null;
                statusStore?.SetActivity(currentAgentId, circuit ? "World Trade stopped for a steal circuit" : "World Trade stopped to turn evil", situation);
                return AutonomousTestActionResult.StatusRefreshPending;
            }

            if (_evilColonistsAboard && _bustSite is { } here && killsHere && here.Sector == sector)
            {
                return await KillColonistsAsync(currentAgentId, situation, planets, snapshot, here, cancellationToken).ConfigureAwait(false);
            }
            if (contract is { } price && _evilTurning && !_evilColonistsAboard)
            {
                if (sector != starDockSector)
                {
                    AutonomousTestActionResult? toDock = await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, starDockSector!.Value,
                        "StarDock", "Post a contract in the Underground to turn evil.", cancellationToken).ConfigureAwait(false);
                    if (toDock is null && sessionState.Travel is null)
                    {
                        _evilContractBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
                    }
                    return toDock;
                }
                _evilContractBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(2);
                _evilContractFailures++;
                // On ourselves, as tt-buster allows: no other player is drawn into it.
                string? password = CorpPlaystyle.PasswordToTry(_undergroundPassword, _undergroundFailed);
                string? reset = password == CorpPlaystyle.DefaultUndergroundPassword ? CorpPlaystyle.NewUndergroundPassword() : null;
                ContractPosting visit = await planets.PostContractAsync(currentAgentId, contractOn!, price,
                    CorpPlaystyle.ContractPasswordCredits, password, reset, cancellationToken).ConfigureAwait(false);
                _evilContractFailures--;
                if (visit.PasswordChanged && reset is not null)
                {
                    _undergroundPassword = reset;
                    await PostTeamAsync(currentAgentId, "underground", reset, cancellationToken).ConfigureAwait(false);
                    await JournalEvilAsync(currentAgentId, "First in with the Underground's default password: reset it and told the corp.", cancellationToken).ConfigureAwait(false);
                }
                else if (CorpPlaystyle.WordToShare(visit, _undergroundPassword) is { } bought)
                {
                    // Corp-e's 02 and 03 each paid 100,000 for the same word and kept it, so its CEO waited for 206,500 to post one of 6,500 (2026-12-28).
                    _undergroundPassword = bought;
                    await PostTeamAsync(currentAgentId, "underground", bought, cancellationToken).ConfigureAwait(false);
                    await JournalEvilAsync(currentAgentId, "Told the corp the word that opened the Underground.", cancellationToken).ConfigureAwait(false);
                }
                if (!visit.Entered)
                {
                    if (password is null)
                    {
                        _evilContractFailures++;
                    }
                    else
                    {
                        _undergroundFailed.Add(password); // never the same wrong word twice: that is what gets a pilot murdered
                        // On to the Grimy Trader while still at StarDock: corp-e's 02 and 03 went trading instead (2026-12-28 12:15).
                        _evilContractBlockedUntil = DateTimeOffset.UtcNow;
                    }
                    string shut = $"The Underground's door stayed shut ({(password is null ? "the Grimy Trader's word" : password == _undergroundPassword ? "the corp's word" : "the default word")}): {string.Join(" | ", visit.Lines.TakeLast(12))}";
                    await SaveNewPlayerGoalAsync(currentAgentId, "EvilPlay", shut, cancellationToken).ConfigureAwait(false);
                    return RecordPlanetStep(currentAgentId, situation, "Kept out of the Underground", "PostContract", shut);
                }
                RememberEvilAct("contract", snapshot);
                string text = $"Went to the Underground to post a contract of {price:N0} credits (had {credits:N0}): {string.Join(" | ", visit.Lines.TakeLast(25))}";
                await JournalEvilAsync(currentAgentId, text, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Posted a contract in the Underground to turn evil", "PostContract", text);
            }
            if (!_evilColonistsAboard && _evilTurning && (makesSite || explodes))
            {
                AutonomousTestActionResult? bust = makesSite
                    ? await MakeBustSiteAsync(currentAgentId, sessionState, situation, planets, snapshot, sector, starDockSector, cancellationToken).ConfigureAwait(false)
                    : await ExplodeBustSiteAsync(currentAgentId, sessionState, situation, planets, snapshot, _bustSite!.Value, sector, starDockSector, cancellationToken).ConfigureAwait(false);
                if (bust is not null || sessionState.Travel is not null)
                {
                    return bust;
                }
                _bustBlockedUntil = _bustBlockedUntil > DateTimeOffset.UtcNow ? _bustBlockedUntil : DateTimeOffset.UtcNow.AddMinutes(5);
            }
            if (mustTurn && (killsHere || dumpingPays) && !_evilColonistsAboard && _evilTurning && snapshot.HoldsEmpty < Math.Max(EvilMinimumColonistHolds, load ?? 0) &&
                DateTimeOffset.UtcNow - _evilHoldsClearedAt > TimeSpan.FromMinutes(5))
            {
                _evilHoldsClearedAt = DateTimeOffset.UtcNow;
                IReadOnlyList<string> cleared = await planets.ClearCargoHoldsAsync(currentAgentId, jettisonRemainder: true, cancellationToken).ConfigureAwait(false);
                return RecordPlanetStep(currentAgentId, situation, "Emptied the holds for colonists", "ClearCargoHolds", string.Join(" | ", cleared.TakeLast(3)));
            }
            if (mustTurn && (killsHere || dumpingPays) && DateTimeOffset.UtcNow >= _evilTripBlockedUntil &&
                (_evilColonistsAboard || snapshot.HoldsEmpty is >= EvilMinimumColonistHolds))
            {
                if (!_evilColonistsAboard && sector == TerraSectorNumber)
                {
                    int groups = await planets.TakeColonistsAtTerraAsync(currentAgentId, killsHere ? int.MaxValue : load ?? int.MaxValue, cancellationToken).ConfigureAwait(false);
                    _evilColonistsAboard = groups > 0;
                    _evilColonistsTakenAt = DateTimeOffset.UtcNow;
                    if (groups <= 0)
                    {
                        _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                    }
                    return RecordPlanetStep(currentAgentId, situation, "Took colonists at Terra to dump in space", "TakeColonists",
                        $"Took {groups} groups of colonists at Terra; they go overboard outside FedSpace to lower the alignment ({alignment}).");
                }
                int? target = !_evilColonistsAboard ? TerraSectorNumber : killsHere ? _bustSite?.Sector : gameWorldProvider is null ? null : CorpPlaystyle.DumpSector(
                    await gameWorldProvider.GetPortsWithinHopsAsync(sector, 12, cancellationToken).ConfigureAwait(false), sector, starDockSector, _federationPorts);
                if (target is null && moveTargetProvider is not null)
                {
                    target = (await moveTargetProvider.GetFreshAdjacentSectorIdsAsync(sector, cancellationToken).ConfigureAwait(false))
                        .Where(next => next > 10 && !_federationPorts.Contains(next)).Cast<int?>().FirstOrDefault();
                }
                if (target is { } goTo && goTo != sector &&
                    await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, goTo,
                        _evilColonistsAboard ? "open space" : "Terra",
                        _evilColonistsAboard ? "Carry colonists out of FedSpace and dump them to turn evil." : "Fetch colonists to dump in space, to turn evil.",
                        cancellationToken).ConfigureAwait(false) is { } trip)
                {
                    return trip;
                }
                if (sessionState.Travel is not null)
                {
                    return null; // a trip sector by sector has begun; the travel routine flies it
                }
                _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
            }

            if (DateTimeOffset.UtcNow < _newPlayer.BlockedUntil || _evilColonistsAboard)
            {
                return null;
            }
            if (mustTurn && (_portAttacksProhibited || _federationPorts.Contains(sector) || !CorpPlaystyle.MayAttackPorts(snapshot.Ship?.Fighters, snapshot.Shields)))
            {
                return null;
            }
            if (circuit && await TryRunStealScriptAsync(currentAgentId, sessionState, situation, snapshot, sector, cancellationToken).ConfigureAwait(false) is { } byScript)
            {
                return byScript;
            }
            if (circuit && sessionState.Travel is not null)
            {
                return null; // on its way to the pair; the travel routine flies it
            }
            int attackedBefore = _newPlayer.LastAttackSector ?? 0;
            AutonomousTestActionResult? step = await TryRunNewPlayerSsmAsync(currentAgentId, sessionState, situation, planets, sector, starDockSector,
                currentSectorIsFederationSpace, snapshot, credits, cancellationToken).ConfigureAwait(false);
            if (mustTurn && (_newPlayer.LastAttackSector ?? 0) != attackedBefore && !_portAttacksProhibited)
            {
                RememberEvilAct("one-fighter port attack", snapshot);
            }
            if (step is null && circuit)
            {
                if (await NextStealPortAsync(sector, HasStealLoad(snapshot), cancellationToken).ConfigureAwait(false) is { } next &&
                    await TravelPreferTransWarpAsync(currentAgentId, sessionState, situation, sector, next, "steal port",
                        "Sell Equipment at the next port and steal it back.", cancellationToken).ConfigureAwait(false) is { } onward)
                {
                    return onward;
                }
                if (sessionState.Travel is not null)
                {
                    return null;
                }
                await EndStealCircuitAsync(currentAgentId, credits, alignment, snapshot.Experience ?? 0, stealsOn: false, cancellationToken).ConfigureAwait(false);
            }
            return step;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _newPlayer.BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            _evilTripBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            _bustBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(3);
            await JournalEvilAsync(currentAgentId, $"Evil step failed in sector {sector}: {exception.Message}", cancellationToken).ConfigureAwait(false);
            statusStore?.SetActivity(currentAgentId, $"Evil step failed: {exception.Message}", situation);
            return AutonomousTestActionResult.StatusRefreshPending;
        }
    }
}
