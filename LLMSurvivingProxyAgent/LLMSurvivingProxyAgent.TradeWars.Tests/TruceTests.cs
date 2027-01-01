using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Models;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>Tolls of other corporations are fought unless the CEOs have a truce (user, 2026-12-28).</summary>
public sealed class TruceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 21, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, 34_999, 1, true, TollAnswer.Attack)]
    [InlineData(false, 34_999, 1, false, TollAnswer.Attack)] // a defensive fighter that offers no toll
    [InlineData(true, 34_999, 1, true, TollAnswer.Pay)]
    [InlineData(true, 34_999, 1, false, TollAnswer.Retreat)]
    [InlineData(false, 34_999, 5_000, true, TollAnswer.Retreat)] // a guard: the war orders decide about it
    [InlineData(false, 3, 1, true, TollAnswer.Pay)] // an escape pod must get home
    public void AnotherCorporationsTollPostIsAttackedUnlessThereIsATruce(bool truce, long ours, long theirs, bool offered, TollAnswer answer) =>
        Assert.Equal(answer, RivalTolls.Answer(truce, ours, theirs, offered));

    [Theory]
    [InlineData("We do not offer a truce.")]
    [InlineData("We will never offer a truce to your kind.")]
    [InlineData("We offer a truce if you leave our planets.")]
    public void ANegatedOrConditionalOfferIsNone(string line) => Assert.Null(TruceTalk.Read(line));

    [Theory]
    [InlineData("Let's keep the truce.", false)]
    [InlineData("We agree to keep our truce.", false)]
    [InlineData("Keep your truce.", true)]
    public void OnlyKeepYourTruceRefuses(string line, bool refuses) => Assert.Equal(refuses, TruceTalk.Read(line) == TruceMove.Refuse);

    [Fact]
    public void AStrangerEndsNoTruce()
    {
        var now = new DateTimeOffset(2026, 12, 28, 22, 0, 0, TimeSpan.Zero);
        CorpTruce agreed = new CorpTruce(2, "Halcyon Syndicate", TruceStatus.None, DateTimeOffset.MinValue)
            .After(TruceMove.Offer, ours: true, now).After(TruceMove.Accept, ours: false, now.AddMinutes(1), "Vex");

        Assert.True(agreed.Heeds("Vex", now.AddMinutes(2)));
        Assert.False(agreed.Heeds("Passerby", now.AddMinutes(2)));
        Assert.Equal(agreed, CorpTruce.Decode(agreed.Encode()));
    }

    [Fact]
    public void OnlyTheNewestSectorsCorporationCounts()
    {
        Assert.Equal((2, 1), RivalTolls.Guard(["Fighters: 1 (belong to Corp#2, Halcyon Syndicate) [Toll]"]));
        Assert.Null(RivalTolls.Guard(["Fighters: 1 (belong to Corp#2, Halcyon Syndicate) [Toll]", "Fighters: 5 (belong to your Corp) [Toll]"]));
        Assert.Null(RivalTolls.Guard(["Fighters: 40 (The Cardassians) [Toll]"]));
        Assert.Equal(",2,12,", RivalTolls.Mark([12, 2, 2]));
        Assert.Equal(string.Empty, RivalTolls.Mark([]));
    }

    [Theory]
    [InlineData("Halcyon Syndicate, Meridian Collective offers you a truce.", TruceMove.Offer)]
    [InlineData("I propose a truce: your toll fighters for mine.", TruceMove.Offer)]
    [InlineData("How about a truce, Meridians?", TruceMove.Offer)]
    [InlineData("Will you accept a truce or do we keep shooting?", TruceMove.Offer)]
    [InlineData("Agreed. The truce stands, Halcyon.", TruceMove.Accept)]
    [InlineData("We accept your offer of a truce.", TruceMove.Accept)]
    [InlineData("You have your truce, Solara. Don't waste it.", null)] // hedged: ask again rather than guess
    [InlineData("No truce. Your fighters burn.", TruceMove.Refuse)]
    [InlineData("Keep your truce, Meridian!", TruceMove.Refuse)]
    [InlineData("The truce is over, Halcyon. Watch your ports.", TruceMove.Break)]
    [InlineData("We're breaking the truce.", TruceMove.Break)]
    // What the strategist's model said in a trial of the prompt (2026-12-28 20:26).
    [InlineData("That truce ends now. War resumes.", TruceMove.Break)]
    [InlineData("Meridian Collective accepts the truce. We'll pay our tolls; no more fighting.", TruceMove.Accept)]
    [InlineData("Halcyon Syndicate, we accept your truce. Toll fighters will now pass without bloodshed.", TruceMove.Accept)]
    [InlineData("Meridian Collective offers Halcyon Syndicate a truce: stop shooting toll fighters and let trade flow.", TruceMove.Offer)]
    [InlineData("If you break the truce you'll regret it.", null)]
    [InlineData("Are you breaking the truce?", null)]
    [InlineData("Don't break the truce, Calon.", null)]
    [InlineData("Your fighters are in my way again.", null)]
    public void ALineMeansWhatAPlayerWouldUnderstand(string line, TruceMove? move) => Assert.Equal(move, TruceTalk.Read(line));

    [Fact]
    public void WhatTheCeoChoseMustBeWhatItSays()
    {
        Assert.True(TruceTalk.Fits("offer", "Meridian Collective offers Halcyon Syndicate a truce."));
        Assert.False(TruceTalk.Fits("accept", "Meridian Collective offers Halcyon Syndicate a truce."));
        Assert.False(TruceTalk.Fits("talk", "The truce is over."));
        Assert.NotNull(FedBanter.Safe("Meridian Collective offers Halcyon Syndicate a truce: stop shooting toll fighters and let trade flow.", []));
        Assert.NotNull(FedBanter.Safe("Meridian Collective accepts the truce. We'll pay our tolls; no more fighting.", []));
        Assert.True(TruceTalk.Fits("talk", "Get your fighters off my ports."));
    }

    [Fact]
    public void ATruceNeedsBothSidesAndLastsUntilOneEndsIt()
    {
        var none = new CorpTruce(2, "Halcyon Syndicate", TruceStatus.None, DateTimeOffset.MinValue);
        CorpTruce offered = none.After(TruceMove.Offer, ours: true, Now);
        Assert.Equal(TruceStatus.WeOffered, offered.Status);
        CorpTruce agreed = offered.After(TruceMove.Accept, ours: false, Now.AddMinutes(20));
        Assert.Equal(TruceStatus.Agreed, agreed.Status);
        Assert.Equal(TruceStatus.Agreed, agreed.At(Now.AddDays(2)));
        Assert.Equal(TruceStatus.Agreed, agreed.After(TruceMove.Offer, ours: false, Now.AddHours(1)).Status);
        Assert.Equal(TruceStatus.None, agreed.After(TruceMove.Break, ours: false, Now.AddHours(1)).Status);

        // Two offers that cross, seen from either side.
        Assert.Equal(TruceStatus.Agreed, offered.After(TruceMove.Offer, ours: false, Now.AddMinutes(1)).Status);
        Assert.Equal(TruceStatus.Agreed, none.After(TruceMove.Offer, ours: false, Now).After(TruceMove.Offer, ours: true, Now.AddMinutes(1)).Status);

        // Nobody agrees alone, nor to an offer long forgotten.
        Assert.Equal(TruceStatus.None, none.After(TruceMove.Accept, ours: true, Now).Status);
        Assert.Equal(TruceStatus.TheyOffered, offered.After(TruceMove.Accept, ours: false, Now.AddHours(4)).Status);
    }

    [Fact]
    public void AnOfferNobodyHeardIsMadeAgain()
    {
        CorpTruce offered = new CorpTruce(2, "Halcyon Syndicate", TruceStatus.None, DateTimeOffset.MinValue).After(TruceMove.Offer, ours: true, Now);
        Assert.DoesNotContain("offer", offered.Choices(Now.AddMinutes(10), attacked: false, wantsWar: false));
        Assert.Contains("offer", offered.Choices(Now.AddMinutes(45), attacked: false, wantsWar: false));
        CorpTruce again = offered.After(TruceMove.Offer, ours: true, Now.AddMinutes(170));
        Assert.Equal(TruceStatus.WeOffered, again.At(Now.AddHours(4))); // it lasts from the last time it was made
    }

    [Fact]
    public void ATruceTheyDoNotKnowOfNeedsOurWord()
    {
        CorpTruce offered = new CorpTruce(2, "Halcyon Syndicate", TruceStatus.None, DateTimeOffset.MinValue).After(TruceMove.Offer, ours: true, Now);
        CorpTruce crossed = offered.After(TruceMove.Offer, ours: false, Now.AddMinutes(5));
        Assert.True(crossed.NeedsOurWord(TruceMove.Offer));
        Assert.True(crossed.After(TruceMove.Offer, ours: false, Now.AddMinutes(9)).NeedsOurWord(TruceMove.Offer));
        Assert.False(offered.After(TruceMove.Accept, ours: false, Now.AddMinutes(5)).NeedsOurWord(TruceMove.Accept)); // no answer to an answer
        Assert.False(new CorpTruce(2, "Halcyon Syndicate", TruceStatus.None, DateTimeOffset.MinValue).After(TruceMove.Offer, false, Now).NeedsOurWord(TruceMove.Offer));
    }

    [Theory]
    [InlineData("CalonCalara destroyed 1 of your fighters in sector 1873", "CalonCalara")]
    [InlineData("> CalonCalara destroyed 1 of your fighters in sector 1873", null)] // shown again at the login
    [InlineData("CalonCalara paid the toll of 5 credits to your fighters in sector 1873", null)]
    public void OldMessagesAreNoNewLosses(string line, string? who) => Assert.Equal(who, AutonomousTestWorker.DestroyedOurs(line));

    [Fact]
    public void AFreshTruceIsKeptUnlessTheOthersAttackOrWarIsWanted()
    {
        var agreed = new CorpTruce(2, "Halcyon Syndicate", TruceStatus.Agreed, Now);
        Assert.DoesNotContain("break", agreed.Choices(Now.AddMinutes(10), attacked: false, wantsWar: false));
        Assert.Contains("break", agreed.Choices(Now.AddMinutes(10), attacked: true, wantsWar: false));
        Assert.Contains("break", agreed.Choices(Now.AddMinutes(10), attacked: false, wantsWar: true));
        Assert.Contains("break", agreed.Choices(Now.AddHours(2), attacked: false, wantsWar: false));
        Assert.Equal(agreed, CorpTruce.Decode(agreed.Encode()));
        Assert.Null(CorpTruce.Decode("2|Friends|x|y"));
    }

    [Fact]
    public void ASpeakerStandsForTheOnlyOtherCorporationOrTheOneItNames()
    {
        var two = new Dictionary<int, string> { [2] = "Halcyon Syndicate" };
        Assert.Equal(2, CorpTruce.SpeaksFor("A truce?", two));
        two[3] = "Iron Wake";
        Assert.Null(CorpTruce.SpeaksFor("A truce?", two));
        Assert.Equal(3, CorpTruce.SpeaksFor("Iron Wake offers a truce.", two));
        Assert.Equal([(2, "Halcyon Syndicate")], FedBanter.CorporationNumbersSeen(["Fighters: 1 (belong to Corp#2, Halcyon Syndicate) [Toll]"]));
    }

    [Fact]
    public void TheCeosAnswerIsRead()
    {
        Assert.Equal(new TruceAnswer("offer", "Hi.", "cheaper"), OllamaFedBanterProvider.ParseTruce("""{"choice":"Offer","say":" Hi. ","why":"cheaper"}"""));
        Assert.Null(OllamaFedBanterProvider.ParseTruce("nonsense"));
        Assert.Contains("the CEOs settle that", OllamaFedBanterProvider.SystemPrompt);
    }
}
