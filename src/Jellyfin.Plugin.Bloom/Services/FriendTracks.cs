using System;
using System.Collections.Generic;
using System.IO;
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
/// once per font. Playback has just analysed the file: this hands Jellyfin what it found then. Subtitles are asked to the
/// friend's server first (<see cref="FriendSubtitles"/>).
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
    private readonly FriendSubtitles _subtitles;
    private readonly ILogger<FriendTracks> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FriendTracks"/> class.
    /// </summary>
    /// <param name="catalog">Catalog service.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSources">Media source manager.</param>
    /// <param name="subtitles">Gets subtitles from friends.</param>
    /// <param name="logger">Logger.</param>
    public FriendTracks(CatalogService catalog, ILibraryManager libraryManager, IMediaSourceManager mediaSources, FriendSubtitles subtitles, ILogger<FriendTracks> logger)
    {
        _catalog = catalog;
        _libraryManager = libraryManager;
        _mediaSources = mediaSources;
        _subtitles = subtitles;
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
        if (method == nameof(ISubtitleEncoder.GetSubtitles) && args is [BaseItem item, string sourceId, int index, ..] && Find(sourceId) is { } video && Known(item, sourceId) is { } source)
        {
            var analysed = IsAnalysed(video, source);
            if (analysed)
            {
                args[0] = new AnalysedVideo(item, source);
            }

            return GetSubtitleAsync(video, source, index, analysed, args, _ => args[0] = new AnalysedVideo(item, source));
        }

        // To burn a subtitle into the picture, or to send one made of pictures. Jellyfin does not analyse the file here.
        if (method == nameof(ISubtitleEncoder.GetSubtitleFilePath) && args is [MediaStream { IsExternal: false } wanted, MediaSourceInfo asked, ..] && Find(asked.Id) is { } friends
            && Known(friends, asked.Id) is { } known && TrackDetails.Fingerprint(known.MediaStreams) == TrackDetails.Fingerprint(asked.MediaStreams))
        {
            return GetSubtitleAsync(friends, known, wanted.Index, true, args, track => (args[0], args[1]) = (track, known));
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
            || Find(sourceId) is not { } video || Known(item, sourceId) is not { } source || !IsAnalysed(video, source) || !source.MediaAttachments.Any(a => a.Index == index))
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
    /// What Jellyfin knows of a friend's file, in a copy of our own. It must know its video: Jellyfin analyses the others.
    /// </summary>
    private MediaSourceInfo? Known(BaseItem item, string sourceId)
        => _mediaSources.GetStaticMediaSources(item, false).FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase)) is { } source
            && source.MediaStreams.Any(s => s.Type == MediaStreamType.Video)
                ? source
                : null;

    /// <summary>
    /// Whether Jellyfin has just analysed a friend's file. Otherwise it only knows what the friend's catalog says, or the
    /// file may have changed since.
    /// </summary>
    private static bool IsAnalysed(Video video, MediaSourceInfo source)
        => DateTime.UtcNow - video.DateLastRefreshed < GoodFor && source.MediaStreams.Any(s => s.Type == MediaStreamType.Video && FriendStreams.IsProbed(s));

    /// <summary>
    /// Gets a subtitle from the friend's server, then has Jellyfin read that one and nothing else of the friend's file.
    /// </summary>
    private async Task GetSubtitleAsync(Video video, MediaSourceInfo source, int index, bool analysed, object?[] args, Action<MediaStream> found)
    {
        var track = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && s.Index == index);
        try
        {
            if (track is not null && await _subtitles.GetAsync(video, source, track, analysed, args.OfType<CancellationToken>().FirstOrDefault()).ConfigureAwait(false))
            {
                SharedTracks.Keep(source, track);
                found(track);
            }
        }
        catch (Exception ex) when (ex is not (FileNotFoundException or OperationCanceledException))
        {
            _logger.LogWarning(ex, "Bloom: Jellyfin extracts subtitle {Index} of {Path} itself", index, video.Path);
        }
    }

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
