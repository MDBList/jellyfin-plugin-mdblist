using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Events;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Regression tests for Jellyfin 12's stale cached <see cref="BaseItem"/>
/// <c>UserData</c> bug: writes must load a fresh item via
/// <see cref="ILibraryManager.RetrieveItem(Guid)"/> rather than
/// <see cref="ILibraryManager.GetItemById(Guid)"/>, without mutating
/// Jellyfin's item cache.
/// </summary>
public class StaleUserDataTests
{
    private static readonly DateTime MidPlaybackTime = new(2026, 12, 10, 2, 40, 0, DateTimeKind.Utc);
    private static readonly DateTime CompletedTime = new(2026, 12, 10, 3, 25, 0, DateTimeKind.Utc);
    private static readonly DateTime FinishedAtTime = new(2026, 12, 10, 4, 15, 30, 500, DateTimeKind.Utc);

    [Fact]
    public void ChangeRating_UsesFreshItemAndPreservesCompletedWatchState()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var staleCachedItem = CreateMovie(itemId, "Sample Movie");
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, staleCachedItem, freshDbItem);
        env.SetInstanceUserData(staleCachedItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            PlaybackPositionTicks = TimeSpan.FromMinutes(40).Ticks,
            LastPlayedDate = MidPlaybackTime,
            Rating = null,
        });
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            PlaybackPositionTicks = 0,
            LastPlayedDate = CompletedTime,
            Rating = null,
        });

        var saved = TryChange(env, user, SyncKind.Ratings, Record(itemId), "8");

        Assert.True(saved);
        Assert.Equal(0, env.GetItemByIdCalls);
        Assert.Equal(1, env.RetrieveItemCalls);
        Assert.Same(freshDbItem, env.LastSavedItem);
        Assert.NotNull(env.LastSavedUserData);
        Assert.Equal(8, env.LastSavedUserData!.Rating);
        Assert.True(env.LastSavedUserData.Played);
        Assert.Equal(1, env.LastSavedUserData.PlayCount);
        Assert.Equal(0, env.LastSavedUserData.PlaybackPositionTicks);
        Assert.Equal(CompletedTime, env.LastSavedUserData.LastPlayedDate);
    }

    [Fact]
    public void ChangeRating_UnrateMapsZeroToNullOnFreshItem()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            Rating = 8,
        });

        var saved = TryChange(env, user, SyncKind.Ratings, Record(itemId, rating: 8), null);

        Assert.True(saved);
        Assert.NotNull(env.LastSavedUserData);
        Assert.Null(env.LastSavedUserData!.Rating);
        Assert.True(env.LastSavedUserData.Played);
    }

    [Fact]
    public void ChangeRating_KeepsARatingChangedInJellyfinDuringTheSync()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        // Unrated in the snapshot, rated 6 in Jellyfin while the pull ran
        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData { Key = itemId.ToString("N"), Rating = 6 });

        var saved = TryChange(env, user, SyncKind.Ratings, Record(itemId), "8");

        Assert.False(saved);
        Assert.Null(env.LastSavedUserData);
    }

    [Fact]
    public void ChangeWatched_UsesFreshItemAndPreservesExistingRatingAndFavorite()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var staleCachedItem = CreateMovie(itemId, "Sample Movie");
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, staleCachedItem, freshDbItem);
        env.SetInstanceUserData(staleCachedItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            Rating = null,
            IsFavorite = false,
        });
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            Rating = 9,
            IsFavorite = true,
        });

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId), TitleRules.Date(CompletedTime));

        Assert.True(saved);
        Assert.Equal(0, env.GetItemByIdCalls);
        Assert.Equal(1, env.RetrieveItemCalls);
        Assert.Same(freshDbItem, env.LastSavedItem);
        Assert.NotNull(env.LastSavedUserData);
        Assert.True(env.LastSavedUserData!.Played);
        Assert.Equal(1, env.LastSavedUserData.PlayCount);
        Assert.Equal(CompletedTime, env.LastSavedUserData.LastPlayedDate);
        Assert.Equal(9, env.LastSavedUserData.Rating);
        Assert.True(env.LastSavedUserData.IsFavorite);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, 1000)]
    public void ChangeWatched_ClearsThePositionUnlessPlayedHereSince(int playedHoursAfterTheWatch, long expected)
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var item = CreateMovie(itemId, "Sample Movie");
        var lastPlayed = CompletedTime.AddHours(playedHoursAfterTheWatch);
        var env = new FakeJellyfinEnv(user, itemId, item, item);
        env.SetInstanceUserData(item, new UserItemData { Key = itemId.ToString("N"), PlayCount = 1, PlaybackPositionTicks = 1000, LastPlayedDate = lastPlayed });

        Assert.True(TryChange(env, user, SyncKind.Watched, Record(itemId, playCount: 1, lastPlayed: lastPlayed), TitleRules.Date(CompletedTime)));

        Assert.Equal((true, expected), (env.LastSavedUserData!.Played, env.LastSavedUserData.PlaybackPositionTicks));
    }

    public static TheoryData<Exception> SaveFailures => new()
    {
        new InvalidOperationException("duplicate key"),
        new Microsoft.EntityFrameworkCore.DbUpdateException("UNIQUE constraint failed"),
        new TimeoutException("database is locked"),
    };

    [Theory]
    [MemberData(nameof(SaveFailures), DisableDiscoveryEnumeration = true)]
    public void ChangeWatched_WhenJellyfinCannotSave_SkipsTheItemAndRestoresFields(Exception failure)
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem)
        {
            ThrowOnSave = failure,
        };
        var existingData = new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            LastPlayedDate = MidPlaybackTime,
        };
        env.SetInstanceUserData(freshDbItem, existingData);

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId, lastPlayed: MidPlaybackTime), TitleRules.Date(CompletedTime));

        Assert.False(saved);
        Assert.False(existingData.Played);
        Assert.Equal(0, existingData.PlayCount);
        Assert.Equal(MidPlaybackTime, existingData.LastPlayedDate);
    }

    [Fact]
    public void ChangeWatched_WhenJellyfinIsShuttingDown_EndsTheSync()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var movie = CreateMovie(itemId, "Sample Movie");
        var env = new FakeJellyfinEnv(user, itemId, movie, movie) { ThrowOnSave = new ObjectDisposedException("db") };

        Assert.Throws<ObjectDisposedException>(() => TryChange(env, user, SyncKind.Watched, Record(itemId), TitleRules.Date(CompletedTime)));
    }

    [Fact]
    public void StampFinishedAt_UsesFreshItemAndPreservesConcurrentRating()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var eventItem = CreateMovie(itemId, "Sample Movie");
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, eventItem, freshDbItem);
        var eventUserData = new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            PlaybackPositionTicks = 0,
            LastPlayedDate = MidPlaybackTime,
            Rating = null,
        };
        env.SetInstanceUserData(eventItem, eventUserData);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            PlaybackPositionTicks = 0,
            LastPlayedDate = MidPlaybackTime,
            Rating = 8,
        });

        var result = CreateLiveSync(env).StampFinishedAt(user.Id, eventItem, eventUserData, FinishedAtTime);

        var expectedTruncated = new DateTime(2026, 12, 10, 4, 15, 30, DateTimeKind.Utc);
        Assert.Equal(0, env.GetItemByIdCalls);
        Assert.Equal(1, env.RetrieveItemCalls);
        Assert.Same(freshDbItem, env.LastSavedItem);
        Assert.Equal(expectedTruncated, result.LastPlayedDate);
        Assert.Equal(8, result.Rating);
    }

    [Fact]
    public void StampFinishedAt_WhenStartedAgainAlready_IsStillAWatch()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var eventItem = CreateMovie(itemId, "Sample Movie");
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, eventItem, freshDbItem);
        var eventUserData = new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            PlaybackPositionTicks = 0,
            LastPlayedDate = MidPlaybackTime,
        };
        env.SetInstanceUserData(eventItem, eventUserData);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            PlaybackPositionTicks = 0,
            LastPlayedDate = MidPlaybackTime,
        });

        var result = CreateLiveSync(env).StampFinishedAt(user.Id, eventItem, eventUserData, FinishedAtTime);

        Assert.Null(env.LastSavedItem);
        Assert.True(result.Played);
        Assert.Equal(new DateTime(2026, 12, 10, 4, 15, 30, DateTimeKind.Utc), result.LastPlayedDate);
    }

    [Fact]
    public void ChangeRating_WhenSaveThrowsInvalidOperation_RestoresRating()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem)
        {
            ThrowOnSave = new InvalidOperationException("duplicate key"),
        };
        var existingData = new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            Rating = 7,
        };
        env.SetInstanceUserData(freshDbItem, existingData);

        var saved = TryChange(env, user, SyncKind.Ratings, Record(itemId, rating: 7), "9");

        Assert.False(saved);
        Assert.Equal(7, existingData.Rating);
    }

    [Fact]
    public void RetrieveFreshItem_EmptyGuid_ReturnsNullWithoutCallingLibrary()
    {
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, Guid.NewGuid(), null, null);

        var item = UserDataWriter.RetrieveFreshItem(env.LibraryManager, Guid.Empty);

        Assert.Null(item);
        Assert.Equal(0, env.RetrieveItemCalls);
    }

    [Fact]
    public void ChangeRating_MissingItem_ReturnsFalseWithoutSaving()
    {
        // Gone since the snapshot: not saved, so the pull doesn't record the
        // rating as synced for an item that was never written
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, itemId, null, null);

        var saved = TryChange(env, user, SyncKind.Ratings, Record(itemId), "8");

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void ChangeWatched_MissingItem_ReturnsNotSavedWithoutSaving()
    {
        // Gone since the snapshot (deleted, or replaced under a new id): not
        // saved, so the pull doesn't record the key as synced -- a later push
        // would otherwise remove the watch from MDBList
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, itemId, null, null);

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId), TitleRules.Date(CompletedTime));

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void ChangeWatched_RewatchedSinceTheSnapshot_SkipsTheRemoteRemoval()
    {
        // Emby issue #10: the pull decided on the snapshot (watched once), but
        // the item was re-watched since -- that newer local watch wins
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");
        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 2,
            LastPlayedDate = CompletedTime,
        });

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId, played: true, playCount: 1, lastPlayed: MidPlaybackTime), null);

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void ChangeWatched_RemoteWatchForAnItemStillUnwatchedWhosePositionMoved_IsSkippedForAFullPull()
    {
        // Unwatched in the snapshot, partly played since (position and date
        // moved, still unwatched): no push carries the skipped remote watch
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");
        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            PlaybackPositionTicks = 1000,
            LastPlayedDate = CompletedTime,
        });

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId), TitleRules.Date(CompletedTime));

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void ChangeWatched_RemoteWatchForAnItemUnwatchedSinceTheSnapshot_IsLeftToThePush()
    {
        // Watched in the snapshot, unwatched since: the push sends that
        // unwatch, and a full pull must not bring the remote watch back
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");
        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            LastPlayedDate = MidPlaybackTime,
        });

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId, played: true, playCount: 1, lastPlayed: MidPlaybackTime), TitleRules.Date(CompletedTime));

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void ChangeWatched_ChangeHiddenByTheStaleCache_IsStillSeen()
    {
        // The cached instance still shows the snapshot's state; the fresh
        // item from the database has the unwatch made since
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var staleCachedItem = CreateMovie(itemId, "Sample Movie");
        var freshDbItem = CreateMovie(itemId, "Sample Movie");
        var env = new FakeJellyfinEnv(user, itemId, staleCachedItem, freshDbItem);
        env.SetInstanceUserData(staleCachedItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = true,
            PlayCount = 1,
            LastPlayedDate = MidPlaybackTime,
        });
        env.SetInstanceUserData(freshDbItem, new UserItemData
        {
            Key = itemId.ToString("N"),
            Played = false,
            PlayCount = 0,
            LastPlayedDate = MidPlaybackTime,
        });

        var saved = TryChange(env, user, SyncKind.Watched, Record(itemId, played: true, playCount: 1, lastPlayed: MidPlaybackTime), TitleRules.Date(CompletedTime));

        Assert.False(saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public async Task HandleAsync_WhileASyncRunsAndSignedOut_KeepsTheChangeQueued()
    {
        // Queued right away, not after waiting for the sync; then there's no
        // token to send it with. And the sync lock is released again.
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mdblist-live-" + Guid.NewGuid().ToString("N") + ".json");
        var user = CreateUser();
        var movie = CreateMovie(Guid.NewGuid(), "A");
        movie.ProviderIds = new() { ["Tmdb"] = "603" };
        var env = new FakeJellyfinEnv(user, movie.Id, movie, movie);
        var orchestrator = CreateOrchestrator();
        using var store = SyncStateStore.ForFile(path);
        using var oauth = new OAuthService(null!, null!, store, NullLogger<OAuthService>.Instance);
        var twoWaySync = new TwoWaySync(store, null!, env.LibraryManager, env.UserDataManager, NullLogger<TwoWaySync>.Instance);
        var liveSync = new LiveSyncService(env.UserManager, env.LibraryManager, env.UserDataManager, oauth, twoWaySync, orchestrator, NullLogger<LiveSyncService>.Instance);
        try
        {
            var runningSync = orchestrator.TryLock();
            var push = liveSync.HandleAsync(SyncKind.Watched, user.Id, movie, new UserItemData { Key = "k" }, certain: true, FinishedAtTime);
            for (var i = 0; i < 100 && !await twoWaySync.HasQueuedAsync(SyncKind.Watched, user.Id, CancellationToken.None); i++)
            {
                await Task.Delay(50);
            }

            Assert.False(push.IsCompleted);
            runningSync!.Dispose();
            await push.WaitAsync(TimeSpan.FromSeconds(10));

            var (_, queue, _) = await store.GetSyncStateAsync(user.Id, SyncCategory.Watched, CancellationToken.None);
            Assert.Equal((null, TitleRules.Date(FinishedAtTime)), (Assert.Single(queue).Value.Value, Assert.Single(queue).Value.At));
            using var next = orchestrator.TryLock();
            Assert.NotNull(next);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task HandleAsync_AnUnexpectedFailure_IsHandled()
    {
        // Nothing awaits a live push: what it throws would be lost without a
        // trace. Here there's no sync to queue it with.
        var user = CreateUser();
        var movie = CreateMovie(Guid.NewGuid(), "A");
        movie.ProviderIds = new() { ["Tmdb"] = "603" };
        var liveSync = CreateLiveSync(new FakeJellyfinEnv(user, movie.Id, movie, movie));

        await liveSync.HandleAsync(SyncKind.Watched, user.Id, movie, new UserItemData { Key = "k" }, certain: true, FinishedAtTime);
    }

    private static SyncOrchestrator CreateOrchestrator()
    {
        return new SyncOrchestrator(
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            NullLogger<SyncOrchestrator>.Instance);
    }

    private static bool TryChange(FakeJellyfinEnv env, User user, SyncKind kind, SnapshotItem record, string? value)
    {
        var title = UserDataLibrary.ToTitle(kind, record);
        return new UserDataLibrary(kind, user, env.LibraryManager, env.UserDataManager, NullLogger.Instance)
            .TryChange(title, title.Copies[0], value, out _);
    }

    private static LiveSyncService CreateLiveSync(FakeJellyfinEnv env, SyncOrchestrator? orchestrator = null)
    {
        return new LiveSyncService(
            env.UserManager,
            env.LibraryManager,
            env.UserDataManager,
            null!,
            null!,
            orchestrator!,
            NullLogger<LiveSyncService>.Instance);
    }

    private static SnapshotItem Record(Guid itemId, bool played = false, int playCount = 0, DateTime? lastPlayed = null, double? rating = null)
    {
        return new SnapshotItem
        {
            Type = "movie", ItemId = itemId, Ids = new Api.Models.MediaIds { Tmdb = 1 }, Title = "Sample Movie",
            Played = played, PlayCount = playCount, LastPlayedDate = lastPlayed, Rating = rating,
        };
    }

    private static User CreateUser()
    {
        return new User("test-user", "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
    }

    private static Movie CreateMovie(Guid id, string name)
    {
        return new TestMovie
        {
            Id = id,
            Name = name,
        };
    }
}
