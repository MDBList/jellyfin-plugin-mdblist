using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// An item a pull couldn't apply is retried alone by the next trusted run --
/// not with a full pull, whose removal step unwatches every watched title
/// MDBList doesn't list.
/// </summary>
public sealed class PullRetryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-retry-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    internal static SnapshotItem Movie(int tmdb, bool played = false, double? rating = null, int? playCount = null, DateTime? lastPlayed = null)
    {
        return new SnapshotItem { Type = "movie", ItemId = Guid.NewGuid(), Title = "Movie " + tmdb, Ids = new MediaIds { Tmdb = tmdb }, Played = played, PlayCount = playCount ?? (played ? 1 : 0), LastPlayedDate = lastPlayed, Rating = rating };
    }

    private static readonly DateTime Played1 = new(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc);

    private static RetryItem Stored(bool unwatch, bool played, int playCount, DateTime? lastPlayed)
    {
        return new RetryItem { Unwatch = unwatch, LocalPlayed = played, LocalPlayCount = playCount, LocalLastPlayed = lastPlayed };
    }

    internal static LibrarySnapshot Snapshot(params SnapshotItem[] records)
    {
        var snapshot = new LibrarySnapshot();
        foreach (var record in records)
        {
            snapshot.AddForTests(record);
        }

        return snapshot;
    }

    internal static SyncItemsResult Listed(params (int Tmdb, int? Rating)[] movies)
    {
        var data = new SyncItemsResult();
        foreach (var (tmdb, rating) in movies)
        {
            data.Movies.Add(new SyncMovieEntry { Movie = new MovieRef { Ids = new MediaIds { Tmdb = tmdb } }, LastWatchedAt = "2026-01-03T12:00:00Z", Rating = rating });
        }

        return data;
    }

    [Fact]
    public void PlanRetry_TakesOnlyTheStoredItem()
    {
        // 88 is watched here but not on MDBList's list: a full pull would unwatch it
        var refused = Movie(77);
        var other = Movie(88, played: true);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = new() { Unwatch = false } };

        var plan = WatchedSync.PlanRetry(Snapshot(refused, other), Listed((77, null)), retry);

        var only = Assert.Single(plan);
        Assert.Same(refused, only.Record);
        Assert.True(only.Watch);
        Assert.Equal("2026-01-03T12:00:00Z", only.WatchedAt);
    }

    [Fact]
    public void PlanRetry_RefusedUnwatch_IsAppliedWhenTheListNoLongerHasIt()
    {
        var record = Movie(77, played: true);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = Stored(unwatch: true, played: true, playCount: 1, null) };

        var only = Assert.Single(WatchedSync.PlanRetry(Snapshot(record), Listed(), retry));

        Assert.Same(record, only.Record);
        Assert.False(only.Watch);
    }

    [Fact]
    public void PlanRetry_RefusedWatchNoLongerListed_IsLeftAlone()
    {
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = new() { Unwatch = false } };

        Assert.Empty(WatchedSync.PlanRetry(Snapshot(Movie(77)), Listed(), retry));
    }

    [Fact]
    public void PlanRetry_RefusedUnwatch_SkipsAnItemRewatchedInJellyfinSince()
    {
        // Refused while watched once; rewatched since, and MDBList's list
        // doesn't show the rewatch: the retry's server-dated unwatch would clear it
        var rewatched = Movie(77, played: true, playCount: 2, lastPlayed: Played1.AddDays(1));
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = Stored(unwatch: true, played: true, playCount: 1, Played1) };

        Assert.Empty(WatchedSync.PlanRetry(Snapshot(rewatched), Listed(), retry));
    }

    [Fact]
    public void PlanRetry_RefusedUnwatch_AppliesWhenJellyfinStillHasTheStoredState()
    {
        var record = Movie(77, played: true, playCount: 1, lastPlayed: Played1);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = Stored(unwatch: true, played: true, playCount: 1, Played1) };

        var only = Assert.Single(WatchedSync.PlanRetry(Snapshot(record), Listed(), retry));

        Assert.False(only.Watch);
    }

    [Fact]
    public void PlanRetry_RefusedWatch_SkipsAnItemUnwatchedInJellyfinSince()
    {
        // Refused while watched at an older date; unwatched in Jellyfin since --
        // an unwatch carries no date, so the remote watch would undo it
        var unwatched = Movie(77, lastPlayed: Played1);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = Stored(unwatch: false, played: true, playCount: 1, Played1) };

        Assert.Empty(WatchedSync.PlanRetry(Snapshot(unwatched), Listed((77, null)), retry));
    }

    [Fact]
    public void PlanRetry_RefusedWatch_AppliesWhenJellyfinStillHasTheStoredState()
    {
        var record = Movie(77);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = Stored(unwatch: false, played: false, playCount: 0, null) };

        var only = Assert.Single(WatchedSync.PlanRetry(Snapshot(record), Listed((77, null)), retry));

        Assert.True(only.Watch);
    }

    [Theory]
    [InlineData(true, false)] // a stored unwatch with no state can't be checked: dropped
    [InlineData(false, true)] // a stored watch is retried as before: a newer local play still wins on date
    public void RetryStillApplies_EntryStoredWithoutState(bool unwatch, bool applies)
    {
        Assert.Equal(applies, WatchedSync.RetryStillApplies(Movie(77, played: true), new RetryItem { Unwatch = unwatch }));
    }

    [Fact]
    public async Task RetryItems_RoundTripAndRemoveOnlyTheHandledKeys()
    {
        var userId = Guid.NewGuid();
        var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        await store.AddRetryItemsAsync(userId, SyncCategory.Watched, new Dictionary<string, RetryItem>
        {
            ["movie:tmdb:77"] = new() { Unwatch = true },
            ["movie:tmdb:88"] = Stored(unwatch: false, played: true, playCount: 2, Played1),
        }, CancellationToken.None);

        await store.RemoveRetryItemsAsync(userId, SyncCategory.Watched, ["movie:tmdb:77"], CancellationToken.None);

        var reread = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var items = await reread.GetRetryItemsAsync(userId, SyncCategory.Watched, CancellationToken.None);
        Assert.Equal(["movie:tmdb:88"], items.Keys.ToList());
        Assert.False(items["movie:tmdb:88"].Unwatch);
        Assert.True(items["movie:tmdb:88"].LocalPlayed);
        Assert.Equal(2, items["movie:tmdb:88"].LocalPlayCount);
        Assert.Equal(Played1, items["movie:tmdb:88"].LocalLastPlayed);
    }
}
