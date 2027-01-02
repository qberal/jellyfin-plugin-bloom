using System.Xml.Linq;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class MediaWriterTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly List<RemoteFile> _downloads = [];

    public void Dispose() => _dir.Delete(true);

    private string LibDir => Path.Combine(_dir.FullName, "lib");

    private MediaWriter Writer(PeerSyncState state, bool offerVersions = false) => new(
        LibDir,
        "lib/",
        state,
        (file, path, _) =>
        {
            lock (_downloads)
            {
                _downloads.Add(file);
            }

            File.WriteAllText(path, file.Kind);
            return Task.FromResult(true);
        },
        NullLogger.Instance)
    {
        OfferVersions = offerVersions
    };

    private static string Url(CatalogItem item) => "https://friend.example/Bloom/Peer/Stream/" + item.Id + "?p=me&t=" + item.StreamToken;

    private static CatalogItem Movie(string id, string name, int year, string? tmdb = null) => new()
    {
        Id = id,
        Type = "Movie",
        Name = name,
        Year = year,
        Overview = "Un film.",
        StreamToken = "tok" + id,
        ProviderIds = tmdb is null ? [] : new Dictionary<string, string> { ["Tmdb"] = tmdb, ["Imdb"] = "tt" + tmdb },
        Images = [new CatalogImage { Type = "Primary", Tag = "1", Ext = ".jpg" }, new CatalogImage { Type = "Backdrop", Tag = "1", Ext = ".png" }],
        Subtitles = [new CatalogSubtitle { Index = 3, Language = "fre", Ext = ".srt" }, new CatalogSubtitle { Index = 4, Language = "fre", Ext = ".srt", Forced = true }],
        People = [new CatalogPerson { Name = "Jean <Dujardin>", Role = "OSS 117", Type = "Actor" }]
    };

    [Fact]
    public async Task MoviesAreMaterializedAsStrmNfoAndArtwork()
    {
        Text.UseRequestLanguage("en");
        var state = new PeerSyncState();
        var items = new List<CatalogItem> { Movie("aaaaaaaaaaaa", "Le Dîner de cons", 1998, "9421"), Movie("bbbbbbbbbbbb", "What/If: Part?", 2020) };

        var result = await Writer(state).WriteAsync("movies", items, Url, "Alice", null, CancellationToken.None);

        Assert.True(result.Changed);
        Assert.Equal(2, result.Imported);
        var folder = Path.Combine(LibDir, "Le Dîner de cons (1998) [tmdbid-9421]");
        Assert.Equal(Url(items[0]) + "\n", File.ReadAllText(Path.Combine(folder, "Le Dîner de cons (1998) - Alice.strm")));
        Assert.True(File.Exists(Path.Combine(folder, "poster.jpg")));
        Assert.True(File.Exists(Path.Combine(folder, "fanart.png")));
        Assert.True(File.Exists(Path.Combine(folder, "Le Dîner de cons (1998) - Alice.fre.srt")));
        Assert.True(File.Exists(Path.Combine(folder, "Le Dîner de cons (1998) - Alice.fre.forced.srt")));

        var nfo = XDocument.Load(Path.Combine(folder, "Le Dîner de cons (1998) - Alice.nfo"));
        Assert.Equal("movie", nfo.Root!.Name.LocalName);
        Assert.Equal("Le Dîner de cons", nfo.Root.Element("title")!.Value);
        Assert.Equal("9421", nfo.Root.Elements("uniqueid").First(e => (string?)e.Attribute("type") == "tmdb").Value);
        Assert.Equal("Jean <Dujardin>", nfo.Root.Element("actor")!.Element("name")!.Value);
        Assert.Contains(nfo.Root.Elements("tag"), t => t.Value == "Shared by Alice");

        // Unsafe characters never reach the file system, and no provider id falls back to the item id.
        Assert.True(Directory.Exists(Path.Combine(LibDir, "What If Part (2020) [jf-bbbbbbbb]")));
    }

    [Fact]
    public async Task JellyfinCanScanBeforeTheImagesCome()
    {
        var state = new PeerSyncState();
        var writer = Writer(state);
        var movie = Movie("aaaaaaaaaaaa", "Dune", 2021, "1");
        var folder = Path.Combine(LibDir, "Dune (2021) [tmdbid-1]");
        string poster = Path.Combine(folder, "poster.jpg"), backdrop = Path.Combine(folder, "fanart.png");

        var result = await writer.WriteTextAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        await writer.AnnounceImagesAsync(CancellationToken.None);

        // Jellyfin finds the movie with its images, and not with a friend's subtitles that are not there yet.
        Assert.Equal((true, 1, 4), (result.Changed, result.Added, writer.PendingCount));
        Assert.Empty(_downloads);
        Assert.Equal(["Dune (2021) - Alice.nfo", "Dune (2021) - Alice.strm", "fanart.png", "poster.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(MediaWriter.IsPendingImage(poster) && MediaWriter.IsPendingImage(backdrop));
        using (SkiaSharp.SKBitmap portrait = SkiaSharp.SKBitmap.Decode(poster), landscape = SkiaSharp.SKBitmap.Decode(backdrop))
        {
            Assert.Equal((2, 3, 16, 9), (portrait.Width, portrait.Height, landscape.Width, landscape.Height));
        }

        // Interrupted here: the next sync downloads the images, and ends as if it had not been.
        await Writer(state).WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        Assert.Equal(("Primary", "Backdrop"), (File.ReadAllText(poster), File.ReadAllText(backdrop)));
        Assert.Equal(6, Directory.GetFiles(folder).Length);

        var direct = new PeerSyncState();
        Directory.Delete(LibDir, true);
        await Writer(direct).WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        Assert.Equal(direct.Files.OrderBy(f => f.Key), state.Files.OrderBy(f => f.Key));
    }

    [Fact]
    public async Task AFileThatCannotBeReplacedIsLeftToTheNextSync()
    {
        // What Windows does when Jellyfin is reading the poster, here with a folder in its place.
        var state = new PeerSyncState();
        var folder = Path.Combine(LibDir, "Dune (2021) [tmdbid-1]");
        var poster = Path.Combine(folder, "poster.jpg");
        Directory.CreateDirectory(poster);
        File.WriteAllText(Path.Combine(poster, "in use"), string.Empty);

        await Writer(state).WriteAsync("movies", [Movie("aaaaaaaaaaaa", "Dune", 2021, "1")], Url, "Alice", null, CancellationToken.None);

        Assert.Equal("Backdrop", File.ReadAllText(Path.Combine(folder, "fanart.png")));
        Assert.DoesNotContain(state.Files.Keys, k => k.EndsWith("poster.jpg", StringComparison.Ordinal));

        Directory.Delete(poster, true);
        await Writer(state).WriteAsync("movies", [Movie("aaaaaaaaaaaa", "Dune", 2021, "1")], Url, "Alice", null, CancellationToken.None);
        Assert.Equal("Primary", File.ReadAllText(poster));
        Assert.Equal(6, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public async Task AnImageTheFriendCannotGiveIsNoLongerAnnounced()
    {
        var state = new PeerSyncState();
        var writer = new MediaWriter(LibDir, "lib/", state, (_, _, _) => Task.FromResult(false), NullLogger.Instance);
        await writer.WriteTextAsync("movies", [Movie("aaaaaaaaaaaa", "Dune", 2021, "1")], Url, "Alice", null, CancellationToken.None);
        await writer.AnnounceImagesAsync(CancellationToken.None);

        await writer.DownloadAsync(CancellationToken.None);

        Assert.Equal([".nfo", ".strm"], Directory.GetFiles(LibDir, "*", SearchOption.AllDirectories).Select(Path.GetExtension).Order(StringComparer.Ordinal));
        Assert.Equal(2, state.Files.Count);
    }

    [Fact]
    public async Task WhatTheFriendCouldNotIdentifyGetsATitle()
    {
        var state = new PeerSyncState();
        var gentlemen = new CatalogItem { Id = "s1", Type = "Series", Name = "The Gentlemen (Season 2)", Year = 2026, PremiereDate = "2026-01-15", SortName = "Gentlemen (Season 2)" };
        var wire = new CatalogItem { Id = "s2", Type = "Series", Name = "The Wire", Year = 2002, ProviderIds = new() { ["Tvdb"] = "79126" } };
        CatalogItem Episode(string id, string series, int season, int number, string name)
            => new() { Id = id, Type = "Episode", Name = name, SeriesId = series, ParentIndexNumber = season, IndexNumber = number, StreamToken = "t" + id };
        var items = new List<CatalogItem>
        {
            gentlemen,
            Episode("e1", "s1", 2, 1, "The.Gentlemen.S02E01.WEBDL"),
            Episode("e2", "s1", 2, 2, "The.Gentlemen.S02E02.Tiger.Team.2160p.WEB-DL"),
            wire,
            Episode("e3", "s2", 1, 1, "The.Wire.S01E01.The.Target.REMASTERED"),
            Episode("e4", "s2", 1, 2, "A.A.R.M."),
        };

        await Writer(state).WriteAsync("tvshows", items, Url, "Dimitri", null, CancellationToken.None);

        // The series, without the season's year our Jellyfin would look it up with.
        var folder = Path.Combine(LibDir, "The Gentlemen [jf-s1]");
        var show = XDocument.Load(Path.Combine(folder, "tvshow.nfo")).Root!;
        Assert.Equal("The Gentlemen", show.Element("title")!.Value);
        Assert.Null(show.Element("year"));
        Assert.Null(show.Element("premiered"));
        Assert.Null(show.Element("sorttitle"));

        // An episode with no title in its file name gets none: our Jellyfin finds it.
        string? Title(string dir, string file) => XDocument.Load(Path.Combine(LibDir, dir, file)).Root!.Element("title")?.Value;
        Assert.Null(Title("The Gentlemen [jf-s1]/Season 02", "The Gentlemen S02E01 - Dimitri.nfo"));
        Assert.Equal("Tiger Team", Title("The Gentlemen [jf-s1]/Season 02", "The Gentlemen S02E02 - Dimitri.nfo"));
        Assert.Equal("The Target", Title("The Wire (2002) [tvdbid-79126]/Season 01", "The Wire S01E01 - Dimitri.nfo"));
        Assert.Equal("A.A.R.M.", Title("The Wire (2002) [tvdbid-79126]/Season 01", "The Wire S01E02 - Dimitri.nfo"));

        // A movie keeps its year; an identified one keeps its name.
        state = new PeerSyncState();
        var interstellar = Movie("m1", "Interstellar (2014) (2014) [1080p]", 2014);
        var identified = Movie("m2", "Spider-Man: Across the Spider-Verse [Part One]", 2023, "569094");
        await Writer(state).WriteAsync("movies", [interstellar, identified], Url, "Dimitri", null, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(LibDir, "Interstellar (2014) [jf-m1]", "Interstellar (2014) - Dimitri.strm")));
        Assert.Equal("Interstellar", XDocument.Load(Path.Combine(LibDir, "Interstellar (2014) [jf-m1]", "Interstellar (2014) - Dimitri.nfo")).Root!.Element("title")!.Value);
        Assert.True(Directory.Exists(Path.Combine(LibDir, "Spider-Man Across the Spider-Verse [Part One] (2023) [tmdbid-569094]")));
    }

    [Fact]
    public async Task SecondSyncIsIncrementalAndRemovesWhatDisappeared()
    {
        var state = new PeerSyncState();
        var a = Movie("aaaaaaaaaaaa", "A", 2001, "1");
        var b = Movie("bbbbbbbbbbbb", "B", 2002, "2");
        await Writer(state).WriteAsync("movies", [a, b], Url, "Alice", null, CancellationToken.None);
        var downloadsAfterFirst = _downloads.Count;

        // A Jellyfin-written file inside a kept folder must survive.
        File.WriteAllText(Path.Combine(LibDir, "A (2001) [tmdbid-1]", "A (2001)-trickplay.bif"), "x");

        var again = await Writer(state).WriteAsync("movies", [a], Url, "Alice", null, CancellationToken.None);

        Assert.True(again.Changed);
        Assert.Equal(downloadsAfterFirst, _downloads.Count);
        Assert.False(Directory.Exists(Path.Combine(LibDir, "B (2002) [tmdbid-2]")));
        Assert.True(File.Exists(Path.Combine(LibDir, "A (2001) [tmdbid-1]", "A (2001)-trickplay.bif")));
        Assert.DoesNotContain(state.Files.Keys, k => k.Contains("B (2002)", StringComparison.Ordinal));

        var unchanged = await Writer(state).WriteAsync("movies", [a], Url, "Alice", null, CancellationToken.None);
        Assert.False(unchanged.Changed);
    }

    [Fact]
    public async Task ARenamedFriendKeepsItsFileNames()
    {
        Text.UseRequestLanguage("en");
        var state = new PeerSyncState();
        var movie = Movie("aaaaaaaaaaaa", "A", 2001, "1");
        var folder = Path.Combine(LibDir, "A (2001) [tmdbid-1]");
        await Writer(state).WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        var downloadsAfterFirst = _downloads.Count;

        var renamed = await Writer(state).WriteAsync("movies", [movie], Url, "Bob", null, CancellationToken.None);

        // Same files, nothing downloaded again: Jellyfin keeps the items it knows.
        Assert.True(File.Exists(Path.Combine(folder, "A (2001) - Alice.strm")));
        Assert.True(File.Exists(Path.Combine(folder, "A (2001) - Alice.fre.srt")));
        Assert.Empty(Directory.GetFiles(folder, "*Bob*"));
        Assert.Equal(downloadsAfterFirst, _downloads.Count);

        // The tag follows the new name.
        Assert.True(renamed.Changed);
        var nfo = XDocument.Load(Path.Combine(folder, "A (2001) - Alice.nfo"));
        Assert.Contains(nfo.Root!.Elements("tag"), t => t.Value == "Shared by Bob");

        // Once nothing of the friend is left on disk, their items come back under the new name.
        await Writer(state).WriteAsync("movies", [], Url, "Bob", null, CancellationToken.None);
        await Writer(state).WriteAsync("movies", [movie], Url, "Bob", null, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(folder, "A (2001) - Bob.strm")));
        Assert.Empty(Directory.GetFiles(folder, "*Alice*"));
    }

    [Fact]
    public async Task ANameChosenByTheAdminRenamesTheFilesOnce()
    {
        Text.UseRequestLanguage("en");
        var state = new PeerSyncState();
        var movie = Movie("aaaaaaaaaaaa", "A", 2001, "1");
        var folder = Path.Combine(LibDir, "A (2001) [tmdbid-1]");
        await Writer(state).WriteAsync("movies", [movie], Url, "Médiathèque", null, CancellationToken.None);

        // What SyncService.RenameFilesAtNextSyncAsync does when the admin names the friend "Max".
        state.FileLabel = null;
        await Writer(state).WriteAsync("movies", [movie], Url, "Max", null, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(folder, "A (2001) - Max.strm")));
        Assert.Empty(Directory.GetFiles(folder, "*Médiathèque*"));
        Assert.Equal("Max", state.FileLabel);
    }

    [Fact]
    public async Task OwnedMoviesAreSkipped()
    {
        var owned = new OwnedIndex();
        owned.AddMovie(new Dictionary<string, string> { ["Imdb"] = "tt1" });
        var result = await Writer(new PeerSyncState()).WriteAsync("movies", [Movie("aaaaaaaaaaaa", "A", 2001, "1"), Movie("bbbbbbbbbbbb", "B", 2002, "2")], Url, "Alice", owned, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Skipped);
        Assert.False(Directory.Exists(Path.Combine(LibDir, "A (2001) [tmdbid-1]")));
    }

    [Fact]
    public async Task SeriesGetSeasonFoldersAndOnlyMissingEpisodesWhenOwned()
    {
        var series = new CatalogItem { Id = "s1", Type = "Series", Name = "Kaamelott", Year = 2005, ProviderIds = new() { ["Tvdb"] = "79175" }, Images = [new CatalogImage { Type = "Primary", Tag = "1" }] };
        var season = new CatalogItem { Id = "se1", Type = "Season", Name = "Livre I", SeriesId = "s1", IndexNumber = 1, Images = [new CatalogImage { Type = "Primary", Tag = "1" }] };
        CatalogItem Episode(string id, int s, int e) => new() { Id = id, Type = "Episode", Name = "Ep " + e, SeriesId = "s1", ParentIndexNumber = s, IndexNumber = e, StreamToken = "t" + id, Images = [new CatalogImage { Type = "Primary", Tag = "1" }] };
        var orphan = new CatalogItem { Id = "x", Type = "Episode", Name = "Orphan", SeriesId = "unknown", ParentIndexNumber = 1, IndexNumber = 1, StreamToken = "t" };

        var owned = new OwnedIndex();
        owned.AddEpisode(new Dictionary<string, string> { ["Tvdb"] = "79175" }, 1, 1, null);

        var result = await Writer(new PeerSyncState()).WriteAsync("tvshows", [series, season, Episode("e1", 1, 1), Episode("e2", 1, 2), Episode("e3", 2, 1), orphan], Url, "Alice", owned, CancellationToken.None);

        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.Skipped);
        var root = Path.Combine(LibDir, "Kaamelott (2005) [tvdbid-79175]");
        Assert.True(File.Exists(Path.Combine(root, "tvshow.nfo")));
        Assert.True(File.Exists(Path.Combine(root, "poster.jpg")));
        Assert.True(File.Exists(Path.Combine(root, "Season 01", "season.nfo")));
        Assert.True(File.Exists(Path.Combine(root, "Season 01", "poster.jpg")));
        Assert.False(File.Exists(Path.Combine(root, "Season 01", "Kaamelott S01E01 - Alice.strm")));
        Assert.True(File.Exists(Path.Combine(root, "Season 01", "Kaamelott S01E02 - Alice.strm")));
        Assert.True(File.Exists(Path.Combine(root, "Season 01", "Kaamelott S01E02 - Alice-thumb.jpg")));
        Assert.True(File.Exists(Path.Combine(root, "Season 02", "Kaamelott S02E01 - Alice.strm")));

        var nfo = XDocument.Load(Path.Combine(root, "Season 02", "Kaamelott S02E01 - Alice.nfo"));
        Assert.Equal("episodedetails", nfo.Root!.Name.LocalName);
        Assert.Equal("2", nfo.Root.Element("season")!.Value);
        Assert.Equal("1", nfo.Root.Element("episode")!.Value);
        Assert.Equal("Kaamelott", nfo.Root.Element("showtitle")!.Value);
        Assert.Single(Directory.GetDirectories(LibDir));
    }

    [Fact]
    public async Task AMaliciousFriendCannotWriteOutsideItsFolder()
    {
        var evilImage = Movie("aaaaaaaaaaaa", "Evil", 2000, "1");
        evilImage.Images = [new CatalogImage { Type = "Primary", Tag = "1", Ext = "/../../../../escaped.txt" }];
        evilImage.Subtitles = [new CatalogSubtitle { Index = 1, Language = "../../x", Ext = "/../../escaped.sh" }];
        var evilId = Movie("../../../escaped", "Evil2", 2000);
        var evilEpisode = new CatalogItem { Id = "e1", Type = "Episode", Name = "x", SeriesId = "../..", ParentIndexNumber = 1, IndexNumber = 1, StreamToken = "t" };

        var result = await Writer(new PeerSyncState()).WriteAsync("movies", [evilImage, evilId, evilEpisode], Url, "Mallory", null, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        var outside = Directory.GetFiles(_dir.FullName, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(LibDir + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.Empty(outside);
        Assert.True(File.Exists(Path.Combine(LibDir, "Evil (2000) [tmdbid-1]", "poster.jpg")));
        Assert.True(File.Exists(Path.Combine(LibDir, "Evil (2000) [tmdbid-1]", "Evil (2000) - Mallory.x.srt")));
    }

    [Theory]
    [InlineData("Mission: Impossible", "Mission Impossible")]
    [InlineData("  ...  ", "Sans titre")]
    [InlineData("AC/DC\tLive", "AC DC Live")]
    [InlineData("Dr. Strangelove.", "Dr. Strangelove")]
    public void NamesAreSafe(string input, string expected) => Assert.Equal(expected, MediaWriter.SafeName(input));

    [Fact]
    public async Task PostersShowTheFriendName()
    {
        // A plain blue poster, like the ones a friend would send.
        static void WritePoster(string path)
        {
            using var bitmap = new SkiaSharp.SKBitmap(400, 600);
            bitmap.Erase(new SkiaSharp.SKColor(30, 60, 200));
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 95);
            File.WriteAllBytes(path, data.ToArray());
        }

        var downloads = new List<RemoteFile>();
        MediaWriter NewWriter(PeerSyncState state, string? name) => new(
            LibDir,
            "lib/",
            state,
            (file, path, _) =>
            {
                lock (downloads)
                {
                    downloads.Add(file);
                }

                if (file.Kind is "Primary" or "Backdrop")
                {
                    WritePoster(path);
                }
                else
                {
                    File.WriteAllText(path, file.Kind);
                }

                return Task.FromResult(true);
            },
            NullLogger.Instance)
        { Badge = name is null ? null : new BadgeSpec(name, BadgeStyle.Classic, 0x007AFF) };

        var state = new PeerSyncState();
        var movie = Movie("aaaaaaaaaaaa", "Le Grand Test", 2020, "900001");
        await NewWriter(state, "Alice").WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);

        var folder = Path.Combine(LibDir, "Le Grand Test (2020) [tmdbid-900001]");
        SkiaSharp.SKColor Pixel(string file, int x, int y)
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(Path.Combine(folder, file));
            return bitmap.GetPixel(x, y);
        }

        // The badge darkens the bottom centre of the poster (the row through its middle); the rest is untouched.
        byte Darkest(string file, int y) => Enumerable.Range(100, 200).Min(x => Pixel(file, x, y).Blue);
        Assert.True(Darkest("poster.jpg", 552) < 120, "badge expected at the bottom of the poster");
        Assert.InRange(Pixel("poster.jpg", 30, 32).Blue, 185, 215);
        Assert.InRange(Pixel("poster.jpg", 200, 300).Blue, 185, 215);
        Assert.True(Darkest("fanart.png", 552) > 185, "backdrops are left alone");

        // Turning the badge off fetches the original poster again; nothing else is downloaded.
        downloads.Clear();
        await NewWriter(state, null).WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        Assert.Equal(["Primary"], downloads.Select(d => d.Kind));
        Assert.True(Darkest("poster.jpg", 552) > 185, "original poster expected");
    }

    [Fact]
    public async Task ACopySeveralFriendsHaveNamesThemAllOnItsBadge()
    {
        string? shared = null;
        var videos = new List<string>();
        var downloads = new List<RemoteFile>();
        MediaWriter NewWriter(PeerSyncState state, string library) => new(
            Path.Combine(_dir.FullName, library),
            library + "/",
            state,
            (file, path, _) =>
            {
                downloads.Add(file);
                File.WriteAllText(path, file.Kind);
                return Task.FromResult(true);
            },
            NullLogger.Instance)
        {
            Badge = new BadgeSpec("Alice", BadgeStyle.Glass, 0x007AFF),
            SharedLabel = video =>
            {
                videos.Add(video);
                return shared;
            }
        };

        var state = new PeerSyncState();
        var movie = Movie("aaaaaaaaaaaa", "Conclave", 2024, "974576");
        var series = new CatalogItem
        {
            Id = "s1", Type = "Series", Name = "Kaamelott", Year = 2005, ProviderIds = new() { ["Tvdb"] = "79175" },
            Images = [new CatalogImage { Type = "Primary", Tag = "1", Ext = ".jpg" }]
        };
        var episode = new CatalogItem
        {
            Id = "e1", Type = "Episode", Name = "Ep 1", SeriesId = "s1", ParentIndexNumber = 1, IndexNumber = 1, StreamToken = "te1",
            Images = [new CatalogImage { Type = "Primary", Tag = "1", Ext = ".jpg" }]
        };
        await NewWriter(state, "films").WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        await NewWriter(state, "series").WriteAsync("tvshows", [series, episode], Url, "Alice", null, CancellationToken.None);
        Assert.Equal(
            ["Conclave (2024) [tmdbid-974576]/Conclave (2024) - Alice", "Kaamelott (2005) [tvdbid-79175]", "Kaamelott (2005) [tvdbid-79175]/Season 01/Kaamelott S01E01 - Alice"],
            videos);
        Assert.Contains(state.Files, f => f.Key.EndsWith("/poster.jpg", StringComparison.Ordinal) && f.Value.EndsWith(":Alice", StringComparison.Ordinal));

        // Once Carol has them too, the posters (the series' too) and the episode image are fetched again and drawn with
        // both names; nothing else.
        shared = "Alice · Carol";
        downloads.Clear();
        await NewWriter(state, "films").WriteAsync("movies", [movie], Url, "Alice", null, CancellationToken.None);
        await NewWriter(state, "series").WriteAsync("tvshows", [series, episode], Url, "Alice", null, CancellationToken.None);
        Assert.Equal(["Alice · Carol", "Alice · Carol", "Alice · Carol"], downloads.Select(d => d.Badge?.Label));
        Assert.Equal([0x007AFFu, 0x007AFFu, 0x007AFFu], downloads.Select(d => d.Badge!.Color));
        Assert.Contains(state.Files, f => f.Key.EndsWith("/poster.jpg", StringComparison.Ordinal) && f.Value.EndsWith(":Alice · Carol", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new[] { "Alice" }, "Alice")]
    [InlineData(new[] { "Quentin", "Alix" }, "Quentin · Alix")]
    [InlineData(new[] { "Quentin", "Alix", "Simon" }, "Quentin · Alix +1")]
    [InlineData(new[] { "Le serveur de Jean-Michel", "Alix" }, "Le serveur de… +1")]
    [InlineData(new[] { "Le serveur de Jean-Michel" }, "Le serveur de Jea…")]
    [InlineData(new[] { "Alice", "  ", "Bruno  Lee" }, "Alice · Bruno Lee")]
    public void SeveralFriendsFitInOneBadge(string[] names, string expected)
    {
        Assert.Equal(expected, PosterBadge.GroupLabel(names));
        Assert.True(new System.Globalization.StringInfo(PosterBadge.GroupLabel(names)).LengthInTextElements <= 18);
    }

    [Fact]
    public void SharedCopiesTellWhichFriendsToDrawAgain()
    {
        var paths = new FederationPaths(_dir.FullName);
        var shared = new SharedCopies(paths, NullLogger<SharedCopies>.Instance);
        string? Name(string id) => id switch { "alice" => "Alice", "carol" => "Carol", _ => null };
        const string AliceCopy = "alice/lib/Conclave (2024) [tmdbid-974576]/Conclave (2024) - Alice 1080p";
        const string CarolCopy = "carol/lib/Conclave (2024) [tmdbid-974576]/Conclave (2024) - Carol 4K";

        var changed = shared.Replace(new Dictionary<string, List<string>> { [AliceCopy] = ["carol", "alice"], [CarolCopy] = ["carol", "alice"] });

        Assert.Equal(["alice", "carol"], changed.Order(StringComparer.Ordinal));
        Assert.Equal("Carol · Alice", shared.Label(AliceCopy, Name));
        Assert.Null(shared.Label("alice/lib/Other/Other - Alice", Name));

        // Remembered across restarts; the same groups change nothing.
        var reloaded = new SharedCopies(paths, NullLogger<SharedCopies>.Instance);
        Assert.Equal("Carol · Alice", reloaded.Label(CarolCopy, Name));
        Assert.Empty(reloaded.Replace(new Dictionary<string, List<string>> { [AliceCopy] = ["carol", "alice"], [CarolCopy] = ["carol", "alice"] }));

        // Carol no longer has it: Alice's poster goes back to her name alone. A friend who is gone is not named.
        Assert.Equal(["alice", "carol"], reloaded.Replace(new Dictionary<string, List<string>>()).Order(StringComparer.Ordinal));
        Assert.Null(reloaded.Label(AliceCopy, Name));
        reloaded.Replace(new Dictionary<string, List<string>> { [AliceCopy] = ["gone", "alice"] });
        Assert.Null(reloaded.Label(AliceCopy, Name));
    }

    [Theory]
    [MemberData(nameof(AllStyles))]
    public void EveryBadgeStyleDrawsOnPostersAndEpisodeImages(BadgeStyle style)
    {
        foreach (var (width, height) in new[] { (400, 600), (640, 360) })
        {
            using var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
            using (var canvas = new SkiaSharp.SKCanvas(bitmap))
            using (var shader = SkiaSharp.SKShader.CreateLinearGradient(new SkiaSharp.SKPoint(0, 0), new SkiaSharp.SKPoint(width, height), [new SkiaSharp.SKColor(200, 60, 40), new SkiaSharp.SKColor(30, 80, 200)], SkiaSharp.SKShaderTileMode.Clamp))
            using (var paint = new SkiaSharp.SKPaint { Shader = shader })
            {
                canvas.DrawRect(0, 0, width, height, paint);
            }

            var before = bitmap.Bytes;
            PosterBadge.Draw(bitmap, new BadgeSpec("Médiathèque", style, PosterBadge.FriendColor("dcf93515c784a43228f3f0945d2dd505")));
            var after = bitmap.Bytes;
            var changed = before.Zip(after).Count(p => p.First != p.Second);
            Assert.True(changed > before.Length / 400, $"{style} {width}x{height}: badge expected ({changed} bytes changed)");
        }
    }

    public static TheoryData<BadgeStyle> AllStyles()
    {
        var data = new TheoryData<BadgeStyle>();
        foreach (var style in Enum.GetValues<BadgeStyle>())
        {
            data.Add(style);
        }

        return data;
    }

    [Fact]
    public void BadgeStylesAndColoursAreStable()
    {
        Assert.Equal(BadgeStyle.Glass, PosterBadge.ParseStyle(null));
        Assert.Equal(BadgeStyle.Glass, PosterBadge.ParseStyle("nonsense"));
        Assert.Equal(BadgeStyle.Ribbon, PosterBadge.ParseStyle("ribbon"));
        Assert.Equal(PosterBadge.FriendColor("abc"), PosterBadge.FriendColor("abc"));

        // Changing the style or the name means drawing the posters again.
        var glass = new RemoteFile("1", "Primary", "t", new BadgeSpec("Alice", BadgeStyle.Glass, 0x007AFF)).StateTag;
        Assert.NotEqual(glass, new RemoteFile("1", "Primary", "t", new BadgeSpec("Alice", BadgeStyle.Ribbon, 0x007AFF)).StateTag);
        Assert.NotEqual(glass, new RemoteFile("1", "Primary", "t", new BadgeSpec("Alicia", BadgeStyle.Glass, 0x007AFF)).StateTag);
    }

    [Fact]
    public void LongFriendNamesAreShortened()
    {
        Assert.Equal("Alice", PosterBadge.Shorten("  Alice "));
        Assert.Equal("Le serveur de Jea…", PosterBadge.Shorten("Le serveur de Jean-Michel"));
        Assert.Equal(18, PosterBadge.Shorten("Le serveur de Jean-Michel").Length);
    }

    [Fact]
    public async Task AnotherVersionOfAMovieWeOwnIsImportedButNotTheSameFile()
    {
        var owned = new OwnedIndex();
        owned.AddMovie(new Dictionary<string, string> { ["Tmdb"] = "1" }, 1_000);
        owned.AddMovie(new Dictionary<string, string> { ["Tmdb"] = "2" }, 2_000);
        var sameFile = Movie("aaaaaaaaaaaa", "A", 2001, "1");
        sameFile.Size = 1_000;
        var better = Movie("bbbbbbbbbbbb", "B", 2002, "2");
        better.Size = 8_000;
        better.Width = 3840;
        better.Height = 1600;
        better.VideoRange = "HDR10";

        var result = await Writer(new PeerSyncState(), offerVersions: true).WriteAsync("movies", [sameFile, better], Url, "Alice", owned, CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Versions);
        Assert.Equal(1, result.Skipped);
        Assert.False(Directory.Exists(Path.Combine(LibDir, "A (2001) [tmdbid-1]")));
        Assert.True(File.Exists(Path.Combine(LibDir, "B (2002) [tmdbid-2]", "B (2002) - Alice 4K HDR.strm")));

        // Without versions, a movie we own is never imported.
        var off = await Writer(new PeerSyncState()).WriteAsync("movies", [sameFile, better], Url, "Alice", owned, CancellationToken.None);
        Assert.Equal(0, off.Imported);
        Assert.Equal(2, off.Skipped);
    }

    [Fact]
    public void OwnedMoviesAreComparedFileByFile()
    {
        var owned = new OwnedIndex();
        owned.AddMovie(new Dictionary<string, string> { ["Imdb"] = "tt1" }, 4_000_000_000);
        owned.AddMovie(new Dictionary<string, string> { ["Imdb"] = "tt1" }, 1_500_000_000);
        CatalogItem Copy(long? size, string imdb = "tt1") => new() { Id = "x", Type = "Movie", Size = size, ProviderIds = new() { ["Imdb"] = imdb } };

        Assert.Equal(OwnedMatch.SameFile, owned.MatchMovie(Copy(1_500_000_000)));
        Assert.Equal(OwnedMatch.OtherVersion, owned.MatchMovie(Copy(9_000_000_000)));
        Assert.Equal(OwnedMatch.SameFile, owned.MatchMovie(Copy(null)));
        Assert.Equal(OwnedMatch.None, owned.MatchMovie(Copy(1_500_000_000, "tt2")));
    }

    [Theory]
    [InlineData(3840, 2160, "HDR10", "Alice 4K HDR")]
    [InlineData(3840, 1600, "DOVIWithHDR10", "Alice 4K DV")]
    [InlineData(1920, 800, "SDR", "Alice 1080p")]
    [InlineData(1280, 720, null, "Alice 720p")]
    [InlineData(720, 576, "HDR10Plus", "Alice SD HDR10+")]
    [InlineData(null, null, null, "Alice")]
    public void VersionsAreLabelledByFriendAndQuality(int? width, int? height, string? range, string expected)
        => Assert.Equal(expected, MediaWriter.VersionLabel("Alice", new CatalogItem { Width = width, Height = height, VideoRange = range }));

    [Fact]
    public async Task EpisodesWeOwnInAnotherQualityBecomeVersions()
    {
        var tvdb = new Dictionary<string, string> { ["Tvdb"] = "79175" };
        var owned = new OwnedIndex();
        owned.AddEpisode(tvdb, 1, 1, null, 100);    // same file as the friend's
        owned.AddEpisode(tvdb, 1, 2, null, 200);    // the friend has it in 1080p
        owned.AddEpisode(tvdb, 1, 3, null, 300);    // the friend has E03-E04 in one file
        owned.AddEpisode(tvdb, 1, 5, 6, 500);       // we have E05-E06 in one file

        var series = new CatalogItem { Id = "s1", Type = "Series", Name = "Kaamelott", Year = 2005, ProviderIds = new() { ["Tvdb"] = "79175" } };
        CatalogItem Episode(string id, int e, long size, int? end = null) => new()
        {
            Id = id, Type = "Episode", Name = "Ep " + e, SeriesId = "s1", ParentIndexNumber = 1, IndexNumber = e, IndexNumberEnd = end,
            Size = size, Width = 1920, Height = 1080, StreamToken = "t" + id
        };
        var items = new List<CatalogItem> { series, Episode("e1", 1, 100), Episode("e2", 2, 999), Episode("e3", 3, 999, 4), Episode("e5", 5, 999), Episode("e7", 7, 999) };

        var result = await Writer(new PeerSyncState(), offerVersions: true).WriteAsync("tvshows", items, Url, "Alice", owned, CancellationToken.None);

        var season = Path.Combine(LibDir, "Kaamelott (2005) [tvdbid-79175]", "Season 01");
        Assert.Equal(2, result.Imported);
        Assert.Equal(1, result.Versions);
        Assert.Equal(3, result.Skipped);
        Assert.Equal(
            ["Kaamelott S01E02 - Alice 1080p.strm", "Kaamelott S01E07 - Alice 1080p.strm"],
            Directory.GetFiles(season, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // Without versions, only the missing episode comes in.
        var off = await Writer(new PeerSyncState()).WriteAsync("tvshows", items, Url, "Alice", owned, CancellationToken.None);
        Assert.Equal(1, off.Imported);
        Assert.Equal(4, off.Skipped);
    }
}

internal static class MediaWriterExtensions
{
    /// <summary>A whole sync of the library: its files, then its images.</summary>
    public static async Task<LibraryWriteResult> WriteAsync(this MediaWriter writer, string collectionType, IReadOnlyList<CatalogItem> items, Func<CatalogItem, string> streamUrl, string peerName, OwnedIndex? owned, CancellationToken cancellationToken)
    {
        await writer.WriteTextAsync(collectionType, items, streamUrl, peerName, owned, cancellationToken);
        await writer.DownloadAsync(cancellationToken);
        return writer.Result;
    }
}
