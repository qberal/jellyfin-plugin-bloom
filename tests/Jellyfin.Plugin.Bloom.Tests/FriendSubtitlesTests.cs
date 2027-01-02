using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.IO;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

/// <summary>
/// Asks a friend's server for the subtitles inside its files.
/// </summary>
public sealed class FriendSubtitlesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-subtitles-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _remoteId = Guid.NewGuid();
    private readonly Movie _movie;
    private readonly MediaSourceInfo _source;
    private readonly FriendSubtitles _subtitles;
    private readonly string _path;
    private readonly ConcurrentQueue<string> _requests = new();
    private Func<int, HttpResponseMessage> _friend = _ => Subtitle("from the friend");

    public FriendSubtitlesTests()
    {
        var paths = new FederationPaths(_root);
        var store = new FederationStore(paths, null, NullLogger<FederationStore>.Instance);
        store.Update(s => s.Peers.Add(new PeerRecord { Id = "alice", Name = "Alice", Url = "https://alice.example" }));
        _movie = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(paths.DefaultMediaRoot, "alice", "films", "Dune (2021)", "Dune (2021).strm"), IsShortcut = true };
        _source = new MediaSourceInfo
        {
            Id = _movie.Id.ToString("N"),
            Path = $"https://alice.example/Bloom/Peer/Stream/{_remoteId:N}?p=bob&t=token",
            Protocol = MediaProtocol.Http,
            MediaStreams =
            [
                new() { Type = MediaStreamType.Subtitle, Index = 0, IsExternal = true, Codec = "subrip", Path = "/friend/Dune.eng.srt" },
                new() { Type = MediaStreamType.Video, Index = 1, Codec = "hevc" },
                new() { Type = MediaStreamType.Audio, Index = 2, Codec = "eac3", Language = "eng" },
                new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "eng" },
                new() { Type = MediaStreamType.Subtitle, Index = 4, Codec = "pgssub", Language = "fre" }
            ]
        };

        var extracted = DispatchProxy.Create<IPathManager, PathsStub>();
        ((PathsStub)extracted).Root = _root;
        _path = Path.Combine(_root, "3.srt");
        var client = new PeerClient(new Friend(this), ServerIdentity.CreateEphemeral(), NullLogger<PeerClient>.Instance);
        _subtitles = new FriendSubtitles(new CatalogService(null!, store, null!, NullLogger<CatalogService>.Instance), store, client, extracted, NullLogger<FriendSubtitles>.Instance)
        {
            Pause = TimeSpan.FromMilliseconds(5)
        };
    }

    public void Dispose()
    {
        _subtitles.Dispose();
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task SubtitleIsAskedOnce()
    {
        Assert.True(await GetAsync());
        Assert.Equal("from the friend", await File.ReadAllTextAsync(_path));

        // Its position in the friend's file, not the number it has here.
        Assert.Equal($"/Bloom/Peer/Track/{_remoteId:N}/2?tracks={TrackDetails.Fingerprint(_source.MediaStreams)}&wait=3", Assert.Single(_requests));

        // Every few seconds of a movie, some apps ask for the next lines.
        Assert.True(await GetAsync());
        Assert.Single(_requests);
        Assert.Empty(Directory.GetFiles(_root, "*.part"));
    }

    [Fact]
    public async Task SubtitleMadeOfPicturesIsKeptWhereJellyfinLooksForIt()
    {
        Assert.True(await GetAsync(4));
        Assert.True(File.Exists(Path.Combine(_root, "4.sup")));
    }

    [Fact]
    public async Task SubtitleThatTakesTimeIsWaitedFor()
    {
        _friend = n => n < 4 ? new HttpResponseMessage(HttpStatusCode.Accepted) : Subtitle("at last");

        Assert.True(await GetAsync());
        Assert.Equal("at last", await File.ReadAllTextAsync(_path));
        Assert.Equal(["3", "20", "20", "20"], _requests.Select(r => r.Split("wait=")[1]));
    }

    [Fact]
    public async Task SubtitleThatTakesTooLongIsNotReadOverTheInternet()
    {
        _subtitles.Total = TimeSpan.FromMilliseconds(50);
        _friend = _ => new HttpResponseMessage(HttpStatusCode.Accepted);

        // Jellyfin answers 404, and the next request asks the friend again.
        await Assert.ThrowsAsync<FileNotFoundException>(() => GetAsync());
        _friend = _ => Subtitle("ready now");
        Assert.True(await GetAsync());
    }

    [Fact]
    public async Task EveryoneWaitsForTheSameRequest()
    {
        using var answer = new ManualResetEventSlim();
        _friend = _ =>
        {
            answer.Wait();
            return Subtitle("for everyone");
        };

        // One app is closed meanwhile: the others still get the subtitle.
        using var closed = new CancellationTokenSource();
        var left = GetAsync(cancellationToken: closed.Token);
        var apps = Enumerable.Range(0, 5).Select(_ => GetAsync()).ToList();
        await closed.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        answer.Set();

        Assert.All(await Task.WhenAll(apps), Assert.True);
        Assert.Single(_requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task FriendWhoCannotIsNotAskedForEachSegment(HttpStatusCode status)
    {
        _friend = _ => new HttpResponseMessage(status);

        Assert.False(await GetAsync());
        Assert.False(await GetAsync());

        Assert.Single(_requests);
        Assert.False(File.Exists(_path));

        // An older Bloom, or a server that is off, has no other subtitle to give either.
        Assert.False(await GetAsync(4));
        Assert.Equal(status == HttpStatusCode.Conflict ? 2 : 1, _requests.Count);
    }

    [Fact]
    public async Task FriendWhoIsOffIsNotWaitedFor()
    {
        _friend = _ => throw new HttpRequestException("refused");

        Assert.False(await GetAsync());
        Assert.False(await GetAsync());
        Assert.Single(_requests);
    }

    [Fact]
    public async Task FriendWhoRestartsIsWaitedFor()
    {
        _friend = n => n switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.Accepted),
            2 => throw new HttpRequestException("refused"),
            3 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => Subtitle("after all")
        };

        Assert.True(await GetAsync());
        Assert.Equal(4, _requests.Count);
    }

    [Fact]
    public async Task SubtitleThatWasCutIsAskedAgain()
    {
        _friend = n => n == 1 ? Subtitle("half of", 100) : Subtitle("the whole");

        Assert.True(await GetAsync());
        Assert.Equal("the whole", await File.ReadAllTextAsync(_path));
    }

    [Theory]
    [InlineData(100L, 6)]
    [InlineData(0L, 1)]
    [InlineData(null, 1)]
    [InlineData(600L * 1024 * 1024, 1)]
    public async Task IncompleteSubtitleIsNeverKept(long? length, int requests)
    {
        _friend = _ => Subtitle("half of", length);

        Assert.False(await GetAsync());
        Assert.Equal(requests, _requests.Count);
        Assert.Empty(Directory.GetFiles(_root, "3.srt*"));
    }

    [Fact]
    public async Task SubtitleOfAReplacedFileIsAskedAgain()
    {
        Assert.True(await GetAsync());
        Assert.True(await GetAsync(4));

        // The friend's file now has its subtitles the other way round.
        (_source.MediaStreams[3].Language, _source.MediaStreams[4].Language) = ("fre", "eng");
        _friend = _ => Subtitle("from the new file");

        Assert.True(await GetAsync());
        Assert.Equal("from the new file", await File.ReadAllTextAsync(_path));

        // Jellyfin would take the other one for a subtitle of the new file.
        Assert.Empty(Directory.GetFiles(_root, "4.sup*"));

        // Not even the old one when the friend does not answer.
        _source.MediaStreams[3].Title = "Forced";
        _friend = _ => throw new HttpRequestException("refused");
        Assert.False(await GetAsync());
        Assert.Empty(Directory.GetFiles(_root, "3.srt*"));
    }

    [Fact]
    public async Task SubtitleThatArrivesForSomebodyElseIsLeftAlone()
    {
        var other = Path.Combine(_root, "4.sup.bloom");
        await File.WriteAllTextAsync(other, string.Empty);

        Assert.True(await GetAsync());
        Assert.True(File.Exists(other));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubtitleExtractedByJellyfinIsKept(bool current)
    {
        await File.WriteAllTextAsync(_path, "from Jellyfin");

        Assert.Equal(current, await GetAsync(current: current));
        Assert.Empty(_requests);
        Assert.Equal("from Jellyfin", await File.ReadAllTextAsync(_path));
    }

    private static HttpResponseMessage Subtitle(string text, long? length = -1)
    {
        var content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        content.Headers.ContentLength = length == -1 ? text.Length : length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = length is null ? new NoLength() : content };
    }

    private Task<bool> GetAsync(int index = 3, bool current = true, CancellationToken cancellationToken = default)
        => _subtitles.GetAsync(_movie, _source, _source.MediaStreams[index], current, cancellationToken);

    private sealed class NoLength : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync("half of"u8.ToArray()).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Friend(FriendSubtitlesTests test) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test._requests.Enqueue(request.RequestUri!.PathAndQuery);
            return Task.Run(() => test._friend(test._requests.Count), CancellationToken.None);
        }
    }

    public class PathsStub : DispatchProxy
    {
        public string Root { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IPathManager.GetSubtitlePath), targetMethod?.Name);
            return Path.Combine(Root, $"{args![1]}{args[2]}");
        }
    }
}
