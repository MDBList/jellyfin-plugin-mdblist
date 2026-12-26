using System;
using System.Collections.Generic;
using System.Reflection;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MDBList.Tests;

internal sealed class TestMovie : Movie
{
    public override List<string> GetUserDataKeys()
    {
        return [Id.ToString("N")];
    }
}

/// <summary>
/// Jellyfin with one user and one item, which it can also have a stale cached
/// instance of.
/// </summary>
internal sealed class FakeJellyfinEnv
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

internal class CallbackProxy<T> : DispatchProxy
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
