using System.Reflection;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class PromptFactAuditTests
{
    private static string PromptOf(Type type)
    {
        FieldInfo field = type.GetField("SystemPrompt", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        return (string)field.GetRawConstantValue()!;
    }

    [Fact]
    public void AShipWithAScannerLosesTheInstructionsToBuyOne()
    {
        string prompt = PromptOf(typeof(OllamaAutonomousTestActionProvider));
        var (audited, removed) = PromptFactAudit.Apply(prompt, new PromptFacts(true, 500_000));
        Assert.NotEmpty(removed);
        Assert.DoesNotContain("prioritize the Density Scanner at StarDock", audited);
        Assert.DoesNotContain("scannerFundingShortfallCredits is the amount still needed", audited);
        // The correct "do not buy a second scanner" instruction stays.
        Assert.Contains("do not buy a separate", audited);
    }

    [Fact]
    public void AShipWithoutAScannerKeepsEveryInstruction()
    {
        string prompt = PromptOf(typeof(OllamaAutonomousTestActionProvider));
        var (audited, removed) = PromptFactAudit.Apply(prompt, new PromptFacts(false, 500));
        Assert.Empty(removed);
        Assert.Equal(prompt, audited);
    }

    [Fact]
    public void UnknownScannerStateIsNotAContradiction()
    {
        string prompt = PromptOf(typeof(OllamaAutonomousTestActionProvider));
        Assert.Empty(PromptFactAudit.Apply(prompt, new PromptFacts(null, null)).Removed);
    }

    [Fact]
    public void TheStrategistPromptLosesTheScannerObjectiveButKeepsTheOwnershipRule()
    {
        string prompt = PromptOf(typeof(OllamaReasoningProvider));
        var (audited, removed) = PromptFactAudit.Apply(prompt, new PromptFacts(true, 2_000_000));
        Assert.NotEmpty(removed);
        Assert.DoesNotContain("buying Density the primary", audited);
        Assert.Contains("Holo is already installed", audited);
    }
}
