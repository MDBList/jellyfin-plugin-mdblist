using System;
using System.Collections.Generic;
using System.Reflection;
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
/// <see cref="ILibraryManager.GetItemById(Guid)"/>, and re-register the saved
/// item so <c>LibraryManager</c>'s cache stays current.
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

        var ratingsSync = new RatingsSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<RatingsSync>.Instance);

        var saved = ratingsSync.SetRating(user, itemId, 8);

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
        Assert.Same(freshDbItem, env.LastRegisteredItem);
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

        var watchedSync = new WatchedSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<WatchedSync>.Instance);

        var (saved, savedDate) = watchedSync.SetWatched(user, itemId, played: true, playCount: 1, lastPlayedDate: CompletedTime);

        Assert.True(saved);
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
        Assert.Same(freshDbItem, env.LastRegisteredItem);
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

        var liveSync = new LiveSyncService(
            env.UserManager,
            env.LibraryManager,
            env.UserDataManager,
            null!,
            null!,
            null!,
            null!,
            NullLogger<LiveSyncService>.Instance);

        var result = liveSync.StampFinishedAt(user.Id, eventItem, eventUserData, FinishedAtTime);

        var expectedTruncated = new DateTime(2026, 12, 10, 4, 15, 30, DateTimeKind.Utc);
        Assert.Equal(0, env.GetItemByIdCalls);
        Assert.Equal(1, env.RetrieveItemCalls);
        Assert.Same(freshDbItem, env.LastSavedItem);
        Assert.Equal(expectedTruncated, result.LastPlayedDate);
        Assert.Equal(8, result.Rating);
        Assert.Same(freshDbItem, env.LastRegisteredItem);
    }

    [Fact]
    public void SetRating_WhenSaveThrowsInvalidOperation_RestoresRatingAndSkipsRegisterItem()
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

        var ratingsSync = new RatingsSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<RatingsSync>.Instance);

        var saved = ratingsSync.SetRating(user, itemId, 9);

        Assert.False(saved);
        Assert.Equal(7, existingData.Rating);
        Assert.Null(env.LastRegisteredItem);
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
    public void SetRating_MissingItem_ReturnsTrueWithoutSaving()
    {
        var itemId = Guid.NewGuid();
        var user = CreateUser();
        var env = new FakeJellyfinEnv(user, itemId, null, null);

        var ratingsSync = new RatingsSync(
            null!,
            null!,
            null!,
            env.LibraryManager,
            env.UserDataManager,
            NullLogger<RatingsSync>.Instance);

        var saved = ratingsSync.SetRating(user, itemId, 8);

        Assert.True(saved);
        Assert.Null(env.LastSavedItem);
        Assert.Null(env.LastRegisteredItem);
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

        public FakeJellyfinEnv(User user, Guid itemId, BaseItem? cachedItem, BaseItem? freshItem)
        {
            TestUser = user;
            ItemId = itemId;
            CachedItem = cachedItem;
            FreshItem = freshItem;

            LibraryManager = CallbackProxy<ILibraryManager>.Create(InvokeLibraryManager);
            UserDataManager = CallbackProxy<IUserDataManager>.Create(InvokeUserDataManager);
            UserManager = CallbackProxy<IUserManager>.Create(InvokeUserManager);
        }

        public User TestUser { get; }

        public Guid ItemId { get; }

        public BaseItem? CachedItem { get; }

        public BaseItem? FreshItem { get; }

        public ILibraryManager LibraryManager { get; }

        public IUserDataManager UserDataManager { get; }

        public IUserManager UserManager { get; }

        public int GetItemByIdCalls { get; private set; }

        public int RetrieveItemCalls { get; private set; }

        public BaseItem? LastSavedItem { get; private set; }

        public UserItemData? LastSavedUserData { get; private set; }

        public BaseItem? LastRegisteredItem { get; private set; }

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
                    return args is [Guid gid] && gid == ItemId ? CachedItem : null;
                case nameof(ILibraryManager.RetrieveItem):
                    RetrieveItemCalls++;
                    return args is [Guid rid] && rid == ItemId ? FreshItem : null;
                case nameof(ILibraryManager.RegisterItem):
                    if (args is [BaseItem registered])
                    {
                        LastRegisteredItem = registered;
                    }

                    return null;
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
                nameof(IUserManager.GetUserById) => args is [Guid uid] && uid == TestUser.Id ? TestUser : null,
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
