using System.Buffers.Text;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

/// <summary>
/// When Jellyfin is asked to scan during a sync, and what is there when it is.
/// </summary>
public sealed class SyncServiceTests : IDisposable
{
    private static readonly byte[] Image = MakeImage();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bloom-sync-" + Guid.NewGuid().ToString("N"));
    private readonly ServerIdentity _friend = ServerIdentity.CreateEphemeral();
    private readonly ServerIdentity _us = ServerIdentity.CreateEphemeral();
    private readonly List<CatalogItem> _movies = [];
    private readonly List<(int Movies, int Waiting, int Posters)> _scans = [];
    private readonly FederationStore _store;
    private readonly SyncService _sync;
    private Func<int, HttpResponseMessage> _image = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
    private int _imagesAsked;

    public SyncServiceTests()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        ((LibraryStub)(object)library).OnScan = () => _scans.Add((Files("*.strm").Length, Files("poster.jpg").Count(MediaWriter.IsPendingImage), Files("poster.jpg").Count(p => !MediaWriter.IsPendingImage(p))));
        var paths = new FederationPaths(_dir);
        _store = new FederationStore(paths, null, NullLogger<FederationStore>.Instance);
        _store.Update(s => s.Peers.Add(new PeerRecord { Id = _friend.ServerId, Name = "Alice", Url = "http://alice", PublicKey = _friend.PublicKey }));
        _sync = new SyncService(
            _store,
            paths,
            new PeerClient(new Factory(this), _us, NullLogger<PeerClient>.Instance),
            new LibraryIntegration(library, NullLogger<LibraryIntegration>.Instance),
            new CatalogService(library, _store, null!, NullLogger<CatalogService>.Instance),
            library,
            _us,
            NullLogger<SyncService>.Instance)
        {
            MaxSilence = TimeSpan.Zero
        };
    }

    public void Dispose()
    {
        _sync.Dispose();
        _friend.Dispose();
        _us.Dispose();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task ABigFirstSyncShowsTheMoviesBeforeTheirImages()
    {
        AddMovies(150);

        Assert.Null(await SyncAsync());

        // The first scan finds all the movies, and knows that their posters are on their way.
        Assert.Equal([(150, 150, 0), (150, 0, 150)], _scans);

        // Nothing new: no scan, nothing downloaded again.
        Assert.Null(await SyncAsync());
        Assert.Equal(2, _scans.Count);
        Assert.Equal(150, _imagesAsked);
    }

    [Fact]
    public async Task AnOrdinarySyncStillScansOnce()
    {
        AddMovies(99);
        Assert.Null(await SyncAsync());
        Assert.Equal([(99, 0, 99)], _scans);

        AddMovies(1);
        Assert.Null(await SyncAsync());
        _movies.RemoveAt(0);
        Assert.Null(await SyncAsync());

        Assert.Equal([(99, 0, 99), (100, 0, 100), (99, 0, 99)], _scans);
    }

    [Theory]
    [InlineData(null)]
    [InlineData((HttpStatusCode)521)] // the proxy in front of a server that is off
    public async Task AFriendWhoGoesAwayIsNotAskedForEverythingElse(HttpStatusCode? proxy)
    {
        AddMovies(150);
        _image = n => n <= 20 ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) }
            : proxy is null ? throw new HttpRequestException(HttpRequestError.ConnectionError)
            : new HttpResponseMessage(proxy.Value);

        Assert.NotNull(await SyncAsync());

        // What came is scanned, and the next sync downloads the rest only.
        Assert.InRange(_imagesAsked, 20, 20 + 8);
        Assert.Equal(2, _scans.Count);
        Assert.Equal((150, 20), (_scans[1].Movies, _scans[1].Posters));
        _image = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
        _imagesAsked = 0;
        Assert.Null(await SyncAsync());
        Assert.Equal(130, _imagesAsked);
        Assert.Equal((150, 0, 150), _scans[^1]);
    }

    [Fact]
    public async Task ImagesTheFriendDoesNotHaveAreNotAFriendWhoIsGone()
    {
        AddMovies(150);
        _image = n => new HttpResponseMessage(n > 100 ? HttpStatusCode.OK : n % 2 == 0 ? HttpStatusCode.NotFound : HttpStatusCode.InternalServerError) { Content = new ByteArrayContent(Image) };

        Assert.Null(await SyncAsync());

        Assert.Equal(150, _imagesAsked);
        Assert.Equal((150, 0, 50), _scans[^1]);
    }

    [Fact]
    public async Task AnInterruptedSyncLeadsToAScan()
    {
        AddMovies(50);
        using var stop = new CancellationTokenSource();
        _image = n =>
        {
            if (n == 20)
            {
                stop.Cancel();
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sync.SyncPeerAsync(_friend.ServerId, stop.Token));

        Assert.Equal(50, Assert.Single(_scans).Movies);
    }

    [Fact]
    public async Task ASyncCutByAShutdownLeavesNoError()
    {
        AddMovies(50);
        _image = n =>
        {
            if (n == 20)
            {
                _us.Dispose();
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
        };

        Assert.Null(await SyncAsync());

        // Nothing for the admin to read on the friend's card, and the next start downloads the rest.
        var friend = _store.FindPeer(_friend.ServerId)!;
        Assert.Equal((null, null), (friend.LastError, friend.LastSync));
        Assert.InRange(_store.LoadSyncState(_friend.ServerId).Files.Keys.Count(k => k.EndsWith("poster.jpg", StringComparison.Ordinal)), 1, 49);
    }

    private Task<string?> SyncAsync() => _sync.SyncPeerAsync(_friend.ServerId, CancellationToken.None);

    private void AddMovies(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid().ToString("N");
            _movies.Add(new CatalogItem { Id = id, Type = "Movie", Name = "Movie " + id, StreamToken = "token", Images = [new CatalogImage { Type = "Primary", Tag = "1" }] });
        }
    }

    private string[] Files(string pattern) => Directory.GetFiles(Path.Combine(_store.GetMediaRoot(), _friend.ServerId), pattern, SearchOption.AllDirectories);

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        object body;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/Bloom/Peer/Libraries":
                body = new CatalogLibrariesResponse { ServerName = "Alice", Libraries = [new CatalogLibrary { Id = "aaaaaaaaaaaa", Name = "Movies", CollectionType = "movies" }] };
                break;
            case "/Bloom/Peer/Catalog":
                body = new CatalogPage { LibraryId = "aaaaaaaaaaaa", Total = _movies.Count, Version = "1", Items = _movies };
                break;
            default:
                return _image(Interlocked.Increment(ref _imagesAsked));
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json.Options);
        var signature = _friend.Sign(FedProtocol.ResponseSigningInput(_friend.ServerId, request.Headers.GetValues(FedProtocol.HeaderNonce).Single(), 200, bytes));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
            Headers = { { FedProtocol.HeaderSignature, Base64Url.EncodeToString(signature) } }
        };
    }

    private static byte[] MakeImage()
    {
        using var bitmap = new SKBitmap(10, 15);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private sealed class Factory(SyncServiceTests test) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(test));
    }

    private sealed class Handler(SyncServiceTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(test.Answer(request));
    }

    /// <summary>Jellyfin with one library of ours, "Movies".</summary>
    public class LibraryStub : DispatchProxy
    {
        private readonly VirtualFolderInfo _movies = new() { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [Path.Combine(Path.GetTempPath(), "our-movies")] };

        internal Action OnScan { get; set; } = () => { };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(ILibraryManager.GetVirtualFolders):
                    return new List<VirtualFolderInfo> { _movies };
                case nameof(ILibraryManager.AddMediaPath):
                    _movies.Locations = [.. _movies.Locations, ((MediaBrowser.Model.Configuration.MediaPathInfo)args![1]!).Path];
                    return null;
                case nameof(ILibraryManager.GetItemById):
                    return null;
                case nameof(ILibraryManager.GetItemList):
                    return new List<BaseItem>();
                case nameof(ILibraryManager.QueueLibraryScan):
                    OnScan();
                    return null;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }
}
