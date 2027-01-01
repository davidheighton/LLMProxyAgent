namespace LLMSurvivingProxyAgent.Core;

/// <summary>The three planet production groups colonists can be assigned to (the game's menu numbers).</summary>
public enum PlanetProduct
{
    FuelOre = 1,
    Organics = 2,
    Equipment = 3
}

public enum StarDockHardware
{
    GenesisTorpedo,
    AtomicDetonator
}

/// <summary>
/// One production row of the planet display. ColonistsPerUnit is the "Colonists 2 Build 1" column: thousands of
/// colonists needed per unit of daily product, so lower is better for that product.
/// </summary>
public sealed record PlanetProductionRow(
    PlanetProduct Product,
    long ColonistsThousands,
    int? ColonistsPerUnit,
    long PlanetAmount,
    long PlanetMaximum,
    // The display's "Daily Product": overpopulation eventually makes it fall as colonists rise.
    long DailyProduct = 0);

/// <summary>What the game shows on landing: "Planet #5 in sector 536: Name", "Class O-J, Oceanic", production.</summary>
public sealed record PlanetReport(
    int PlanetNumber,
    int Sector,
    string Name,
    char ClassLetter,
    string ClassName,
    IReadOnlyList<PlanetProductionRow> Production)
{
    /// <summary>The planet display's "TransWarp power = N hops" line: the hops its Fuel Ore can move it (null when not shown).</summary>
    public int? PowerHops { get; init; }

    /// <summary>The ship's empty holds, from the display's "You have N free cargo holds." (null when not shown): newer than any ship status.</summary>
    public int? FreeHolds { get; init; }

    /// <summary>The citadel is building its next level ("Planetary Defense Shielding under construction, 1 day(s) till complete."): nothing to start.</summary>
    public bool Building => UnderConstruction is not null;

    /// <summary>What is being built and for how long: "Quasar Cannon, 1 day(s) left"; null when nothing is.</summary>
    public string? UnderConstruction { get; init; }

    public static string? ReadConstruction(IEnumerable<string> landing) =>
        landing.Select(line => System.Text.RegularExpressions.Regex.Match(line, @"^\s*(?<what>[A-Za-z][A-Za-z ]*?) under construction, (?<days>\d+) day"))
            .Where(match => match.Success).Select(match => $"{match.Groups["what"].Value}, {match.Groups["days"].Value} day(s) left").LastOrDefault();

    public static int? ReadFreeHolds(IEnumerable<string> landing) =>
        landing.Select(line => System.Text.RegularExpressions.Regex.Match(line, @"^\s*You have (?<n>[\d,]+) free cargo holds?\b"))
            .Where(match => match.Success)
            .Select(match => (int?)int.Parse(match.Groups["n"].Value, System.Globalization.NumberStyles.AllowThousands,
                System.Globalization.CultureInfo.InvariantCulture)).LastOrDefault();

    /// <summary>
    /// What the next load may hold, once landed: the planet's own word on the empty holds, or what was known before. Corp-d's CEO took "too few empty
    /// holds" from a status read before its fuel was unloaded, and carried nobody with 175 holds free (2026-12-27 23:08).
    /// </summary>
    public int NextLoad(int believedEmpty, int left) => Math.Max(0, Math.Min(FreeHolds ?? believedEmpty, left));

    /// <summary>
    /// What to take of a product for a citadel that lacks <paramref name="left"/>: no more than stands here, and nothing once the planet is drained.
    /// Corp-c's CEO went back 27 times for the 1 to 17 units its source had made since, four minutes for 151 of 3,000 (2026-12-27 23:20).
    /// </summary>
    public int FerryLoad(PlanetProduct product, int left, int worthIt) =>
        Row(product) is not { } row ? left : row.PlanetAmount < Math.Min(worthIt, left) ? 0 : (int)Math.Min(row.PlanetAmount, left);

    /// <summary>The report after goods were brought (or, below zero, taken): between two landings it is the best there is.</summary>
    public PlanetReport After(PlanetProduct product, long change) =>
        this with { Production = Production.Select(row => row.Product == product ? row with { PlanetAmount = Math.Max(0, row.PlanetAmount + change) } : row).ToArray() };

    public PlanetProductionRow? Row(PlanetProduct product) =>
        Production.FirstOrDefault(row => row.Product == product);
}

