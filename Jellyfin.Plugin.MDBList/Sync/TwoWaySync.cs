using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using MdbListSync;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// The two-way sync of watched state and ratings: connects the logic in
/// Sync/Core, which Emby's plugin shares, to Jellyfin and MDBList.
/// </summary>
public class TwoWaySync
{
    private const int PageSize = 1000;

    private readonly SyncStateStore _stateStore;
    private readonly MDBListApiClient _apiClient;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<TwoWaySync> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TwoWaySync"/> class.
    /// </summary>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{TwoWaySync}"/> interface.</param>
    public TwoWaySync(
        SyncStateStore stateStore,
        MDBListApiClient apiClient,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ILogger<TwoWaySync> logger)
    {
        _stateStore = stateStore;
        _apiClient = apiClient;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Syncs the whole library.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="snapshot">The user's library.</param>
    /// <param name="serverTime">MDBList's own time, which the next sync's changes start from.</param>
    /// <param name="reads">What this run read from MDBList, for watched state and ratings both.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was done, or null when the library is empty.</returns>
    internal Task<SyncCounts?> SyncAsync(
        SyncKind kind, User user, string accessToken, LibrarySnapshot snapshot, string serverTime, SyncReads reads, CancellationToken cancellationToken)
    {
        return Create(kind, user.Id, accessToken, reads).SyncAsync(
            new UserDataLibrary(kind, user, _libraryManager, _userDataManager, _logger),
            snapshot.Movies.Concat(snapshot.Episodes).Select(item => UserDataLibrary.ToTitle(kind, item)),
            serverTime,
            cancellationToken);
    }

    /// <summary>
    /// Queues an item's change, to be sent.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="items">The item's current state, for each episode in its file.</param>
    /// <param name="certain">Whether the user set or cleared it, rather than it being saved for some reason.</param>
    /// <param name="changedAt">When it was changed.</param>
    /// <param name="ignoreThumbs">Whether a rating of 1 or 10, or clearing that, is a thumb that isn't to be sent.</param>
    /// <returns>What was queued.</returns>
    internal Task<IReadOnlyList<QueuedChange>> QueueAsync(SyncKind kind, Guid userId, IEnumerable<SnapshotItem> items, bool certain, DateTime changedAt, bool ignoreThumbs = false)
    {
        return Create(kind, userId, string.Empty).QueueAsync(
            items.Select(item => UserDataLibrary.ToTitle(kind, item)), certain, TitleRules.Date(changedAt)!, CancellationToken.None, ignoreThumbs);
    }

    /// <summary>
    /// Sends changes just queued. Should it fail, the next sync does it.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="changes">The changes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal Task SendAsync(SyncKind kind, Guid userId, string accessToken, IReadOnlyList<QueuedChange> changes, CancellationToken cancellationToken)
    {
        return Create(kind, userId, accessToken).SendAsync(changes, cancellationToken);
    }

    /// <summary>
    /// Whether changes are waiting to be sent.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when there are any.</returns>
    internal async Task<bool> HasQueuedAsync(SyncKind kind, Guid userId, CancellationToken cancellationToken)
    {
        return (await _stateStore.GetSyncStateAsync(userId, ToCategory(kind), cancellationToken).ConfigureAwait(false)).Queue.Count > 0;
    }

    /// <summary>
    /// MDBList's full list as titles.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="list">The list.</param>
    /// <returns>The titles.</returns>
    internal static List<RemoteChange> ToChanges(SyncKind kind, SyncItemsResult list)
    {
        var movies = list.Movies.Select(entry => new RemoteChange(
            ToTitle("movie", entry.Movie?.Ids, null, null, null),
            ValueOf(kind, entry.LastWatchedAt, entry.Rating),
            TitleRules.Date(kind == SyncKind.Watched ? entry.LastWatchedAt : entry.RatedAt)));
        var episodes = list.Episodes.Select(entry => new RemoteChange(
            ToTitle("episode", entry.Episode?.Show?.Ids, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids),
            ValueOf(kind, entry.LastWatchedAt, entry.Rating),
            TitleRules.Date(kind == SyncKind.Watched ? entry.LastWatchedAt : entry.RatedAt)));
        return movies.Concat(episodes).ToList();
    }

    /// <summary>
    /// MDBList's recent changes as titles. Show and season rows are left out:
    /// their episodes have rows of their own.
    /// </summary>
    /// <param name="kind">Watched state or ratings.</param>
    /// <param name="journal">The changes.</param>
    /// <returns>The titles.</returns>
    internal static List<RemoteChange> ToChanges(SyncKind kind, IEnumerable<JournalEntry> journal)
    {
        return journal
            .Where(entry => entry.Category == (kind == SyncKind.Watched ? "watched" : "rated") && entry.ItemType is "movie" or "episode")
            .Select(entry =>
            {
                var title = ToTitle(entry.ItemType!, entry.Ids, entry.Season, entry.Episode, entry.EpisodeIds);
                return new RemoteChange(
                    title,
                    entry.Status == "removed" ? null : ValueOf(kind, entry.ValueAt ?? entry.ActionAt, entry.Rating),
                    TitleRules.Date(entry.ActionAt));
            }).ToList();
    }

    private static string? ValueOf(SyncKind kind, string? watchedAt, int? rating)
    {
        return kind == SyncKind.Watched ? (string.IsNullOrEmpty(watchedAt) ? null : TitleRules.Date(watchedAt))
            : rating > 0 ? rating.Value.ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// A title as MDBList describes it.
    /// </summary>
    /// <param name="type">"movie" or "episode".</param>
    /// <param name="ids">The movie's ids, or the show's for an episode.</param>
    /// <param name="season">The season number.</param>
    /// <param name="episode">The episode number.</param>
    /// <param name="episodeIds">The episode's own ids.</param>
    /// <returns>The title.</returns>
    internal static SyncTitle ToTitle(string type, MediaIds? ids, int? season, int? episode, MediaIds? episodeIds)
    {
        return new SyncTitle
        {
            Type = type,
            Ids = ids?.ToDictionary() ?? new Dictionary<string, string>(),
            Season = season,
            Episode = episode,
            EpisodeIds = episodeIds?.ToDictionary() ?? new Dictionary<string, string>(),
        };
    }

    private static SyncCategory ToCategory(SyncKind kind) => kind == SyncKind.Watched ? SyncCategory.Watched : SyncCategory.Ratings;

    /// <summary>
    /// What one run reads from MDBList, to pass to each <see cref="SyncAsync"/> of it.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <returns>Nothing read yet.</returns>
    internal SyncReads CreateReads(string accessToken) => new(accessToken, _apiClient);

    private TitleSync Create(SyncKind kind, Guid userId, string accessToken, SyncReads? reads = null)
    {
        return new TitleSync(kind, new Service(kind, accessToken, _apiClient, reads ?? CreateReads(accessToken)), new Store(ToCategory(kind), userId, _stateStore), new Log(_logger));
    }

    private sealed class Service(SyncKind kind, string accessToken, MDBListApiClient apiClient, SyncReads reads) : ISyncService
    {
        private readonly string _endpoint = kind == SyncKind.Watched ? "/sync/watched" : "/sync/ratings";

        public async Task<IReadOnlyList<RemoteChange>?> ReadChangesAsync(string since, CancellationToken cancellationToken)
        {
            var journal = await reads.JournalAsync(since, cancellationToken).ConfigureAwait(false);
            return journal is null ? null : ToChanges(kind, journal);
        }

        public async Task<IReadOnlyList<RemoteChange>> ReadAllAsync(CancellationToken cancellationToken)
        {
            // extended: null, not ids_only, which has only TMDb ids: a title can
            // be in the library without one
            var list = await apiClient.FetchSyncItemsAsync(accessToken, _endpoint, mediatype: null, since: null, extended: null, PageSize, cancellationToken)
                .ConfigureAwait(false);
            return ToChanges(kind, list);
        }

        public async Task<IReadOnlyDictionary<string, (string? Value, string? At)>> AskAsync(string type, string provider, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        {
            var state = await reads.StateAsync(type, provider, ids, cancellationToken).ConfigureAwait(false);
            var answers = new Dictionary<string, (string? Value, string? At)>(StringComparer.Ordinal);
            foreach (var entry in state.Items)
            {
                answers[entry.Id] = (ValueOf(kind, entry.LastWatchedAt, entry.Rating), TitleRules.Date(kind == SyncKind.Watched ? entry.LastWatchedAt : entry.RatedAt));
            }

            return answers;
        }

        public Task<JsonObject> SendAsync(JsonObject payload, bool remove, CancellationToken cancellationToken)
        {
            return apiClient.WriteBatchAsync(accessToken, _endpoint + (remove ? "/remove" : string.Empty), payload, cancellationToken);
        }
    }

    // Saved also when the sync is being cancelled: it's what was already done
    private sealed class Store(SyncCategory category, Guid userId, SyncStateStore stateStore) : ISyncStore
    {
        public Task<(Dictionary<string, SeenCopy> Seen, Dictionary<string, QueuedChange> Queue, string? SyncedAt)> ReadAsync(CancellationToken cancellationToken)
        {
            return stateStore.GetSyncStateAsync(userId, category, cancellationToken);
        }

        public Task SaveAsync(StateChanges changes)
        {
            return stateStore.SaveSyncStateAsync(userId, category, changes, CancellationToken.None);
        }
    }

    private sealed class Log(ILogger logger) : ISyncLog
    {
        public void Debug(string message) => logger.LogDebug("MDBList Sync: {Message}", message);

        public void Warn(string message) => logger.LogWarning("MDBList Sync: {Message}", message);
    }
}
