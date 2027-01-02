using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Bloom.Api;

/// <summary>
/// Before playing, apps ask Jellyfin how to play the item (<c>/Items/{id}/PlaybackInfo</c>), and Jellyfin reads a
/// friend's .strm stream right then. When the item is a friend's, this filter first makes sure the friend's server is
/// up, waking it if it sleeps when idle: the app shows its loading spinner meanwhile, instead of a playback error.
/// When nothing answers, the app gets its error right away: Jellyfin would try to read the stream, for a long time or
/// forever, then offer it all the same.
/// </summary>
public sealed class WakeFriendFilter : IAsyncActionFilter
{
    private readonly CatalogService _catalog;
    private readonly FederationStore _store;
    private readonly PeerWaker _waker;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="WakeFriendFilter"/> class.
    /// </summary>
    /// <param name="catalog">Catalog service.</param>
    /// <param name="store">Store.</param>
    /// <param name="waker">Waker.</param>
    /// <param name="libraryManager">Library manager.</param>
    public WakeFriendFilter(CatalogService catalog, FederationStore store, PeerWaker waker, ILibraryManager libraryManager)
    {
        _catalog = catalog;
        _store = store;
        _waker = waker;
        _libraryManager = libraryManager;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "MediaInfo", ActionName: "GetPlaybackInfo" or "GetPostedPlaybackInfo" }
            && _store.FindPeer(_catalog.PeerIdOf(PlayedPath(context))) is { Enabled: true, RevokedByPeer: false } peer)
        {
            var result = await _waker.WaitUpAsync(peer, context.HttpContext.RequestAborted).ConfigureAwait(false);

            // A server that sleeps may still be starting: Jellyfin goes on waiting for it.
            if (result == WakeResult.NoAnswer && !peer.Sleeps && !OffersOtherVersions(context))
            {
                context.Result = new StatusCodeResult(StatusCodes.Status502BadGateway);
                return;
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the app may play another version than the friend's: when it did not pick one, Jellyfin gives it them all,
    /// ours included.
    /// </summary>
    private bool OffersOtherVersions(ActionExecutingContext context)
    {
        var args = context.ActionArguments;
        var picked = args.TryGetValue("mediaSourceId", out var query) ? query as string : null;
        if (picked is null && args.TryGetValue("playbackInfoDto", out var dto) && dto is not null)
        {
            picked = dto.GetType().GetProperty("MediaSourceId")?.GetValue(dto) as string;
        }

        return string.IsNullOrWhiteSpace(picked)
            && args.TryGetValue("itemId", out var item) && item is Guid itemId
            && _libraryManager.GetItemById(itemId)?.GetMediaSources(false).Count > 1;
    }

    /// <summary>
    /// Path of the version about to be played: the media source the app picked (a friend's version of one of our
    /// movies), or else the item itself.
    /// </summary>
    private string? PlayedPath(ActionExecutingContext context)
    {
        var args = context.ActionArguments;
        var sourceId = args.TryGetValue("mediaSourceId", out var query) ? query as string : null;
        if (sourceId is null && args.TryGetValue("playbackInfoDto", out var dto) && dto is not null)
        {
            sourceId = dto.GetType().GetProperty("MediaSourceId")?.GetValue(dto) as string;
        }

        if (Guid.TryParse(sourceId, out var id) && _libraryManager.GetItemById(id) is { } source)
        {
            return source.Path;
        }

        return args.TryGetValue("itemId", out var item) && item is Guid itemId ? _libraryManager.GetItemById(itemId)?.Path : null;
    }
}
