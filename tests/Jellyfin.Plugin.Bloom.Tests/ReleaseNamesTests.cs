using Jellyfin.Plugin.Bloom.Services;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

// Names taken from friends' libraries as Jellyfin shows them when it could not identify a file.
public sealed class ReleaseNamesTests
{
    [Theory]
    [InlineData("Chernobyl COMPLETE Season 1", null, "Chernobyl", null)]
    [InlineData("The Gentlemen (Season 2)", 2026, "The Gentlemen", null)]
    [InlineData("The Wire S01", null, "The Wire", null)]
    [InlineData("Breaking.Bad.S01.1080p.BluRay.x264-GROUP", null, "Breaking Bad", null)]
    [InlineData("Kaamelott.S01E01.Heat.FRENCH", null, "Kaamelott", null)]
    [InlineData("Dark Saisons 1 à 3 MULTi 1080p", null, "Dark", null)]
    [InlineData("The Office (2005)", null, "The Office", 2005)]
    [InlineData("Andor", 2022, "Andor", 2022)]
    [InlineData("Your Friends & Neighbors", 2025, "Your Friends & Neighbors", 2025)]
    [InlineData("Max", null, "Max", null)]
    public void UnidentifiedSeriesAreNamedAfterTheSeries(string name, int? year, string expected, int? expectedYear)
        => Assert.Equal((expected, expectedYear), ReleaseNames.Clean(name, year, series: true));

    [Theory]
    [InlineData("Interstellar (2014) (2014) [1080p]", 2014, "Interstellar", 2014)]
    [InlineData("Koh-Lanta.S34E11.FRENCH.TF1P", 2026, "Koh-Lanta S34E11", 2026)]
    [InlineData("L.amour.est.dans.le.pre", 2005, "L amour est dans le pre", 2005)]
    [InlineData("Dance Machine - Best Of 1 (VHSRIP)", null, "Dance Machine - Best Of 1", null)]
    [InlineData("Fun Radio Ibiza Experience - L'intégrale du 21 octobre [x850rr2]", null, "Fun Radio Ibiza Experience - L'intégrale du 21 octobre", null)]
    [InlineData("Interstella 5555 - De Geniale Transmediale Interpreter van Daft Punk’s Concept Album Discovery (2025)", 2025, "Interstella 5555 - De Geniale Transmediale Interpreter van Daft Punk’s Concept Album Discovery", 2025)]
    [InlineData("Inception.2010.1080p.BluRay.x264-GRP", null, "Inception", 2010)]
    [InlineData("Le_Diner_de_cons_1998_DVDRip", null, "Le Diner de cons", 1998)]
    [InlineData("Blade Runner 2049", null, "Blade Runner 2049", null)]
    [InlineData("Wonder Woman 1984", null, "Wonder Woman 1984", null)]
    [InlineData("2001 A Space Odyssey", 1968, "2001 A Space Odyssey", 1968)]
    [InlineData("The Web", null, "The Web", null)]
    [InlineData("Mr. Robot", null, "Mr. Robot", null)]
    [InlineData("[1080p]", null, "[1080p]", null)]
    public void UnidentifiedMoviesLoseWhatTheFileNameAdds(string name, int? year, string expected, int? expectedYear)
        => Assert.Equal((expected, expectedYear), ReleaseNames.Clean(name, year, series: false));

    [Theory]
    [InlineData("The.Wire.S01E01.The.Target.REMASTERED", "The Target")]
    [InlineData("Dix.pour.cent.S01E01.Cecile.FRENCH.AD.1080p.NF.WEB.H265-THESYNDiCATE", "Cecile")]
    [InlineData("Desperate Housewives - S02E24 - Remember (2) SDTV", "Remember (2)")]
    [InlineData("Pretty Little Liars - S04E00 - A LiArs Guide to Rosewood VOSTFR 1080p AMZN WEB-DL x265 NoTag", "A LiArs Guide to Rosewood")]
    [InlineData("Friends (1994) - S04E24 - The One With Ross's Wedding (2) (1080p BluRay x265 Silence)", "The One With Ross's Wedding (2)")]
    [InlineData("Friends - S07E24 - The One With Chandler And Monica's Wedding (2)", "The One With Chandler And Monica's Wedding (2)")]
    [InlineData("show_s01e02_le_pilote", "le pilote")]
    [InlineData("The.Gentlemen.S02E01.WEBDL", null)]
    [InlineData("Desperate.Housewives.S07E23.1080p.MULTi.WEB-DL.AvALoN", null)]
    [InlineData("Chernobyl.S01E01.1.23.45", null)]
    [InlineData("Show S01E01E02", null)]
    public void EpisodesNamedAfterTheirFileKeepOnlyTheirTitle(string name, string? expected)
        => Assert.Equal(expected, ReleaseNames.EpisodeTitle(name));

    [Theory]
    [InlineData("A.A.R.M.")]
    [InlineData("D.A.B")]
    [InlineData("L'I.O.C")]
    [InlineData("The Web")]
    [InlineData("Max")]
    [InlineData("Pilot (Extended)")]
    [InlineData("")]
    public void RealEpisodeTitlesAreKept(string name) => Assert.Equal(name, ReleaseNames.EpisodeTitle(name));
}
