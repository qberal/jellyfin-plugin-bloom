using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Bloom.Api;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public class LibrarySourceFilterTests
{
    [Theory]
    [InlineData("GetQueryFilters", false)]
    [InlineData("GetQueryFiltersLegacy", true)]
    public async Task ExposesLocalTagAlongsideFriendTags(string action, bool legacy)
    {
        var (filter, _, _) = CreateFilter();
        var context = CreateContext("Filter", action);
        context.ActionArguments["includeItemTypes"] = new[] { BaseItemKind.Movie };
        var current = new QueryFilters { Tags = ["Shared by Alice"] };
        var old = new QueryFiltersLegacy { Tags = ["Shared by Alice"] };

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, [], context.Controller)
        {
            Result = new ObjectResult(legacy ? old : current)
        }));

        Assert.Equal(2, (legacy ? old.Tags : current.Tags).Count);
        Assert.Contains("Shared by Alice", legacy ? old.Tags : current.Tags);
        Assert.Contains(Text.Get("LocalSourceTag"), legacy ? old.Tags : current.Tags);
    }

    [Fact]
    public async Task SkipsLocalTagWhenLibraryHasNoFederatedItems()
    {
        var (filter, stub, _) = CreateFilter();
        stub.Items = [new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv") }];
        var context = CreateContext("Filter", "GetQueryFilters");
        context.ActionArguments["includeItemTypes"] = new[] { BaseItemKind.Movie };
        var current = new QueryFilters { Tags = ["Action"] };

        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, [], context.Controller)
        {
            Result = new ObjectResult(current)
        }));

        Assert.Equal(["Action"], current.Tags);
    }

    [Theory]
    [InlineData("GetItems", false)]
    [InlineData("GetItemsByUserIdLegacy", true)]
    public async Task AppliesSourceExclusionsBeforeJellyfinPaginates(string action, bool includeAlice)
    {
        var (filter, library, _) = CreateFilter();
        var local = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv") };
        var alice = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "alice", "movie.strm"), Tags = ["Fédération : Alice"] };
        var claire = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "claire", "movie.strm") };
        library.Items = [local, alice, claire];

        var context = CreateContext("Items", action);
        var priorExclusion = Guid.NewGuid();
        context.ActionArguments["tags"] = includeAlice
            ? new[] { "Bloom · Ce serveur", "federation alice" }
            : new[] { "Bloom · This server" };
        context.ActionArguments["excludeItemIds"] = new[] { priorExclusion };
        context.ActionArguments["includeItemTypes"] = new[] { BaseItemKind.Movie };
        context.ActionArguments["limit"] = 1;

        await filter.OnActionExecutionAsync(context, () =>
        {
            var excluded = Assert.IsType<Guid[]>(context.ActionArguments["excludeItemIds"]);
            Assert.Contains(priorExclusion, excluded);
            Assert.Contains(claire.Id, excluded);
            Assert.DoesNotContain(local.Id, excluded);
            Assert.Equal(!includeAlice, excluded.Contains(alice.Id));
            Assert.Empty(Assert.IsType<string[]>(context.ActionArguments["tags"]));
            Assert.Equal(1, context.ActionArguments["limit"]);
            return Task.FromResult(new ActionExecutedContext(context, [], context.Controller));
        });
    }

    [Fact]
    public async Task PreservesNormalTagsWhenFilteringBySource()
    {
        var (filter, library, store) = CreateFilter();
        store.Update(s => s.Peers.Add(new PeerRecord { Id = "alice", Name = "Alice" }));
        var local = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv"), Tags = ["christmas"] };
        var alice = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "alice", "movie.strm"), Tags = ["Shared by Alice", "christmas"] };
        library.Items = [local, alice];

        var context = CreateContext("Items", "GetItems");
        context.ActionArguments["tags"] = new[] { "Shared by Alice", "christmas" };
        context.ActionArguments["includeItemTypes"] = new[] { BaseItemKind.Movie };

        await filter.OnActionExecutionAsync(context, () =>
        {
            var excluded = Assert.IsType<Guid[]>(context.ActionArguments["excludeItemIds"]);
            Assert.Contains(local.Id, excluded);
            Assert.DoesNotContain(alice.Id, excluded);
            Assert.Equal(["christmas"], Assert.IsType<string[]>(context.ActionArguments["tags"]));
            return Task.FromResult(new ActionExecutedContext(context, [], context.Controller));
        });
    }

    [Theory]
    [InlineData("GetItems")]
    [InlineData("GetItemsByUserIdLegacy")]
    public async Task ListsTheItemsToKeepInsideALibrary(string action)
    {
        var (filter, library, _) = CreateFilter();
        var (context, local, alice) = CreateLibraryPage(library, action);
        var priorExclusion = Guid.NewGuid();
        context.ActionArguments["excludeItemIds"] = new[] { priorExclusion };
        context.ActionArguments["tags"] = new[] { "Bloom · This server", "christmas" };

        await Run(filter, context);

        // One id per hidden item would be one SQL parameter each: slow in the thousands, an error past 32,766.
        Assert.Equal([local.Id], Assert.IsType<Guid[]>(context.ActionArguments["ids"]));
        Assert.Equal([priorExclusion], Assert.IsType<Guid[]>(context.ActionArguments["excludeItemIds"]));
        Assert.Equal(["christmas"], Assert.IsType<string[]>(context.ActionArguments["tags"]));

        // Jellyfin only checks that the user may open this library: nothing from elsewhere may be in the list.
        Assert.Equal([context.ActionArguments["parentId"]], library.ListedFrom.Select(f => (object)f.Id));
    }

    [Fact]
    public async Task NothingToKeepGivesAnEmptyPage()
    {
        var (filter, library, _) = CreateFilter();
        var (context, local, alice) = CreateLibraryPage(library);
        context.ActionArguments["tags"] = new[] { "Shared by Nobody" };

        await Run(filter, context);

        // An empty list would be no filter at all, so the whole library.
        var id = Assert.Single(Assert.IsType<Guid[]>(context.ActionArguments["ids"]));
        Assert.DoesNotContain(id, new[] { Guid.Empty, local.Id, alice.Id });
    }

    [Fact]
    public async Task NothingToHideLeavesTheRequestAlone()
    {
        var (filter, library, store) = CreateFilter();
        store.Update(s => s.Peers.Add(new PeerRecord { Id = "alice", Name = "Alice" }));
        var (context, _, _) = CreateLibraryPage(library);
        context.ActionArguments["tags"] = new[] { "Bloom · This server", "Shared by Alice" };

        await Run(filter, context);

        Assert.DoesNotContain("ids", context.ActionArguments);
        Assert.DoesNotContain("excludeItemIds", context.ActionArguments);
        Assert.Empty(Assert.IsType<string[]>(context.ActionArguments["tags"]));
    }

    [Theory]
    [InlineData("no parent")]
    [InlineData("unknown parent")]
    [InlineData("series")]
    [InlineData("plain folder")]
    [InlineData("grouped view")]
    [InlineData("search")]
    [InlineData("own ids")]
    [InlineData("not recursive")]
    [InlineData("no order")]
    [InlineData("resumable")]
    [InlineData("other types")]
    [InlineData("any type")]
    [InlineData("collections asked for")]
    [InlineData("movies grouped into collections")]
    [InlineData("API key")]
    public async Task HidesItemsWhereAListOfItemsToKeepWouldChangeThePage(string request)
    {
        var (filter, library, _) = CreateFilter();
        var (context, local, alice) = CreateLibraryPage(library);
        var args = context.ActionArguments;
        var ownIds = new[] { local.Id, alice.Id };
        switch (request)
        {
            case "no parent": args.Remove("parentId"); break;
            case "unknown parent": library.Folder = null; break;
            case "series": library.Folder = new Series { Id = library.Folder!.Id }; break;
            case "plain folder": library.Folder = new Folder { Id = library.Folder!.Id }; break;
            case "grouped view": library.Folder = new UserView { Id = library.Folder!.Id }; break;
            case "search": args["searchTerm"] = "movie"; break;
            case "own ids": args["ids"] = ownIds; break;
            case "not recursive": args["recursive"] = false; break;
            case "no order": args["sortBy"] = Array.Empty<ItemSortBy>(); break;
            case "resumable": args["filters"] = new[] { ItemFilter.IsFavorite, ItemFilter.IsResumable }; break;
            case "other types": args["includeItemTypes"] = new[] { BaseItemKind.Movie, BaseItemKind.BoxSet }; break;
            case "any type": args["includeItemTypes"] = Array.Empty<BaseItemKind>(); break;
            case "collections asked for": args["collapseBoxSetItems"] = true; break;
            case "movies grouped into collections": library.Configuration.EnableGroupingMoviesIntoCollections = true; break;
            case "API key": context.HttpContext.User = new ClaimsPrincipal(); break;
        }

        await Run(filter, context);

        Assert.Equal([alice.Id], Assert.IsType<Guid[]>(args["excludeItemIds"]));
        if (request == "own ids")
        {
            Assert.Equal(ownIds, args["ids"]);
        }
        else
        {
            Assert.DoesNotContain("ids", args);
        }
    }

    [Fact]
    public void SourcesEndpointListsLocalAndPeersWithHiddenTags()
    {
        var (_, library, store) = CreateFilter();
        store.Update(s =>
        {
            s.Peers.Add(new PeerRecord { Id = "bob-id", Name = "Bob" });
            s.Peers.Add(new PeerRecord { Id = "alice-id", Name = "Alice" });
        });
        library.Items =
        [
            new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv"), Tags = ["christmas"] },
            new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "bob-id", "m.strm"), Tags = ["Shared by Bob"] },
            new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "alice-id", "m.strm"), Tags = ["Fédération : Alice"] }
        ];

        var controller = CreateController(library, store);
        var result = controller.Sources(null, "Movie");
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<LibrarySourcesResponse>(ok.Value);

        Assert.True(payload.HasOtherTags);
        Assert.Equal(["local", "alice-id", "bob-id"], payload.Sources.Select(s => s.Id));
        Assert.True(payload.Sources[0].IsLocal);
        Assert.Equal("Alice", payload.Sources[1].Name);
        Assert.Equal("Bob", payload.Sources[2].Name);
        Assert.Contains("Bloom · This server", payload.HiddenTags);
        Assert.Contains("Bloom · Ce serveur", payload.HiddenTags);
        Assert.Contains("Fédération : Alice", payload.HiddenTags);
        Assert.Contains("Shared by Bob", payload.HiddenTags);
    }

    [Fact]
    public void SourcesEndpointOmitsCategoryWhenOnlyOneSourceExists()
    {
        var (_, library, store) = CreateFilter();
        store.Update(s => s.Peers.Add(new PeerRecord { Id = "alice-id", Name = "Alice" }));
        library.Items = [new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv") }];

        var controller = CreateController(library, store);
        var ok = Assert.IsType<OkObjectResult>(controller.Sources(null, "Movie").Result);
        var payload = Assert.IsType<LibrarySourcesResponse>(ok.Value);

        Assert.Empty(payload.Sources);
        Assert.False(payload.HasOtherTags);
        // A user who sees none of Alice's items doesn't learn her name.
        Assert.DoesNotContain(payload.HiddenTags, t => t.Contains("Alice", StringComparison.Ordinal));
    }

    [Fact]
    public void ScriptAssetServesFilterScript()
    {
        var (_, library, store) = CreateFilter();
        var controller = CreateController(library, store);
        controller.ControllerContext.HttpContext = new DefaultHttpContext();

        var result = controller.ScriptAsset(LibraryFilterController.ScriptVersion);
        Assert.Equal("application/javascript; charset=utf-8", result.ContentType);
        Assert.Contains("bloomSources-accordion", result.Content);
        Assert.Contains("Bloom/Sources", result.Content);
        Assert.Equal("public, max-age=31536000, immutable", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("/web/index.html", "../Bloom/Web/library-filter.js")]
    [InlineData("/jellyfin/web/", "../Bloom/Web/library-filter.js")]
    [InlineData("/web", "Bloom/Web/library-filter.js")]
    public async Task MiddlewareInjectsScriptIntoWebIndexHtml(string path, string expectedPrefix)
    {
        var middleware = new WebClientFilterMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.ETag = "\"abc123\"";
            await ctx.Response.WriteAsync("<html><body><div id=\"root\"></div></body></html>");
        });

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Headers.IfNoneMatch = "\"abc123\"";
        var body = new MemoryStream();
        context.Response.Body = body;

        await middleware.InvokeAsync(context);

        var html = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains($"<script defer src=\"{expectedPrefix}?v={LibraryFilterController.ScriptVersion}\"></script></body>", html);
        Assert.Equal(body.Length, context.Response.ContentLength);
        Assert.Equal($"\"abc123-bloom-{LibraryFilterController.ScriptVersion}\"", context.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task MiddlewareKeeps304WhenETagAlreadyMatchesCurrentScript()
    {
        string? forwardedIfNoneMatch = null;
        var middleware = new WebClientFilterMiddleware(ctx =>
        {
            forwardedIfNoneMatch = ctx.Request.Headers.IfNoneMatch.ToString();
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            ctx.Response.Headers.ETag = "\"abc123\"";
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/web/index.html";
        context.Request.Headers.IfNoneMatch = $"\"abc123-bloom-{LibraryFilterController.ScriptVersion}\"";

        await middleware.InvokeAsync(context);

        Assert.Equal("\"abc123\"", forwardedIfNoneMatch);
        Assert.Equal(StatusCodes.Status304NotModified, context.Response.StatusCode);
        Assert.Equal($"\"abc123-bloom-{LibraryFilterController.ScriptVersion}\"", context.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task StartupFilterInjectsScriptThroughRealStaticFilesAndCompression()
    {
        var webRoot = Path.Combine(Path.GetTempPath(), "bloom-web-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(webRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!DOCTYPE html><html><body><div id=\"reactRoot\"></div></body></html>");

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddResponseCompression();
            builder.Services.AddSingleton<IStartupFilter, WebInjectionStartupFilter>();

            await using var app = builder.Build();
            app.UseResponseCompression();
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(webRoot), RequestPath = "/web" });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(webRoot), RequestPath = "/web" });
            await app.StartAsync();

            var address = app.Urls.First();
            using var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
            var response = await client.GetAsync(address + "/web/index.html");
            var html = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains($"<script defer src=\"../Bloom/Web/library-filter.js?v={LibraryFilterController.ScriptVersion}\"></script></body>", html);

            var etag = response.Headers.ETag?.ToString();
            Assert.NotNull(etag);
            Assert.Contains($"-bloom-{LibraryFilterController.ScriptVersion}", etag);

            using var conditional = new HttpRequestMessage(HttpMethod.Get, address + "/web/");
            conditional.Headers.IfNoneMatch.ParseAdd(etag);
            var cached = await client.SendAsync(conditional);
            Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        }
        finally
        {
            Directory.Delete(webRoot, true);
        }
    }

    private static ActionExecutingContext CreateContext(string controller, string action)
        => new(new ActionContext(new DefaultHttpContext(), new RouteData(), new ControllerActionDescriptor
        {
            ControllerName = controller,
            ActionName = action
        }), [], new Dictionary<string, object?>(), new object());

    /// <summary>A signed-in user's page of a movie library, filtered on this server, holding one movie of ours and one of Alice's.</summary>
    private static (ActionExecutingContext Context, Movie Local, Movie Alice) CreateLibraryPage(LibraryStub library, string action = "GetItems")
    {
        var local = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "local.mkv") };
        var alice = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(library.MediaRoot, "alice", "movie.strm") };
        library.Items = [local, alice];
        library.Folder = new CollectionFolder { Id = Guid.NewGuid() };

        var context = CreateContext("Items", action);
        context.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N"))]));
        context.ActionArguments["parentId"] = library.Folder.Id;
        context.ActionArguments["recursive"] = true;
        context.ActionArguments["includeItemTypes"] = new[] { BaseItemKind.Movie };
        context.ActionArguments["sortBy"] = new[] { ItemSortBy.SortName };
        context.ActionArguments["tags"] = new[] { "Bloom · This server" };
        return (context, local, alice);
    }

    private static Task Run(LibrarySourceFilter filter, ActionExecutingContext context)
        => filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, [], context.Controller)));

    private static (LibrarySourceFilter Filter, LibraryStub Stub, FederationStore Store) CreateFilter()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        var stub = (LibraryStub)library;
        var paths = new FederationPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        stub.MediaRoot = paths.DefaultMediaRoot;
        var store = new FederationStore(paths, null, NullLogger<FederationStore>.Instance);
        var catalog = new CatalogService(library, store, null!, NullLogger<CatalogService>.Instance);
        var configuration = DispatchProxy.Create<IServerConfigurationManager, ConfigurationStub>();
        ((ConfigurationStub)configuration).Configuration = stub.Configuration;
        return (new LibrarySourceFilter(library, catalog, store, configuration), stub, store);
    }

    private static LibraryFilterController CreateController(LibraryStub stub, FederationStore store)
    {
        var library = (ILibraryManager)(object)stub;
        var users = DispatchProxy.Create<IUserManager, UserStub>();
        var catalog = new CatalogService(library, store, null!, NullLogger<CatalogService>.Instance);
        return new LibraryFilterController(library, users, catalog, store)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    public class LibraryStub : DispatchProxy
    {
        public string MediaRoot { get; set; } = string.Empty;

        public IReadOnlyList<BaseItem> Items { get; set; } = [];

        public Folder? Folder { get; set; }

        public IReadOnlyList<BaseItem> ListedFrom { get; private set; } = [];

        public ServerConfiguration Configuration { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(ILibraryManager.GetItemById):
                    return Folder?.Id == (Guid)args![0]! ? Folder : null;
                case nameof(ILibraryManager.GetItemList):
                    ListedFrom = args!.ElementAtOrDefault(1) as IReadOnlyList<BaseItem> ?? [];
                    return Items;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    public class ConfigurationStub : DispatchProxy
    {
        public ServerConfiguration Configuration { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_" + nameof(IServerConfigurationManager.Configuration) ? Configuration : throw new NotSupportedException(targetMethod?.Name);
    }

    public class UserStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IUserManager.GetUserById) ? null : throw new NotSupportedException(targetMethod?.Name);
    }
}
