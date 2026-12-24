using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Deleting a file doesn't undo having watched or rated it (Jellyfin issue #9):
/// watched and ratings mark the item missing without telling MDBList, and only an
/// item still in the library and cleared there is removed from MDBList.
/// </summary>
public sealed class DeletedItemTests : IDisposable
{
    private static readonly MediaIds Show = new() { Tmdb = 1399 };

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-deleted-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();
    private readonly SyncStateStore _store;
    private readonly List<KnownSyncItem> _removed = [];
    private readonly List<KnownSyncItem> _added = [];
    private bool _failAdd;

    public DeletedItemTests()
    {
        var paths = DispatchProxy.Create<IApplicationPaths, PathsProxy>();
        ((PathsProxy)(object)paths).Root = _directory;
        _store = new SyncStateStore(paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedItems_AreMarkedMissingWithoutARemoval(bool allowRemovals)
    {
        await SeedAsync(Movie(1), Movie(2), Episode(1), Episode(2));

        var result = await PushAsync(Library((Movie(1), true), (Episode(1), true)), allowRemovals);

        Assert.Empty(_removed);
        Assert.Empty(_added);
        Assert.Equal(0, result.PushedRemove);
        Assert.Equal(0, result.SkippedRemove);
        var known = await KnownAsync();
        Assert.Equal(["episode:tmdb:1399:1:2", "movie:tmdb:2"], known.Where(k => k.Value.MissingSince is not null).Select(k => k.Key).Order());
        Assert.Equal(4, known.Count);
    }

    [Fact]
    public async Task OfflineDriveBack_SendsNothingAgain()
    {
        await SeedAsync(Movie(1), Movie(2));

        await PushAsync(Library((Movie(1), true)));
        await PushAsync(Library((Movie(1), true), (Movie(2), true)));

        Assert.Empty(_added);
        Assert.Empty(_removed);
        Assert.All((await KnownAsync()).Values, item => Assert.Null(item.MissingSince));
    }

    [Fact]
    public async Task UnwatchedThenDeletedBeforeATrustedRun_IsStillRemoved()
    {
        await SeedAsync(Movie(1), Movie(2));

        await PushAsync(Library((Movie(1), true), (Movie(2), false)), allowRemovals: false);
        await PushAsync(Library((Movie(1), true)), allowRemovals: false);
        Assert.Empty(_removed);
        await PushAsync(Library((Movie(1), true)));

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(_removed)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewCopySavedUnwatchedOrUnrated_IsNotRemovedLive(bool ratings)
    {
        var category = ratings ? SyncCategory.Ratings : SyncCategory.Watched;
        await _store.MergeKnownItemsAsync(
            _userId, category, new Dictionary<string, KnownSyncItem> { ["movie:tmdb:1"] = Movie(1).WithMarks("2026-12-01T00:00:00Z", false) }, [], CancellationToken.None);
        var record = new SnapshotItem { ItemId = Guid.NewGuid(), Type = "movie", Ids = new MediaIds { Tmdb = 1 } };
        var builder = new SyncPayloadBuilder(new Api.MDBListApiClient(null!), _store, NullLogger<SyncPayloadBuilder>.Instance);
        Task<PushOutcome> Push(bool userCleared) => ratings
            ? new RatingsSync(builder, _store, null!, null!, null!, NullLogger<RatingsSync>.Instance).PushSingleAsync(_userId, "t", record, userCleared, CancellationToken.None)
            : new WatchedSync(builder, _store, null!, null!, null!, NullLogger<WatchedSync>.Instance).PushSingleAsync(_userId, "t", record, userCleared, CancellationToken.None);

        // Cleared by the user: sent, which fails here as there's no server
        await Assert.ThrowsAnyAsync<Exception>(() => Push(userCleared: true));
        Assert.Single(await _store.GetKnownItemsAsync(_userId, category, CancellationToken.None));

        Assert.Equal(PushOutcome.NoOp, await Push(userCleared: false));
        Assert.Empty(await _store.GetKnownItemsAsync(_userId, category, CancellationToken.None));
    }

    [Fact]
    public async Task ManyItemsJustGone_HoldsTheRemovalOfTheRest()
    {
        var movies = Enumerable.Range(1, 40).Select(Movie).ToArray();
        await SeedAsync(movies);
        var library = Library(movies.Take(20).Select(m => (m, m != movies[0])).ToArray());

        var result = await PushAsync(library);
        Assert.Empty(_removed);
        Assert.Equal(1, result.SkippedRemove);
        Assert.False((await KnownAsync())["movie:tmdb:1"].RemovalPending);

        // Gone for longer than an outage: deleted, and holds nothing back
        var old = (await KnownAsync()).Where(k => k.Value.MissingSince is not null)
            .ToDictionary(k => k.Key, k => k.Value.WithMarks("2020-01-01T00:00:00Z", false));
        await _store.MergeKnownItemsAsync(_userId, SyncCategory.Watched, old, [], CancellationToken.None);
        await PushAsync(library);
        Assert.Equal("movie:tmdb:1", Key(Assert.Single(_removed)));
    }

    [Fact]
    public async Task ChangedKey_IsForgottenOnlyOnceTheNewOneIsPushed()
    {
        await SeedAsync(new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } });
        var library = Library((new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } }, true));

