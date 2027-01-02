using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public class LibraryFoldersTests
{
    private readonly LibraryStub _library;
    private readonly FederationStore _store;
    private readonly string _mediaRoot;
    private readonly User _user = new("someone", "auth", "reset");

    public LibraryFoldersTests()
    {
        var paths = new FederationPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        _mediaRoot = paths.DefaultMediaRoot;
        _store = new FederationStore(paths, null, NullLogger<FederationStore>.Instance);
        _library = (LibraryStub)DispatchProxy.Create<ILibraryManager, LibraryStub>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingIsReadWithoutAFriendInTheLibrary(bool friendElsewhere)
    {
        if (friendElsewhere)
        {
            AddFriend("alice", "Alice");
        }

        var movies = AddLibrary(Ours("movies"));
        AddMovie(movies, "ours.mkv", "christmas");

        var sources = Sources(movies.Id);
        var tags = await Filters(movies.Id, null, "christmas");

        Assert.Empty(sources.Sources);
        Assert.True(sources.HasOtherTags);
        Assert.DoesNotContain(sources.HiddenTags, t => t.Contains("Alice", StringComparison.Ordinal));
        Assert.Equal(["christmas"], tags);
        Assert.Equal([nameof(ILibraryManager.GetTagNames)], _library.Calls);
    }

    /// <summary>The folders and the list of every item give the same answer: only the second one loads the library.</summary>
    [Theory]
    [InlineData("both", "local,alice")]
    [InlineData("two friends", "alice,bob")]
    [InlineData("everyone", "local,alice,bob")]
    [InlineData("friend shares nothing", "")]
    [InlineData("friend only", "")]
    [InlineData("friend only, with a missing episode", "local,alice")]
    [InlineData("empty", "")]
    [InlineData("friend hidden from this user", "")]
    [InlineData("one of two friends hidden from this user", "local,bob")]
    [InlineData("other tags", "local,alice")]
    [InlineData("friend under an old name", "local,alice")]
    [InlineData("no friend's folder", "")]
    [InlineData("link to a friend's folder", "")]
    [InlineData("friend's folder in another case", "")]
    [InlineData("folders with a trailing slash", "local,alice")]
    public async Task FoldersTellTheSameAsReadingEveryItem(string scene, string expected)
    {
        AddFriend("alice", "Alice");
        AddFriend("bob", "Bob");
        string ours = Ours("shows"), alice = Friends("alice"), bob = Friends("bob");
        var library = scene switch
        {
            "no friend's folder" or "link to a friend's folder" => AddLibrary(ours),
            "friend's folder in another case" => AddLibrary(ours, alice = Path.Combine(_mediaRoot.ToUpperInvariant(), "alice", "library")),
            "folders with a trailing slash" => AddLibrary(ours += Path.DirectorySeparatorChar, alice += Path.DirectorySeparatorChar),
            _ => AddLibrary(ours, alice, bob)
        };
        void Our(params string[] tags) => AddEpisode(library, ours, "S01E01.mkv", tags);
        void Alices(params string[] tags) => AddEpisode(library, alice, "S01E01.strm", ["Shared by Alice", .. tags]);
        void Bobs() => AddEpisode(library, bob, "S01E01.strm", "Fédération : Bob");
        switch (scene)
        {
            case "both": Our(); Alices(); break;
            case "two friends": Alices(); Bobs(); break;
            case "everyone": Our(); Alices(); Bobs(); break;
            case "friend shares nothing": Our("christmas"); break;
            case "friend only": Alices(); break;
            case "friend only, with a missing episode": Alices(); AddEpisode(library, alice, null); break;
            case "friend hidden from this user": Our(); Alices("christmas"); Block("Shared by Alice"); break;
            case "one of two friends hidden from this user": Our(); Alices("christmas"); Bobs(); Block("shared by alice"); break;
            case "other tags": Our("christmas"); Alices(); break;
            case "friend under an old name": Our(); Alices("Shared by Alicia"); break;
            case "no friend's folder": Our("christmas"); break;
            case "link to a friend's folder": Our("Shared by Alice"); break;
            case "friend's folder in another case": Our(); Alices(); break;
            case "folders with a trailing slash": Our("christmas"); Alices(); break;
        }

        // Without a library to look at, every item is read.
        var read = Sources(null, _user);
        var readTags = await Filters(null, _user);
        Assert.All(_library.Calls, c => Assert.Equal(nameof(ILibraryManager.GetItemList), c));
        _library.Calls.Clear();

        var told = Sources(library.Id, _user);
        var toldTags = await Filters(library.Id, _user);

        Assert.DoesNotContain(nameof(ILibraryManager.GetItemList), _library.Calls);
        Assert.Equal(expected, string.Join(',', told.Sources.Select(s => s.Id)));
        Assert.Equal(read.Sources.Select(s => (s.Id, s.Name, s.Tag)), told.Sources.Select(s => (s.Id, s.Name, s.Tag)));
        Assert.Equal(read.HiddenTags.Order(), told.HiddenTags.Order());
        Assert.Equal(read.HasOtherTags, told.HasOtherTags);
        Assert.Equal(readTags, toldTags);
    }

    [Theory]
    [InlineData("friends' folders inside ours")]
    [InlineData("friend removed a moment ago")]
    [InlineData("unknown folder")]
    [InlineData("seasons")]
    [InlineData("show")]
    [InlineData("last friend removed a moment ago")]
    [InlineData("whole server, last friend removed a moment ago")]
    public async Task ItemsAreReadWhenTheFoldersCannotTell(string scene)
    {
        var removed = scene.Contains("removed", StringComparison.Ordinal);
        if (!scene.Contains("last friend", StringComparison.Ordinal))
        {
            AddFriend("alice", "Alice");
        }

        var types = scene == "seasons" ? "Season" : "Episode";
        var library = scene switch
        {
            "friends' folders inside ours" => AddLibrary(Path.GetDirectoryName(_mediaRoot)!),
            _ when removed => AddLibrary(Ours("shows"), Friends("claire")),
            _ => AddLibrary(Ours("shows"), Friends("alice"))
        };
        switch (scene)
        {
            case "unknown folder": _library.ById.Remove(library.PhysicalFolderIds[1]); break;
            case "show": _library.ById[library.Id] = new Series { Id = library.Id }; break;
        }

        AddEpisode(library, Ours("shows"), "S01E01.mkv");
        AddEpisode(library, Friends(removed ? "claire" : "alice"), "S01E01.strm", "Shared by Someone");

        Guid? parentId = scene.StartsWith("whole server", StringComparison.Ordinal) ? null : library.Id;
        Assert.Equal(2, Sources(parentId, types: types).Sources.Count);
        Assert.Single(await Filters(parentId, null, types: types));
        Assert.Equal([nameof(ILibraryManager.GetItemList), nameof(ILibraryManager.GetItemList)], _library.Calls);
    }

    private string Ours(string name) => Path.Combine(Path.GetDirectoryName(_mediaRoot)!, "ours", name);

    private string Friends(string peerId) => Path.Combine(_mediaRoot, peerId, "library");

    private void AddFriend(string id, string name) => _store.Update(s => s.Peers.Add(new PeerRecord { Id = id, Name = name }));

    private void Block(string tag) => _user.SetPreference(PreferenceKind.BlockedTags, [tag]);

    private CollectionFolder AddLibrary(params string[] paths)
    {
        var folders = paths.Select(p => new Folder { Id = Guid.NewGuid(), Path = p }).ToList();
        var library = new CollectionFolder { Id = Guid.NewGuid(), PhysicalFolderIds = folders.Select(f => f.Id).ToArray() };
        folders.ForEach(f => _library.ById[f.Id] = f);
        _library.ById[library.Id] = library;
        return library;
    }

    private void AddMovie(CollectionFolder library, string file, params string[] tags)
        => _library.Items.Add((new Movie { Id = Guid.NewGuid(), Path = Path.Combine(_library.ById[library.PhysicalFolderIds[0]].Path, file), Tags = tags }, library.PhysicalFolderIds[0]));

    private void AddEpisode(CollectionFolder library, string folder, string? file, params string[] tags)
        => _library.Items.Add((
            new Episode { Id = Guid.NewGuid(), Path = file is null ? null : Path.Combine(folder, file), IsVirtualItem = file is null, Tags = tags },
            library.PhysicalFolderIds.FirstOrDefault(id => _library.ById.TryGetValue(id, out var f) && f.Path == folder)));

    private LibrarySourcesResponse Sources(Guid? parentId, User? user = null, string types = "Movie,Episode")
    {
        var users = DispatchProxy.Create<IUserManager, UserStub>();
        ((UserStub)users).User = user;
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString("N"))])) };
        var controller = new LibraryFilterController((ILibraryManager)(object)_library, users, Catalog(), _store) { ControllerContext = new ControllerContext { HttpContext = http } };
        return Assert.IsType<LibrarySourcesResponse>(Assert.IsType<OkObjectResult>(controller.Sources(parentId, types).Result).Value);
    }

    /// <summary>The tags Jellyfin's filter menu receives, when it found <paramref name="tags"/> itself.</summary>
    private async Task<IReadOnlyList<string>> Filters(Guid? parentId, User? user, string? tags = null, string types = "Movie,Episode")
    {
        var filter = new LibrarySourceFilter((ILibraryManager)(object)_library, Catalog(), _store, null!);
        var context = new ActionExecutingContext(
            new ActionContext(new DefaultHttpContext(), new RouteData(), new ControllerActionDescriptor { ControllerName = "Filter", ActionName = "GetQueryFilters" }),
            [],
            new Dictionary<string, object?> { ["parentId"] = parentId, ["userId"] = user?.Id, ["includeItemTypes"] = types.Split(',').Select(Enum.Parse<BaseItemKind>).ToArray() },
            new object());
        var result = new QueryFilters { Tags = tags is null ? [] : [tags] };
        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, [], context.Controller) { Result = new ObjectResult(result) }));
        return result.Tags;
    }

    private CatalogService Catalog() => new((ILibraryManager)(object)_library, _store, null!, NullLogger<CatalogService>.Instance);

    /// <summary>A library manager that answers queries from a list of items, each in a folder of a library.</summary>
    public class LibraryStub : DispatchProxy
    {
        public Dictionary<Guid, BaseItem> ById { get; } = [];

        public List<(BaseItem Item, Guid FolderId)> Items { get; } = [];

        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILibraryManager.GetItemById))
            {
                return ById.GetValueOrDefault((Guid)args![0]!);
            }

            Calls.Add(targetMethod!.Name);
            var query = Assert.IsType<InternalItemsQuery>(args![0]);
            Assert.True(query is { IncludeOwnedItems: true, IncludeAlternateVersions: true, GroupByPresentationUniqueKey: false });
            var found = Items.Where(i => query.IncludeItemTypes.Contains(i.Item.GetBaseItemKind()) || query.IncludeItemTypes.Contains(BaseItemKind.Season))
                .Where(i => query.TopParentIds.Length == 0 || query.TopParentIds.Contains(i.FolderId))
                .Where(i => query.IsVirtualItem is null || query.IsVirtualItem == i.Item.IsVirtualItem)
                .Where(i => !i.Item.Tags.Any(t => query.ExcludeInheritedTags.Contains(t.GetCleanValue())))
                .Select(i => i.Item)
                .ToList();
            return targetMethod.Name switch
            {
                nameof(ILibraryManager.GetItemList) => found,
                nameof(ILibraryManager.GetCount) => query.TopParentIds.Length > 0 ? found.Count : throw new InvalidOperationException("counted the whole server"),
                nameof(ILibraryManager.GetTagNames) => found.SelectMany(i => i.Tags).Distinct().ToList(),
                _ => throw new NotSupportedException(targetMethod.Name)
            };
        }
    }

    public class UserStub : DispatchProxy
    {
        public User? User { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IUserManager.GetUserById) ? User : throw new NotSupportedException(targetMethod?.Name);
    }
}
