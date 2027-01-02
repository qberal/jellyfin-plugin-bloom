using System.Collections.Concurrent;
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class CatalogBuildTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bloom-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly CollectionFolder _films = new() { Id = Guid.NewGuid(), Name = "Films", CollectionType = CollectionType.movies };
    private readonly CollectionFolder _kids = new() { Id = Guid.NewGuid(), Name = "Kids", CollectionType = CollectionType.movies };
    private readonly LibraryStub _library;
    private readonly CatalogService _catalog;
    private readonly ManualClock _clock = new();

    public CatalogBuildTests()
    {
        var library = DispatchProxy.Create<ILibraryManager, LibraryStub>();
        _library = (LibraryStub)library;
        _library.Folders = [_films, _kids];
        _library.Add(_films, 3);
        _library.Add(_kids, 1);
        _catalog = new CatalogService(library, new FederationStore(new FederationPaths(_root), null, NullLogger<FederationStore>.Instance), null!, NullLogger<CatalogService>.Instance) { Clock = _clock };
    }

    public void Dispose()
    {
        _library.Hold.Set();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task FriendsAskingTogetherShareOneBuild()
    {
        _library.Hold.Reset();
        var libraries = Enumerable.Range(0, 5).Select(_ => _catalog.GetSharedLibrariesAsync(Friend(_films))).ToList();
        var pages = Enumerable.Range(0, 5).Select(_ => Page(_films)).ToList();
        await _library.BuildStarted();
        Assert.All(pages, p => Assert.False(p.IsCompleted));

        _library.Hold.Set();

        Assert.All(await Task.WhenAll(pages).WaitAsync(Patience), p => Assert.Equal(3, p!.Total));
        Assert.All(await Task.WhenAll(libraries).WaitAsync(Patience), l => Assert.Equal(3, Assert.Single(l).ItemCount));
        Assert.Equal(1, _library.Builds);
    }

    [Fact]
    public async Task AFriendWhoGivesUpDoesNotStopTheBuild()
    {
        using var gone = new CancellationTokenSource();
        _library.Hold.Reset();
        var first = Page(_films, cancellationToken: gone.Token);
        await _library.BuildStarted();
        var second = Page(_films);
        await gone.CancelAsync();

        _library.Hold.Set();

        Assert.Equal(3, (await second.WaitAsync(Patience))!.Total);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Patience));
        await Page(_films);
        Assert.Equal(1, _library.Builds);
    }

    [Fact]
    public async Task AFailedBuildIsToldToAllWhoWaitAndTriedAgain()
    {
        _library.Hold.Reset();
        _library.Failure = new InvalidOperationException("database is locked");
        var waiting = Enumerable.Range(0, 3).Select(_ => Page(_films)).ToList();
        await _library.BuildStarted();
        _library.Hold.Set();
        foreach (var page in waiting)
        {
            Assert.Equal("database is locked", (await Assert.ThrowsAsync<InvalidOperationException>(() => page.WaitAsync(Patience))).Message);
        }

        Assert.Equal(1, _library.Builds);

        _library.Failure = null;
        Assert.Equal(3, (await Page(_films).WaitAsync(Patience))!.Total);
        Assert.Equal(2, _library.Builds);
    }

    [Fact]
    public async Task AChangeDuringABuildIsNotLost()
    {
        _library.Hold.Reset();
        var before = Page(_films);
        await _library.BuildStarted();
        _library.Add(_films, 1);
        _catalog.Invalidate();
        var after = Page(_films);
        _library.Hold.Set();

        Assert.Equal(3, (await before.WaitAsync(Patience))!.Total);
        Assert.Equal(4, (await after.WaitAsync(Patience))!.Total);
        Assert.Equal(4, (await Page(_films).WaitAsync(Patience))!.Total);
        Assert.Equal(2, _library.Builds);
    }

    [Fact]
    public async Task ABuildOutdatedBeforeItsEndIsNotKept()
    {
        _library.Hold.Reset();
        var before = Page(_films);
        await _library.BuildStarted();
        _library.Add(_films, 1);
        _catalog.Invalidate();
        _library.Hold.Set();
        Assert.Equal(3, (await before.WaitAsync(Patience))!.Total);

        Assert.Equal(4, Assert.Single(await _catalog.GetSharedLibrariesAsync(Friend(_films)).WaitAsync(Patience)).ItemCount);
    }

    [Fact]
    public async Task BuildsDoNotPileUpDuringAScan()
    {
        _library.Hold.Reset();
        var pages = new List<Task<CatalogPage?>> { Page(_films) };
        await _library.BuildStarted();
        for (var i = 0; i < 50; i++)
        {
            _library.Add(_films, 1);
            _catalog.Invalidate();
            pages.Add(Page(_films));
        }

        // Time for more builds to start, if they could.
        await Task.Delay(200);
        Assert.Equal(1, _library.Builds);
        _library.Hold.Set();

        var totals = (await Task.WhenAll(pages).WaitAsync(Patience)).Select(p => p!.Total).ToList();
        Assert.Equal(3, totals[0]);
        Assert.All(totals.Skip(1), t => Assert.Equal(53, t));
        Assert.Equal(2, _library.Builds);
        Assert.Equal(1, _library.MostAtOnce);
    }

    [Fact]
    public async Task AFriendReadsAllPagesOfTheSameCatalogDuringAScan()
    {
        var first = (await Page(_films, limit: 1).WaitAsync(Patience))!;
        for (var start = 1; start < first.Total; start++)
        {
            _library.Add(_films, 1);
            _catalog.Invalidate();
            var page = (await Page(_films, start, 1).WaitAsync(Patience))!;
            Assert.Equal(first.Version, page.Version);
            Assert.Equal(first.Total, page.Total);
        }

        Assert.Equal(1, _library.Builds);

        // Reading it again from the start: everything added meanwhile is there.
        Assert.Equal(5, (await Page(_films, limit: 1).WaitAsync(Patience))!.Total);
        Assert.Equal(2, _library.Builds);
    }

    [Fact]
    public async Task ALibraryDoesNotWaitForAnotherOne()
    {
        _library.Hold.Reset();
        _library.HeldFolder = _films.Id;
        var films = Page(_films);
        await _library.BuildStarted();

        Assert.Equal(1, (await Page(_kids).WaitAsync(Patience))!.Total);
        Assert.False(films.IsCompleted);

        _library.Hold.Set();
        Assert.Equal(3, (await films.WaitAsync(Patience))!.Total);
    }

    [Fact]
    public async Task AStuckBuildBlocksNeitherNewRequestsNorTheOneWaiting()
    {
        _library.Hold.Reset();
        _library.HeldBuilds = 1;
        var stuck = Page(_films);
        await _library.BuildStarted();
        _library.Add(_films, 1);
        _catalog.Invalidate();
        var waiting = Page(_films);
        Assert.Equal(1, _library.Builds);

        await _clock.FiveMinutesPass();

        await Assert.ThrowsAsync<TimeoutException>(() => stuck.WaitAsync(Patience));
        Assert.Equal(4, (await waiting.WaitAsync(Patience))!.Total);
        Assert.Equal(4, (await Page(_films).WaitAsync(Patience))!.Total);
        Assert.Equal(2, _library.Builds);
        Assert.Equal(1, _library.Running);
    }

    [Fact]
    public async Task AStuckBuildThatEndsDoesNotReplaceANewerCatalog()
    {
        _library.Hold.Reset();
        _library.HeldBuilds = 1;
        var stuck = Page(_films);
        await _library.BuildStarted();
        await _clock.FiveMinutesPass();
        await Assert.ThrowsAsync<TimeoutException>(() => stuck.WaitAsync(Patience));
        _library.Add(_films, 1);
        _catalog.Invalidate();
        var version = (await Page(_films).WaitAsync(Patience))!.Version;

        _library.Hold.Set();
        await Until(() => _library.Running == 0);
        await Task.Delay(50);

        Assert.Equal(version, (await Page(_films).WaitAsync(Patience))!.Version);
        Assert.Equal(version, (await Page(_films, start: 1).WaitAsync(Patience))!.Version);
        Assert.Equal(2, _library.Builds);
    }

    [Fact]
    public async Task BuildsDoNotPileUpOnADeadDrive()
    {
        _library.Hold.Reset();
        for (var i = 1; i <= 3; i++)
        {
            var stuck = Page(_films);
            await Until(() => _library.Builds == i);
            await _clock.FiveMinutesPass();
            await Assert.ThrowsAsync<TimeoutException>(() => stuck.WaitAsync(Patience));
        }

        // Told at once from now on. The other library is not on that drive.
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => Page(_films).WaitAsync(Patience));
        }

        Assert.Equal(3, _library.Builds);
        _library.HeldFolder = _films.Id;
        Assert.Equal(1, (await Page(_kids).WaitAsync(Patience))!.Total);

        // The drive is back.
        _library.Hold.Set();
        await Until(() => _library.Running == 0);
        await Task.Delay(50);
        Assert.Equal(3, (await Page(_films).WaitAsync(Patience))!.Total);
    }

    [Fact]
    public async Task ABuildThatEndsLeavesNoTimer()
    {
        await Page(_films).WaitAsync(Patience);
        await Until(() => _clock.Timers == 0);
        Assert.Equal(1, _clock.Created);
    }

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "It never happened");
            await Task.Delay(5);
        }
    }

    private static PeerRecord Friend(params CollectionFolder[] shared) => new() { Id = "alice", Name = "Alice", SharedLibraryIds = shared.Select(f => f.Id).ToList() };

    private Task<CatalogPage?> Page(CollectionFolder folder, int start = 0, int limit = 500, CancellationToken cancellationToken = default)
        => _catalog.GetPageAsync(Friend(folder), folder.Id, null, start, limit, cancellationToken);

    /// <summary>Libraries whose reading (one per build) is counted, and can be held or made to fail.</summary>
    public class LibraryStub : DispatchProxy
    {
        private readonly Dictionary<Guid, List<BaseItem>> _items = [];
        private int _builds;
        private int _running;

        public IReadOnlyList<CollectionFolder> Folders { get; set; } = [];

        public ManualResetEventSlim Hold { get; } = new(true);

        public Guid? HeldFolder { get; set; }

        public int HeldBuilds { get; set; } = int.MaxValue;

        public Exception? Failure { get; set; }

        public int Builds => Volatile.Read(ref _builds);

        public int Running => Volatile.Read(ref _running);

        public int MostAtOnce { get; private set; }

        public void Add(CollectionFolder folder, int count)
        {
            lock (_items)
            {
                _items.TryAdd(folder.Id, []);
                _items[folder.Id].AddRange(Enumerable.Range(0, count).Select(_ => new Movie { Id = Guid.NewGuid(), Name = "Movie" }));
            }
        }

        public Task BuildStarted() => Until(() => Builds > 0);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(ILibraryManager.GetItemById):
                    return Folders.FirstOrDefault(f => f.Id == (Guid)args![0]!);
                case nameof(ILibraryManager.GetPeople):
                    return new List<PersonInfo>();
                case nameof(ILibraryManager.GetPeopleByItems):
                    return new Dictionary<Guid, IReadOnlyList<PersonInfo>>();
                case nameof(ILibraryManager.GetItemList):
                    return Read(((List<BaseItem>)args![1]!).Single().Id);
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }

        private List<BaseItem> Read(Guid folder)
        {
            // Like a real build: what it will find is what is there when it starts.
            List<BaseItem> found;
            lock (_items)
            {
                found = [.. _items[folder]];
                MostAtOnce = Math.Max(MostAtOnce, ++_running);
            }

            if (Interlocked.Increment(ref _builds) <= HeldBuilds && (HeldFolder is null || HeldFolder == folder))
            {
                Hold.Wait(Patience);
            }

            lock (_items)
            {
                _running--;
            }

            return Failure is null ? found : throw Failure;
        }
    }

    /// <summary>Time passes when a test says so.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly ConcurrentDictionary<Timer, Action> _timers = new();
        private int _created;

        public int Timers => _timers.Count;

        public int Created => Volatile.Read(ref _created);

        public async Task FiveMinutesPass()
        {
            await Until(() => Timers > 0);
            foreach (var (_, callback) in _timers)
            {
                callback();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMinutes(5), dueTime);
            Interlocked.Increment(ref _created);
            var timer = new Timer(this);
            _timers[timer] = () => callback(state);
            return timer;
        }

        private sealed class Timer(ManualClock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => clock._timers.TryRemove(this, out _);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
