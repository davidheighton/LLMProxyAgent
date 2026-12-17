using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class AgentStatePathsTests
{
    [Theory]
    [InlineData(new[] { "MTC.exe", "--team-id", "corp-y" }, "corp-y")]
    [InlineData(new[] { "MTC.exe", "--team-id=corp-y" }, "corp-y")]
    [InlineData(new[] { "MTC.exe", "--team-id", ".." }, null)]
    [InlineData(new[] { "MTC.exe", "--team-id", "a\\b" }, null)]
    [InlineData(new[] { "MTC.exe", "--agent-id", "x" }, null)]
    public void ReadsTheTeamFromTheCommandLine(string[] args, string? expected) =>
        Assert.Equal(expected, AgentStatePaths.TeamIdFrom(args));

    [Fact]
    public void EachTeamKeepsItsOwnGameFolder()
    {
        Assert.Equal(Path.Combine("root", "games", "corp-y"), AgentStatePaths.GameRoot("root", "corp-y"));
        Assert.Equal("root", AgentStatePaths.GameRoot("root", null));
    }
}
