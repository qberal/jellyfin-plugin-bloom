using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class CatalogCompressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-compression-" + Guid.NewGuid().ToString("N"));
    private readonly CollectionFolder _folder = new() { Id = Guid.NewGuid(), Name = "Films", CollectionType = CollectionType.movies };
    private readonly ServerIdentity _alice = ServerIdentity.CreateEphemeral();
    private readonly ServerIdentity _bob = ServerIdentity.CreateEphemeral();
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddResponseCompression() // As Jellyfin does: not over HTTPS.
        .AddMvcCore().Services
        .BuildServiceProvider();

    private readonly PeerController _controller;

    public CatalogCompressionTests()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        ((LibraryStub)library).Folder = _folder;
        var store = new FederationStore(new FederationPaths(_root), null, NullLogger<FederationStore>.Instance);
        store.Update(s => s.Peers.Add(new PeerRecord { Id = _bob.ServerId, Name = "Bob", PublicKey = _bob.PublicKey, SharedLibraryIds = [_folder.Id] }));
        var catalog = new CatalogService(library, store, null!, NullLogger<CatalogService>.Instance);
        _controller = new PeerController(store, _alice, new NonceCache(), null!, catalog, null!, null!, null!, library, null!, NullLogger<PeerController>.Instance);
    }

    public void Dispose()
    {
        _services.Dispose();
        _alice.Dispose();
        _bob.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData("http", "gzip, deflate, br", "br")]
    [InlineData("https", "gzip, deflate, br", "br")]
    [InlineData("https", "gzip", "gzip")]
    [InlineData("https", "br;q=0, gzip", "gzip")]
    [InlineData("https", "gzip;q=0, br;q=0", null)]
    [InlineData("https", "identity", null)]
    [InlineData("https", null, null)]
    public async Task TheCatalogIsCompressedOnceForThoseWhoAcceptIt(string scheme, string? accepted, string? encoding)
    {
        var (response, sent, nonce) = await AskAsync(scheme, accepted, _folder.Id);

        Assert.Equal(encoding, (string?)response.Headers.ContentEncoding);
        Assert.Equal(accepted is null ? null : "Accept-Encoding", (string?)response.Headers.Vary);
        using Stream body = encoding switch
        {
            "br" => new BrotliStream(new MemoryStream(sent), CompressionMode.Decompress),
            "gzip" => new GZipStream(new MemoryStream(sent), CompressionMode.Decompress),
            _ => new MemoryStream(sent)
        };
        using var json = new MemoryStream();
        await body.CopyToAsync(json);
        Assert.Equal(encoding is not null, sent.Length < json.Length / 2);

        // The friend checks the signature on what it reads once decompressed.
        Assert.True(IsSigned(response, nonce, json.ToArray()));
        Assert.Equal(50, JsonSerializer.Deserialize<CatalogPage>(json.ToArray(), Json.Options)!.Items.Count);
    }

    [Fact]
    public async Task OtherAnswersAreLeftToJellyfin()
    {
        var (response, sent, nonce) = await AskAsync("https", "gzip, deflate, br", Guid.NewGuid());

        Assert.Equal(StatusCodes.Status404NotFound, response.StatusCode);
        Assert.Equal(0, response.Headers.ContentEncoding.Count);
        Assert.True(IsSigned(response, nonce, sent));
    }

    /// <summary>Bob asks for a page of a library, and Jellyfin's compression sends Alice's answer.</summary>
    private async Task<(HttpResponse Response, byte[] Sent, string Nonce)> AskAsync(string scheme, string? accepted, Guid library)
    {
        const string Path = "/Bloom/Peer/Catalog";
        var (id, nonce, timestamp) = (library.ToString("N"), FedProtocol.RandomToken(18), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var query = "?library=" + id;
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = scheme;
        context.Request.Path = Path;
        context.Request.QueryString = new QueryString(query);
        context.Request.Headers.AcceptEncoding = accepted;
        context.Request.Headers[FedProtocol.HeaderSender] = _bob.ServerId;
        context.Request.Headers[FedProtocol.HeaderNonce] = nonce;
        context.Request.Headers[FedProtocol.HeaderTimestamp] = timestamp.ToString(CultureInfo.InvariantCulture);
        context.Request.Headers[FedProtocol.HeaderSignature] = Base64Url.EncodeToString(
            _bob.Sign(FedProtocol.RequestSigningInput(HttpMethods.Get, Path, query, _alice.ServerId, _bob.ServerId, timestamp, nonce, [])));
        using var sent = new MemoryStream();
        context.Response.Body = sent;

        var jellyfin = new ApplicationBuilder(_services);
        jellyfin.UseResponseCompression();
        jellyfin.Run(async http =>
        {
            _controller.ControllerContext = new ControllerContext { HttpContext = http };
            var answer = await _controller.Catalog(id);
            await answer.ExecuteResultAsync(new ActionContext(http, new RouteData(), new()));
        });
        await jellyfin.Build()(context);
        return (context.Response, sent.ToArray(), nonce);
    }

    private bool IsSigned(HttpResponse response, string nonce, byte[] body)
        => ServerIdentity.Verify(
            _alice.PublicKey,
            FedProtocol.ResponseSigningInput(_alice.ServerId, nonce, response.StatusCode, body),
            FedProtocol.TryDecodeBase64Url(response.Headers[FedProtocol.HeaderSignature])!);

    private class LibraryStub : DispatchProxy
    {
        private readonly List<BaseItem> _movies = Enumerable.Range(0, 50)
            .Select(i => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = "Movie " + i, Overview = "What the movie is about." })
            .ToList();

        public CollectionFolder? Folder { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILibraryManager.GetItemById) => (Guid)args![0]! == Folder!.Id ? Folder : null,
            nameof(ILibraryManager.GetItemList) => _movies,
            _ => throw new InvalidOperationException(targetMethod?.Name) // Movies without people.
        };
    }
}
