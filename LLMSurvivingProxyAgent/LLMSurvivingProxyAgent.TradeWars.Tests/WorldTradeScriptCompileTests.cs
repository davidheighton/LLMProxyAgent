using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class WorldTradeScriptCompileTests
{
    [Theory]
    // The earners run World Trade all day and the citadel builders Mass Upgrade; an edit to an include must still compile.
    [InlineData("2-worldtrade.ts")]
    [InlineData("2-massupgrade-agent.ts")]
    [InlineData("2-masscolonise--twx30-scripts-pack2.ts", "planet-citadel")]
    [InlineData("2-build.ts", "utilities")] // not run by the agents; its jumps wait for a locating beam since 2026-12-26
    public void AScriptTheAgentsRunCompilesWithItsIncludes(string name, string folder = "trading-cashing")
    {
        using var compiler = new ScriptCmp();
        compiler.CompileFromFile(Path.Combine(ScriptsRoot(), folder, name), string.Empty);
    }

    [Fact]
    public void WorldTradeUsesPortsUnderTheCorpsOwnFighters()
    {
        // Corp-d, 2026-12-27: density-only ships took only a density of exactly 100 for a port, and a fighter adds 5.
        string includes = Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include");
        string check = File.ReadAllText(Path.Combine(includes, "PortCheck.ts")).ReplaceLineEndings("\n");
        int guard = check.IndexOf("multiply $guardDensity 5\nadd $guardedPort $guardDensity", StringComparison.Ordinal);
        int use = check.IndexOf("(SECTOR.DENSITY[$sect] = $guardedPort)", StringComparison.Ordinal);
        Assert.True(guard > 0 && use > guard);

        // A personal fighter from before the corporation becomes the corp's; a stack never does ("f1" would pull it aboard).
        string move = File.ReadAllText(Path.Combine(includes, "move.ts"));
        Assert.Contains("(CURRENTCORP > 0) and (SECTOR.FIGS.QUANTITY[$CurSector] = 1) and (SECTOR.FIGS.OWNER[$CurSector] = \"yours\")", move);
    }

    [Theory]
    [InlineData("findProduct.ts")]
    [InlineData("moveProduct.ts")]
    public void APortReportThatDoesNotPrintIsAskedForAgain(string name)
    {
        string script = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include", name))
            .ReplaceLineEndings("\n");
        Assert.DoesNotContain("waitOn \"Commerce report for \"", script);
        int here = script.IndexOf("reportHere :reportHere \"Commerce report for \"", StringComparison.Ordinal);
        int missed = script.IndexOf("reportMissed :reportMissed \"<Computer deactivated>\"", StringComparison.Ordinal);
        int again = script.IndexOf("goto :askReport", StringComparison.Ordinal);
        Assert.True(here > 0 && missed > here && again > missed);
        Assert.Contains(":getProduct\nkillTrigger reportMissed", script); // a report that printed is not asked for twice
    }

    [Fact]
    public void MassColoniseNeverSaysYesToABlindJumpHome()
    {
        // Corp-a's defender, 2026-12-26 15:15: a second "y" typed ahead answered "Do you want to make this jump blind?".
        string includes = Path.Combine(ScriptsRoot(), "includes", "aliases", "twx30-main-scripts-include");
        string colonise = File.ReadAllText(Path.Combine(includes, "colonise.ts")).ReplaceLineEndings("\n");

        Assert.DoesNotContain("$sector & \"*yy", colonise);
        Assert.DoesNotContain("$sector & \"yy", colonise);
        int blind = colonise.IndexOf("\n      :jumpBlind", StringComparison.Ordinal);
        int locked = colonise.IndexOf("\n      :jumpLocked", StringComparison.Ordinal);
        Assert.True(blind > 0 && locked > blind);
        Assert.Contains("send \"n\"", colonise[blind..locked]);
        Assert.DoesNotContain("send \"y", colonise[blind..locked]);
        // Back at Terra's Command prompt the caller must not send its "q".
        string mass = File.ReadAllText(Path.Combine(includes, "massColonise.ts"));
        int stop = mass.IndexOf("if ($Colonise~Result = 11)", StringComparison.Ordinal);
        Assert.InRange(stop, 0, mass.IndexOf("# go find another planet", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAgentsMassUpgradeLeavesColonistsWhereTheyStand()
    {
        string agentScript = File.ReadAllText(Path.Combine(ScriptsRoot(), "trading-cashing", "2-massupgrade-agent.ts"));
        string include = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include", "planetUpgrade.ts"));

        Assert.Contains("setVar $PlanetUpgrade~LeaveColonists 1", agentScript);
        // Back to the planet loop before the lift-off: the loop sends Q next, which at the Command prompt would quit the game.
        int check = include.IndexOf("if ($LeaveColonists = 1)", StringComparison.Ordinal);
        Assert.InRange(check, 0, include.IndexOf("send \"q\"", StringComparison.Ordinal));
        Assert.Contains("if ($colosNeeded > 0) and ($LeaveColonists <> 1)", include);
        // Nor does it haul products for a citadel that lacks most of its colonists.
        Assert.InRange(include.IndexOf("if ($LeaveColonists = 1) and ($colosNeeded > $totalColos)", StringComparison.Ordinal),
            0, include.IndexOf("send \"q\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("pink-scripts-scripts2-include")]
    [InlineData("pink-scripts-scripts3-include")]
    public void EachPortsStockIsReadAfreshAndADryPortEndsTheRun(string folder)
    {
        string script = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", folder, "moveProduct.ts"));
        int used = script.IndexOf("setVar $Quantity $PortQuantity", StringComparison.Ordinal);
        Assert.InRange(script.IndexOf("setVar $PortQuantity 0", StringComparison.Ordinal), used, script.IndexOf("if ($Safe)", StringComparison.Ordinal));
        Assert.Contains("setDelayTrigger noOffer :noOffer", script);
        Assert.Contains("killTrigger noOffer", script);
    }

    private static string ScriptsRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "LLMProxyScripts")))
        {
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("LLMProxyScripts not found above the test output.");
        }
        return Path.Combine(root, "LLMProxyScripts");
    }
}
