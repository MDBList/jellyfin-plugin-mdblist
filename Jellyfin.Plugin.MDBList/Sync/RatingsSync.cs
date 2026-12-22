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
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Ratings two-way sync -- port of ratings_sync.py.
///
/// No local "rated at" timestamp exists in Jellyfin's UserItemData any more
/// than it did in Kodi, so unlike watched status this is not true
/// last-write-wins: push always runs before pull (see SyncOrchestrator), so
/// on the first sync any conflicting item is already resolved local-wins by
/// the time pull happens. After that, pull only ever applies items that
/// changed remotely since the last sync watermark, which keeps the
/// collision window to "rated locally and remotely in between two sync
/// runs" -- acceptable given there's nothing to compare timestamps against.
/// </summary>
public class RatingsSync
{
    private const SyncCategory Category = SyncCategory.Ratings;
    private const string Endpoint = "/sync/ratings";
    private const string RemoveEndpoint = "/sync/ratings/remove";
    private const string FieldName = "rating";
    private const string JournalCategory = "rated";
    private const int JournalPageSize = 1000;

    private readonly SyncPayloadBuilder _payloadBuilder;
    private readonly SyncStateStore _stateStore;
    private readonly MDBListApiClient _apiClient;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<RatingsSync> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RatingsSync"/> class.
    /// </summary>
    /// <param name="payloadBuilder">Instance of the <see cref="SyncPayloadBuilder"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{RatingsSync}"/> interface.</param>
    public RatingsSync(
        SyncPayloadBuilder payloadBuilder,
        SyncStateStore stateStore,
        MDBListApiClient apiClient,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ILogger<RatingsSync> logger)
    {
        _payloadBuilder = payloadBuilder;
        _stateStore = stateStore;
        _apiClient = apiClient;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Full membership+value diff against the whole snapshot.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="snapshot">The current library snapshot.</param>
    /// <param name="allowRemovals">See <see cref="SyncPayloadBuilder.DiffAndReconcileAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were pushed as added/removed/skipped.</returns>
    public async Task<PushResult> PushAsync(Guid userId, string accessToken, LibrarySnapshot snapshot, bool allowRemovals, CancellationToken cancellationToken)
    {
        var current = CurrentRatedItems(snapshot);

        return await _payloadBuilder.DiffAndReconcileAsync(
            userId,
            Category,
            current,
            items => _payloadBuilder.PushItemsAsync(userId, Category, accessToken, Endpoint, FieldName, items, GetRatingValue, cancellationToken),
            items => _payloadBuilder.PushItemsRemoveAsync(userId, Category, accessToken, RemoveEndpoint, items, cancellationToken),
            valueChanged: (known, item) => known.Rating != item.Rating,
            cancellationToken,
            allowRemovals,
            isPhantom: item => item.Type == "episode" && snapshot.IsImplausibleEpisode(item.Ids, item.Season, item.Episode)).ConfigureAwait(false);
    }

    /// <summary>
    /// Immediate push for one item, triggered by a live <c>UserDataSaved</c>
    /// notification.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="record">The single item's current state.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What happened: not mappable, no-op, added, or removed.</returns>
    public async Task<PushOutcome> PushSingleAsync(Guid userId, string accessToken, SnapshotItem record, CancellationToken cancellationToken)
    {
        var key = CanonicalKey(record);
        if (key is null)
        {
            return PushOutcome.NotMappable;
        }

        var known = await _stateStore.GetKnownItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        known.TryGetValue(key, out var knownItem);

        var rating = ToApiRating(record.Rating);

        if (rating > 0)
        {
            var item = BuildKnownItem(record, rating);
            if (knownItem is not null && knownItem.Rating == rating)
            {
                return PushOutcome.NoOp;
            }

            await _payloadBuilder.PushItemsAsync(userId, Category, accessToken, Endpoint, FieldName, [item], GetRatingValue, cancellationToken).ConfigureAwait(false);
            return PushOutcome.Added;
        }

        if (knownItem is null)
        {
            return PushOutcome.NoOp;
        }

        await _payloadBuilder.PushItemsRemoveAsync(userId, Category, accessToken, RemoveEndpoint, [knownItem], cancellationToken).ConfigureAwait(false);
        return PushOutcome.Removed;
    }

    /// <summary>
    /// Pulls remote rating changes into Jellyfin.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="user">The resolved Jellyfin user, for writing user data.</param>
    /// <param name="snapshot">The current library snapshot, to match remote entries against.</param>
    /// <param name="serverTime">/sync/last_activities' own server_time -- see WatchedSync.PullAsync.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were actually changed, and which mode ran.</returns>
    public async Task<PullResult> PullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, CancellationToken cancellationToken)
    {
        var since = await _stateStore.GetSyncedAtAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(since))
        {
            _logger.LogDebug("MDBList Sync: ratings pull for user {UserName} has no cursor - running full pull", user.Username);
            return await PullFullAsync(userId, accessToken, user, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
        }

        if (await _stateStore.GetFullReconcilePendingAsync(userId, Category, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("MDBList Sync: ratings pull for user {UserName} has ratings Jellyfin refused to save in an earlier run - running full pull", user.Username);
            return await PullFullAsync(userId, accessToken, user, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
        }

        var journal = await _apiClient.FetchJournalAsync(accessToken, since, JournalPageSize, cancellationToken).ConfigureAwait(false);
        if (journal.RequiresFullSync)
        {
            _logger.LogDebug(
                "MDBList Sync: ratings pull cursor {Since} for user {UserName} is outside journal retention - running full pull",
                since,
                user.Username);
            return await PullFullAsync(userId, accessToken, user, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug(
            "MDBList Sync: ratings pull cursor {Since} for user {UserName} - running incremental pull ({Count} journal entries)",
            since,
            user.Username,
            journal.Entries.Count);
        return await PullIncrementalAsync(userId, user, journal.Entries, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PullResult> PullFullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, CancellationToken cancellationToken)
    {
        var changes = new PulledRatingChanges();
        try
        {
            return await PullFullCoreAsync(userId, accessToken, user, snapshot, serverTime, changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also on a later item's failure: what earlier items already
            // changed in Jellyfin must still be recorded (see ApplyRating).
            await PersistPulledStateAsync(userId, changes, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<PullResult> PullFullCoreAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, PulledRatingChanges changes, CancellationToken cancellationToken)
    {
        // extended=null (full, not ids_only): MDBList's ids_only ratings
        // response only carries the episode's own tmdb id, not
        // season/episode/show, so it can't be matched the way ids_only
        // works for /sync/watched.
        var data = await _apiClient.FetchSyncItemsAsync(accessToken, Endpoint, mediatype: null, since: null, extended: null, JournalPageSize, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogDebug(
            "MDBList Sync: ratings full pull for user {UserName} fetched {MovieCount} movies, {EpisodeCount} episodes from MDBList",
            user.Username,
            data.Movies.Count,
            data.Episodes.Count);

        var applied = 0;

        foreach (var entry in data.Movies)
        {
            var ids = entry.Movie?.Ids;
            if (ids is null || ids.IsEmpty)
            {
                continue;
            }

            if (ApplyRating(user, snapshot.FindMovie(ids), entry.Rating ?? 0, changes))
            {
                applied++;
            }
        }

        foreach (var entry in data.Episodes)
        {
            var showIds = entry.Episode?.Show?.Ids;
            if (showIds is null || showIds.IsEmpty)
            {
                continue;
            }

            var match = snapshot.FindEpisode(showIds, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids);
            if (ApplyRating(user, match, entry.Rating ?? 0, changes))
            {
                applied++;
            }
        }

        await PersistPulledStateAsync(userId, changes, cancellationToken).ConfigureAwait(false);
        // A rating refused here, in a full pull, isn't flagged again: this was
        // the retry, and one rating that is always refused would otherwise
        // make every run a full pull. Cleared before the cursor moves, which
        // is safe: if the run stops between the two, the next one reads the
        // journal from the old cursor again.
        await _stateStore.SetFullReconcilePendingAsync(userId, Category, false, cancellationToken).ConfigureAwait(false);
        await _stateStore.SetSyncedAtAsync(userId, Category, serverTime ?? NowIso(), cancellationToken).ConfigureAwait(false);
        return new PullResult { PulledApplied = applied, Mode = "full" };
    }

    private async Task<PullResult> PullIncrementalAsync(
        Guid userId,
        User user,
        IReadOnlyCollection<JournalEntry> entries,
        LibrarySnapshot snapshot,
        string? serverTime,
        CancellationToken cancellationToken)
    {
        var changes = new PulledRatingChanges();
        try
        {
            return await PullIncrementalCoreAsync(userId, user, entries, snapshot, serverTime, changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also on a later item's failure: what earlier items already
            // changed in Jellyfin must still be recorded (see ApplyRating).
            await PersistPulledStateAsync(userId, changes, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<PullResult> PullIncrementalCoreAsync(
        Guid userId,
        User user,
        IReadOnlyCollection<JournalEntry> entries,
        LibrarySnapshot snapshot,
        string? serverTime,
        PulledRatingChanges changes,
        CancellationToken cancellationToken)
    {
        var applied = 0;
        var skippedType = 0;

        foreach (var entry in entries)
        {
            if (entry.Category != JournalCategory || entry.Ids is null)
            {
                continue;
            }

            var rating = entry.Status != "removed" ? entry.Rating ?? 0 : 0;

            if (entry.ItemType == "movie")
            {
                if (ApplyRating(user, snapshot.FindMovie(entry.Ids), rating, changes))
                {
                    applied++;
                }
            }
            else if (entry.ItemType == "episode")
            {
                var match = snapshot.FindEpisode(entry.Ids, entry.Season, entry.Episode, entry.EpisodeIds);
                if (ApplyRating(user, match, rating, changes))
                {
                    applied++;
                }
            }
            else
            {
                skippedType++;
            }
        }

        if (skippedType > 0)
        {
            _logger.LogDebug(
                "MDBList Sync: ratings incremental pull for user {UserName} skipped {Count} journal entries with unhandled item type",
                user.Username,
                skippedType);
        }

        await PersistPulledStateAsync(userId, changes, cancellationToken).ConfigureAwait(false);
        if (changes.RetryInFullPull)
        {
            // The cursor moves past a rating Jellyfin refused to save: a full
            // pull on the next run applies it again. Set first, so an
            // interrupted run can't move the cursor without it.
            await _stateStore.SetFullReconcilePendingAsync(userId, Category, true, cancellationToken).ConfigureAwait(false);
        }

        await _stateStore.SetSyncedAtAsync(userId, Category, serverTime ?? NowIso(), cancellationToken).ConfigureAwait(false);

        return new PullResult { PulledApplied = applied, Mode = "incremental" };
    }

    private bool ApplyRating(User user, SnapshotItem? match, int rating, PulledRatingChanges changes)
    {
        if (match is null)
        {
            return false;
        }

        // This pull may already have changed the item (rated, then un-rated, in
        // one batch): compare against that, not the pre-pull snapshot.
        var localRating = changes.Current.TryGetValue(match.ItemId, out var current) ? current : ToApiRating(match.Rating);
        var alreadyMatches = localRating == rating;
        if (!alreadyMatches)
        {
            // A save Jellyfin refused (logged), or an item gone since the
            // snapshot: not recorded as synced, so nothing is pushed back. A
            // refused rating is retried by a full pull on the next run (an
            // incremental one has moved past it). A refused un-rate isn't: the
            // full pull only lists the ratings MDBList has, so it couldn't.
            var outcome = SetRating(user, match.ItemId, rating);
            if (outcome != WriteOutcome.Saved)
            {
                changes.RetryInFullPull |= outcome == WriteOutcome.Failed && rating > 0;
                return false;
            }

            changes.Current[match.ItemId] = rating;
        }

        // Record what this change makes MDBList and Jellyfin agree on, for the
        // known-items state: without it the next push diffs a pulled rating as
        // a new local one and pushes it back -- undoing a later remote change.
        // Also when it already matched (e.g. applied by an earlier, interrupted
        // pull), so a retry heals the record.
        var key = CanonicalKey(match);
        if (key is not null)
        {
            if (rating > 0)
            {
                changes.Upserts[key] = BuildKnownItem(match, rating);
                changes.Removed.Remove(key);
            }
            else
            {
                changes.Removed.Add(key);
                changes.Upserts.Remove(key);
            }
        }

        return !alreadyMatches;
    }

    private async Task PersistPulledStateAsync(Guid userId, PulledRatingChanges changes, CancellationToken cancellationToken)
    {
        if (changes.Upserts.Count == 0 && changes.Removed.Count == 0)
        {
            return;
        }

        await _stateStore.MergeKnownItemsAsync(userId, Category, changes.Upserts, changes.Removed.ToList(), cancellationToken).ConfigureAwait(false);
        changes.Upserts.Clear();
        changes.Removed.Clear();
    }

    internal WriteOutcome SetRating(User user, Guid itemId, int rating)
    {
        // Gone since the snapshot: nothing was written, so not saved -- see
        // WatchedSync.SetWatched
        var item = UserDataWriter.RetrieveFreshItem(_libraryManager, itemId);
        if (item is null)
        {
            _logger.LogDebug("MDBList Sync: ratings pull skipped item {ItemId} - no longer in the library", itemId);
            return WriteOutcome.Missing;
        }

        var userData = _userDataManager.GetUserData(user, item) ?? new UserItemData { Key = item.GetUserDataKeys().First() };

        // 0 means "unrated" -- must map to null, not 0, which is itself a
        // legal (if unusual) low rating and would read back as one.
        // Put back if the save fails: this can be Jellyfin's cached instance
        var oldRating = userData.Rating;
        userData.Rating = rating > 0 ? rating : null;

        if (!UserDataWriter.TrySave(_userDataManager, _logger, user, item, userData))
        {
            userData.Rating = oldRating;
            return WriteOutcome.Failed;
        }

        return WriteOutcome.Saved;
    }

    private static int ToApiRating(double? rating)
    {
        return rating.HasValue ? (int)Math.Round(rating.Value, MidpointRounding.AwayFromZero) : 0;
    }

    private static string? CanonicalKey(SnapshotItem record)
    {
        return record.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(record.Ids)
            : ItemKeys.CanonicalEpisodeKey(record.Ids, record.Season, record.EpisodeNumber);
    }

    private static KnownSyncItem BuildKnownItem(SnapshotItem record, int rating)
    {
        return new KnownSyncItem
        {
            Type = record.Type,
            Ids = record.Ids,
            Season = record.Season,
            Episode = record.EpisodeNumber,
            Rating = rating,
        };
    }

    private static JsonNode? GetRatingValue(KnownSyncItem item)
    {
        return item.Rating.HasValue ? JsonValue.Create(item.Rating.Value) : null;
    }

    private static Dictionary<string, KnownSyncItem> CurrentRatedItems(LibrarySnapshot snapshot)
    {
        var items = new Dictionary<string, KnownSyncItem>(StringComparer.Ordinal);

        foreach (var movie in snapshot.Movies)
        {
            var rating = ToApiRating(movie.Rating);
            if (rating <= 0)
            {
                continue;
            }

            var key = ItemKeys.CanonicalMovieKey(movie.Ids);
            if (key is not null)
            {
                items[key] = BuildKnownItem(movie, rating);
            }
        }

        foreach (var episode in snapshot.Episodes)
        {
            var rating = ToApiRating(episode.Rating);
            if (rating <= 0)
            {
                continue;
            }

            var key = ItemKeys.CanonicalEpisodeKey(episode.Ids, episode.Season, episode.EpisodeNumber);
            if (key is not null)
            {
                items[key] = BuildKnownItem(episode, rating);
            }
        }

        return items;
    }

    private static string NowIso()
    {
        return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Known-items changes from one pull run: items it rated in Jellyfin
    /// (upserts) and unrated (removed).
    /// </summary>
    private sealed class PulledRatingChanges
    {
        public Dictionary<string, KnownSyncItem> Upserts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets each item's rating as this pull left it, for later entries in the
        /// same batch.
        /// </summary>
        public Dictionary<Guid, int> Current { get; } = new();

        /// <summary>
        /// Gets or sets a value indicating whether Jellyfin refused to save a
        /// rating, so the next run must pull in full to apply it again.
        /// </summary>
        public bool RetryInFullPull { get; set; }
    }
}