/// <summary>
/// Planet building and colonizing steps. Each method starts and ends at a verified prompt (Command, or Planet
/// command while landed), answers only prompts it recognizes, and throws without sending anything at an unknown one.
/// </summary>
public enum TransWarpOutcome
{
    Arrived,
    NoLocatorBeam,
    NotEnoughFuel,
    Refused,
    /// <summary>The ship has no TransWarp drive: the game offered its autopilot instead.</summary>
    NoDrive
}

public enum StealOutcome
{
    Success,
    Busted,
    /// <summary>"There aren't that many holds" of the product on the port.</summary>
    NotEnoughProduct,
    Unknown
}

public sealed record StealResult(StealOutcome Outcome, int Holds, IReadOnlyList<string> Lines);

/// <summary>A look at a port's cash through its Rob question: what it showed, what was asked for (0: only looked), and how that went.</summary>
public sealed record RobResult(StealOutcome Outcome, long? Shown, long Asked, IReadOnlyList<string> Lines);

/// <summary>What a visit to the Underground came to: whether its door opened, and whether the password was changed to ours.</summary>
/// <param name="Word">The password in force after a visit that got in; for the corp only, never for a journal or a prompt.</param>
public sealed record ContractPosting(IReadOnlyList<string> Lines, bool Entered, bool PasswordChanged, string? Word = null);

/// <summary>Planet cargo aboard the ship from the latest quick-stats display; null when not seen recently.</summary>
public sealed record PlanetCargoCounts(
    int? GenesisTorpedoes,
    int? AtomicDetonators,
    int? Colonists,
    DateTimeOffset? ObservedAt = null);

/// <summary>The outcome of one port upgrade: units invested (0 when none), the game's offered maximum, and the text.</summary>
public sealed record PortUpgradeResult(int UnitsInvested, int? MaximumUnits, bool NoPort, IReadOnlyList<string> Lines);

/// <summary>
/// What a planetary trade agreement moved: units the planet sold to the port and bought from it, the port's buying
/// percentage per product as its agreement listed it (absent when not seen), and the server's lines.
/// </summary>
public sealed record PlanetPortTradeResult(
    IReadOnlyDictionary<PlanetProduct, int> Sold,
    IReadOnlyDictionary<PlanetProduct, int> Bought,
    IReadOnlyDictionary<PlanetProduct, int> BuyingPercent,
    IReadOnlyList<string> Lines);

public static class PlanetLanding
{
    private const string NoPlanets = "the sector has no planets";

    /// <summary>
    /// The failure of a landing in a sector without planets. Not worded as "not in the landing list": that would drop the farms of a new
    /// home from the corp's records before they are built.
    /// </summary>
    public static string NoPlanetsFailure(string planetName) => $"Landing on {planetName} was not possible: {NoPlanets}.";

    public static bool IsNoPlanetsFailure(string failure) => failure.Contains(NoPlanets, StringComparison.Ordinal);

    /// <summary>The game's answer to "L" in a sector without planets, given at the Command prompt.</summary>
    public static bool SaysNoPlanets(string line) =>
        line.TrimStart().StartsWith("There isn't a planet in this sector", StringComparison.OrdinalIgnoreCase);
}

