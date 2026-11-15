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
    long PlanetMaximum);

/// <summary>What the game shows on landing: "Planet #5 in sector 536: Name", "Class O-J, Oceanic", production.</summary>
public sealed record PlanetReport(
    int PlanetNumber,
    int Sector,
    string Name,
    char ClassLetter,
    string ClassName,
    IReadOnlyList<PlanetProductionRow> Production)
{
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
    Refused
}

/// <summary>Planet cargo aboard the ship from the latest quick-stats display; null when not seen recently.</summary>
public sealed record PlanetCargoCounts(
    int? GenesisTorpedoes,
    int? AtomicDetonators,
    int? Colonists,
    DateTimeOffset? ObservedAt = null);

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

    /// <summary>Planets ("(M) Name") listed in the most recent display of the current sector.</summary>
    IReadOnlyList<string> GetPlanetsInCurrentSector(string agentId, int sector);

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

    /// <summary>At a Command prompt: takes an unmanned owned ship in this sector under tow. Returns the server's lines.</summary>
    Task<IReadOnlyList<string>> TowOwnedShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At a Command prompt: TransWarps to the target (the destination needs our fighter as a locator beam, except
    /// StarDock and FedSpace for a high-alignment trader). Declines a jump without a beam. Returns the outcome.
    /// </summary>
    Task<TransWarpOutcome> TransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default);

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

    /// <summary>At a Command prompt: transports the pilot into another owned ship in this sector (X). Returns the lines.</summary>
    Task<IReadOnlyList<string>> TransportToShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// At StarDock's Command prompt: buys one single-unit Hardware Emporium item (R Holographic long-range scanner,
    /// F Planet Scanner, Y Psychic Probe, W Type 2 TransWarp drive), accepting the offer. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> BuyEmporiumEquipmentAsync(
        string agentId,
        char itemKey,
        CancellationToken cancellationToken = default);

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

    /// <summary>
    /// At a Command prompt: frees the holds for colonists. Sells everything this sector's port buys (buying nothing),
    /// then jettisons whatever cargo is left when jettisonRemainder. Returns the server's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ClearCargoHoldsAsync(
        string agentId,
        bool jettisonRemainder,
        CancellationToken cancellationToken = default);

    /// <summary>Latest Genesis torpedo, Atomic Detonator, and colonist counts from the ship's quick stats.</summary>
    PlanetCargoCounts GetPlanetCargo(string agentId);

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

    /// <summary>From Planet command: lifts off back to the Command prompt.</summary>
    Task LeavePlanetAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>From Planet command: destroys the planet with an Atomic Detonator; ends at Command.</summary>
    Task DestroyLandedPlanetAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>At sector 1's Command prompt: lands on Terra and takes a full load of colonists. Returns groups taken.</summary>
    Task<int> TakeColonistsAtTerraAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>From Planet command: leaves every colonist aboard in the given production group.</summary>
    Task LeaveColonistsAsync(
        string agentId,
        PlanetProduct product,
        CancellationToken cancellationToken = default);
}
