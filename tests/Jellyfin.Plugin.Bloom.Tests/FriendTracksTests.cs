using System.Reflection;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

/// <summary>
/// Asks for the subtitles and fonts of movies the way Jellyfin's controllers do.
/// </summary>
public sealed class FriendTracksTests : IDisposable
{
    private const int Subtitle = 3;
    private const int Font = 4;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-tracks-" + Guid.NewGuid().ToString("N"));
    private readonly Movie _movie;
    private readonly Movie _ours;
    private readonly Movie _otherVersion;
    private readonly JellyfinStub _jellyfin;
    private readonly FriendTracks _tracks;
    private readonly IAttachmentExtractor _extractor;
    private readonly FontsStub _fonts;

    public FriendTracksTests()
    {
        var paths = new FederationPaths(_root);
        var store = new FederationStore(paths, null, NullLogger<FederationStore>.Instance);
        _movie = FriendMovie(paths, "Dune (2021) - Alice 4K");
        _otherVersion = FriendMovie(paths, "Dune (2021) - Alice 1080p");
        _ours = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(_root, "library", "Ours.mkv"), DateLastRefreshed = DateTime.UtcNow };

        var library = DispatchProxy.Create<ILibraryManager, JellyfinStub>();
        ((JellyfinStub)library).Movies = [_movie, _otherVersion, _ours];
        var sources = DispatchProxy.Create<IMediaSourceManager, JellyfinStub>();
        _jellyfin = (JellyfinStub)sources;
        _jellyfin.Sources = [Source(_movie), Source(_otherVersion), Source(_ours)];

