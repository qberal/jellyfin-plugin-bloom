using System.Net;
using System.Reflection;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

/// <summary>
/// Playing a friend's movie while the friend's server is off: see <see cref="WakeFriendFilter"/>.
/// </summary>
public sealed class OfflineFriendTests : IDisposable
{
    private const string Friend = "aaaa";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bloom-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ILibraryManager _library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
    private readonly List<string> _clients = [];
    private readonly FederationStore _store;
    private readonly TestMovie _movie;
    private Func<HttpResponseMessage> _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);

    public OfflineFriendTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new FederationStore(new FederationPaths(_dir), null, NullLogger<FederationStore>.Instance);
        _store.Update(s => s.Peers.Add(new PeerRecord { Id = Friend, Name = "Alice", Url = "http://alice" }));
        _movie = new TestMovie { Id = Guid.NewGuid(), Path = Path.Combine(_store.GetMediaRoot(), Friend, "Movies", "A Film", "A Film.strm") };
        ((LibraryStub)(object)_library).Items[_movie.Id] = _movie;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    public static TheoryData<Exception> NothingAnswers => new()
    {
        new HttpRequestException(HttpRequestError.ConnectionError),
        new HttpRequestException(HttpRequestError.NameResolutionError),
        new TaskCanceledException() // the connection or the answer took too long
    };

    public static TheoryData<Exception> SomethingIsThere => new()
    {
        new HttpRequestException(HttpRequestError.SecureConnectionError), // expired certificate: Jellyfin does not check it
        new HttpRequestException(HttpRequestError.ResponseEnded),
        new HttpRequestException(HttpRequestError.InvalidResponse)
    };

    [Theory]
    [MemberData(nameof(NothingAnswers))]
    public async Task JellyfinDoesNotReadTheMovieOfAFriendWhoIsOff(Exception error)
    {
        _answer = () => throw error;

        var (played, result) = await PlayAsync();

        Assert.False(played);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Theory]
    [MemberData(nameof(SomethingIsThere))]
    public async Task AServerThatOnlyRefusesTheWakeRequestStillPlays(Exception error)
    {
        _answer = () => throw error;

        Assert.True((await PlayAsync()).Played);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)] // older Bloom
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AnyAnswerMeansTheFriendIsUp(HttpStatusCode status)
    {
        _answer = () => new HttpResponseMessage(status);

        Assert.True((await PlayAsync()).Played);
    }

    [Fact]
    public async Task AServerThatWasStartingStillPlays()
    {
        // It said "not ready", then closed for a moment, as Jellyfin does halfway through its start.
        var answers = new Queue<Func<HttpResponseMessage>>([
            () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            () => throw new HttpRequestException(HttpRequestError.ConnectionError)
        ]);
        _answer = () => answers.Dequeue()();

        Assert.True((await PlayAsync()).Played);
        Assert.Empty(answers);
    }

    [Fact]
    public async Task AFriendThatSleepsKeepsAllItsTime()
    {
        _store.UpdatePeer(Friend, p => p.Sleeps = true);
        _answer = () => throw new TaskCanceledException();

        Assert.True((await PlayAsync()).Played);
        Assert.Equal([PeerClient.HttpClientName], _clients); // not the one that gives up on connecting
    }

    [Fact]
    public async Task AnotherVersionStillPlaysUnlessTheFriendsWasPicked()
    {
        _answer = () => throw new HttpRequestException(HttpRequestError.ConnectionError);
        _movie.Versions = 2;

        Assert.True((await PlayAsync()).Played);
        Assert.False((await PlayAsync(_movie.Id.ToString("N"))).Played);
    }

    [Fact]
    public async Task TheNextPlayAsksAgain()
    {
        _answer = () => throw new HttpRequestException(HttpRequestError.ConnectionError);
        Assert.False((await PlayAsync()).Played);

        _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);
        Assert.True((await PlayAsync()).Played);
    }

    private async Task<(bool Played, IActionResult? Result)> PlayAsync(string? mediaSourceId = null)
    {
        var client = new PeerClient(new Factory(this), ServerIdentity.CreateEphemeral(), NullLogger<PeerClient>.Instance);
        var catalog = new CatalogService(_library, _store, null!, NullLogger<CatalogService>.Instance);
        var filter = new WakeFriendFilter(catalog, _store, new PeerWaker(client, NullLogger<PeerWaker>.Instance), _library);

        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" });
        var context = new ActionExecutingContext(action, [], new Dictionary<string, object?> { ["itemId"] = _movie.Id, ["mediaSourceId"] = mediaSourceId }, new object());
        var played = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            played = true;
            return Task.FromResult(new ActionExecutedContext(action, [], new object()));
        });
        return (played, context.Result);
    }

    private sealed class TestMovie : Movie
    {
        public int Versions { get; set; } = 1;

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => Enumerable.Range(0, Versions).Select(_ => new MediaSourceInfo()).ToList();
    }

    private sealed class Factory(OfflineFriendTests test) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            test._clients.Add(name);
            return new HttpClient(new Handler(test));
        }
    }

    private sealed class Handler(OfflineFriendTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/Bloom/Peer/Wake", request.RequestUri!.AbsolutePath);
            return Task.FromResult(test._answer());
        }
    }

    /// <summary>Library that knows the movie.</summary>
    public class LibraryStub : DispatchProxy
    {
        internal Dictionary<Guid, BaseItem> Items { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name == nameof(ILibraryManager.GetItemById) ? Items.GetValueOrDefault((Guid)args![0]!) : null;
    }
}
