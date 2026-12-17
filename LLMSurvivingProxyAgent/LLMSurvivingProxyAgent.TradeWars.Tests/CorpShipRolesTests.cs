using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpShipRolesTests
{
    private static readonly ShipSpec Holoship = new("Colonial HoloShip", 200_000, 240, 4_000, 400, 2, true, 1.0, 0, 1.0, ShipSpec.CatalogSource);
    private static readonly ShipSpec Galaxy = new("Galaxy StarShip", 9_000_000, 160, 100_000, 2_500, 2, true, 2.0, 0, 1.0, ShipSpec.CatalogSource);
    private static readonly ShipSpec Hideki = new("Hideki", 0, 20, 1_000, 100, 4, false, 0.8, 0, 1.0, ShipSpec.CapturedSource);
    private static readonly ShipSpec Enterprise = new("Enterprise StarShip", 0, 160, 55_000, 2_500, 3, true, 1.0, 0, 1.0, ShipSpec.CatalogSource);

    private static readonly ShipSpec[] Specs = [Holoship, Galaxy, Hideki, Enterprise];

    [Fact]
    public void TheBestOwnedTradeShipIsNeverSold()
    {
        FleetShip[] fleet =
        [
            new(1, 10, "MC Spare 1", 0, 0, 0, "Colonial HoloShip"),
            new(2, 10, "Hideki 2", 0, 0, 0, "Hideki"),
        ];

        IReadOnlySet<int> protectedNumbers = CorpShipRoles.ProtectedNumbers(fleet, Specs);

        Assert.Contains(1, protectedNumbers);
        Assert.DoesNotContain(2, protectedNumbers);
    }

    [Fact]
    public void APowerfulReplacementWarshipIsKeptFromTheSaleList()
    {
        FleetShip[] fleet =
        [
            new(1, 10, "MC Galaxy 1", 100_000, 2_500, 0, "Galaxy StarShip"),
            new(2, 10, "Hideki 2", 0, 0, 0, "Hideki"),
            new(3, 10, "Hideki 3", 0, 0, 0, "Hideki"),
        ];

        IReadOnlyList<FleetShip> sold = CorpFleetCleanup.ToSell(fleet, 10, null, Specs);

        Assert.DoesNotContain(sold, ship => ship.Number == 1);
        Assert.Contains(sold, ship => ship.Number == 2 || ship.Number == 3);
    }

    [Fact]
    public void WithoutSpecsTheSaleListIsUnchanged()
    {
        FleetShip[] fleet =
        [
            new(1, 10, "MC Galaxy 1", 100_000, 2_500, 0, "Galaxy StarShip"),
            new(2, 10, "Hideki 2", 0, 0, 0, "Hideki"),
        ];

        IReadOnlyList<FleetShip> sold = CorpFleetCleanup.ToSell(fleet, 10);

        Assert.Contains(sold, ship => ship.Number == 2);
    }

    [Fact]
    public void PodsAreNeverProtected()
    {
        FleetShip[] fleet =
        [
            new(1, 10, "Pod 1", 0, 0, 0, "Escape Pod"),
            new(2, 10, "MC Galaxy 1", 100_000, 2_500, 0, "Galaxy StarShip"),
        ];

        IReadOnlySet<int> protectedNumbers = CorpShipRoles.ProtectedNumbers(fleet, Specs);

        Assert.DoesNotContain(1, protectedNumbers);
    }
}
