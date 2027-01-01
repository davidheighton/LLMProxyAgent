using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class WorldTradeScriptCompileTests
{
    [Theory]
    // The earners run World Trade all day and the citadel builders Mass Upgrade; an edit to an include must still compile.
    [InlineData("2-worldtrade.ts")]
    [InlineData("2-massupgrade-agent.ts")]
    [InlineData("port-fuel-to-planet-agent.ts")]
    [InlineData("2-masscolonise--twx30-scripts-pack2.ts", "planet-citadel")]
    [InlineData("2-build.ts", "utilities")] // not run by the agents; its jumps wait for a locating beam since 2026-12-26
    public void AScriptTheAgentsRunCompilesWithItsIncludes(string name, string folder = "trading-cashing")
    {
        using var compiler = new ScriptCmp();
        compiler.CompileFromFile(Path.Combine(ScriptsRoot(), folder, name), string.Empty);
    }

    /// <summary>Two files named move.ts are read into one script; a label belongs to the first of them.</summary>
    [Theory]
    [InlineData("2-worldtrade.ts")]
    [InlineData("2-massupgrade-agent.ts")]
    [InlineData("port-fuel-to-planet-agent.ts")]
    public void TheAgentsScriptsMoveByOurRules(string name)
    {
        using var compiler = new ScriptCmp();
        compiler.CompileFromFile(Path.Combine(ScriptsRoot(), "trading-cashing", name), string.Empty);

        string[] inUse = compiler.LabelList.Where(label => label.Name.StartsWith("MOVE~", StringComparison.OrdinalIgnoreCase))
            .Select(label => label.Name.ToUpperInvariant()).ToArray();

        Assert.Equal("MOVE~MOVE", inUse[0]);
        Assert.Contains("MOVE~TOLLOWNER", inUse[..Array.IndexOf(inUse, "MOVE~TOLLFIGS")]); // only our copy asks whose toll it is
    }

    /// <summary>The next check read the right file and missed that these scripts used another of the same name (2026-12-28).</summary>
    [Theory]
    [InlineData("2-massupgrade-agent.ts", "FINDPRODUCT")]
    [InlineData("2-massupgrade-agent.ts", "MOVEPRODUCT")]
    [InlineData("port-fuel-to-planet-agent.ts", "FINDPRODUCT")]
    [InlineData("port-fuel-to-planet-agent.ts", "MOVEPRODUCT")]
    public void TheAgentsScriptsAskAgainForAPortReport(string name, string include)
    {
        using var compiler = new ScriptCmp();
        compiler.CompileFromFile(Path.Combine(ScriptsRoot(), "trading-cashing", name), string.Empty);

        string[] labels = compiler.LabelList.Where(label => label.Name.StartsWith(include + "~", StringComparison.OrdinalIgnoreCase))
            .Select(label => label.Name.ToUpperInvariant()).ToArray();
        int second = Array.IndexOf(labels, labels[0], 1); // where another file of that name begins

        Assert.Contains(include + "~REPORTMISSED", second < 0 ? labels : labels[..second]);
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

    [Fact]
    public void ATollOnTheWayBackFromARetreatIsStillAnswered()
    {
        string move = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include", "move.ts"))
            .ReplaceLineEndings("\n");
        int from = move.IndexOf("\n:Retreated\n", StringComparison.Ordinal);
        string back = move[from..move.IndexOf("\n:WayBack\n", from, StringComparison.Ordinal)];

        Assert.Contains("setTextLineTrigger TollOwner :TollOwner", back);
        Assert.Contains("setTextLineTrigger TollFigs :TollFigs", back);
        Assert.Contains("setTextLineTrigger Figs :Figs", back);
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
        if (name == "findProduct.ts")
        {
            // A port under another corp's fighter has no report: the search goes on instead of waiting for good.
            Assert.Contains("\"I have no information about a port in that sector\"", script);
            Assert.Contains("goto :askReport\nend\nreturn\n", script);
        }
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

    [Theory]
    [InlineData("pink-scripts-scripts3-include", "move.ts")]
    [InlineData("pink-scripts-scripts3-include", "warp.ts")]
    [InlineData("pink-scripts-scripts2-include", "warp.ts")]
    [InlineData("twx30-main-scripts-include", "warp.ts")]
    public void ATrucePartnersGuardIsNotAttacked(string folder, string name)
    {
        string script = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", folder, name)).ReplaceLineEndings("\n");
        int guard = script.IndexOf(":Figs\n", StringComparison.Ordinal);
        if (guard < 0)
        {
            guard = script.IndexOf(":Figs\r", StringComparison.Ordinal);
        }
        Assert.True(guard > 0);
        Assert.Contains("gosub :Tolls~Guard", script.Substring(guard, 80));
        string tolls = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include", "tolls.ts"));
        Assert.Contains(":Guard", tolls);
        Assert.Contains("send \"r\"", tolls);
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

    [Theory]
    [InlineData("pink-scripts-scripts3-include", "PortCheck.ts")]
    [InlineData("pink-scripts-scripts2-include", "findProduct.ts")]
    [InlineData("pink-scripts-scripts3-include", "findProduct.ts")]
    public void TheTradingScriptsPassTheBustedPortsBy(string folder, string name)
    {
        string script = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", folder, name)).ReplaceLineEndings("\n");
        int read = script.IndexOf("getSectorParameter $Sector \"BUSTED\" $bustedHere\n", StringComparison.Ordinal);
        Assert.True(read > 0 && script.IndexOf("$bustedHere ", read + 50, StringComparison.Ordinal) > read);
        if (name == "PortCheck.ts")
        {
            Assert.Contains("getSectorParameter $sect \"BUSTED\" $bustedThere\nif ($bustedThere = 1)\nsetVar $pairClass 0\nend\n", script);
        }
    }

    [Theory]
    [InlineData("pink-scripts-scripts3-include", "move.ts")]
    [InlineData("pink-scripts-scripts2-include", "warp.ts")]
    public void TheScriptsAskTheTollRuleInsteadOfPaying(string folder, string name)
    {
        string script = File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", folder, name));
        Assert.DoesNotContain("send \"py\"", script);
        Assert.Contains("gosub :Tolls~Answer", script);
        Assert.Contains("gosub :Tolls~Owner", script);
        Assert.Contains($"\"{LLMSurvivingProxyAgent.Core.RivalTolls.Parameter}\"",
            File.ReadAllText(Path.Combine(ScriptsRoot(), "includes", "aliases", "pink-scripts-scripts3-include", "tolls.ts")));
    }
}