        _failAdd = true;
        await Assert.ThrowsAsync<IOException>(() => PushAsync(library));

        Assert.Equal(["movie:imdb:tt1"], await KnownKeysAsync());
    }

    // MDBList identifies a title by its IMDb id before its TMDb id
    [Theory]
    [InlineData("tt1", false)]
    [InlineData("tt9", true)]
    public async Task CorrectedMatch_RemovesTheOldTitleOnlyIfMdblistTookItForAnother(string oldImdb, bool removed)
    {
        await SeedAsync(new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 9, Imdb = oldImdb, Tvdb = 5 } });

        await PushAsync(Library((new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1, Imdb = "tt1", Tvdb = 5 } }, true)));

        Assert.Equal(removed ? 1 : 0, _removed.Count);
    }

    [Fact]
    public async Task UnwatchedItemStillInTheLibrary_IsRemoved()
    {
        await SeedAsync(Movie(1), Movie(2), Episode(1), Episode(2));

        // Movie 2 and episode 2 are there, unwatched; movie 1 was deleted
        await PushAsync(Library((Movie(2), false), (Episode(1), true), (Episode(2), false)));

        Assert.Equal(["episode:tmdb:1399:1:2", "movie:tmdb:2"], _removed.Select(Key).Order());
    }

    [Fact]
    public async Task DeletedOneAtATime_NothingIsEverRemoved()
    {
        var movies = Enumerable.Range(1, 40).Select(Movie).ToArray();
        await SeedAsync(movies);

        for (var left = 39; left >= 10; left--)
        {
            await PushAsync(Library(movies.Take(left).Select(m => (m, true)).ToArray()));
        }

        Assert.Empty(_removed);
    }

    [Fact]
    public async Task DeletedThenAddedBackUnwatched_IsNotRemoved()
    {
        await SeedAsync(Movie(1), Movie(2));

        await PushAsync(Library((Movie(1), true)), allowRemovals: false);
        await PushAsync(Library((Movie(1), true), (Movie(2), false)));

        Assert.Empty(_removed);
        Assert.Equal(["movie:tmdb:1"], await KnownKeysAsync());
    }

    // Issue #8: a title that gains a TMDb id changes key
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StillCurrentUnderAnotherKey_IsNotRemoved(bool collection)
    {
        var before = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } };
        var after = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } };
        await SeedAsync(before);

        await PushAsync(Library((after, true)), collection: collection);

        Assert.Empty(_removed);
        Assert.Equal("movie:tmdb:1", Key(Assert.Single(_added)));
        Assert.DoesNotContain("movie:imdb:tt1", await KnownKeysAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShowGainsATmdbId_NoEpisodeIsRemovedAndNoOldKeyIsLeft(bool collection)
    {
        // More episodes than the removal limit lets through
        KnownSyncItem[] Episodes(MediaIds show) => Enumerable.Range(1, 40)
            .Select(n => new KnownSyncItem { Type = "episode", Ids = show, Season = 1, Episode = n }).ToArray();
        await SeedAsync(Episodes(new MediaIds { Tvdb = 7 }));

        var result = await PushAsync(
            Library(Episodes(new MediaIds { Tvdb = 7, Tmdb = 8 }).Select(e => (e, true)).ToArray()), collection: collection);

        Assert.Empty(_removed);
        Assert.Equal(40, _added.Count);
        Assert.Equal(0, result.SkippedRemove);
        Assert.Empty(await KnownKeysAsync());
    }

    [Fact]
    public async Task MostOfTheLibraryMissing_RemovesNothing()
    {
        var movies = Enumerable.Range(1, 40).Select(Movie).ToArray();
        await SeedAsync(movies);

        await PushAsync(Library((movies[0], true)));

        Assert.Empty(_removed);
        Assert.Equal(40, (await KnownKeysAsync()).Count);
    }

    [Fact]
    public async Task Collection_DeletedItemIsStillRemoved()
    {
        await SeedAsync(Movie(1), Movie(2));

        await PushAsync(Library((Movie(1), true)), collection: true);

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(_removed)));
    }

    private static KnownSyncItem Movie(int tmdb) => new() { Type = "movie", Ids = new MediaIds { Tmdb = tmdb } };

    private static KnownSyncItem Episode(int number) => new() { Type = "episode", Ids = Show, Season = 1, Episode = number };

    private static string Key(KnownSyncItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)!
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.Episode)!;
    }

    // The library, and the items in it that are watched
    private static (LibrarySnapshot Snapshot, Dictionary<string, KnownSyncItem> Watched) Library(params (KnownSyncItem Item, bool Watched)[] items)
    {
        var snapshot = new LibrarySnapshot();
        foreach (var (item, watched) in items)
        {
            snapshot.AddForTests(new SnapshotItem
            {
                ItemId = Guid.NewGuid(), Type = item.Type, Ids = item.Ids, Season = item.Season, EpisodeNumber = item.Episode, Played = watched,
            });
        }

        return (snapshot, items.Where(i => i.Watched).ToDictionary(i => Key(i.Item), i => i.Item));
    }

    private Task SeedAsync(params KnownSyncItem[] items)
    {
        return _store.MergeKnownItemsAsync(_userId, SyncCategory.Watched, items.ToDictionary(Key), [], CancellationToken.None);
    }

    private Task<Dictionary<string, KnownSyncItem>> KnownAsync()
    {
        return _store.GetKnownItemsAsync(_userId, SyncCategory.Watched, CancellationToken.None);
    }

    private async Task<List<string>> KnownKeysAsync()
    {
        return (await KnownAsync()).Keys.Order(StringComparer.Ordinal).ToList();
    }

    private Task<PushResult> PushAsync((LibrarySnapshot Snapshot, Dictionary<string, KnownSyncItem> Watched) library, bool allowRemovals = true, bool collection = false)
    {
        return new SyncPayloadBuilder(new Api.MDBListApiClient(null!), _store, NullLogger<SyncPayloadBuilder>.Instance).DiffAndReconcileAsync(
            _userId,
            SyncCategory.Watched,
            library.Watched,
            items =>
            {
                if (_failAdd)
                {
                    throw new IOException("push failed");
                }

                _added.AddRange(items);
                return Task.CompletedTask;
            },
            items => { _removed.AddRange(items); return Task.CompletedTask; },
            valueChanged: null,
            CancellationToken.None,
            allowRemovals,
            findInLibrary: library.Snapshot.Find,
            keepDeleted: !collection);
    }

    // Stand-in for Jellyfin's IApplicationPaths, pointed at the temp directory
    public class PathsProxy : DispatchProxy
    {
        public string Root { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name == "get_PluginConfigurationsPath" ? Root : null;
        }
    }
}
