using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class CatalogServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly CollectionFolder _folder = new() { Id = Guid.NewGuid(), Name = "Library" };
    private readonly LibraryStub _library;
    private readonly StreamsStub _streams;
    private readonly CatalogService _catalog;
    private readonly PeerRecord _peer;

    public CatalogServiceTests()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        _library = (LibraryStub)library;
        _library.Folder = _folder;
        var streams = DispatchProxy.Create<IMediaSourceManager, StreamsStub>();
        _streams = (StreamsStub)streams;
        BaseItem.MediaSourceManager = streams;
        _catalog = new CatalogService(library, new FederationStore(new FederationPaths(_root), null, NullLogger<FederationStore>.Instance), null!, NullLogger<CatalogService>.Instance);
        _peer = new PeerRecord { Id = "bob", Name = "Bob", SharedLibraryIds = [_folder.Id] };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task ABigLibraryIsReadInAFewQueries()
    {
        _folder.CollectionType = CollectionType.movies;
        for (var i = 0; i < 1001; i++)
        {
            var movie = NewMovie();
            _library.Items.Add(movie);
            _library.Credits[movie.Id] = [Person("Ann", "Hero")];
        }

        Assert.Equal(1001, await CountAsync());

        Assert.Equal([500, 500, 1], _library.PeopleQueries);
        Assert.Equal(1001, _streams.Queries);
        Assert.False(_library.ReadPlayState);
    }

    [Fact]
    public async Task AnEmptyLibraryAsksForNobody()
    {
        _folder.CollectionType = CollectionType.movies;

        Assert.Equal(0, await CountAsync());

        Assert.Empty(_library.PeopleQueries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeopleAreTheSameAsAskedOneByOne(bool unreadableTogether)
    {
        _library.UnreadableTogether = unreadableTogether;
        PersonInfo ann = Person("Ann", "Novel"), bob = Person("Bob", "Hero");
        var twoRoles = NewSeries(ann, bob, new PersonInfo { Id = ann.Id, Name = "Ann", Role = "Screenplay", Type = ann.Type });
        var crowd = NewSeries([.. Enumerable.Range(0, 40).Select(i => Person("Extra " + i, "Himself"))]);
        var nobody = NewSeries();

        var page = await _catalog.GetPageAsync(_peer, _folder.Id, null, 0, 100, CancellationToken.None);

        List<string> People(Series series) => page!.Items.Single(i => i.Id == series.Id.ToString("N")).People.ConvertAll(p => p.Name + ": " + p.Role);
        Assert.Equal(["Ann: Novel", "Ann: Screenplay", "Bob: Hero"], People(twoRoles));
        Assert.Equal(Enumerable.Range(0, 25).Select(i => $"Extra {i}: Himself"), People(crowd));
        Assert.Empty(People(nobody));
    }

    [Theory]
    [InlineData(null, null, null)] // Jellyfin found no video stream: the first one is not a guess to make.
    [InlineData(1, 640, 1)]
    [InlineData(3, 3840, 2)] // Numbered after the external subtitle, which is not in the file.
    [InlineData(9, null, null)]
    public void TheVideoIsTheDefaultStream(int? defaultIndex, int? width, int? videoIndex)
    {
        var movie = NewMovie();
        movie.DefaultVideoStreamIndex = defaultIndex;
        _streams.Streams =
        [
            new MediaStream { Index = 0, Type = MediaStreamType.Audio },
            new MediaStream { Index = 1, Type = MediaStreamType.Video, Width = 640 },
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, IsExternal = true, Path = "/movies/movie.srt" },
            new MediaStream { Index = 3, Type = MediaStreamType.Video, Width = 3840 }
        ];
        var item = new CatalogItem();

        Assert.True(CatalogService.AddVideoInfo(item, movie));

        Assert.Equal(width, item.Width);
        Assert.Equal(videoIndex, item.VideoIndex);
        Assert.Equal(movie.GetDefaultVideoStream()?.Width, item.Width);
    }

    // Past the last item: the whole library is built, and no trickplay is read from the database.
    private async Task<int> CountAsync() => (await _catalog.GetPageAsync(_peer, _folder.Id, null, 5000, 1, CancellationToken.None))!.Total;

    private static PersonInfo Person(string name, string role) => new() { Name = name, Role = role, Type = PersonKind.Actor };

    private static Movie NewMovie() => new() { Id = Guid.NewGuid(), Name = "Movie", Path = "/movies/movie.mkv", Size = 1, DefaultVideoStreamIndex = 0 };

    private Series NewSeries(params PersonInfo[] credits)
    {
        _folder.CollectionType = CollectionType.tvshows;
        var series = new Series { Id = Guid.NewGuid(), Name = "Series", Path = "/shows/series" };
        _library.Items.Add(series);
        _library.Credits[series.Id] = credits;
        return series;
    }

    private class LibraryStub : DispatchProxy
    {
        public CollectionFolder? Folder { get; set; }

        public List<BaseItem> Items { get; } = [];

        /// <summary>Gets the credits of each item, in order.</summary>
        public Dictionary<Guid, PersonInfo[]> Credits { get; } = [];

        /// <summary>Gets the number of items of each query for people.</summary>
        public List<int> PeopleQueries { get; } = [];

        public bool ReadPlayState { get; private set; }

        public bool UnreadableTogether { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(ILibraryManager.GetItemById):
                    return Folder;
                case nameof(ILibraryManager.GetItemList):
                    ReadPlayState |= ((InternalItemsQuery)args![0]!).DtoOptions.EnableUserData;
                    return Items;
                case nameof(ILibraryManager.GetPeople): // One item: the roles of one person follow each other.
                    PeopleQueries.Add(1);
                    return Credits[((BaseItem)args![0]!).Id].GroupBy(p => p.Id).SelectMany(p => p).ToList();
                case nameof(ILibraryManager.GetPeopleByItems): // Many items: in the order of the credits, without those who have nobody.
                    var ids = (IReadOnlyList<Guid>)args![0]!;
                    PeopleQueries.Add(ids.Count);
                    return UnreadableTogether ? throw new InvalidOperationException()
                        : ids.Where(id => Credits[id].Length > 0).ToDictionary(id => id, id => (IReadOnlyList<PersonInfo>)Credits[id]);
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    private class StreamsStub : DispatchProxy
    {
        public List<MediaStream> Streams { get; set; } = [];

        public int Queries { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IMediaSourceManager.GetPathProtocol):
                    return MediaProtocol.File;
                case nameof(IMediaSourceManager.GetMediaStreams):
                    Queries++;
                    var wanted = ((MediaStreamQuery)args![0]!).Index;
                    return Streams.Where(s => wanted is null || s.Index == wanted).ToList();
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }
}
