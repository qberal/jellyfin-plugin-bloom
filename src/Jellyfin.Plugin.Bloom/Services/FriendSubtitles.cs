using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Asks a friend's server for the subtitles inside its files and puts them where Jellyfin keeps those it extracts.
/// Jellyfin would read the friend's whole file to find them. Whenever this does not work, it still does.
/// </summary>
public sealed class FriendSubtitles : IDisposable
{
    /// <summary>Added to the path of a subtitle that came from a friend: which tracks the file had.</summary>
    private const string MarkExtension = ".bloom";

    /// <summary>The largest ones are pictures (PGS): about 100 MB for a long movie.</summary>
    private const long MaxBytes = 512L * 1024 * 1024;

    /// <summary>Downloads of one subtitle before we do without: the line may be cut, or our disk full.</summary>
    private const int MaxDownloads = 5;

    /// <summary>The first answer only has to say that the friend's server is on it.</summary>
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(3);

    /// <summary>Time for an answer to arrive, or for more of it.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10);

    private readonly CatalogService _catalog;
    private readonly FederationStore _store;
    private readonly PeerClient _client;
    private readonly IPathManager _paths;
    private readonly ILogger<FriendSubtitles> _logger;

    // One request at a time per subtitle, however many apps and segments wait for it.
    private readonly ConcurrentDictionary<(string Path, string Tracks), Lazy<Task<bool>>> _asking = new();

    // Friends and subtitles left to Jellyfin for a while.
    private readonly MemoryCache _without = new(new MemoryCacheOptions());

