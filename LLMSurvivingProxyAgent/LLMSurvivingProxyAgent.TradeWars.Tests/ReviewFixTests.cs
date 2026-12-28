using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;
using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class ReviewFixTests
{
    [Fact]
    public async Task MembersUpdatingShieldDepotsAtOnceKeepEachOthersPlanets()
    {
        string directory = Directory.CreateTempSubdirectory("twbot-depots-").FullName;
        try
        {
            string path = Path.Combine(directory, "depots.txt");
            DateTimeOffset until = DateTimeOffset.UtcNow.AddHours(6);
            ShieldDepotFile.Update(path, "No Citadel", depot => depot with { NoCitadelUntil = until });

            await Task.WhenAll(Enumerable.Range(0, 4).Select(member => Task.Run(() =>
            {
                for (int round = 0; round < 10; round++)
                {
                    ShieldDepotFile.Update(path, $"Farm {member}", depot => depot with { Stock = depot.Stock + 1 });
                }
            })));

            Dictionary<string, ShieldDepotState> depots = ShieldDepotFile.Read(path);
            Assert.Equal(5, depots.Count);
            Assert.All(Enumerable.Range(0, 4), member => Assert.Equal(10, depots[$"Farm {member}"].Stock));
            Assert.Equal(until, depots["No Citadel"].NoCitadelUntil);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AnUnreadableShieldDepotFileIsNotTakenForAnEmptyOne()
    {
        string directory = Directory.CreateTempSubdirectory("twbot-depots-").FullName;
        try
        {
            string path = Path.Combine(directory, "depots.txt");
            ShieldDepotFile.Update(path, "Farm 1", depot => depot with { Stock = 700 });
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => ShieldDepotFile.Update(path, "Farm 2", depot => depot with { Stock = 1 }));
            }
            Assert.Equal(700, ShieldDepotFile.Read(path)["Farm 1"].Stock);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Farm 9 is not in the landing list. Planets listed: 12 lines since the landing began: < 35 > Farm 1", "Farm 9")]
    [InlineData("Landing on Meridian 03-1424-13 stopped at an unrecognized prompt: 'Land on which planet <Q to abort> ?'", "Meridian 03-1424-13")]
    [InlineData("Landed on Farm 1, but its planet display could not be read.", null)]
    [InlineData("Landing on Farm 1 stopped at an unrecognized prompt: '[Pause]'", null)]
    public void BothLandingMissMessagesNameThePlanet(string message, string? planet) =>
        Assert.Equal(planet, AutonomousTestWorker.PlanetMissingFromLandingList(message));

    /// <summary>Corp-a 03's farm records, 2026-12-26: the lost planet held a role and an inspection, and both survived every restart.</summary>
    [Fact]
    public void AForgottenPlanetLosesItsInspectionAndItsSavedRole()
    {
        var farm = new AutonomousTestWorker.PlanetFarmState { PendingInspection = "Meridian 03-1424-13" };
        farm.Roles[PlanetProduct.FuelOre] = "Meridian 03-1424-13";
        farm.RoleLastOutput[PlanetProduct.FuelOre] = (51, 51);
        farm.Roles[PlanetProduct.Equipment] = "Farm 1";

        farm.Forget("Meridian 03-1424-13");

        Assert.Null(farm.PendingInspection);
        Assert.Equal((string.Empty, string.Empty), farm.Saved(PlanetProduct.FuelOre));
        Assert.Equal(("Farm 1", string.Empty), farm.Saved(PlanetProduct.Equipment));

        farm.PendingInspection = "Farm 1";
        farm.Forget("Farm 9");
        Assert.Equal("Farm 1", farm.PendingInspection);
    }

    [Fact]
    public void RemovingAnotherScriptsMenusKeepsTheNewestCopy()
    {
        var menus = new MenuManager();
        object older = new(), newer = new(), other = new();
        menus.AddCustomMenu("MAIN", "WORLDTRADE", "", "", "", 'W', false, older);
        menus.AddCustomMenu("MAIN", "WORLDTRADE", "", "", "", 'W', false, newer);
        menus.AddCustomMenu("MAIN", "OTHER", "", "", "", 'O', false, other);

        menus.RemoveScriptMenus(other);

        Assert.Same(newer, menus.GetMenuByName("WORLDTRADE")!.Script);
    }
}