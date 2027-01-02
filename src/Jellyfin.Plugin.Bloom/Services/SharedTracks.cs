using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Takes subtitles out of our files for friends, with Jellyfin's own extraction: a friend who reads our file over the
/// internet has to download all of it to find them. They are kept where Jellyfin keeps them for our own users.
/// </summary>
public sealed class SharedTracks : IDisposable
{
    /// <summary>Longest wait for one answer: proxies cut requests that stay silent, often after a minute.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);

    /// <summary>Files read at the same time: each one is read from start to end, at the speed of the disk.</summary>
    private const int MaxReading = 2;

    /// <summary>Files being read or next in line. Past that, friends ask again.</summary>
    private const int MaxFiles = 8;

    private readonly IMediaSourceManager _mediaSources;
    private readonly ISubtitleEncoder _subtitles;
    private readonly IPathManager _paths;
    private readonly ILogger<SharedTracks> _logger;
    private readonly SemaphoreSlim _reading = new(MaxReading);

    // One extraction at a time per file. Gives the subtitle it was started for.
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _files = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="SharedTracks"/> class.
    /// </summary>
    /// <param name="mediaSources">Media source manager.</param>
    /// <param name="subtitles">Jellyfin's extraction.</param>
    /// <param name="paths">Where Jellyfin keeps what it extracts.</param>
    /// <param name="logger">Logger.</param>
    public SharedTracks(IMediaSourceManager mediaSources, ISubtitleEncoder subtitles, IPathManager paths, ILogger<SharedTracks> logger)
    {
        _mediaSources = mediaSources;
        _subtitles = subtitles;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Takes a subtitle out of one of our files. Goes on when nobody waits any more: it is there for the next request.
    /// </summary>
    /// <param name="video">Our movie or episode, which the friend may see.</param>
    /// <param name="index">Position of the track in the file.</param>
    /// <param name="tracks">What the friend knows of the tracks (<see cref="TrackDetails.Fingerprint"/>).</param>
    /// <param name="wait">How long to wait for it.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>Whether we are done, and then the subtitle, or null when it cannot be given.</returns>
    public async Task<(bool Ready, string? Path)> GetAsync(Video video, int index, string? tracks, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (Find(video, index, tracks) is not { } found)
        {
            return (true, null);
        }

        var (source, track, path) = found;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > MaxWait ? MaxWait : wait);
        try
        {
            while (true)
            {
                if (_files.Count >= MaxFiles && !_files.ContainsKey(source.Id))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), limit.Token).ConfigureAwait(false);
                    continue;
                }

                var extraction = _files.GetOrAdd(source.Id, _ => new Lazy<Task<string>>(() => Task.Run(() => ExtractAsync(source, track, path), CancellationToken.None)));
                if (await extraction.Value.WaitAsync(limit.Token).ConfigureAwait(false) == path)
                {
                    return (true, IsExtracted(path) ? path : null);
                }

                // That was for another track of the same file: ours has most likely been extracted with it.
            }
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _reading.Dispose();

    /// <summary>
    /// Where Jellyfin keeps a subtitle taken out of a file. If that changes, files are not found there and friends do without.
    /// </summary>
    /// <param name="paths">Jellyfin's paths.</param>
    /// <param name="source">Version of the movie.</param>
    /// <param name="track">The subtitle.</param>
    /// <returns>The path.</returns>
    internal static string? PathOf(IPathManager paths, MediaSourceInfo source, MediaStream track) => paths.GetSubtitlePath(source.Id, track.Index, track.Codec?.ToLowerInvariant() switch
    {
        "pgssub" => ".sup",
        "ass" => ".ass",
        "ssa" => ".ssa",
        var codec => MediaStream.IsVobSubFormat(codec) ? ".mks" : ".srt"
    });

    /// <summary>
    /// Has Jellyfin extract one subtitle and leave the others. They stay in the list: Jellyfin counts them.
    /// </summary>
    /// <param name="source">Version of the movie, that nothing else uses.</param>
    /// <param name="track">The subtitle, from that version.</param>
    /// <param name="andText">Keep those made of text as well.</param>
    internal static void Keep(MediaSourceInfo source, MediaStream track, bool andText = false)
    {
        foreach (var other in source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle && s != track && !(andText && s.IsTextSubtitleStream)))
        {
            other.SupportsExternalStream = false;
        }
    }

    /// <summary>
    /// Finds a subtitle inside one of our files, if we are sure that it is the one the friend asks for.
    /// </summary>
    private (MediaSourceInfo Source, MediaStream Track, string Path)? Find(Video video, int index, string? tracks)
    {
        var id = video.Id.ToString("N");
        var source = _mediaSources.GetStaticMediaSources(video, false).FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (source is not { Protocol: MediaProtocol.File, VideoType: VideoType.VideoFile } || !File.Exists(source.Path) || TrackDetails.Fingerprint(source.MediaStreams) is not { } ours || ours != tracks)
        {
            return null;
        }

        // The file was replaced, and Jellyfin has not looked inside the new one yet.
        if (video.RequiresRefresh())
        {
            return null;
        }

        // Jellyfin counts the streams in its list: a library that hides some of the subtitles shifts the others.
        var track = source.MediaStreams.FirstOrDefault(s => s is { Type: MediaStreamType.Subtitle, IsExternal: false, IsExtractableSubtitleStream: true, SupportsExternalStream: true }
            && TrackDetails.IndexInFile(source.MediaStreams, s) == index);
        return track is not null && EncodingHelper.GetSubtitleStreamIndexForFfmpeg(source, track) == index && PathOf(_paths, source, track) is { } path
            ? (source, track, path)
            : null;
    }

    /// <summary>
    /// Whether Jellyfin has finished with a subtitle: it writes the .meta last.
    /// </summary>
    private static bool IsExtracted(string path) => File.Exists(path + ".meta") && new FileInfo(path) is { Exists: true, Length: > 0 };

    private async Task<string> ExtractAsync(MediaSourceInfo source, MediaStream track, string path)
    {
        var read = !IsExtracted(path);
        if (read)
        {
            await _reading.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            if (!Directory.Exists(Path.GetDirectoryName(path)))
            {
                // First time: all the subtitles in one reading of the file, as Jellyfin does. Except those made of
                // pictures: a movie can have thirty, of 40 MB each, and they stay on our disk.
                Keep(source, track, andText: true);
                var started = Stopwatch.GetTimestamp();
                await _subtitles.ExtractAllExtractableSubtitles(source, CancellationToken.None).ConfigureAwait(false);
                if (!File.Exists(path) && Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(1))
                {
                    // Jellyfin stopped it after its time limit (30 minutes), and would stop the next one too.
                    return path;
                }
            }

            // Nothing to do when it worked. Otherwise another subtitle of the file may be at fault. Jellyfin also
            // checks here that what it has comes from the file as it is now.
            Keep(source, track);
            await _subtitles.ExtractAllExtractableSubtitles(source, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bloom: could not take subtitle {Index} out of {Path}", track.Index, source.Path);
        }
        finally
        {
            if (read)
            {
                _reading.Release();
            }

            _files.TryRemove(source.Id, out _);
        }

        return path;
    }
}
