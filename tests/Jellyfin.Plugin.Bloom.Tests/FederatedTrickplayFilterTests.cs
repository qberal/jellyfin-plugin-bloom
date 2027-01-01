using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class FederatedTrickplayFilterTests : IDisposable
{
    private readonly FederationPaths _paths = new(Path.Combine(Path.GetTempPath(), "bloom-trickplay-test-" + Guid.NewGuid().ToString("N")));
    private readonly LibraryStub _library;
    private readonly UserStub _users;
    private readonly FriendTrickplay _trickplay;
    private readonly FederatedTrickplayFilter _filter;

    public FederatedTrickplayFilterTests()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        var users = DispatchProxy.Create<IUserManager, UserStub>();
        _library = (LibraryStub)library;
        _users = (UserStub)users;
        _library.Users = users;
        var store = new FederationStore(_paths, null, NullLogger<FederationStore>.Instance);
        store.Update(s => s.Peers.Add(new PeerRecord { Id = "alice", Name = "Alice", Enabled = true }));
        var catalog = new CatalogService(library, store, null!, NullLogger<CatalogService>.Instance);
        _trickplay = new FriendTrickplay(catalog, store, null!, NullLogger<FriendTrickplay>.Instance);
        _filter = new FederatedTrickplayFilter(library, users, _trickplay);
    }

    public void Dispose()
    {
        _trickplay.Dispose();
        if (Directory.Exists(_paths.DefaultMediaRoot))
        {
            Directory.Delete(_paths.DefaultMediaRoot, true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task ReadsTheUserOnceHoweverLongTheList(int count)
    {
        var user = AddUser();
        var movies = Enumerable.Range(0, count).Select(i => i % 2 == 0 ? Own() : Friends()).ToList();

        var answer = await AskAsync(user.Id, movies);

        Assert.Equal(1, _users.Reads);
        Assert.Equal(movies.Select(m => m.Path!.EndsWith(".strm", StringComparison.Ordinal)), answer.Select(a => a.Trickplay!.Count == 1));
    }

    [Fact]
    public async Task ReadsNothingWhenTheAnswerHasNoPreviewsToFillIn()
    {
        var user = AddUser();
        var movie = Friends();

        await RunAsync(user.Id, new QueryResult<BaseItemDto>([new BaseItemDto { Id = movie.Id }]));
        await RunAsync(user.Id, new QueryResult<BaseItemDto>([]));
        await RunAsync(user.Id, "something else");

        Assert.Equal(0, _users.Reads);
        Assert.Equal(0, _library.Reads);
    }

    [Fact]
    public async Task AFriendsVersionStaysHiddenFromAUserWhoMayNotSeeIt()
    {
        var (kid, me) = (AddUser(), AddUser());
        var (own, hers) = (Own(), Friends());
        own.Versions = [own, hers];
        hers.HiddenFrom.Add(kid.Id);

        Assert.Empty(Assert.Single(await AskAsync(kid.Id, [own])).Trickplay!);
        Assert.Equal([hers.Id.ToString("N")], Assert.Single(await AskAsync(me.Id, [own])).Trickplay!.Keys);
    }

    [Fact]
    public async Task AnItemTheUserMayNotSeeGetsNoPreviewsAndTheNextOneDoes()
    {
        var kid = AddUser();
        var (hidden, seen) = (Friends(), Friends());
        hidden.HiddenFrom.Add(kid.Id);

        var answer = await AskAsync(kid.Id, [hidden, seen]);

        Assert.Empty(answer[0].Trickplay!);
        Assert.Single(answer[1].Trickplay!);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("00000000-0000-0000-0000-000000000000", 0)]
    [InlineData("11111111-1111-1111-1111-111111111111", 1)]
    public async Task WithoutAUserEveryVersionIsShown(string? claim, int reads)
    {
        // An API key, or a user removed in the meantime: Jellyfin then checks nothing.
        var kid = AddUser();
        var (own, hers) = (Own(), Friends());
        own.Versions = [own, hers];
        hers.HiddenFrom.Add(kid.Id);

        var answer = await AskAsync(claim is null ? null : Guid.Parse(claim), [own]);

        Assert.Equal([hers.Id.ToString("N")], answer[0].Trickplay!.Keys);
        Assert.Equal(reads, _users.Reads);
    }

    [Fact]
    public async Task KeepsThePreviewsJellyfinAlreadyFoundAndAnswersOneItemToo()
    {
        var user = AddUser();
        var (own, hers) = (Own(), Friends());
        own.Versions = [own, hers];
        var mine = new Dictionary<int, TrickplayInfoDto>();
        var dto = new BaseItemDto { Id = own.Id, Trickplay = new() { [own.Id.ToString("N")] = mine } };

        await RunAsync(user.Id, dto);

        Assert.Same(mine, dto.Trickplay[own.Id.ToString("N")]);
        Assert.Equal(320, Assert.Single(dto.Trickplay[hers.Id.ToString("N")]).Key);
        Assert.Equal(1, _users.Reads);
    }

    private User AddUser()
    {
        var user = new User("user" + _users.Known.Count, "auth", "reset");
        _users.Known[user.Id] = user;
        return user;
    }

    private StubMovie Own() => Add(Path.Combine(Path.GetTempPath(), "movies", "movie.mkv"));

    private StubMovie Friends()
    {
        var folder = Path.Combine(_paths.DefaultMediaRoot, "alice", "films", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "movie" + FriendTrickplay.ManifestExtension),
            """{"itemId":"11111111-1111-1111-1111-111111111111","resolutions":[{"width":320,"height":180,"tileWidth":10,"tileHeight":10,"thumbnailCount":720,"interval":10000,"bandwidth":12000}]}""");
        return Add(Path.Combine(folder, "movie.strm"));
    }

    private StubMovie Add(string path)
    {
        var movie = new StubMovie { Id = Guid.NewGuid(), Path = path };
        movie.Versions = [movie];
        _library.Items[movie.Id] = movie;
        return movie;
    }

    private async Task<List<BaseItemDto>> AskAsync(Guid? userId, IEnumerable<StubMovie> movies)
    {
        var list = movies.Select(m => new BaseItemDto { Id = m.Id, Trickplay = [] }).ToList();
        await RunAsync(userId, new QueryResult<BaseItemDto>(list));
        return list;
    }

    private async Task RunAsync(Guid? userId, object value)
    {
        var http = new DefaultHttpContext();
        if (userId is { } id)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", id.ToString("N", CultureInfo.InvariantCulture))]));
        }

        var context = new ActionContext(http, new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var answered = false;
        await _filter.OnResultExecutionAsync(new ResultExecutingContext(context, [], new ObjectResult(value), new object()), () =>
        {
            answered = true;
            return Task.FromResult(new ResultExecutedContext(context, [], new ObjectResult(value), new object()));
        });
        Assert.True(answered);
    }

    private sealed class StubMovie : Movie
    {
        public HashSet<Guid> HiddenFrom { get; } = [];

        public IReadOnlyList<StubMovie> Versions { get; set; } = [];

        public override bool IsVisibleStandalone(User user) => !HiddenFrom.Contains(user.Id);

        /// <summary>Reads the streams of every version: too slow for a list.</summary>
        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution) => throw new NotSupportedException();

        protected override IEnumerable<(BaseItem Item, MediaSourceType MediaSourceType)> GetAllItemsForMediaSources()
            => Versions.Select(v => ((BaseItem)v, MediaSourceType.Default));
    }

    public class LibraryStub : DispatchProxy
    {
        public Dictionary<Guid, BaseItem> Items { get; } = [];

        public IUserManager Users { get; set; } = null!;

        public int Reads { get; private set; }

        /// <summary>Like Jellyfin: given an ID, it reads the user again; given no user, it checks nothing.</summary>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ILibraryManager.GetItemById) || args is not { Length: 2 })
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            Reads++;
            var user = args[1] is Guid id ? (id == Guid.Empty ? null : Users.GetUserById(id)) : (User?)args[1];
            return Items.GetValueOrDefault((Guid)args[0]!) is { } item && (user is null || item.IsVisibleStandalone(user)) ? item : null;
        }
    }

    public class UserStub : DispatchProxy
    {
        public Dictionary<Guid, User> Known { get; } = [];

        public int Reads { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IUserManager.GetUserById))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            Reads++;
            return Known.GetValueOrDefault((Guid)args![0]!);
        }
    }
}
