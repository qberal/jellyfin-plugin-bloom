using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Provider side: decides what a friend may see and builds the catalog of our shared libraries.
/// </summary>
public sealed class CatalogService
{
    private const int MaxStuckBuilds = 3;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(5);

    private static readonly ImageType[] ExportedImages = [ImageType.Primary, ImageType.Backdrop, ImageType.Logo, ImageType.Thumb, ImageType.Banner];

    private readonly ILibraryManager _libraryManager;
    private readonly FederationStore _store;
    private readonly IDbContextFactory<JellyfinDbContext> _dbProvider;
    private readonly ILogger<CatalogService> _logger;
    private readonly ConcurrentDictionary<(Guid LibraryId, string Type), CachedLibrary> _cache = new();
    private readonly Dictionary<(Guid LibraryId, string Type), LibraryBuild> _builds = [];
    private readonly ConcurrentDictionary<(Guid LibraryId, string Type), List<Task>> _running = new();
    private int _changes;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="store">Store.</param>
    /// <param name="dbProvider">Jellyfin's database, used to read trickplay metadata in batches.</param>
    /// <param name="logger">Logger.</param>
    public CatalogService(ILibraryManager libraryManager, FederationStore store, IDbContextFactory<JellyfinDbContext> dbProvider, ILogger<CatalogService> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _dbProvider = dbProvider;
        _logger = logger;
    }

    /// <summary>Gets the clock that tells when a build is stuck.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Maps a Jellyfin collection type to the federated one.
    /// </summary>
    /// <param name="type">Collection type.</param>
    /// <returns>"movies", "tvshows" or null when not shareable.</returns>
    public static string? ToFederatedType(CollectionType? type) => type switch
    {
        CollectionType.movies => "movies",
        CollectionType.tvshows => "tvshows",
        _ => null
    };

    /// <summary>
    /// Outdates the catalogs built so far, and those being built (called when the library changes: for each item during a scan).
    /// </summary>
    public void Invalidate() => Interlocked.Increment(ref _changes);

