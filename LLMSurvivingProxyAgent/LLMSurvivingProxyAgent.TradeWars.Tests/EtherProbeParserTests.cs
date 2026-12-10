using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class EtherProbeParserTests
{
    // The live transcript of 2026-12-06 23:38 (member 04, one adjacent sector).
    private static readonly string[] Captured =
    [
        "Command [TL=00:00:00]:[23005] (?=Help)? : E",
        "SubSpace Ether Probe loaded in launch tube, 3 remaining.",
        "Please enter a destination for this probe :  21239",
        "Probe entering sector : 21239",
        "Sector  : 21239 in uncharted space.",
        "Ports   : Mainz III, Class 4 (SSB)",
        "Planets : (M) Meridian 02-2041-5",
        "(H) Meridian 02-2041-6",
        "Fighters: 1 (belong to your Corp) [Toll]",
        "Probe Self Destructs",
        "Command [TL=00:00:00]:[23005] (?=Help)? :"
    ];

    [Fact]
    public void TheCapturedAdjacentProbeIsReadInFull()
    {
        EtherProbeReport report = EtherProbeParser.Parse(21239, Captured);

        ProbedSector sector = Assert.Single(report.Sectors);
        Assert.Equal(21239, sector.Sector);
        Assert.Equal(("Mainz III", 4, "SSB"), (sector.PortName, sector.PortClass, sector.PortType));
        Assert.Equal(1, sector.Fighters);
        Assert.Equal("belong to your Corp", sector.FighterOwner);
        Assert.Equal("Toll", sector.FighterMode);
        Assert.Equal(["(M) Meridian 02-2041-5", "(H) Meridian 02-2041-6"], sector.Planets);
        Assert.True(report.ReachedTarget);
        Assert.False(report.Destroyed);
    }

    [Fact]
    public void ALongerRouteGivesOneEntryPerSectorAndADestroyedProbeIsFlagged()
    {
        string[] lines =
        [
            "Probe entering sector : 100",
            "Ports   : Alpha, Class 1 (BBS)",
            "Probe entering sector : 200",
            "Fighters: 12,500 (belong to Cardassian Gul Dukat) [Defensive]",
            "Traders : Captain Zed, w/ 3,000 ftrs,",
            "Your probe was destroyed by the fighters in sector 200."
        ];

        EtherProbeReport report = EtherProbeParser.Parse(300, lines);

        Assert.Equal([100, 200], report.Sectors.Select(sector => sector.Sector));
        Assert.Equal(1, report.Sectors[0].PortClass);
        Assert.Null(report.Sectors[0].Fighters);
        Assert.Equal(12_500, report.Sectors[1].Fighters);
        Assert.Single(report.Sectors[1].Occupants);
        Assert.True(report.Destroyed);
        Assert.False(report.ReachedTarget);
        Assert.Contains("destroyed", report.DestroyedNote);
    }

    [Fact]
    public void ABusLineRoundTripsAndRefusesGarbage()
    {
        ProbedSector sector = EtherProbeParser.Parse(21239, Captured).Sectors[0];

        ProbedSector? decoded = EtherProbeParser.Decode(EtherProbeParser.Encode(sector));

        Assert.NotNull(decoded);
        Assert.Equal((21239, 4, "SSB", 1, "Toll"), (decoded.Sector, decoded.PortClass, decoded.PortType, decoded.Fighters, decoded.FighterMode));
        Assert.Null(EtherProbeParser.Decode("not a probe line"));
    }

    [Fact]
    public void AnEmptyTranscriptIsAnEmptyReport()
    {
        EtherProbeReport report = EtherProbeParser.Parse(5, []);

        Assert.Empty(report.Sectors);
        Assert.False(report.ReachedTarget);
    }
}
