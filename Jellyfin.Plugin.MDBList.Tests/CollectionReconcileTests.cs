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
/// The collection follows the library: a deleted item is removed from it, but
/// not one that only has other ids now (Jellyfin issue #8), nor most of the
/// library at once.
/// </summary>
public sealed class CollectionReconcileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-deleted-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();
    private readonly SyncStateStore _store;
    private readonly List<KnownSyncItem> _removed = [];
    private readonly List<KnownSyncItem> _added = [];
    private bool _failAdd;

    public CollectionReconcileTests()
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

    [Fact]
    public async Task ChangedKey_IsForgottenOnlyOnceTheNewOneIsPushed()
    {
        await SeedAsync(new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } });
        var library = Library(new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } });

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

        await PushAsync(Library(new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1, Imdb = "tt1", Tvdb = 5 } }));

        Assert.Equal(removed ? 1 : 0, _removed.Count);
    }

    // Issue #8: a title that gains a TMDb id changes key
    [Fact]
    public async Task StillCurrentUnderAnotherKey_IsNotRemoved()
    {
        var before = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } };
        var after = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } };
        await SeedAsync(before);

        await PushAsync(Library(after));

        Assert.Empty(_removed);
        Assert.Equal("movie:tmdb:1", Key(Assert.Single(_added)));
        Assert.DoesNotContain("movie:imdb:tt1", await KnownKeysAsync());
    }

    [Fact]
    public async Task ShowGainsATmdbId_NoEpisodeIsRemovedAndNoOldKeyIsLeft()
    {
        // More episodes than the removal limit lets through
        KnownSyncItem[] Episodes(MediaIds show) => Enumerable.Range(1, 40)
            .Select(n => new KnownSyncItem { Type = "episode", Ids = show, Season = 1, Episode = n }).ToArray();
        await SeedAsync(Episodes(new MediaIds { Tvdb = 7 }));

        var result = await PushAsync(
            Library(Episodes(new MediaIds { Tvdb = 7, Tmdb = 8 })));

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

        await PushAsync(Library(movies[0]));

        Assert.Empty(_removed);
        Assert.Equal(40, (await KnownKeysAsync()).Count);
    }

    [Fact]
    public async Task DeletedItem_IsRemoved()
    {
        await SeedAsync(Movie(1), Movie(2));

        await PushAsync(Library(Movie(1)));

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(_removed)));
    }

    private static KnownSyncItem Movie(int tmdb) => new() { Type = "movie", Ids = new MediaIds { Tmdb = tmdb } };

    private static string Key(KnownSyncItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)!
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.Episode)!;
    }

    private static (LibrarySnapshot Snapshot, Dictionary<string, KnownSyncItem> Items) Library(params KnownSyncItem[] items)
    {
        var snapshot = new LibrarySnapshot();
        foreach (var item in items)
        {
            snapshot.Add(new SnapshotItem { ItemId = Guid.NewGuid(), Type = item.Type, Ids = item.Ids, Season = item.Season, EpisodeNumber = item.Episode });
        }

        return (snapshot, items.ToDictionary(Key));
    }

    private Task SeedAsync(params KnownSyncItem[] items)
    {
        return _store.MergeKnownItemsAsync(_userId, SyncCategory.Collection, items.ToDictionary(Key), [], CancellationToken.None);
    }

    private async Task<List<string>> KnownKeysAsync()
    {
        return (await _store.GetKnownItemsAsync(_userId, SyncCategory.Collection, CancellationToken.None)).Keys.Order(StringComparer.Ordinal).ToList();
    }

    private Task<PushResult> PushAsync((LibrarySnapshot Snapshot, Dictionary<string, KnownSyncItem> Items) library, bool allowRemovals = true)
    {
        return new SyncPayloadBuilder(new Api.MDBListApiClient(null!), _store, NullLogger<SyncPayloadBuilder>.Instance).DiffAndReconcileAsync(
            _userId,
            SyncCategory.Collection,
            library.Items,
            items =>
            {
                if (_failAdd)
                {
                    throw new IOException("push failed");
                }

                _added.AddRange(items);
                return Task.FromResult(0);
            },
            items => { _removed.AddRange(items); return Task.FromResult(0); },
            valueChanged: null,
            CancellationToken.None,
            allowRemovals,
            findInLibrary: library.Snapshot.Find);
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
