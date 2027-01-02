using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Gets the subtitles and fonts inside a friend's file faster. Jellyfin analyses a .strm again each time an app asks for
/// one of them (or for a few seconds of a subtitle), even when it is already on our disk, and reads the friend's file
/// once per font. Playback has just analysed the file: this hands Jellyfin what it found then.
/// </summary>
public sealed class FriendTracks
{
    /// <summary>
    /// How long an analysis is good for. Apps ask for subtitles and fonts while they play, and starting to play analyses
    /// the file.
    /// </summary>
    private static readonly TimeSpan GoodFor = TimeSpan.FromHours(24);

    private readonly CatalogService _catalog;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSources;
    private readonly ILogger<FriendTracks> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FriendTracks"/> class.
    /// </summary>
    /// <param name="catalog">Catalog service.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSources">Media source manager.</param>
    /// <param name="logger">Logger.</param>
    public FriendTracks(CatalogService catalog, ILibraryManager libraryManager, IMediaSourceManager mediaSources, ILogger<FriendTracks> logger)
    {
        _catalog = catalog;
        _libraryManager = libraryManager;
        _mediaSources = mediaSources;
        _logger = logger;
    }

    /// <summary>
    /// Called before Jellyfin gives a subtitle to an app.
    /// </summary>
    /// <param name="method">Method of <see cref="ISubtitleEncoder"/>.</param>
    /// <param name="args">Its arguments.</param>
    /// <returns>What to wait for, or null.</returns>
    public Task? BeforeSubtitle(string method, object?[] args)
    {
        if (method == nameof(ISubtitleEncoder.GetSubtitles) && args is [BaseItem item, string sourceId, ..] && Analysed(item, sourceId) is { } source)
        {
            args[0] = new AnalysedVideo(item, source);
        }

        return null;
    }

    /// <summary>
    /// Called before Jellyfin gives a font to an app.
    /// </summary>
    /// <param name="own">Jellyfin's own service.</param>
    /// <param name="method">Method of <see cref="IAttachmentExtractor"/>.</param>
    /// <param name="args">Its arguments.</param>
    /// <returns>What to wait for, or null.</returns>
    public Task? BeforeFont(IAttachmentExtractor own, string method, object?[] args)
    {
        // The list of fonts is checked too: a library scan empties it.
        if (method != nameof(IAttachmentExtractor.GetAttachment) || args is not [BaseItem item, string sourceId, int index, ..]
            || Analysed(item, sourceId) is not { } source || !source.MediaAttachments.Any(a => a.Index == index))
        {
            return null;
        }

        args[0] = new AnalysedVideo(item, source);
        return ExtractFontsAsync(own, source);
    }

    /// <summary>
    /// A friend's movie or episode, by the id of its version.
    /// </summary>
    private Video? Find(string? sourceId)
        => Guid.TryParse(sourceId, out var id) && _libraryManager.GetItemById(id) is Video { IsShortcut: true } video && _catalog.IsFederatedPath(video.Path) ? video : null;

    /// <summary>
    /// What Jellyfin knows of a friend's file, if it has just analysed it. Otherwise it only knows what the friend's
    /// catalog says, or the file may have changed since.
    /// </summary>
    private MediaSourceInfo? Analysed(BaseItem item, string sourceId)
        => Find(sourceId) is { } video && DateTime.UtcNow - video.DateLastRefreshed < GoodFor
            && _mediaSources.GetStaticMediaSources(item, false).FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase)) is { } source
            && source.MediaStreams.Any(s => s.Type == MediaStreamType.Video && FriendStreams.IsProbed(s))
                ? source
                : null;

    private async Task ExtractFontsAsync(IAttachmentExtractor own, MediaSourceInfo source)
    {
        try
        {
            // One reading of the friend's file for all the fonts. Does nothing once they are on our disk.
            await own.ExtractAllAttachments(source.Path, source, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bloom: fonts of {Id} are extracted one by one", source.Id);
        }
    }

    /// <summary>
    /// A friend's item with the version to read, already analysed: Jellyfin analyses an item when its path is a .strm.
    /// Only handed to Jellyfin for one call, never saved.
    /// </summary>
    private sealed class AnalysedVideo : Video
    {
        private readonly MediaSourceInfo _source;

        public AnalysedVideo(BaseItem item, MediaSourceInfo source)
        {
            Id = item.Id;
            Path = source.Path;
            _source = source;
        }

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution) => [_source];
    }
}