public interface IAutonomousPlanetOperations
{
    /// <summary>
    /// Read-only: at StarDock's Command prompt, opens one StarDock area (for example P, the Federal Space Police HQ),
    /// captures its text, and leaves with Q without choosing anything. Returns the captured lines.
    /// </summary>
    Task<IReadOnlyList<string>> ProbeStarDockAreaAsync(
        string agentId,
        char areaKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only: at StarDock's Command prompt, opens the Shipyards and each given option in turn (for example S "Sell
    /// extra Ships", R "Change Ship Registration"), answering every question N or Q so nothing is sold or renamed.
    /// Returns the captured lines.
    /// </summary>
    Task<IReadOnlyList<string>> ProbeShipyardOptionsAsync(
        string agentId,
        string optionKeys,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>Planets ("(M) Name") listed in the most recent display of the current sector.</summary>
    IReadOnlyList<string> GetPlanetsInCurrentSector(string agentId, int sector);

    /// <summary>
    /// The planets with a citadel, highest level first, from the most recent landing list ("Land on which planet") shown in
    /// <paramref name="sector"/>; empty when no such list was seen. Not every operations host can: the default knows none.
    /// </summary>
    IReadOnlyList<(string Name, int Level)> GetCitadelPlanetsFromLandingList(string agentId, int sector) => [];

    /// <summary>
    /// At StarDock's Command prompt: applies for a Federal Commission at the FedPolice desk (accepting only a Y/N
    /// confirmation) and returns the server's reply lines.
    /// </summary>
    Task<IReadOnlyList<string>> ApplyForFederalCommissionAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: buys the named ship type at the Shipyards WITHOUT trading in the current ship
    /// (it stays parked in the sector). Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> BuyShipWithoutTradeInAsync(
        string agentId,
        string shipType,
        string shipName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt: takes a ship in this sector under tow - an unmanned owned ship, or (manned) a corp mate's
    /// ship with its pilot aboard, for the escort service. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> TowOwnedShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default,
        bool manned = false);

    /// <summary>
    /// At a Command prompt: asks for a course to a distant sector and takes the autopilot's express over it only when <paramref name="mayCross"/>
    /// accepts the whole route the game shows; declines it otherwise. Ends at the Command prompt, or at a fighter prompt met on the way.
    /// </summary>
    Task<ExpressWarpResult> ExpressWarpAsync(
        string agentId,
        int targetSector,
        Func<IReadOnlyList<int>, bool> mayCross,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Express moves are not supported by this session.");

    /// <summary>
    /// At a Command prompt: TransWarps to the target (the destination needs our fighter as a locator beam, except
    /// StarDock and FedSpace for a high-alignment trader). Declines a jump without a beam. Returns the outcome.
    /// </summary>
    Task<TransWarpOutcome> TransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt in a port sector: docks and waits at the trade prompt (safe from the sector's aliens) until a
    /// server line contains one of <paramref name="releaseOn"/>, <paramref name="release"/> says so or <paramref name="hold"/>
    /// passes, then trades nothing and leaves. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ShelterInPortAsync(
        string agentId,
        TimeSpan hold,
        IReadOnlyList<string> releaseOn,
        CancellationToken cancellationToken = default,
        Func<bool>? release = null);

    /// <summary>At a Command prompt: sets this sector's deployed defensive corporate fighters to the given count.</summary>
    Task<IReadOnlyList<string>> DeployFightersAsync(
        string agentId,
        int count,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt in a sector whose port sells Fuel Ore: buys up to the quantity at the asking price and
    /// declines every other product. Returns units bought.
    /// </summary>
    Task<int> BuyFuelOreAsync(
        string agentId,
        int quantity,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: sells one corp escape pod parked in this sector at the shipyard (S, "Sell an old Ship").
    /// Only a row naming an Escape Pod in this sector is chosen; anything else backs out. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> SellEscapePodAsync(string agentId, int dockSector, CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: sells one owned ship orbiting StarDock, named by "#number" (the fleet listing's ship
    /// number) or by name or type. Anything not listed in the dock sector backs out. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> SellOwnedShipAsync(string agentId, int dockSector, string shipNameOrType,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// At StarDock's Command prompt: re-registers the ship the pilot is in under a new name at the shipyard's registrar
    /// (R, 10,000 credits). Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> RenameShipAsync(string agentId, string newName,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// From Planet command on a planet with a citadel Transporter: beams the pilot's ship to <paramref name="targetSector"/>
    /// (a sector holding corp fighters), first buying range upgrades (50,000 each, one hop per upgrade) until the range
    /// reaches <paramref name="neededRange"/> or <paramref name="maxUpgradeSpend"/> is used up. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> BeamShipFromCitadelAsync(string agentId, int targetSector, int neededRange, long maxUpgradeSpend,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// At a Command prompt: transports the pilot into another owned ship (X), in this sector unless maxHops allows a ship
    /// further away within the transporter's range. Returns the lines.
    /// </summary>
    Task<IReadOnlyList<string>> TransportToShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default,
        int maxHops = 0);

    /// <summary>
    /// At StarDock's Command prompt: buys one single-unit Hardware Emporium item (R Holographic long-range scanner,
    /// D the Density long-range scanner, F Planet Scanner, Y Psychic Probe, W Type 2 TransWarp drive), accepting the
    /// offer. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> BuyEmporiumEquipmentAsync(
        string agentId,
        char itemKey,
        CancellationToken cancellationToken = default,
        int quantity = 1);

    /// <summary>
    /// At a Command prompt: E (Sub-space EtherProbe) launches a probe to targetSector and records every line the game prints
    /// until the Command prompt returns (2026-12-06: capture only, the prompts and the per-sector report are unconfirmed).
    /// Returns the lines; an unrecognized prompt throws with its text.
    /// </summary>
    Task<IReadOnlyList<string>> LaunchEtherProbeAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// At a Command prompt: F (Drop/Take Fighters) pools the ship's and the sector's fighters ("You have N fighters
    /// available. Your ship can support up to M"). Leaves max(keepInSector, available - M) defending the sector, or
    /// all of them when depositAll; the rest board the ship. Returns the fighters left in the sector.
    /// </summary>
    Task<int> SetSectorFightersAsync(
        string agentId,
        int keepInSector,
        bool depositAll,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt while towing: releases the tractor beam (W). Returns the server's lines.</summary>
    Task<IReadOnlyList<string>> ReleaseTowAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>Reads a menu's "?" help, read-only, and backs out to the parent prompt (the Command or planet prompt).</summary>
    Task<IReadOnlyList<string>> ReadMenuHelpAsync(string agentId, string openKey, bool fromPlanet, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The Corporate menu's "L" list of corporate planets (T, L, Q), paged through; the lines name each planet's sector.</summary>
    Task<IReadOnlyList<string>> ReadCorporatePlanetsAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The game's instructions ("Z", "Y"), paged through to the end.</summary>
    Task<IReadOnlyList<string>> ReadGameInstructionsAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Makes the ship flown now a corporate ship (Computer, O Change Ship Settings, a blank password, C), so the corp's
    /// fleet housekeeping can tow and sell it. Returns the dialog's lines.
    /// </summary>
    /// <summary>
    /// At a Command prompt: the computer's "Scan Current Ship" (C, then ";", then Q) - the spec sheet of the ship flown,
    /// with the same labels as the ship catalog (user, 2026-12-05). Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ReadCurrentShipSpecsAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    Task<IReadOnlyList<string>> MakeShipCorporateAsync(string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// At a Command prompt: frees the holds for colonists. Sells everything this sector's port buys (buying nothing),
    /// then jettisons whatever cargo is left when jettisonRemainder. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ClearCargoHoldsAsync(
        string agentId,
        bool jettisonRemainder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: trades the current ship in for a new one of the given class (the pilot moves
    /// straight into it). Returns the server's lines; "Want to buy it" among them means the sale was offered.
    /// </summary>
    Task<IReadOnlyList<string>> BuyShipWithTradeInAsync(
        string agentId,
        string shipType,
        string shipName,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt with a port: buys up to the quantity of one product (nothing else). Returns holds bought.</summary>
    Task<int> BuyPortProductAsync(
        string agentId,
        PlanetProduct product,
        int quantity,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt with a port: asks to rob it, reads the cash it shows, and takes what <paramref name="amount"/> says; 0 leaves without
    /// robbing, which costs nothing.
    /// </summary>
    Task<RobResult> RobPortAsync(string agentId, Func<long, long> amount, CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt with a port: steals the given holds of a product through the port's hidden Rob/Steal
    /// option. Busts cost holds and a fine; the result says which happened.
    /// </summary>
    Task<StealResult> StealProductAsync(
        string agentId,
        PlanetProduct product,
        int holds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At any Command prompt: reads the ship computer's catalog (C C for ships, C J for planet types): the list,
    /// then every entry's spec sheet. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ReadComputerCatalogAsync(
        string agentId,
        bool planetTypes,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt: creates a corporation (Corporate menu M). Returns the server's lines.</summary>
    Task<IReadOnlyList<string>> CreateCorporationAsync(
        string agentId,
        string corporationName,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt in the same sector as a corp mate: gives them credits (Corporate menu C, the mate chosen by
    /// name, (T)ransfer to). Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> GiveCreditsToCorpMateAsync(
        string agentId,
        string mateName,
        long amount,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt: leaves the current corporation (Corporate menu X, Y). Returns the lines.</summary>
    Task<IReadOnlyList<string>> LeaveCorporationAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt: joins corporation number with its password (Corporate menu J). Returns the lines.</summary>
    Task<IReadOnlyList<string>> JoinCorporationAsync(
        string agentId,
        int corporationNumber,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>At a Command prompt: sets the ship's sub-space radio channel (Computer, N, 4).</summary>
    Task<IReadOnlyList<string>> SetSubspaceChannelAsync(
        string agentId,
        int channel,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt: turns the game's "silence ALL messages" setting on or off. Returns the state the game last
    /// showed, or null when unknown. Not every operations host can: the default does nothing.
    /// </summary>
    Task<bool?> SetMessageSilenceAsync(
        string agentId,
        bool silenced,
        CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);

    /// <summary>At a Command prompt: sends one line on the public Federation comm-link (`). Not every host can.</summary>
    Task SendFederationMessageAsync(
        string agentId,
        string message,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This host cannot send on the Federation comm-link.");

    /// <summary>At a Command prompt: sends one line on the current sub-space radio channel (').</summary>
    Task SendSubspaceMessageAsync(
        string agentId,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: buys fighters then shield points from the shipyard hardware menu, spending at most
    /// the budget (about 60% on fighters), each capped by the ship's maximum. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> BuyStarDockDefensesAsync(
        string agentId,
        long budget,
        CancellationToken cancellationToken = default,
        bool includeHolds = true,
        bool classZeroPort = false,
        bool holdsFirst = false);

    /// <summary>At StarDock's Command prompt: buys up to the given shield points from the port's hardware menu.</summary>
    Task<IReadOnlyList<string>> BuyShieldPointsAsync(
        string agentId,
        int points,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt with a trading port: attacks the port (its menu's A) with the given fighters, a small
    /// alignment penalty used to turn evil. Never targets a player. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> AttackPortAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default);

    /// <summary>Latest Genesis torpedo, Atomic Detonator, and colonist counts from the ship's quick stats.</summary>
    PlanetCargoCounts GetPlanetCargo(string agentId);

    /// <summary>
    /// At StarDock's Command prompt: enters the Galactic Bank (P, S, G), sends one command key ("?" for help, or the
    /// bank's deposit/withdraw key), answers an amount question with the amount when given, then leaves. Returns the text.
    /// </summary>
    Task<IReadOnlyList<string>> UseGalacticBankAsync(
        string agentId,
        string command,
        long? amount,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The Galactic Bank is not supported by this game session.");

    /// <summary>
    /// At the Command prompt in a sector with a port: invests in the port's capacity for one product (O, then 1 Fuel
    /// Ore, 2 Organics or 3 Equipment, then units, each +10 capacity). The units are capped by the game's offered
    /// maximum. Without a port the construction offer is declined and nothing is spent.
    /// </summary>
    /// <summary>
    /// At the Command prompt in the planet's sector, beside a port that sells Fuel Ore: runs the Gather script (land, buy a
    /// load at the port, leave it on the planet, repeat) until the quantity is moved or the port runs short. Returns false
    /// when the session cannot run it (the caller falls back to hauling load by load).
    /// </summary>
    Task<bool> GatherPortFuelOreToPlanetAsync(
        string agentId,
        int sector,
        int planetNumber,
        int quantity,
        int holds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<PortUpgradeResult> UpgradePortAsync(
        string agentId,
        int product,
        int units,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Port upgrades are not supported by this game session.");

    /// <summary>
    /// At a Command prompt in a sector with a corp planet's partner port: the planetary trade agreement (P, N, the planet's
    /// registry number). The planet sells each product in <paramref name="sell"/> (its stock, or 0 to keep it) and buys each
    /// product in <paramref name="buy"/> (0 to skip) from the port, within the port's offer. Returns what moved.
    /// </summary>
    Task<PlanetPortTradeResult> NegotiatePlanetTradeAsync(
        string agentId,
        int planetNumber,
        IReadOnlyDictionary<PlanetProduct, int> sell,
        IReadOnlyDictionary<PlanetProduct, int> buy,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Planetary trade agreements are not supported by this game session.");

    /// <summary>
    /// From Planet command on a citadel planet: C, then P (Planetary TransWarp) to <paramref name="targetSector"/>. The
    /// target needs one of our fighters as the locating beam; the planet burns Fuel Ore for the jump. Ends at the
    /// planet's command (the citadel is left with Q).
    /// </summary>
    Task<TransWarpOutcome> PlanetaryTransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Planetary TransWarp is not supported by this game session.");
    /// <summary>At StarDock's Command prompt: buys up to the quantity (capped by the game's Max). Returns the count bought.</summary>
    Task<int> BuyStarDockHardwareAsync(
        string agentId,
        StarDockHardware item,
        int quantity,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt outside FedSpace: launches a Genesis torpedo and names/claims the new planet. Returns the
    /// planet class the server announced with the naming question, when seen.
    /// </summary>
    Task<char?> LaunchGenesisTorpedoAsync(
        string agentId,
        string planetName,
        bool corporate,
        CancellationToken cancellationToken = default);

    /// <summary>Lands on the named planet in the current sector and returns its display; ends at Planet command.</summary>
    Task<PlanetReport> LandOnPlanetAsync(
        string agentId,
        string planetName,
        CancellationToken cancellationToken = default);

    /// <summary>Recovery requires a specific planet number, even when multiple planets share a name.</summary>
    Task<PlanetReport> LandOnListedPlanetAsync(string agentId, string planetName, int planetNumber,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Numbered planet recovery is not supported by this session.");

    /// <summary>From Planet command: lifts off back to the Command prompt.</summary>
    Task LeavePlanetAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// From Planet command: presses C to construct a citadel (accepting the build) or, when one exists, enters it and
    /// requests the next upgrade (U, accepting it), then returns to Planet command. Returns the captured lines.
    /// </summary>
    Task<IReadOnlyList<string>> BuildOrUpgradeCitadelAsync(string agentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel work is not supported by this session.");

    /// <summary>
    /// From Planet command on a planet with a Combat Control System (citadel level 2+): enters the citadel and sets the
    /// Military Reaction Level (M) to <paramref name="offensivePercent"/>, the share of planet fighters that attack a
    /// lander (the rest defend), then returns to Planet command. Returns the captured lines.
    /// </summary>
    /// <summary>
    /// Landed on a planet with a citadel: opens Transporter Control (B). Without a Transporter it accepts only the
    /// "place a subspace order for one? (Y/N)" offer (100,000 credits); any other prompt is left with Q. Returns the lines.
    /// </summary>
    Task<IReadOnlyList<string>> OrderCitadelTransporterAsync(string agentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel transporters are not supported by this session.");

    Task<IReadOnlyList<string>> SetMilitaryReactionAsync(string agentId, int offensivePercent, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel settings are not supported by this session.");

    /// <summary>
    /// From Planet command: enters the citadel, opens one menu item (G shield generator, N interdictor, S scan, P planetary
    /// TransWarp, ...), answers every question with its default (Enter) so nothing is changed, backs out, and returns the
    /// lines. A read-only capture of screens the bot has no routine for yet.
    /// </summary>
    Task<IReadOnlyList<string>> MovePlanetShieldsAsync(string agentId, bool toPlanet, int planetaryShields, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The planet shield generator is not supported by this session.");

    /// <summary>
    /// From Planet command (citadel level 5+): the Shield Generator Control (G). <paramref name="toPlanet"/> false takes
    /// <paramref name="planetaryShields"/> from the planet to the ship (the Rin reloaders send "g f&lt;N&gt; *", 10 ship shields per
    /// planetary shield); true stores the ship's shields on the planet. Returns the captured lines.
    /// </summary>
    Task<IReadOnlyList<string>> ReadCitadelMenuAsync(string agentId, char menuKey, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel menu capture is not supported by this session.");

    /// <summary>
    /// From Planet command: P (Change Population Levels) moves <paramref name="thousands"/> thousand colonists from one
    /// production group to another on this planet. Returns the captured lines; ends at Planet command.
    /// </summary>
    Task<IReadOnlyList<string>> ChangePopulationAsync(
        string agentId,
        PlanetProduct from,
        PlanetProduct to,
        int thousands,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Population changes are not supported by this session.");

    /// <summary>
    /// From Planet command: takes product from the planet into the holds, or leaves product from the holds on the
    /// planet (T, L/T, product, amount), capped at what the game offers. Returns the units moved; ends at Planet command.
    /// </summary>
    Task<int> MovePlanetProductAsync(
        string agentId,
        PlanetProduct product,
        bool take,
        int units,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Planet product transfers are not supported by this session.");

    /// <summary>
    /// From Planet command: takes fighters the planet has built (M, T, amount), keeping <paramref name="keepOnPlanet"/>
    /// there for its defence. Returns the fighters taken; ends at Planet command.
    /// </summary>
    Task<int> TakePlanetFightersAsync(
        string agentId,
        int keepOnPlanet,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Planet fighter transfers are not supported by this session.");

    /// <summary>
    /// From Planet command: leaves ship fighters on the planet until it holds <paramref name="targetOnPlanet"/>, using
    /// at most <paramref name="maximumFromShip"/>. Returns the fighters left once the planet holds the target, or -1
    /// when it does not (unknown count, or not enough to spare); ends at Planet command.
    /// </summary>
    Task<int> LeavePlanetFightersAsync(
        string agentId,
        int targetOnPlanet,
        int maximumFromShip,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Planet fighter transfers are not supported by this session.");

    /// <summary>From Planet command on a citadel planet: withdraws credits from the treasury; ends at Planet command.</summary>
    Task<IReadOnlyList<string>> WithdrawCitadelTreasuryAsync(
        string agentId,
        long amount,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel treasury transfers are not supported by this session.");

    /// <summary>
    /// As above, but never leaves less than <paramref name="keepInTreasury"/>: the amount is capped against the balance the
    /// citadel shows just before it asks ("the Treasury has N"). Sessions that cannot read it withdraw the amount as asked.
    /// </summary>
    Task<IReadOnlyList<string>> WithdrawCitadelTreasuryAsync(
        string agentId,
        long amount,
        long keepInTreasury,
        CancellationToken cancellationToken = default) =>
        WithdrawCitadelTreasuryAsync(agentId, CitadelTreasury.CappedWithdrawal(amount, null, keepInTreasury), cancellationToken);

    /// <summary>From Planet command on a citadel planet: deposits credits in the treasury; ends at Planet command.</summary>
    Task<IReadOnlyList<string>> DepositCitadelTreasuryAsync(
        string agentId,
        long amount,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Citadel treasury transfers are not supported by this session.");

    /// <summary>
    /// At StarDock's Command prompt: enters the Underground with <paramref name="password"/>, or with the one the Grimy Trader sells (for at most
    /// <paramref name="passwordCredits"/>) when null, sets <paramref name="newPassword"/> if given and offered, and posts a contract there. Ends at Command.
    /// </summary>
    Task<ContractPosting> PostContractAsync(string agentId, string trader, long credits, long passwordCredits, string? password, string? newPassword,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Contracts are not supported by this session.");

    /// <summary>
    /// From Planet command: Z, (A)ttack Colonists with at most <paramref name="fighters"/> fighters. Returns the captured lines; ends at Planet command.
    /// </summary>
    Task<IReadOnlyList<string>> AttackColonistsAsync(string agentId, int fighters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Attacking colonists is not supported by this session.");

    /// <summary>From Planet command: destroys the planet with an Atomic Detonator; ends at Command.</summary>
    Task DestroyLandedPlanetAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>At sector 1's Command prompt: lands on Terra and takes a full load of colonists. Returns groups taken.</summary>
    Task<int> TakeColonistsAtTerraAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes at most <paramref name="maximumGroups"/> groups, leaving the rest of the holds for Fuel Ore (observed 2026-12-07
    /// 10:02: 03 filled all 200 holds with colonists, kept 43 Fuel Ore and its TransWarp to the farm was refused for fuel, a 25-sector walk).
    /// </summary>
    Task<int> TakeColonistsAtTerraAsync(string agentId, int maximumGroups, CancellationToken cancellationToken = default) =>
        TakeColonistsAtTerraAsync(agentId, cancellationToken);

    /// <summary>From Planet command: leaves every colonist aboard in the given production group.</summary>
    Task LeaveColonistsAsync(
        string agentId,
        PlanetProduct product,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// From Planet command: S, (T)ake colonists from the given production group, up to <paramref name="groups"/> (one group
    /// per hold, a thousand colonists). Returns the captured lines; ends at Planet command.
    /// </summary>
    Task<IReadOnlyList<string>> TakeColonistsFromPlanetAsync(
        string agentId,
        PlanetProduct product,
        int groups,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Taking colonists from a planet is not supported by this session.");
}