    /// <summary>
    /// Whether a path lies inside the folder where we materialize friends' items.
    /// Such items are never re-shared: federation is strictly friend-to-friend, not transitive.
    /// </summary>
    /// <param name="path">Path.</param>
    /// <returns>Whether it is federated content.</returns>
    public bool IsFederatedPath(string? path)
        => !string.IsNullOrEmpty(path) && path.StartsWith(MediaRootPrefix(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// The friend a federated item comes from: its files live in <c>&lt;media root&gt;/&lt;friend id&gt;/</c>.
    /// </summary>
    /// <param name="path">Path of the item.</param>
    /// <returns>The friend's server id, or null for our own items.</returns>
    public string? PeerIdOf(string? path)
    {
        if (!IsFederatedPath(path))
        {
            return null;
        }

        var rest = path![MediaRootPrefix().Length..];
        var end = rest.IndexOf(Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return end > 0 ? rest[..end] : null;
    }

    /// <summary>
    /// Names a friend's movie or episode across syncs and scans: its path under the media root, without extension and
    /// with '/' separators ("&lt;friend id&gt;/&lt;library&gt;/&lt;folder&gt;/&lt;file&gt;").
    /// </summary>
    /// <param name="path">Path of the item's video (.strm).</param>
    /// <returns>The key, or null for our own items.</returns>
    public string? FederatedKey(string? path)
    {
        if (!IsFederatedPath(path))
        {
            return null;
        }

        var rest = path![MediaRootPrefix().Length..];
        var ext = Path.GetExtension(rest);
        return (ext.Length > 0 ? rest[..^ext.Length] : rest).Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>
    /// Names a friend's series across syncs and scans: its folder under the media root, with '/' separators
    /// ("&lt;friend id&gt;/&lt;library&gt;/&lt;folder&gt;"). Unlike <see cref="FederatedKey"/>, nothing that looks like
    /// an extension is cut ("Mr. Robot (2015)").
    /// </summary>
    /// <param name="path">Path of the series folder.</param>
    /// <returns>The key, or null for our own series.</returns>
    public string? FederatedFolderKey(string? path)
        => IsFederatedPath(path) ? path![MediaRootPrefix().Length..].TrimEnd(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/') : null;

    private string MediaRootPrefix() => _store.GetMediaRoot().TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    /// <summary>
    /// Lists the shareable libraries of this server.
    /// </summary>
    /// <returns>Libraries.</returns>
    public IReadOnlyList<CatalogLibrary> GetLocalShareableLibraries()
    {
        var result = new List<CatalogLibrary>();
        foreach (var folder in _libraryManager.GetVirtualFolders())
        {
            if (!Guid.TryParse(folder.ItemId, out var id))
            {
                continue;
            }

            var type = folder.CollectionType switch
            {
                CollectionTypeOptions.movies => "movies",
                CollectionTypeOptions.tvshows => "tvshows",
                null => "mixed",
                _ => null
            };

            // A library whose only folders are federated ones is a friend's library: not ours to share.
            if (type is null || (folder.Locations.Length > 0 && folder.Locations.All(IsFederatedPath)))
            {
                continue;
            }

            result.Add(new CatalogLibrary { Id = id.ToString("N"), Name = folder.Name, CollectionType = type });
        }

        return result;
    }

    /// <summary>
    /// Names and types of some of our shareable libraries: what an invite shares.
    /// </summary>
    /// <param name="ids">Library ids.</param>
    /// <returns>Libraries, in the server's order.</returns>
    public List<InviteLibrary> DescribeLibraries(IEnumerable<Guid> ids)
    {
        var wanted = ids.ToHashSet();
        return GetLocalShareableLibraries()
            .Where(l => Guid.TryParse(l.Id, out var id) && wanted.Contains(id))
            .Select(l => new InviteLibrary { Name = l.Name, CollectionType = l.CollectionType })
            .ToList();
    }

    /// <summary>
    /// Lists the libraries a friend may see.
    /// </summary>
    /// <param name="peer">Friend.</param>
    /// <returns>Libraries.</returns>
    public async Task<List<CatalogLibrary>> GetSharedLibrariesAsync(PeerRecord peer)
    {
        var result = new List<CatalogLibrary>();
        foreach (var id in peer.SharedLibraryIds.Distinct())
        {
            if (_libraryManager.GetItemById(id) is not CollectionFolder folder)
            {
                continue;
            }

            var type = ToFederatedType(folder.CollectionType);
            if (folder.CollectionType is null)
            {
                result.Add(await DescribeCatalogAsync(folder, "movies", $"{folder.Name} (Movies)", mixed: true).ConfigureAwait(false));
                result.Add(await DescribeCatalogAsync(folder, "tvshows", $"{folder.Name} (Shows)", mixed: true).ConfigureAwait(false));
            }
            else if (type is not null)
            {
                result.Add(await DescribeCatalogAsync(folder, type, folder.Name, mixed: false).ConfigureAwait(false));
            }
        }

        return result;
    }

    private async Task<CatalogLibrary> DescribeCatalogAsync(CollectionFolder folder, string type, string name, bool mixed) => new()
    {
        Id = CatalogId(folder.Id, mixed ? type : null),
        Name = name,
        CollectionType = type,
        ItemCount = (await GetLibraryAsync(folder, type).ConfigureAwait(false)).Items.Count
    };

    // Keep typed-library IDs unchanged. Mixed libraries use two stable, alphanumeric IDs understood by v1 importers.
    private static string CatalogId(Guid libraryId, string? mixedType) => mixedType + libraryId.ToString("N");

    internal static bool TryParseCatalogId(string? catalogId, out Guid libraryId, out string? mixedType)
    {
        mixedType = null;
        if (Guid.TryParse(catalogId, out libraryId))
        {
            return true;
        }

        if (catalogId?.StartsWith("movies", StringComparison.Ordinal) == true)
        {
            mixedType = "movies";
        }
        else if (catalogId?.StartsWith("tvshows", StringComparison.Ordinal) == true)
        {
            mixedType = "tvshows";
        }

        return mixedType is not null && Guid.TryParseExact(catalogId.AsSpan(mixedType.Length), "N", out libraryId);
    }

    /// <summary>
    /// Returns a page of a shared library, with stream tokens issued for this friend.
    /// </summary>
    /// <param name="peer">Friend.</param>
    /// <param name="libraryId">Library id.</param>
    /// <param name="mixedType">Type of the requested mixed-library catalog, or null for a dedicated library.</param>
    /// <param name="start">Start index.</param>
    /// <param name="limit">Page size.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The page, or null if the library is not shared with this friend.</returns>
    public async Task<CatalogPage?> GetPageAsync(PeerRecord peer, Guid libraryId, string? mixedType, int start, int limit, CancellationToken cancellationToken)
    {
        if (!peer.SharedLibraryIds.Contains(libraryId) || _libraryManager.GetItemById(libraryId) is not CollectionFolder folder)
        {
            return null;
        }

        var type = (folder.CollectionType, mixedType) switch
        {
            (null, "movies" or "tvshows") => mixedType,
            (_, null) => ToFederatedType(folder.CollectionType),
            _ => null
        };
        if (type is null)
        {
            return null;
        }

        var library = await GetLibraryAsync(folder, type, nextPage: start > 0).ConfigureAwait(false);
        start = Math.Max(0, start);
        limit = Math.Clamp(limit, 1, 1000);
        var entries = library.Items.Skip(start).Take(limit).ToList();
        var playableIds = entries.Where(entry => entry.Playable).Select(entry => entry.Id).ToArray();
        ILookup<Guid, TrickplayInfo>? previews = null;
        if (playableIds.Length > 0)
        {
            // Read only this page, in one query. Jellyfin can generate tiles without a library change.
            await using var db = await _dbProvider.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var rows = await db.TrickplayInfos.AsNoTracking().Where(info => playableIds.Contains(info.ItemId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            previews = rows.ToLookup(info => info.ItemId);
        }

        var items = new List<CatalogItem>(entries.Count);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = entry.Item;
            if (entry.Playable)
            {
                copy = entry.Item.ShallowCopy();
                copy.StreamToken = StreamTokens.Compute(peer.StreamSecret, entry.Id);
                var resolutions = previews![entry.Id].Select(TrickplayResolution.From)
                    .Where(r => r.IsValid).OrderBy(r => r.Width).Take(16).ToList();
                if (resolutions.Count > 0)
                {
                    copy.Trickplay = resolutions;
                }
            }

            items.Add(copy);
        }

        return new CatalogPage
        {
            LibraryId = CatalogId(libraryId, mixedType),
            Start = start,
            Total = library.Items.Count,
            Version = library.Version,
            Items = items
        };
    }

    /// <summary>
    /// Whether a friend may access an item (stream, image, subtitle).
    /// </summary>
    /// <param name="peer">Friend.</param>
    /// <param name="item">Item.</param>
    /// <returns>Whether access is allowed.</returns>
    public bool IsItemShared(PeerRecord peer, BaseItem item)
    {
        if (item.IsVirtualItem || IsFederatedPath(item.Path) || item.IsShortcut)
        {
            return false;
        }

        var series = item switch
        {
            Episode e => e.Series,
            Season s => s.Series,
            _ => null
        };
        if (series is not null && IsFederatedPath(series.Path))
        {
            return false;
        }

        return _libraryManager.GetCollectionFolders(item).Any(f => peer.SharedLibraryIds.Contains(f.Id)
            && (f is not CollectionFolder { CollectionType: null } || item is Movie or Series or Season or Episode));
    }

    private static string? FormatDate(DateTime? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// The catalog of a library, built once for all the friends who ask for it at the same time: a change makes them all sync at once.
    /// </summary>
    private Task<CachedLibrary> GetLibraryAsync(CollectionFolder folder, string type, bool nextPage = false)
    {
        var key = (folder.Id, type);

        // A friend goes on reading the catalog it began, even if the library changed since. During a scan it changes
        // faster than we build: each page would need its own build, and the friend wants pages of a single version.
        if (nextPage && _cache.TryGetValue(key, out var cached) && IsRecent(cached))
        {
            return Task.FromResult(cached);
        }

        lock (_builds)
        {
            if (_builds.TryGetValue(key, out var last) && CanShare(last))
            {
                return last.Result.Task;
            }

            // On its own, not in this request: the others still get their answer if this friend gives up.
            var build = _builds[key] = new LibraryBuild();
            _ = Task.Run(() => RunBuildAsync(build, last?.Result.Task ?? Task.CompletedTask, folder, type));
            return build.Result.Task;
        }
    }

    // Everything that changed before a request must be in what it gets, and a failed build is tried again.
    private bool CanShare(LibraryBuild build)
    {
        var result = build.Result.Task;
        return (build.Changes is null || build.Changes == _changes)
            && (!result.IsCompleted || (result.IsCompletedSuccessfully && IsRecent(result.Result)));
    }

    private static bool IsRecent(CachedLibrary library) => DateTime.UtcNow - library.BuiltAt < CacheTtl;

    private async Task RunBuildAsync(LibraryBuild build, Task previous, CollectionFolder folder, string type)
    {
        try
        {
            // One at a time for a library, however often it changes: those who ask meanwhile share the next build.
            await Task.WhenAny(previous).ConfigureAwait(false);
            lock (_builds)
            {
                build.Changes = _changes;
            }

            // A drive that no longer answers can hold a build for ever. It is then left behind as a failed one, and what it
            // may still find is not used. The next ones would hang there too: after a few, they fail at once until one ends.
            var key = (folder.Id, type);
            var running = _running.GetOrAdd(key, _ => []);
            running.RemoveAll(t => t.IsCompleted);
            if (running.Count >= MaxStuckBuilds)
            {
                throw new TimeoutException($"The catalog of {folder.Name} cannot be built: is its drive answering?");
            }

            var work = Task.Run(() => BuildLibrary(folder, type));
            running.Add(work);
            var built = await work.WaitAsync(StuckAfter, Clock).ConfigureAwait(false);
            _cache[key] = built;
            build.Result.SetResult(built);
        }
        catch (Exception ex)
        {
            build.Result.SetException(ex);
        }
    }

    private CachedLibrary BuildLibrary(CollectionFolder folder, string type)
    {
        var started = DateTime.UtcNow;
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = type == "movies"
                ? [BaseItemKind.Movie]
                : [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
            DtoOptions = new DtoOptions(true)
        };

        var items = _libraryManager.GetItemList(query, [folder]);
        var entries = new List<CatalogEntry>(items.Count);
        var seriesIds = new HashSet<Guid>(items.OfType<Series>().Where(s => !IsFederatedPath(s.Path)).Select(s => s.Id));

        foreach (var item in items)
        {
            if (IsFederatedPath(item.Path) || item.IsShortcut)
            {
                continue;
            }

            var entry = item switch
            {
                Movie movie => ToEntry(movie, "Movie"),
                Series series => ToEntry(series, "Series"),
                Season season when seriesIds.Contains(season.SeriesId) => ToEntry(season, "Season"),
                Episode episode when seriesIds.Contains(episode.SeriesId) => ToEntry(episode, "Episode"),
                _ => null
            };

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        // Stable order: parents first, then by id. Makes paging predictable.
        entries.Sort((a, b) =>
        {
            var byType = TypeRank(a.Item.Type).CompareTo(TypeRank(b.Item.Type));
            return byType != 0 ? byType : a.Id.CompareTo(b.Id);
        });

        _logger.LogDebug("Bloom: catalog of {Library} built ({Count} items, {Ms} ms)", folder.Name, entries.Count, (DateTime.UtcNow - started).TotalMilliseconds);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var entry in entries)
        {
            hash.AppendData(entry.Id.ToByteArray());
        }

        return new CachedLibrary(DateTime.UtcNow, Convert.ToHexStringLower(hash.GetHashAndReset(), 0, 12), entries);
    }

    private static int TypeRank(string type) => type switch
    {
        "Series" => 0,
        "Season" => 1,
        _ => 2
    };

    private CatalogEntry ToEntry(BaseItem item, string type)
    {
        var ci = new CatalogItem
        {
            Id = item.Id.ToString("N"),
            Type = type,
            Name = item.Name ?? string.Empty,
            OriginalTitle = item.OriginalTitle,
            SortName = item.ForcedSortName,
            Year = item.ProductionYear,
            PremiereDate = FormatDate(item.PremiereDate),
            EndDate = FormatDate(item.EndDate),
            Overview = item.Overview,
            Tagline = item.Tagline,
            OfficialRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            CriticRating = item.CriticRating,
            RunTimeTicks = item.RunTimeTicks,
            Genres = item.Genres?.ToList() ?? [],
            Studios = item.Studios?.ToList() ?? [],
            Tags = item.Tags?.ToList() ?? [],
            ProviderIds = item.ProviderIds is null ? [] : new Dictionary<string, string>(item.ProviderIds.Where(p => !string.IsNullOrWhiteSpace(p.Value))),
        };

        foreach (var imageType in ExportedImages)
        {
            var info = item.GetImageInfo(imageType, 0);
            if (info is null || !info.IsLocalFile || string.IsNullOrEmpty(info.Path))
            {
                continue;
            }

            var ext = Path.GetExtension(info.Path).ToLowerInvariant();
            ci.Images.Add(new CatalogImage
            {
                Type = imageType.ToString(),
                Tag = info.DateModified.Ticks.ToString(CultureInfo.InvariantCulture),
                Ext = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" ? ext : ".jpg"
            });
        }

        var playable = false;
        switch (item)
        {
            case Series series:
                ci.Status = series.Status?.ToString();
                AddPeople(ci, item, 25);
                break;
            case Season season:
                ci.SeriesId = season.SeriesId.ToString("N");
                ci.IndexNumber = season.IndexNumber;
                break;
            case Episode episode:
                ci.SeriesId = episode.SeriesId.ToString("N");
                ci.IndexNumber = episode.IndexNumber;
                ci.IndexNumberEnd = episode.IndexNumberEnd;
                ci.ParentIndexNumber = episode.ParentIndexNumber;
                playable = AddVideoInfo(ci, episode);
                break;
            case Movie movie:
                AddPeople(ci, item, 25);
                playable = AddVideoInfo(ci, movie);
                break;
        }

        return new CatalogEntry(item.Id, ci, playable);
    }

    private bool AddVideoInfo(CatalogItem ci, Video video)
    {
        // Only single-file videos can be streamed over plain HTTP (no DVD/Blu-ray folder rips).
        if (video.VideoType != VideoType.VideoFile || !video.IsFileProtocol || string.IsNullOrEmpty(video.Path))
        {
            return false;
        }

        ci.Container = video.Container;
        ci.Size = video.Size;
        if (ci.Size is null or <= 0)
        {
            try
            {
                ci.Size = new FileInfo(video.Path).Length;
            }
            catch (IOException)
            {
                ci.Size = null;
            }
        }

        var videoStream = video.GetDefaultVideoStream();
        ci.Width = videoStream?.Width;
        ci.Height = videoStream?.Height;
        ci.VideoRange = videoStream is null ? null : videoStream.VideoRangeType.ToString();
        ci.VideoCodec = videoStream?.Codec;
        var streams = video.GetMediaStreams();
        ci.VideoIndex = videoStream is null ? null : TrackDetails.IndexInFile(streams, videoStream);
        ci.Tracks = TrackDetails.Export(streams);
        foreach (var stream in streams)
        {
            if (stream.Type != MediaStreamType.Subtitle || !stream.IsExternal || string.IsNullOrEmpty(stream.Path))
            {
                continue;
            }

            var ext = Path.GetExtension(stream.Path).ToLowerInvariant();
            if (ext is not (".srt" or ".ass" or ".ssa" or ".vtt" or ".sub" or ".smi" or ".sup"))
            {
                continue;
            }

            ci.Subtitles.Add(new CatalogSubtitle
            {
                Index = stream.Index,
                Language = stream.Language,
                Ext = ext,
                Forced = stream.IsForced,
                HearingImpaired = stream.IsHearingImpaired
            });
        }

        return true;
    }

    private void AddPeople(CatalogItem ci, BaseItem item, int max)
    {
        try
        {
            foreach (var person in _libraryManager.GetPeople(item).Take(max))
            {
                if (!string.IsNullOrWhiteSpace(person.Name))
                {
                    ci.People.Add(new CatalogPerson { Name = person.Name, Role = person.Role, Type = person.Type.ToString() });
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            _logger.LogDebug(ex, "Bloom: no people for {Item}", item.Name);
        }
    }

    private sealed record CatalogEntry(Guid Id, CatalogItem Item, bool Playable);

    private sealed record CachedLibrary(DateTime BuiltAt, string Version, List<CatalogEntry> Items);

    private sealed class LibraryBuild
    {
        // Those who wait go on in their own threads, not one after another in the one that built.
        public TaskCompletionSource<CachedLibrary> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Value of _changes when it started, null while it waits for its turn.
        public int? Changes { get; set; }
    }
}
