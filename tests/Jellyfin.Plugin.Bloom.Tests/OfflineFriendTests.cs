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
    private readonly List<string> _asked = [];
    private Func<HttpResponseMessage> _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);

    /// <summary>When set, the wake request stays without an answer, and this answers the request that follows it.</summary>
    private Func<HttpResponseMessage>? _secondAnswer;

    public OfflineFriendTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new FederationStore(new FederationPaths(_dir), null, NullLogger<FederationStore>.Instance);
        _store.Update(s => s.Peers.Add(new PeerRecord { Id = Friend, Name = "Alice", Url = "http://alice" }));
        _movie = new TestMovie { Id = Guid.NewGuid(), Path = Path.Combine(_store.GetMediaRoot(), Friend, "Movies", "A Film", "A Film.strm") };
        ((LibraryStub)(object)_library).Items[_movie.Id] = _movie;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    public static TheoryData<Exception> FailsFast => new()
    {
        new HttpRequestException(HttpRequestError.ConnectionError), // refused: Jellyfin will see it as fast as we did
        new HttpRequestException(HttpRequestError.NameResolutionError), // our DNS may be the one that is down
        new HttpRequestException(HttpRequestError.SecureConnectionError), // expired certificate: Jellyfin does not check it
        new HttpRequestException(HttpRequestError.ResponseEnded),
        new HttpRequestException(HttpRequestError.InvalidResponse)
    };

    [Fact]
    public async Task JellyfinDoesNotReadTheMovieOfAFriendWhoIsOff()
    {
        _answer = NothingInTime;

        var (played, result) = await PlayAsync();

        Assert.False(played);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Theory]
    [MemberData(nameof(FailsFast))]
    public async Task AWakeRequestThatFailsFastChangesNothing(Exception error)
    {
        _answer = () => throw error;

        Assert.True((await PlayAsync()).Played);
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed)] // Bloom, old or new: that address is only for GET
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AProxyThatSwallowsTheWakeRequestDoesNotStopTheMovie(HttpStatusCode status)
    {
        _secondAnswer = () => new HttpResponseMessage(status);

        Assert.True((await PlayAsync()).Played);
        Assert.Equal(["POST /Bloom/Peer/Wake", "HEAD /Bloom/Peer/Info"], _asked);
    }

    [Fact]
    public async Task AFriendWhoStaysSilentOnBothAddressesIsOff()
    {
        _secondAnswer = NothingInTime;

        Assert.False((await PlayAsync()).Played);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task AFriendWhoAnswersInTimeIsAskedOnce()
    {
        Assert.True((await PlayAsync()).Played);
        Assert.Equal(["POST /Bloom/Peer/Wake"], _asked);
    }

    [Fact]
    public void AFriendWhoCannotBeConnectedToIsAskedOnce()
        => Assert.True(PeerClient.SecondRequestDelay > PeerClient.WakeConnectTimeout);

    [Fact]
    public void AServerThatMayBeStartingHasAsLongAsAProxyHoldsARequest()
    {
        static double Limit(bool sleeps, int elapsed) => PeerClient.AnswerTimeout(sleeps, TimeSpan.FromSeconds(elapsed)).TotalSeconds;

        Assert.Equal(90, Limit(false, 0));
        Assert.Equal(30, Limit(false, 61)); // after a proxy gave up (504) at 60 seconds: 91 in all
        Assert.Equal(30, Limit(false, 100)); // after minutes of "not ready": still a fair try
        Assert.Equal(30, Limit(true, 0)); // Jellyfin goes on waiting after that one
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
        Assert.True(await PlaysAfterAsync(HttpStatusCode.ServiceUnavailable));
        Assert.True(await PlaysAfterAsync(HttpStatusCode.BadGateway));

        // The proxy waited in vain too: nobody heard from that server.
        Assert.False(await PlaysAfterAsync(HttpStatusCode.GatewayTimeout));

        async Task<bool> PlaysAfterAsync(HttpStatusCode notReady)
        {
            var answers = new Queue<Func<HttpResponseMessage>>([() => new HttpResponseMessage(notReady), NothingInTime]);
            _answer = () => answers.Dequeue()();
            var (played, _) = await PlayAsync();
            Assert.Empty(answers);
            return played;
        }
    }

    [Fact]
    public async Task AFriendThatSleepsKeepsAllItsTime()
    {
        _store.UpdatePeer(Friend, p => p.Sleeps = true);
        _answer = NothingInTime;

        Assert.True((await PlayAsync()).Played);
        Assert.Equal([PeerClient.HttpClientName], _clients); // not the one that gives up on connecting
        Assert.Equal(["POST /Bloom/Peer/Wake"], _asked);
    }

    [Fact]
    public async Task AnotherVersionStillPlaysUnlessTheFriendsWasPicked()
    {
        _answer = NothingInTime;
        _movie.Versions = 2;

        Assert.True((await PlayAsync()).Played);
        Assert.False((await PlayAsync(_movie.Id.ToString("N"))).Played);
    }

    [Fact]
    public async Task TheNextPlayAsksAgain()
    {
        _answer = NothingInTime;
        Assert.False((await PlayAsync()).Played);

        _answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);
        Assert.True((await PlayAsync()).Played);
    }

    /// <summary>The connection, or the answer, took too long.</summary>
    private static HttpResponseMessage NothingInTime() => throw new TaskCanceledException();

    private async Task<(bool Played, IActionResult? Result)> PlayAsync(string? mediaSourceId = null)
    {
        var client = new PeerClient(new Factory(this), ServerIdentity.CreateEphemeral(), NullLogger<PeerClient>.Instance)
        {
            // No real wait. The one before the second request only ends when the wake request stays without an answer.
            Delay = (wait, token) => wait == PeerClient.SecondRequestDelay && _secondAnswer is null ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask
        };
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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test._asked.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (test._secondAnswer is null || test._asked.Count > 1)
            {
                return (test._secondAnswer ?? test._answer)();
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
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
