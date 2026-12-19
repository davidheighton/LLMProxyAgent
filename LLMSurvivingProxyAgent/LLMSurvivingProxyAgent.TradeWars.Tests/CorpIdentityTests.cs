using LLMSurvivingProxyAgent.Runtime;
using Xunit;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpIdentityTests
{
    [Fact]
    public void WithoutAConfiguredNameTheOriginalNamesApply()
    {
        Assert.Equal(("Meridian Collective", "MC"), CorpIdentity.Resolve(null, null));
    }

    [Fact]
    public void ANameWithoutAPrefixGetsItsInitials()
    {
        Assert.Equal(("Halcyon Trade Syndicate", "HTS"), CorpIdentity.Resolve("Halcyon Trade Syndicate", null));
    }

    [Fact]
    public void APrefixIsKeptShortBecauseShipListsShowFifteenCharacters()
    {
        Assert.Equal("ABCD", CorpIdentity.Resolve("Alpha Beta", "ABCDEFG").Prefix);
    }

    [Fact]
    public void TwoCorpsNeverShareShipNames()
    {
        (string nameA, string prefixA) = CorpIdentity.Resolve("Meridian Collective", "MC");
        (string nameB, string prefixB) = CorpIdentity.Resolve("Halcyon Syndicate", "HS");
        Assert.NotEqual(nameA, nameB);
        Assert.NotEqual(prefixA, prefixB);
    }
}
