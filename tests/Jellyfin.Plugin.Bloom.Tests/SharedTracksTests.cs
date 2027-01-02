using System.Reflection;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

/// <summary>
/// Takes subtitles out of our files for a friend.
/// </summary>
public sealed class SharedTracksTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-shared-" + Guid.NewGuid().ToString("N"));
    private readonly JellyfinStub _jellyfin;
    private readonly SharedTracks _shared;
    private readonly Movie _movie;

    public SharedTracksTests()
    {
        Directory.CreateDirectory(_root);
        var encoder = DispatchProxy.Create<ISubtitleEncoder, JellyfinStub>();
        var sources = DispatchProxy.Create<IMediaSourceManager, JellyfinStub>();
        var paths = DispatchProxy.Create<IPathManager, JellyfinStub>();
        _jellyfin = (JellyfinStub)encoder;
        _jellyfin.Root = ((JellyfinStub)paths).Root = _root;
        ((JellyfinStub)sources).Sources = Sources;
        _shared = new SharedTracks(sources, encoder, paths, NullLogger<SharedTracks>.Instance);
        _movie = Movie("Dune");
    }

    /// <summary>Gets what Jellyfin knows of a file: a subtitle next to it, then its streams. Read from the database each time.</summary>
    private static Func<Movie, MediaSourceInfo> Sources => movie => new MediaSourceInfo
    {
        Id = movie.Id.ToString("N"),
        Path = movie.Path,
        Protocol = MediaProtocol.File,
        VideoType = VideoType.VideoFile,
        MediaStreams =
        [
            new() { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Codec = "subrip", Path = "/media/Dune.srt", SupportsExternalStream = true },
            new() { Type = MediaStreamType.Video, Index = 1, Codec = "hevc" },
            new() { Type = MediaStreamType.Audio, Index = 2, Codec = "eac3", Language = "eng" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "eng", SupportsExternalStream = true },
            new() { Type = MediaStreamType.Subtitle, Index = 4, Codec = "ass", Language = "fre", SupportsExternalStream = true },
            new() { Type = MediaStreamType.Subtitle, Index = 5, Codec = "dvb_teletext", Language = "fre" },
            new() { Type = MediaStreamType.Subtitle, Index = 6, Codec = "pgssub", Language = "eng", SupportsExternalStream = true }
        ]
    };

    private string Tracks => TrackDetails.Fingerprint(Sources(_movie).MediaStreams)!;

    public void Dispose()
    {
        _shared.Dispose();
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task AllTextIsExtractedInOneReading()
    {
        Assert.Equal((true, Extracted(_movie, "3.srt")), await GetAsync(2));
        Assert.Equal((true, Extracted(_movie, "4.ass")), await GetAsync(3));
        Assert.Equal(1, _jellyfin.Readings);

        // Pictures take space on our disk: only when a friend wants them.
        Assert.False(File.Exists(Extracted(_movie, "6.sup")));
        Assert.Equal((true, Extracted(_movie, "6.sup")), await GetAsync(5));
        Assert.Equal(2, _jellyfin.Readings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(-1)]
    public async Task OnlySubtitlesInsideTheFileAreGiven(int index)
    {
        // The video, the audio, a subtitle that Jellyfin cannot extract, or nothing at all.
        Assert.Equal((true, null), await GetAsync(index));
        Assert.Equal(0, _jellyfin.Readings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public async Task FriendWhoKnowsOtherTracksGetsNothing(string? tracks)
    {
        Assert.Equal((true, null), await _shared.GetAsync(_movie, 2, tracks, Long, CancellationToken.None));
        Assert.Equal(0, _jellyfin.Readings);
    }

    [Fact]
    public async Task ReplacedFileIsNotReadUntilJellyfinKnowsIt()
    {
        var files = DispatchProxy.Create<IFileSystem, JellyfinStub>();
        ((JellyfinStub)files).Modified = DateTime.UtcNow;
        var before = BaseItem.FileSystem;
        BaseItem.FileSystem = files;
        try
        {
            _movie.DateModified = DateTime.UtcNow.AddDays(-1);
            Assert.Equal((true, null), await GetAsync(2));

            _movie.DateModified = ((JellyfinStub)files).Modified;
            Assert.NotNull((await GetAsync(2)).Path);
        }
        finally
        {
            BaseItem.FileSystem = before;
        }

        File.Delete(_movie.Path);
        Assert.Equal((true, null), await GetAsync(2));
    }

    [Fact]
    public async Task LongExtractionGoesOnAndIsSharedByAll()
    {
        _jellyfin.Hold();
        using var closed = new CancellationTokenSource();
        var left = _shared.GetAsync(_movie, 2, Tracks, Long, closed.Token);
        await closed.CancelAsync();
        Assert.Equal((false, null), await left);
        Assert.Equal((false, null), await GetAsync(2, TimeSpan.Zero));

        // Five people, two languages.
        var people = Enumerable.Range(0, 5).Select(i => GetAsync(2 + (i % 2))).ToList();
        _jellyfin.Release();

        Assert.All(await Task.WhenAll(people), answer => Assert.NotNull(answer.Path));
        Assert.Equal(1, _jellyfin.Readings);
    }

    [Fact]
    public async Task OnlyTwoFilesAreReadAtOnce()
    {
        _jellyfin.Hold();
        var movies = Enumerable.Range(0, 12).Select(i => Movie("Movie " + i)).ToList();
        Assert.All(await Task.WhenAll(movies.Select(m => _shared.GetAsync(m, 2, Tracks, TimeSpan.FromMilliseconds(200), CancellationToken.None))), answer => Assert.False(answer.Ready));
        Assert.True(SpinWait.SpinUntil(() => _jellyfin.Readings == 2, Long));

        // The next ones in line follow, the last ones have to ask again.
        _jellyfin.Release();
        Assert.All(await Task.WhenAll(movies.Select(m => _shared.GetAsync(m, 2, Tracks, Long, CancellationToken.None))), answer => Assert.NotNull(answer.Path));
        Assert.Equal(12, _jellyfin.Readings);
        Assert.Equal(2, _jellyfin.MostAtOnce);
    }

    [Fact]
    public async Task SubtitleIsExtractedAloneWhenAnotherOneFails()
    {
        _jellyfin.Broken = 4;

        Assert.NotNull((await GetAsync(2)).Path);
        Assert.Equal((true, null), await GetAsync(3));
    }

    [Fact]
    public async Task UnfinishedSubtitleIsNotGiven()
    {
        // Jellyfin was stopped in the middle: the start of the file is there, without what it writes last.
        var path = Extracted(_movie, "3.srt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "half of");

        Assert.Equal((true, path), await GetAsync(2));
        Assert.Equal("whole subtitle", await File.ReadAllTextAsync(path));
    }

    private Movie Movie(string name)
    {
        var path = Path.Combine(_root, name + ".mkv");
        File.WriteAllText(path, "movie");
        return new Movie { Id = Guid.NewGuid(), Path = path };
    }

    private string Extracted(Movie movie, string name) => Path.Combine(_root, movie.Id.ToString("N"), name);

    private Task<(bool Ready, string? Path)> GetAsync(int index, TimeSpan? wait = null) => _shared.GetAsync(_movie, index, Tracks, wait ?? Long, CancellationToken.None);

    /// <summary>Extracts like Jellyfin: what is not there yet, in one reading, and nothing is finished if one fails.</summary>
    public class JellyfinStub : DispatchProxy
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource? _held;
        private int _now;

        public string Root { get; set; } = string.Empty;

        public Func<Movie, MediaSourceInfo>? Sources { get; set; }

        public DateTime Modified { get; set; }

        public int? Broken { get; set; }

        public int Readings { get; private set; }

        public int MostAtOnce { get; private set; }

        public void Hold() => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _held!.SetResult();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IMediaSourceManager.GetStaticMediaSources) => new[] { Sources!((Movie)args![0]!) },
            nameof(IPathManager.GetSubtitlePath) => PathOf((string)args![0]!, (int)args[1]!, (string)args[2]!),
            nameof(IFileSystem.GetFileSystemInfo) => new FileSystemMetadata { Exists = true, LastWriteTimeUtc = Modified },
            nameof(ISubtitleEncoder.ExtractAllExtractableSubtitles) => ExtractAsync((MediaSourceInfo)args![0]!),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };

        private string PathOf(string id, int index, string extension) => Path.Combine(Root, id, index + extension);

        private async Task ExtractAsync(MediaSourceInfo source)
        {
            var wanted = source.MediaStreams
                .Where(s => s is { IsExternal: false, IsExtractableSubtitleStream: true, SupportsExternalStream: true })
                .Select(s => (s.Index, Path: PathOf(source.Id, s.Index, s.Codec switch { "ass" => ".ass", "pgssub" => ".sup", _ => ".srt" })))
                .Where(s => !File.Exists(s.Path + ".meta"))
                .ToList();
            if (wanted.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                Readings++;
                MostAtOnce = Math.Max(MostAtOnce, ++_now);
            }

            await (_held?.Task ?? Task.CompletedTask);
            await Task.Delay(5);
            foreach (var (index, path) in wanted)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (index != Broken)
                {
                    await File.WriteAllTextAsync(path, "whole subtitle");
                }
            }

            foreach (var (_, path) in wanted.Where(_ => wanted.All(w => w.Index != Broken)))
            {
                await File.WriteAllTextAsync(path + ".meta", "size:date");
            }

            lock (_lock)
            {
                _now--;
            }
        }
    }
}