        _extractor = DispatchProxy.Create<IAttachmentExtractor, FontsStub>();
        _fonts = (FontsStub)_extractor;
        _tracks = new FriendTracks(new CatalogService(library, store, null!, NullLogger<CatalogService>.Instance), library, sources, NullLogger<FriendTracks>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void SubtitleOfAMovieBeingPlayedIsNotAnalysedAgain()
    {
        var item = AskSubtitle(_movie, _movie);

        // What Jellyfin checks to decide whether to analyse a file.
        Assert.False(item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(item.GetMediaSources(false)[0].MediaStreams, s => s.Type == MediaStreamType.Video);

        // The same file, with the numbers the app got.
        var source = Assert.Single(item.GetMediaSources(false));
        Assert.Same(_jellyfin.Sources[0], source);
        Assert.Equal(_movie.Id, item.Id);
    }

    [Fact]
    public void OurOwnMoviesAreLeftToJellyfin()
    {
        _jellyfin.SourcesAsked = () => Assert.Fail("Nothing to look up");

        Assert.Same(_ours, AskSubtitle(_ours, _ours));
        Assert.Same(_ours, AskFont(_ours, _ours).Item);
        Assert.Equal(0, _fonts.Extractions);
    }

    [Fact]
    public void FileThatWasNeverAnalysedIsAnalysed()
    {
        // What Bloom gives Jellyfin from the friend's catalog.
        _jellyfin.Sources[0].MediaStreams.First(s => s.Type == MediaStreamType.Video).TimeBase = null;

        Assert.Same(_movie, AskSubtitle(_movie, _movie));
        Assert.Same(_movie, AskFont(_movie, _movie).Item);
    }

    [Fact]
    public void FileAnalysedLongAgoIsAnalysedAgain()
    {
        _movie.DateLastRefreshed = DateTime.UtcNow.AddHours(-25);

        Assert.Same(_movie, AskSubtitle(_movie, _movie));
        Assert.Same(_movie, AskFont(_movie, _movie).Item);
    }

    [Fact]
    public void VersionsAreNotMixedUp()
    {
        // The app plays another version of the movie it shows.
        var source = Assert.Single(AskSubtitle(_movie, _otherVersion).GetMediaSources(false));
        Assert.Equal(_otherVersion.Id.ToString("N"), source.Id);

        // That one was never analysed, even if the first one was.
        _otherVersion.DateLastRefreshed = default;
        Assert.Same(_movie, AskSubtitle(_movie, _otherVersion));

        // A friend's version of one of our movies.
        Assert.Single(AskSubtitle(_ours, _movie).GetMediaSources(false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an id")]
    [InlineData("00000000000000000000000000000000")]
    public void UnknownVersionIsLeftToJellyfin(string source)
    {
        object?[] args = [_movie, source, Subtitle, "vtt", 0L, 0L, false, CancellationToken.None];

        Assert.Null(_tracks.BeforeSubtitle(nameof(ISubtitleEncoder.GetSubtitles), args));
        Assert.Same(_movie, args[0]);
    }

    [Fact]
    public async Task FontsAreExtractedTogether()
    {
        var (item, before) = AskFont(_movie, _movie);

        await before!;
        Assert.Equal(1, _fonts.Extractions);
        Assert.Same(_jellyfin.Sources[0], Assert.Single(item.GetMediaSources(false)));
    }

    [Fact]
    public async Task FontsThatCannotBeExtractedTogetherAreStillAskedOneByOne()
    {
        _fonts.Fails = true;

        var (item, before) = AskFont(_movie, _movie);

        await before!;
        Assert.NotSame(_movie, item);
    }

    [Fact]
    public void FontThatAScanForgotIsLeftToJellyfin()
    {
        _jellyfin.Sources[0].MediaAttachments = [];

        var (item, before) = AskFont(_movie, _movie);

        Assert.Null(before);
        Assert.Same(_movie, item);
    }

    private static Movie FriendMovie(FederationPaths paths, string name) => new()
    {
        Id = Guid.NewGuid(),
        Path = Path.Combine(paths.DefaultMediaRoot, "alice", "films", "Dune (2021)", name + ".strm"),
        IsShortcut = true,
        DateLastRefreshed = DateTime.UtcNow
    };

    private static MediaSourceInfo Source(Movie movie) => new()
    {
        Id = movie.Id.ToString("N"),
        Path = movie.IsShortcut ? "http://alice/Bloom/Peer/Stream/" + movie.Id.ToString("N") + "?p=bob&t=token" : movie.Path,
        Protocol = movie.IsShortcut ? MediaProtocol.Http : MediaProtocol.File,
        MediaStreams =
        [
            new() { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Codec = "subrip", Path = "/friend/Dune.eng.srt" },
            new() { Type = MediaStreamType.Video, Index = 1, Codec = "hevc", TimeBase = "1/1000" },
            new() { Type = MediaStreamType.Audio, Index = 2, Codec = "eac3", Language = "eng" },
            new() { Type = MediaStreamType.Subtitle, Index = Subtitle, Codec = "ass", Language = "fre" }
        ],
        MediaAttachments = [new() { Index = Font, FileName = "font.ttf", Codec = "ttf" }]
    };

    private BaseItem AskSubtitle(Movie item, Movie version)
    {
        object?[] args = [item, version.Id.ToString("N"), Subtitle, "vtt", 0L, 0L, false, CancellationToken.None];
        Assert.Null(_tracks.BeforeSubtitle(nameof(ISubtitleEncoder.GetSubtitles), args));
        return (BaseItem)args[0]!;
    }

    private (BaseItem Item, Task? Before) AskFont(Movie item, Movie version)
    {
        object?[] args = [item, version.Id.ToString("N"), Font, CancellationToken.None];
        var before = _tracks.BeforeFont(_extractor, nameof(IAttachmentExtractor.GetAttachment), args);
        return ((BaseItem)args[0]!, before);
    }

    public class JellyfinStub : DispatchProxy
    {
        public IReadOnlyList<Movie> Movies { get; set; } = [];

        public IReadOnlyList<MediaSourceInfo> Sources { get; set; } = [];

        public Action? SourcesAsked { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILibraryManager.GetItemById))
            {
                return Movies.FirstOrDefault(m => m.Id == (Guid)args![0]!);
            }

            Assert.Equal(nameof(IMediaSourceManager.GetStaticMediaSources), targetMethod?.Name);
            SourcesAsked?.Invoke();
            return Sources;
        }
    }

    public class FontsStub : DispatchProxy
    {
        public int Extractions { get; private set; }

        public bool Fails { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IAttachmentExtractor.ExtractAllAttachments), targetMethod?.Name);
            Extractions++;
            return Fails ? Task.FromException(new InvalidOperationException("ffmpeg failed")) : Task.CompletedTask;
        }
    }
}
