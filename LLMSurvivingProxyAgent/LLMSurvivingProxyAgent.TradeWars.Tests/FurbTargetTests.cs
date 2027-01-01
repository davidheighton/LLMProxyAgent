using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FurbTargetTests
{
    [Theory]
    [InlineData("Attack CalaxMiris [1]'s unmanned Colonial HoloShip (0-0) (Y/N) [N]?", true)]
    [InlineData("Attack Captain CalaxMiris [1]'s unmanned Ahsil Colonial HoloShip (Y/N) [N]?", true)]
    [InlineData("Attack CalaxMiris [1]'s Defiant FlagShip (65,000-4,500) (Y/N) [N]?", false)] // the flagship, manned
    [InlineData("Attack CalaxMiris's unmanned Saber BattleShip (60,000) (Y/N) [N]?", false)] // the parked warship
    [InlineData("Attack MirisOryeth [1]'s unmanned Colonial HoloShip (Y/N) [N]?", false)] // the pirate's own steal ship
    [InlineData("Attack NotCalaxMiris [1]'s unmanned Colonial HoloShip (Y/N) [N]?", false)]
    [InlineData("CalaxMiris's unmanned Colonial HoloShip", false)]
    public void OnlyTheEmptyHullBroughtForItIsAttacked(string offer, bool attack) =>
        Assert.Equal(attack, FurbTarget.Matches(offer, "CalaxMiris", "Colonial HoloShip"));
}
