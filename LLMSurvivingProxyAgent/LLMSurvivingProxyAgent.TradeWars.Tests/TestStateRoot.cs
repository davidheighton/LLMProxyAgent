using System.Runtime.CompilerServices;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>
/// Points the agents' data folder at a temporary one before any test runs. Without this, worker tests wrote their feedback
/// into the live file: 563 test entries read as a pilot fault in the Game X review.
/// </summary>
internal static class TestStateRoot
{
    [ModuleInitializer]
    internal static void Use() => Environment.SetEnvironmentVariable(
        AgentStatePaths.RootVariable,
        Path.Combine(Path.GetTempPath(), "llmspa-tests-" + Environment.ProcessId));
}
