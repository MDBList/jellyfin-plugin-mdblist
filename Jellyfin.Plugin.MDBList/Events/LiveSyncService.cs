using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Events;

/// <summary>
/// Sends what a user marks, unmarks, watches or rates in Jellyfin right away.
/// It's queued first: should sending fail, the next sync does it.
/// </summary>
public class LiveSyncService
{
    // Longer than any sync should take -- a push still waiting after this is
    // left to the next full run
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromMinutes(30);

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly OAuthService _oauthService;
    private readonly LiveQueue _edits = new();
    private readonly TwoWaySync _twoWaySync;
    private readonly SyncOrchestrator _orchestrator;
    private readonly ILogger<LiveSyncService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveSyncService"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="oauthService">Instance of the <see cref="OAuthService"/>.</param>
    /// <param name="twoWaySync">Instance of the <see cref="TwoWaySync"/>.</param>
    /// <param name="orchestrator">Instance of the <see cref="SyncOrchestrator"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LiveSyncService}"/> interface.</param>
    public LiveSyncService(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        OAuthService oauthService,
        TwoWaySync twoWaySync,
        SyncOrchestrator orchestrator,
        ILogger<LiveSyncService> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _oauthService = oauthService;
        _twoWaySync = twoWaySync;
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <summary>
    /// Entry point from <see cref="MDBListEventHostedService"/>. Filters
    /// down to relevant events synchronously, then hands off to a
    /// background task -- <c>UserDataSaved</c> fires synchronously on the
    /// caller's own thread (an API request, a playback session), so
    /// awaiting an HTTP push here would block it.
    /// </summary>
    /// <param name="e">The event args.</param>
    public void HandleUserDataSaved(UserDataSaveEventArgs e)
    {
        if (e.SaveReason == UserDataSaveReason.Import)
        {
            // Our own write of a change on MDBList
            return;
        }

        if (e.Item is not (Movie or Episode))
        {
            return;
        }

        var linkedUserConfig = Plugin.Instance?.Configuration.Users.FirstOrDefault(u => u.JellyfinUserId == e.UserId);
        if (linkedUserConfig is null)
        {
            return;
        }

        // Taken now, not in the background task, which may run later
        var savedAt = DateTime.UtcNow;
        if (linkedUserConfig.WatchedEnabled && IsWatchedChange(e.SaveReason, e.UserData))
        {
            var finished = e.SaveReason == UserDataSaveReason.PlaybackFinished;
            _ = HandleAsync(SyncKind.Watched, e.UserId, e.Item, e.UserData, true, savedAt, finished: finished);
        }

        // The stock web UI's thumbs-up/down button always writes exactly
        // 10 or 1 via UpdateUserRating, regardless of what the user
        // actually intends -- pushing that as a real MDBList rating would
        // silently overwrite (or invent) one. UpdateUserData (genuine
        // numeric ratings, e.g. from Infuse) is unaffected. Clearing another
        // rating isn't a thumb.
        var rated = e.SaveReason == UserDataSaveReason.UpdateUserRating;
        if (linkedUserConfig.RatingsEnabled && IsRatingSave(e.SaveReason, e.UserData.Rating))
        {
            _ = HandleAsync(SyncKind.Ratings, e.UserId, e.Item, e.UserData, rated, savedAt, rated && linkedUserConfig.IgnoreThumbRatings);
        }
    }

    /// <summary>
    /// Whether the user marked the item watched or unwatched with this save, or
    /// played it to the end. Starting a play clears the played flag too.
    /// </summary>
    /// <param name="reason">Why the user data was saved.</param>
    /// <param name="userData">The saved user data.</param>
    /// <returns>True for a watch or an unwatch.</returns>
    internal static bool IsWatchedChange(UserDataSaveReason reason, UserItemData userData)
    {
        return reason == UserDataSaveReason.TogglePlayed
            || (reason == UserDataSaveReason.PlaybackFinished && IsPlayedToCompletion(userData.Played, userData.PlaybackPositionTicks));
    }

    /// <summary>
    /// Whether the save can be of a rating. Apps save other changes as
    /// <c>UpdateUserData</c> too, so there it's one only if it's another than
    /// before. An item without any wasn't necessarily un-rated by it.
    /// </summary>
    /// <param name="reason">Why the user data was saved.</param>
    /// <param name="rating">The item's saved rating.</param>
    /// <returns>True when it can be.</returns>
    internal static bool IsRatingSave(UserDataSaveReason reason, double? rating)
    {
        return reason == UserDataSaveReason.UpdateUserRating || (reason == UserDataSaveReason.UpdateUserData && rating is not null);
    }

    /// <summary>
    /// Whether a <c>PlaybackFinished</c> save is a play to completion:
    /// Jellyfin resets the resume position to 0 and marks the item played
    /// then, while a stop partway through keeps the position.
    /// </summary>
    /// <param name="played">The item's saved played flag.</param>
    /// <param name="positionTicks">The item's saved resume position.</param>
    /// <returns>True when the playback ran to completion.</returns>
    internal static bool IsPlayedToCompletion(bool played, long positionTicks)
    {
        return played && positionTicks == 0;
    }

    internal async Task HandleAsync(SyncKind kind, Guid userId, BaseItem item, UserItemData userData, bool certain, DateTime savedAt, bool ignoreThumbs = false, bool finished = false)
    {
        try
        {
            // The host may reuse its user data object on the next save.
            var snapshot = LibrarySnapshot.Records(item, userData);
            var queued = await _edits.EnqueueAsync(userId, () =>
            {
                var records = finished
                    ? LibrarySnapshot.Records(item, StampFinishedAt(userId, item, userData, savedAt))
                    : snapshot;
                return _twoWaySync.QueueAsync(kind, userId, records, certain, savedAt, ignoreThumbs);
            }).ConfigureAwait(false);
            if (queued.Count == 0)
            {
                return;
            }

            // Not while a sync runs: that may be sending it already
            using var handle = await _orchestrator.WaitLockAsync(LockWaitTimeout).ConfigureAwait(false);
            if (handle is null)
            {
                return;
            }

            var accessToken = await _oauthService.EnsureValidTokenAsync(userId, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(accessToken))
            {
                await _twoWaySync.SendAsync(kind, userId, accessToken, queued, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (MDBListApiException ex)
        {
            _logger.LogDebug(ex, "MDBList live push for {Item} failed, the next sync sends it", item.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The sync state couldn't be read or saved
            _logger.LogWarning(ex, "MDBList live push for {Item} failed", item.Name);
        }
        catch (ObjectDisposedException)
        {
            // Jellyfin is shutting down
        }
    }

    /// <summary>
    /// Jellyfin sets <c>LastPlayedDate</c> when playback starts and leaves
    /// it there when it finishes, so the watch would land on MDBList at the
    /// start time. It's moved to when the playback finished, in Jellyfin
    /// too: the full sync pushes <c>LastPlayedDate</c>, and a push of the
    /// start time after this one would read as a second, earlier play.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="item">The item that finished playing.</param>
    /// <param name="userData">The item's user data as saved.</param>
    /// <param name="finishedAt">When the playback finished.</param>
    /// <returns>The item's user data with the finish time, as Jellyfin stored it.</returns>
    internal UserItemData StampFinishedAt(Guid userId, BaseItem item, UserItemData userData, DateTime finishedAt)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return userData;
        }

        // Retrieve a fresh item so we merge LastPlayedDate onto current DB
        // state rather than a stale BaseItem copy (Jellyfin 12+).
        var freshItem = UserDataWriter.RetrieveFreshItem(_libraryManager, item.Id);
        if (freshItem is null)
        {
            return userData;
        }

        // The current data, which can be Jellyfin's cached instance -- and the
        // same object as userData
        var data = _userDataManager.GetUserData(user, freshItem) ?? userData;

        // Whole seconds, MDBList's precision, so the stored value and the
        // pushed one compare equal on the next full sync
        finishedAt = new DateTime(finishedAt.Ticks - (finishedAt.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        if (!IsPlayedToCompletion(data.Played, data.PlaybackPositionTicks))
        {
            // Started again already, which clears the played flag: it was
            // watched all the same
            return new UserItemData { Key = data.Key, Played = true, PlayCount = 1, LastPlayedDate = finishedAt };
        }

        var startedAt = data.LastPlayedDate;
        data.LastPlayedDate = finishedAt;

        // Saved as Import, which this service ignores above, so it doesn't
        // come back here as another push. If Jellyfin can't save it (logged),
        // the start time is put back and pushed, as before.
        if (!UserDataWriter.TrySave(_userDataManager, _logger, user, freshItem, data))
        {
            data.LastPlayedDate = startedAt;
            return data;
        }

        return _userDataManager.GetUserData(user, freshItem) ?? data;
    }
}
