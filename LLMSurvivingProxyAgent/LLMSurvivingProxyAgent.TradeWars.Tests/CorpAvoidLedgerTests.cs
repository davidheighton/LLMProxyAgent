using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CorpAvoidLedgerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AShipInsideRaceSpaceMayGoOnThroughIt()
    {
        var ledger = new CorpAvoidLedger();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ledger.Record(13954, AvoidKind.RaceSpace, 0, now, "race space");
        ledger.Record(3699, AvoidKind.RaceSpace, 0, now, "race space");
        ledger.Record(20419, AvoidKind.Mines, 0, now, "space mines detonated");
        Assert.True(ledger.LeadsOnThroughRaceSpace(13954, 3699));
        Assert.False(ledger.LeadsOnThroughRaceSpace(13954, 20419)); // mines stay shut
        Assert.False(ledger.LeadsOnThroughRaceSpace(415, 3699));    // from outside, race space stays shut
    }

    [Fact]
    public void AvoidsLastAsLongAsTheirDanger()
    {
        Assert.Null(CorpAvoidLedger.Lifetime(AvoidKind.RaceSpace, 0)); // race space stays avoided
        Assert.Equal(TimeSpan.FromHours(48), CorpAvoidLedger.Lifetime(AvoidKind.RaceFighters, 50_000)); // Vulcan stronghold
        Assert.Equal(TimeSpan.FromHours(48), CorpAvoidLedger.Lifetime(AvoidKind.Mines, 0));
        Assert.Equal(TimeSpan.FromHours(12), CorpAvoidLedger.Lifetime(AvoidKind.RaceFighters, 7_500));
        Assert.Equal(TimeSpan.FromHours(4), CorpAvoidLedger.Lifetime(AvoidKind.RaceFighters, 1_993)); // Dominion at an SBB port
        Assert.Equal(TimeSpan.FromHours(1), CorpAvoidLedger.Lifetime(AvoidKind.RaceFighters, 1)); // one roaming Borg fighter
        Assert.Equal(TimeSpan.FromHours(3), CorpAvoidLedger.Lifetime(AvoidKind.Retreat, 0));
        Assert.Equal(TimeSpan.FromHours(6), CorpAvoidLedger.Lifetime(AvoidKind.Legacy, 0));
    }

    [Fact]
    public void PostsCarryTheirKindAndOldPostsAreReadByTheirText()
    {
        string body = CorpAvoidLedger.FormatPost(new HostileTerritoryEvidence(21847, AvoidKind.RaceFighters, 1993));
        Assert.Equal("21847|1,993 alien fighters|RaceFighters|1993", body);
        Assert.True(CorpAvoidLedger.TryParsePost(body, out int sector, out AvoidKind kind, out long fighters, out _));
        Assert.Equal((21847, AvoidKind.RaceFighters, 1993L), (sector, kind, fighters));

        Assert.True(CorpAvoidLedger.TryParsePost("1444|alien territory (defensive fighters or mines)", out _, out kind, out _, out _));
        Assert.Equal(AvoidKind.Legacy, kind);
        Assert.True(CorpAvoidLedger.TryParsePost("9038|retreated from guarded sector", out _, out kind, out _, out _));
        Assert.Equal(AvoidKind.Retreat, kind);
        Assert.True(CorpAvoidLedger.TryParsePost("26991|Vulcans Space: 50,000 fighters and Armid mines", out _, out kind, out _, out _));
        Assert.Equal(AvoidKind.RaceSpace, kind);
        Assert.False(CorpAvoidLedger.TryParsePost("x|nothing", out _, out _, out _, out _));
    }

    [Fact]
    public void OnlyStacksThatCanHurtUsAreAvoidedCorpWide()
    {
        Assert.False(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(7987, AvoidKind.RaceFighters, 1)));
        Assert.False(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(14590, AvoidKind.RaceFighters, 50)));
        Assert.True(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(25056, AvoidKind.RaceFighters, 719)));
        Assert.True(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(1473, AvoidKind.RaceSpace, 0)));
        Assert.True(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(9038, AvoidKind.Mines, 0)));
        Assert.True(CorpAvoidLedger.WorthAvoiding(new HostileTerritoryEvidence(9038, AvoidKind.Retreat, 0)));
    }

    [Fact]
    public void SmallAlienStacksExpireWhileRaceSpaceStays()
    {
        var ledger = new CorpAvoidLedger();
        ledger.Record(212, AvoidKind.RaceFighters, 1, Now.AddHours(-2), "1 alien fighters");
        ledger.Record(822, AvoidKind.RaceFighters, 1993, Now.AddHours(-2), "1,993 alien fighters");
        ledger.Record(1473, AvoidKind.RaceSpace, 50_000, Now.AddDays(-5), "race space");
        ledger.Record(1444, AvoidKind.Legacy, 0, Now.AddDays(-1), "alien territory (defensive fighters or mines)");

        Assert.Equal([212, 1444], ledger.Expired(Now).Select(entry => entry.Sector));
        Assert.Contains(822, ledger.Expired(Now.AddHours(2)).Select(entry => entry.Sector));
        Assert.DoesNotContain(1473, ledger.Expired(Now.AddDays(30)).Select(entry => entry.Sector));
    }

    [Fact]
    public void AWeakerLaterSightingNeverDowngradesRaceSpace()
    {
        var ledger = new CorpAvoidLedger();
        ledger.Record(26991, AvoidKind.RaceSpace, 0, Now.AddHours(-1), "race space");
        ledger.Record(26991, AvoidKind.Retreat, 0, Now, "retreated from guarded sector");
        ledger.Record(26991, AvoidKind.Legacy, 0, Now.AddMinutes(1), "alien territory (defensive fighters or mines)");

        Assert.True(ledger.TryGet(26991, out CorpAvoidLedger.Entry entry));
        Assert.Equal(AvoidKind.RaceSpace, entry.Kind);
        Assert.Empty(ledger.Expired(Now.AddDays(30)));
    }

    [Fact]
    public void AFreshSightingKeepsAStillHostileSectorAvoided()
    {
        var ledger = new CorpAvoidLedger();
        var dominion = new HostileTerritoryEvidence(822, AvoidKind.RaceFighters, 1993);
        Assert.True(ledger.NeedsPost(dominion, Now)); // not on record

        ledger.Record(822, AvoidKind.RaceFighters, 1993, Now, "1,993 alien fighters");
        Assert.False(ledger.NeedsPost(dominion, Now.AddMinutes(30))); // posted recently
        Assert.True(ledger.NeedsPost(dominion, Now.AddHours(2))); // past half of its 4 hours: refresh it
        Assert.True(ledger.NeedsPost(dominion with { Fighters = 25_000 }, Now.AddMinutes(30))); // worse than on record
        Assert.True(ledger.NeedsPost(new HostileTerritoryEvidence(822, AvoidKind.RaceSpace, 0), Now.AddMinutes(30)));

        // A replayed older post does not overwrite a newer sighting.
        ledger.Record(822, AvoidKind.Legacy, 0, Now.AddDays(-2), "alien territory (defensive fighters or mines)");
        Assert.True(ledger.TryGet(822, out CorpAvoidLedger.Entry entry));
        Assert.Equal(AvoidKind.RaceFighters, entry.Kind);
    }
}

public sealed class CombatWaveSizingTests
{
    [Fact]
    public void ACaptureWaveShrinksToTheFightersTheAttackPromptShows()
    {
        // Observed 2026-12-02 10:10: sized for 17,156, the prompt showed 11,400.
        Assert.Equal(9_968, LLMSurvivingProxyAgent.Core.CombatWaveSizing.ScaleToShownFighters(15_000, 17_156, 11_400));
        Assert.Equal(15_000, LLMSurvivingProxyAgent.Core.CombatWaveSizing.ScaleToShownFighters(15_000, 17_156, 20_000)); // more: as sized
        Assert.Equal(15_000, LLMSurvivingProxyAgent.Core.CombatWaveSizing.ScaleToShownFighters(15_000, null, 11_400)); // not a capture wave
        Assert.Equal(15_000, LLMSurvivingProxyAgent.Core.CombatWaveSizing.ScaleToShownFighters(15_000, 17_156, null)); // no prompt count
        Assert.Equal(1, LLMSurvivingProxyAgent.Core.CombatWaveSizing.ScaleToShownFighters(15_000, 17_156, 0));
    }
}

