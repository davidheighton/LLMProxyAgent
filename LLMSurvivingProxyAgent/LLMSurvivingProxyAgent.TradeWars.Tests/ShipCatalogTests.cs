using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ShipCatalogTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 3, 29, 0, TimeSpan.Zero);

    private static string TempPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "shipcatalog-" + Guid.NewGuid().ToString("N"));
        return Path.Combine(dir, "ship-specs.jsonl");
    }

    private static void Cleanup(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StarDockCapturedAndAlienEntriesShareOneFileAndReadBack()
    {
        string path = TempPath(out string dir);
        try
        {
            var cargo = new ShipSpec("Cargo Vessel", 0, 200, 8_000, 500, 3, true, 0.8, 0, 1.0, ShipSpec.CapturedSource);
            var holoShip = new ShipSpec("Colonial HoloShip", 200_000, 100, 4_000, 400, 2, false, 1.0, 0, 1.0, ShipSpec.CatalogSource);
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.StarDock, "Colonial HoloShip", null, holoShip, null, null));
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Captured, "Cargo Vessel", "MC Cargo 01", cargo,
                ["Cargo Vessel", "Maximum Holds: 200"], null));
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Alien, "Vulcan StarShip", "Sovrick", null, null, 78_912));

            IReadOnlyList<CatalogEntry> entries = ShipCatalog.Load(path);
            Assert.Equal(3, entries.Count);
            Assert.Equal(78_912, entries[2].FightersSeen);
            Assert.Equal("MC Cargo 01", entries[1].ShipName);
            Assert.Equal(["Cargo Vessel", "Maximum Holds: 200"], entries[1].Sheet);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void LatestSpecsKeepTheNewestSheetPerHullAndLeaveAliensOut()
    {
        string path = TempPath(out string dir);
        try
        {
            var older = new ShipSpec("Cargo Vessel", 0, 40, 0, 100, 3, false, 0.8, 0, 1.0, ShipSpec.CapturedSource);
            var newer = new ShipSpec("Cargo Vessel", 0, 200, 8_000, 500, 3, true, 0.8, 0, 1.0, ShipSpec.CapturedSource);
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Captured, "Cargo Vessel", "X", older, [], null));
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Captured, "Cargo Vessel", "Y", newer, [], null));
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Alien, "Vulcan StarShip", "Z", null, null, 78_912));

            ShipSpec only = Assert.Single(ShipCatalog.LatestSpecs(path));
            Assert.Equal(200, only.MaxHolds);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ADamagedLineIsSkippedAndTheRestStillLoad()
    {
        string path = TempPath(out string dir);
        try
        {
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Alien, "Vulcan StarShip", null, null, null, 5));
            File.AppendAllText(path, "{\"At\":\"2026-12" + Environment.NewLine);
            ShipCatalog.Append(path, new CatalogEntry(At, "a", ShipCatalog.Alien, "Breen Warship", null, null, null, 9));

            Assert.Equal(2, ShipCatalog.Load(path).Count);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void OwnStatusIsNotTrustedUntilReadAfterTheTransportBack()
    {
        var returned = new DateTimeOffset(2026, 12, 5, 4, 0, 0, TimeSpan.Zero);
        Assert.False(ShipCatalog.OwnStatusTrusted(returned.AddSeconds(-30), returned, returned.AddSeconds(5)));
        Assert.True(ShipCatalog.OwnStatusTrusted(returned.AddSeconds(3), returned, returned.AddSeconds(5)));
        Assert.True(ShipCatalog.OwnStatusTrusted(returned.AddSeconds(-30), null, returned));
        Assert.True(ShipCatalog.OwnStatusTrusted(returned.AddSeconds(-30), returned, returned.AddMinutes(2)));
    }

    [Fact]
    public void AHullIsSoldOnlyAfterItsComputerScan()
    {
        Assert.True(CorpFleetCleanup.IsSaleCandidate("Hideki"));
        Assert.True(CorpFleetCleanup.IsSaleCandidate("Enterprise StarShip"));
        Assert.False(CorpFleetCleanup.IsSaleCandidate("Galaxy StarShip"));

        ShipSpec[] specs = [new("Hideki", 1_000_000, 20, 0, 1_000, 3, false, 1.0, 0, 1.0, ShipSpec.CatalogSource)];
        var hideki = ("Hideki 2", 20784, 0, "Hideki", 5_000);
        // Not yet scanned: the corp reads its computer scan before any sale.
        Assert.True(AutonomousTestWorker.NeedsInventory(hideki, 20784, specs, new HashSet<string>()));
        // Scanned: nothing more to read.
        Assert.False(AutonomousTestWorker.NeedsInventory(hideki, 20784, specs, new HashSet<string>(["Hideki"])));
    }
}
