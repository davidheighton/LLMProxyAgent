using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class WorldTradeScriptCompileTests
{
    [Fact]
    public void TheWorldTradeScriptCompilesWithItsIncludes()
    {
        // The earners run this script all day; an edit to an include (PPT.ts, move.ts) must still compile.
        string root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "LLMProxyScripts")))
        {
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("LLMProxyScripts not found above the test output.");
        }
        string script = Path.Combine(root, "LLMProxyScripts", "trading-cashing", "2-worldtrade.ts");

        using var compiler = new ScriptCmp();
        compiler.CompileFromFile(script, string.Empty);
    }
}
