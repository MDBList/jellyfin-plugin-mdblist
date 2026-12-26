using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Pulls the positions titles were paused at on other devices (opt-in). Apart
/// from the watched and ratings sync: it only ever sets the position and
/// date of an unwatched title, and remembers nothing. Sending them is scrobbling's job.
/// </summary>
public class ResumeSync
{
    // Jellyfin's own defaults for keeping a position. Without them, a title only
    // sampled here would come back from MDBList, which keeps any position.
    private const double MinProgress = 5;
    private const long MinRunTimeTicks = 5 * TimeSpan.TicksPerMinute;

    // In percent. Within it, it's most likely this server's own pause.
    private const double Tolerance = 1;

    private readonly MDBListApiClient _apiClient;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<ResumeSync> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResumeSync"/> class.
    /// </summary>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ResumeSync}"/> interface.</param>
    public ResumeSync(MDBListApiClient apiClient, ILibraryManager libraryManager, IUserDataManager userDataManager, ILogger<ResumeSync> logger)
    {
        _apiClient = apiClient;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Pulls every resume point. MDBList failing is logged, not thrown: it
    /// must not fail the rest of the sync.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="snapshot">The user's library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many positions were set, or null if MDBList failed.</returns>
    internal async Task<int?> PullAsync(User user, string accessToken, LibrarySnapshot snapshot, CancellationToken cancellationToken)
    {
        try
        {
            var entries = await _apiClient.FetchPlaybackAsync(accessToken, cancellationToken).ConfigureAwait(false);
            return Apply(user, snapshot, entries, cancellationToken);
        }
        catch (MDBListApiException ex)
        {
            _logger.LogWarning(ex, "MDBList Sync: resume points not read");
            return null;
        }
    }

    /// <summary>
    /// Sets the positions in the library.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="snapshot">The user's library.</param>
    /// <param name="entries">MDBList's resume points.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many were set.</returns>
    internal int Apply(User user, LibrarySnapshot snapshot, IReadOnlyList<PlaybackEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return 0;
        }

        // A file with several episodes has one position, which is in none of them in particular
        var titles = snapshot.Movies.Concat(snapshot.Episodes)
            .GroupBy(item => item.ItemId)
            .Where(records => records.Count() == 1)
            .Select(records => UserDataLibrary.ToTitle(SyncKind.Watched, records.First()));
        var index = new TitleIndex<SyncTitle>(titles);

        var applied = 0;
        foreach (var entry in entries)
        {
            if (entry.Progress is not (>= MinProgress and < 100) || TitleRules.ParseDate(TitleRules.Date(entry.PausedAt)) is not { } pausedAt)
            {
                continue;
            }

            var title = entry.Movie is not null
                ? TwoWaySync.ToTitle("movie", entry.Movie.Ids, null, null, null)
                : TwoWaySync.ToTitle("episode", entry.Show?.Ids, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids);
            foreach (var copy in index.Find(title).SelectMany(found => found.Copies))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TrySet(user, (SnapshotItem)copy.Item!, entry.Progress.Value, pausedAt))
                {
                    applied++;
                }
            }
        }

        return applied;
    }

    private bool TrySet(User user, SnapshotItem record, double progress, DateTime pausedAt)
    {
        // Read again, not from the snapshot: the watched sync just ran
        var item = UserDataWriter.RetrieveFreshItem(_libraryManager, record.ItemId);
        if (item?.RunTimeTicks is not { } runTime || runTime < MinRunTimeTicks)
        {
            return false;
        }

        var data = _userDataManager.GetUserData(user, item) ?? new UserItemData { Key = item.GetUserDataKeys().First() };
        var (position, lastPlayed) = (data.PlaybackPositionTicks, data.LastPlayedDate);
        if (data.Played || data.LastPlayedDate >= pausedAt || Math.Abs((100.0 * position / runTime) - progress) <= Tolerance)
        {
            return false;
        }

        // As if paused here: Continue Watching is sorted by the date
        data.PlaybackPositionTicks = (long)(runTime * progress / 100);
        data.LastPlayedDate = pausedAt;
        if (UserDataWriter.TrySave(_userDataManager, _logger, user, item, data))
        {
            _logger.LogDebug("MDBList Sync: resume point of {Title} set to {Progress}%", item.Name, progress);
            return true;
        }

        // It can be Jellyfin's cached instance, which would show it
        (data.PlaybackPositionTicks, data.LastPlayedDate) = (position, lastPlayed);
        return false;
    }
}
