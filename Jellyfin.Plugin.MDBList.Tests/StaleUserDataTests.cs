using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Events;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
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
    public void SetRating_UsesFreshItemAndPreservesCompletedWatchState()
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

        var saved = CreateRatingsSync(env).SetRating(user, itemId, 8);

        Assert.Equal(WriteOutcome.Saved, saved);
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
    public void SetRating_UnrateMapsZeroToNullOnFreshItem()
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

        var saved = CreateRatingsSync(env).SetRating(user, itemId, 0);

        Assert.Equal(WriteOutcome.Saved, saved);
        Assert.NotNull(env.LastSavedUserData);
        Assert.Null(env.LastSavedUserData!.Rating);
        Assert.True(env.LastSavedUserData.Played);
    }

    [Fact]
    public void SetRating_KeepsARatingChangedInJellyfinDuringTheSync()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var freshDbItem = CreateMovie(itemId, "Sample Movie");

        // Unrated in the snapshot, rated 6 in Jellyfin while the pull ran
        var env = new FakeJellyfinEnv(user, itemId, freshDbItem, freshDbItem);
        env.SetInstanceUserData(freshDbItem, new UserItemData { Key = itemId.ToString("N"), Rating = 6 });

        var saved = CreateRatingsSync(env).SetRating(user, itemId, 8, expected: 0);

        Assert.Equal(WriteOutcome.ChangedLocally, saved);
        Assert.Null(env.LastSavedUserData);
    }

    [Fact]
    public void SetWatched_UsesFreshItemAndPreservesExistingRatingAndFavorite()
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

        var (outcome, savedDate, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(false, 0, null), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.Saved, outcome);
        Assert.Equal(CompletedTime, savedDate);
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

    [Fact]
    public void SetWatched_WhenSaveThrowsInvalidOperation_RestoresFields()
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
            Played = false,
            PlayCount = 0,
            LastPlayedDate = MidPlaybackTime,
        };
        env.SetInstanceUserData(freshDbItem, existingData);

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(false, 0, MidPlaybackTime), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.Failed, outcome);
        Assert.False(existingData.Played);
        Assert.Equal(0, existingData.PlayCount);
        Assert.Equal(MidPlaybackTime, existingData.LastPlayedDate);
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
    public void StampFinishedAt_WhenFreshItemNoLongerPlayedToCompletion_SkipsSave()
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
        Assert.False(result.Played);
        Assert.Equal(MidPlaybackTime, result.LastPlayedDate);
    }

    [Fact]
    public void SetRating_WhenSaveThrowsInvalidOperation_RestoresRating()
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

        var saved = CreateRatingsSync(env).SetRating(user, itemId, 9);

        Assert.Equal(WriteOutcome.Failed, saved);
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
    public void SetRating_MissingItem_ReturnsFalseWithoutSaving()
    {
        // Gone since the snapshot: not saved, so the pull doesn't record the
        // rating as synced for an item that was never written
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, itemId, null, null);

        var saved = CreateRatingsSync(env).SetRating(user, itemId, 8);

        Assert.Equal(WriteOutcome.Missing, saved);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void SetWatched_MissingItem_ReturnsNotSavedWithoutSaving()
    {
        // Gone since the snapshot (deleted, or replaced under a new id): not
        // saved, so the pull doesn't record the key as synced -- a later push
        // would otherwise remove the watch from MDBList
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, itemId, null, null);

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(false, 0, null), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.Missing, outcome);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void SetWatched_RewatchedSinceTheSnapshot_SkipsTheRemoteRemoval()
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

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(true, 1, MidPlaybackTime), played: false, playCount: 0, lastPlayedDate: null);

        Assert.Equal(WriteOutcome.ChangedLocally, outcome);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void SetWatched_RemoteWatchForAnItemStillUnwatchedWhosePositionMoved_IsSkippedForAFullPull()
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

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(false, 0, null), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.ChangedLocallyStillUnwatched, outcome);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void SetWatched_RemoteWatchForAnItemUnwatchedSinceTheSnapshot_IsLeftToThePush()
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

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(true, 1, MidPlaybackTime), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.ChangedLocally, outcome);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public void SetWatched_ChangeHiddenByTheStaleCache_IsStillSeen()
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

        var (outcome, _, _) = CreateWatchedSync(env).SetWatched(user, Record(itemId), new LocalWatchState(true, 1, MidPlaybackTime), played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.Equal(WriteOutcome.ChangedLocally, outcome);
        Assert.Null(env.LastSavedItem);
    }

    [Fact]
    public async Task HandleAsync_ItemDeletedWhileWaitingForSync_ReleasesTheLock()
    {
        // A live push waits behind a running sync; the item is deleted
        // meanwhile. The push is dropped -- and must still release the sync
        // lock, or every later sync and live push stays blocked
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var eventItem = CreateMovie(itemId, "Deleted While Waiting");
        var env = new FakeJellyfinEnv(user, itemId, eventItem, null);
        var orchestrator = CreateOrchestrator();
        var liveSync = CreateLiveSync(env, orchestrator);

        var runningSync = orchestrator.TryLock();
        Assert.NotNull(runningSync);
        var push = liveSync.HandleAsync(user.Id, eventItem, new UserItemData { Key = "k", Played = true }, pushWatched: true, pushRating: false, finishedAt: null);
        runningSync!.Dispose();
        await push.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, env.RetrieveItemCalls);
        using var next = orchestrator.TryLock();
        Assert.NotNull(next);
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

    private static RatingsSync CreateRatingsSync(FakeJellyfinEnv env)
    {
        return new RatingsSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<RatingsSync>.Instance);
    }

    private static WatchedSync CreateWatchedSync(FakeJellyfinEnv env)
    {
        return new WatchedSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<WatchedSync>.Instance);
    }

    private static LiveSyncService CreateLiveSync(FakeJellyfinEnv env, SyncOrchestrator? orchestrator = null)
    {
        return new LiveSyncService(
            env.UserManager,
            env.LibraryManager,
            env.UserDataManager,
            null!,
            null!,
            null!,
            orchestrator!,
            NullLogger<LiveSyncService>.Instance);
    }

    private static SnapshotItem Record(Guid itemId)
    {
        return new SnapshotItem { Type = "movie", ItemId = itemId, Ids = new Api.Models.MediaIds { Tmdb = 1 }, Title = "Sample Movie" };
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

    private sealed class TestMovie : Movie
    {
        public override List<string> GetUserDataKeys()
        {
            return [Id.ToString("N")];
        }
    }

    private sealed class FakeJellyfinEnv
    {
        private readonly Dictionary<BaseItem, UserItemData> _userDataByInstance = new(ReferenceEqualityComparer.Instance);
        private readonly User _testUser;
        private readonly Guid _itemId;
        private readonly BaseItem? _cachedItem;
        private readonly BaseItem? _freshItem;

        public FakeJellyfinEnv(User user, Guid itemId, BaseItem? cachedItem, BaseItem? freshItem)
        {
            _testUser = user;
            _itemId = itemId;
            _cachedItem = cachedItem;
            _freshItem = freshItem;

            LibraryManager = CallbackProxy<ILibraryManager>.Create(InvokeLibraryManager);
            UserDataManager = CallbackProxy<IUserDataManager>.Create(InvokeUserDataManager);
            UserManager = CallbackProxy<IUserManager>.Create(InvokeUserManager);
        }

        public ILibraryManager LibraryManager { get; }

        public IUserDataManager UserDataManager { get; }

        public IUserManager UserManager { get; }

        public int GetItemByIdCalls { get; private set; }

        public int RetrieveItemCalls { get; private set; }

        public BaseItem? LastSavedItem { get; private set; }

        public UserItemData? LastSavedUserData { get; private set; }

        public Exception? ThrowOnSave { get; set; }

        public void SetInstanceUserData(BaseItem item, UserItemData data)
        {
            _userDataByInstance[item] = data;
        }

        private object? InvokeLibraryManager(MethodInfo method, object?[]? args)
        {
            switch (method.Name)
            {
                case nameof(ILibraryManager.GetItemById):
                    GetItemByIdCalls++;
                    return args is [Guid gid] && gid == _itemId ? _cachedItem : null;
                case nameof(ILibraryManager.RetrieveItem):
                    RetrieveItemCalls++;
                    return args is [Guid rid] && rid == _itemId ? _freshItem : null;
                default:
                    throw new NotImplementedException($"Unexpected ILibraryManager call: {method.Name}");
            }
        }

        private object? InvokeUserDataManager(MethodInfo method, object?[]? args)
        {
            switch (method.Name)
            {
                case nameof(IUserDataManager.GetUserData):
                    if (args is [User, BaseItem item] && _userDataByInstance.TryGetValue(item, out var data))
                    {
                        return data;
                    }

                    return null;
                case nameof(IUserDataManager.SaveUserData):
                    if (ThrowOnSave is not null)
                    {
                        throw ThrowOnSave;
                    }

                    if (args is [User, BaseItem savedItem, UserItemData savedData, ..])
                    {
                        LastSavedItem = savedItem;
                        LastSavedUserData = savedData;
                        _userDataByInstance[savedItem] = savedData;
                    }

                    return null;
                default:
                    throw new NotImplementedException($"Unexpected IUserDataManager call: {method.Name}");
            }
        }

        private object? InvokeUserManager(MethodInfo method, object?[]? args)
        {
            return method.Name switch
            {
                nameof(IUserManager.GetUserById) => args is [Guid uid] && uid == _testUser.Id ? _testUser : null,
                _ => throw new NotImplementedException($"Unexpected IUserManager call: {method.Name}"),
            };
        }
    }

    private class CallbackProxy<T> : DispatchProxy
        where T : class
    {
        private Func<MethodInfo, object?[]?, object?>? _handler;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            object proxy = Create<T, CallbackProxy<T>>();
            ((CallbackProxy<T>)proxy)._handler = handler;
            return (T)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || _handler is null)
            {
                throw new InvalidOperationException("Proxy not initialized.");
            }

            return _handler(targetMethod, args);
        }
    }
}
