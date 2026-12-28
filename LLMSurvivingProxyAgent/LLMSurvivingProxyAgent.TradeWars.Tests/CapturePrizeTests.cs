using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class CapturePrizeTests
{
    [Theory]
    [InlineData("Cardassian Galor", 3.3, 41, 1_436)]        // 2026-12-11 23:35, from a Vor'Cha
    [InlineData("Ferengi Assault Trader", 3.3, 100, 432)]   // 2026-12-13 07:08, from a Vor'Cha
    public void TheHullSheetSaysWhatEmptyShipsReallyTook(string hull, double odds, int percent, int took) =>
        Assert.InRange(CapturePrize.FightersPerPercent(hull, odds)!.Value * percent, took * 0.92, took * 1.02);

    [Fact]
    public void AHullNeverCapturedHasNoSheet()
    {
        Assert.Null(CapturePrize.SheetFor("Breen Interdictor Warship")); // not the Warship's sheet
        Assert.Null(CapturePrize.SheetFor("Tholian Webship"));
        Assert.Equal(2_000, CapturePrize.SheetFor("Klingon B'rel Bird of Prey")!.MaxShields); // not the Romulan Bird of Prey's
    }

    [Fact]
    public void OnlyHullsSeenToShowShieldsReadThem()
    {
        Assert.True(CapturePrize.ReadsShields("Provornyy Galaxy StarShip Ported=449 Kills=0"));
        Assert.False(CapturePrize.ReadsShields("Murene Soyuz Destroyer Ported=147 Kills=0"));
        Assert.False(CapturePrize.ReadsShields(null));
    }

    [Theory]
    [InlineData("Klingon Vor'Cha Attack Cruiser", 0.47)]
    [InlineData("Klingon Vor'Cha Attack Cruiser", 1.0)]
    [InlineData("Breen Scout", 1.0)]
    [InlineData("Klingon Negh'Var FlagShip", 0.83)]
    [InlineData("Ferengi Something New", 0.6)]
    public void ReadingThenShootingNeverLeavesMoreThanATenthOver(string hull, double startShare)
    {
        // The game's side: shields 7% tougher than the sheet says, shown as whole percent before each shot.
        CapturePrize.HullSheet real = CapturePrize.SheetFor(hull) ?? new(hull, 2_000, 1.4, 1.9);
        double full = real.MaxShields * real.DefensiveOdds / 2.9 * 1.07;
        double left = full * startShare;
        int? percent = null, last = null, sized = null, reading = null;
        double? rate = CapturePrize.FightersPerPercent(hull, 2.9);
        for (int round = 1; round <= 20; round++)
        {
            int shot = CapturePrize.NextShot(percent, last, sized, rate);
            percent = left > 0 ? (int)(left / full * 100) : null;
            if (shot == 1 && percent is not null)
            {
                rate ??= CapturePrize.MeasuredPerPercent(reading, percent, sized);
                reading = percent;
            }
            if (shot >= left)
            {
                Assert.True(shot == 1 || (shot - left) / shot <= 0.1, $"round {round}: {shot} at {left:N0} left");
                return;
            }
            left -= shot;
            last = shot;
            sized = shot > 1 ? shot : sized;
        }
        Assert.True(left < full * 0.02, $"{left:N0} left"); // out of rounds beside a ship nearly bare, not a destroyed one
    }

    [Fact]
    public void AWaveTakesTheShieldsBeforeTheFighters()
    {
        Assert.Equal(0, CapturePrize.PercentLeft(100, 15_000, 79));
        Assert.Equal(50, CapturePrize.PercentLeft(100, 5_000, 100));
    }

    [Fact]
    public void AMateComesForAFreshCallAndTheCeoOnlyWhenNobodyElseDoes()
    {
        TimeSpan soon = TimeSpan.FromSeconds(10);
        Assert.True(CapturePrize.Answers(soon, false, true, true, 57_000, waitsForOthers: false));
        Assert.False(CapturePrize.Answers(soon, false, true, true, 57_000, waitsForOthers: true)); // or another mate is named
        Assert.True(CapturePrize.Answers(TimeSpan.FromSeconds(60), false, true, true, 57_000, waitsForOthers: true));
        Assert.False(CapturePrize.Answers(soon, true, true, true, 57_000, waitsForOthers: false));
        Assert.False(CapturePrize.Answers(soon, false, false, true, 57_000, waitsForOthers: false)); // it would shoot blind too
        Assert.False(CapturePrize.Answers(soon, false, true, true, 5_000, waitsForOthers: false));
        Assert.False(CapturePrize.Answers(TimeSpan.FromMinutes(4), false, true, true, 57_000, waitsForOthers: false));
    }
}