    /// <summary>
    /// Initializes a new instance of the <see cref="FriendSubtitles"/> class.
    /// </summary>
    /// <param name="catalog">Catalog service.</param>
    /// <param name="store">Store.</param>
    /// <param name="client">Peer client.</param>
    /// <param name="paths">Where Jellyfin keeps what it extracts.</param>
    /// <param name="logger">Logger.</param>
    public FriendSubtitles(CatalogService catalog, FederationStore store, PeerClient client, IPathManager paths, ILogger<FriendSubtitles> logger)
    {
        _catalog = catalog;
        _store = store;
        _client = client;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Gets or sets how long a friend's server may take in all. Jellyfin gives up an extraction after 30 minutes, over
    /// there too.
    /// </summary>
    internal TimeSpan Total { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>Gets or sets the pause before asking again a friend's server that stopped answering.</summary>
    internal TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets a subtitle inside a friend's file, unless it is already on our disk.
    /// </summary>
    /// <param name="video">Friend's movie or episode.</param>
    /// <param name="source">What we know of its file.</param>
    /// <param name="track">The subtitle.</param>
    /// <param name="current">Whether what we know was checked lately: a subtitle that Jellyfin extracted is then the right one.</param>
    /// <param name="cancellationToken">Stops waiting (the request itself goes on, for the others and the next time).</param>
    /// <returns>Whether Jellyfin will find it on our disk, or has to extract it.</returns>
    /// <exception cref="FileNotFoundException">The friend's server is on it, but it takes too long.</exception>
    public async Task<bool> GetAsync(Video video, MediaSourceInfo source, MediaStream track, bool current, CancellationToken cancellationToken)
    {
        if (!track.IsExtractableSubtitleStream || TrackDetails.Fingerprint(source.MediaStreams) is not { } tracks || SharedTracks.PathOf(_paths, source, track) is not { } path)
        {
            return false;
        }

        if (new FileInfo(path) is { Exists: true, Length: > 0 })
        {
            if (!File.Exists(path + MarkExtension))
            {
                return current;
            }

            if (await File.ReadAllTextAsync(path + MarkExtension, cancellationToken).ConfigureAwait(false) == tracks)
            {
                return true;
            }
        }

        // The friend's file may have been replaced by another one: what came from the old one is not right any more.
        var folder = Path.GetDirectoryName(path)!;
        foreach (var mark in Directory.Exists(folder) ? Directory.GetFiles(folder, "*" + MarkExtension) : [])
        {
            // Empty: being written, for somebody else.
            var known = await File.ReadAllTextAsync(mark, cancellationToken).ConfigureAwait(false);
            if (known.Length > 0 && known != tracks)
            {
                File.Delete(mark[..^MarkExtension.Length]);
                File.Delete(mark);
            }
        }

        if (_store.FindPeer(_catalog.PeerIdOf(video.Path)) is not { Enabled: true, RevokedByPeer: false } peer
            || !Uri.TryCreate(source.Path, UriKind.Absolute, out var url) || !Guid.TryParse(url.Segments[^1], out var remoteId)
            || _without.TryGetValue(peer.Id, out _) || _without.TryGetValue((path, tracks), out _))
        {
            return false;
        }

        var query = string.Create(CultureInfo.InvariantCulture, $"/Bloom/Peer/Track/{remoteId:N}/{TrackDetails.IndexInFile(source.MediaStreams, track)}?tracks={tracks}&wait=");
        return await _asking.GetOrAdd((path, tracks), key => new Lazy<Task<bool>>(() => AskAsync(peer, query, key.Path, key.Tracks))).Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _without.Dispose();

    private async Task<bool> AskAsync(PeerRecord peer, string query, string path, string tracks)
    {
        var started = Stopwatch.GetTimestamp();
        var heard = started;
        var accepted = false;
        var downloads = 0;
        try
        {
            while (Stopwatch.GetElapsedTime(started) < Total)
            {
                var wait = accepted ? SharedTracks.MaxWait : FirstWait;
                using var timeout = new CancellationTokenSource(wait + Silence);
                HttpStatusCode? status = null;
                try
                {
                    using var response = await _client.GetRawAsync(PeerEndpoint.From(peer), query + wait.TotalSeconds.ToString(CultureInfo.InvariantCulture), timeout.Token, TimeSpan.Zero).ConfigureAwait(false);
                    status = response.StatusCode;
                    if (status == HttpStatusCode.OK)
                    {
                        if (response.Content.Headers.ContentLength is not (> 0 and <= MaxBytes) || ++downloads > MaxDownloads)
                        {
                            status = HttpStatusCode.Conflict;
                        }
                        else
                        {
                            await SaveAsync(response, path, tracks, timeout).ConfigureAwait(false);
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Bloom: no subtitle from {Peer} yet for {Path}", peer.Name, path);
                }

                switch (status)
                {
                    case HttpStatusCode.OK or HttpStatusCode.Accepted:
                        // Not ready, or cut while it arrived.
                        accepted = true;
                        heard = Stopwatch.GetTimestamp();
                        break;
                    case HttpStatusCode.NotFound:
                        // An older Bloom.
                        _without.Set(peer.Id, true, TimeSpan.FromHours(1));
                        return false;
                    case HttpStatusCode.Conflict:
                        // Its file is not the one we know, or it cannot take the subtitle out either.
                        _without.Set((path, tracks), true, TimeSpan.FromMinutes(10));
                        return false;
                    default:
                        // Off. Or starting again, if it was on it a moment ago.
                        if (!accepted || Stopwatch.GetElapsedTime(heard) > Waking.Budget)
                        {
                            _without.Set(peer.Id, true, TimeSpan.FromMinutes(1));
                            return false;
                        }

                        break;
                }

                await Task.Delay(status == HttpStatusCode.Accepted ? Pause / 5 : Pause).ConfigureAwait(false);
            }
        }
        finally
        {
            _asking.TryRemove((path, tracks), out _);
        }

        // Jellyfin would not find it in time either, over the internet.
        throw new FileNotFoundException($"{peer.Name} is still looking for this subtitle in its file.", path);
    }

    /// <summary>
    /// Saves a subtitle under its name once all of it is there.
    /// </summary>
    private static async Task SaveAsync(HttpResponseMessage response, string path, string tracks, CancellationTokenSource timeout)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        try
        {
            long size = 0;
            timeout.CancelAfter(Silence);
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var output = File.Create(part);
                await using (output.ConfigureAwait(false))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                        size += read;
                        timeout.CancelAfter(Silence);
                    }
                }
            }

            if (size != response.Content.Headers.ContentLength)
            {
                throw new IOException("The subtitle was cut.");
            }

            await File.WriteAllTextAsync(path + MarkExtension, tracks, CancellationToken.None).ConfigureAwait(false);
            File.Move(part, path, true);
        }
        finally
        {
            File.Delete(part);
        }
    }
}
