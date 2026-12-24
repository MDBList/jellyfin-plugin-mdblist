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
            isPhantom: item => item.Type == "episode" && snapshot.IsImplausibleEpisode(item.Ids, item.Season, item.Episode),
            findInLibrary: snapshot.Find,
            keepDeleted: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Immediate push for one item, triggered by a live <c>UserDataSaved</c>
    /// notification.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="record">The single item's current state.</param>
    /// <param name="userCleared">
    /// Whether the user marked the item unrated just now, rather than it being
    /// saved for another reason (e.g. a play stopped partway).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What happened: not mappable, no-op, added, or removed.</returns>
    public async Task<PushOutcome> PushSingleAsync(Guid userId, string accessToken, SnapshotItem record, bool userCleared, CancellationToken cancellationToken)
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

        if (knownItem.MissingSince is not null && !userCleared)
        {
            // Deleted, and back as a new copy that starts unrated: not a
            // change to send (see SyncPayloadBuilder.SplitMissing)
            await _stateStore.MergeKnownItemsAsync(userId, Category, new Dictionary<string, KnownSyncItem>(), [key], cancellationToken).ConfigureAwait(false);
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

        // 1.0.0.22 asked for a full pull to retry a refused rating; the item is
        // retried alone now, and a full pull isn't needed for it
        if (await _stateStore.GetFullReconcilePendingAsync(userId, Category, cancellationToken).ConfigureAwait(false))
        {
            await _stateStore.SetFullReconcilePendingAsync(userId, Category, false, cancellationToken).ConfigureAwait(false);
        }

        var retried = 0;
        var retry = await _stateStore.GetRetryItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        if (retry.Count > 0)
        {
            retried = await PullRetryAsync(userId, accessToken, user, snapshot, retry, cancellationToken).ConfigureAwait(false);
        }

        PullResult result;
        var journal = await _apiClient.FetchJournalAsync(accessToken, since, JournalPageSize, cancellationToken).ConfigureAwait(false);
        if (journal.RequiresFullSync)
        {
            _logger.LogDebug(
                "MDBList Sync: ratings pull cursor {Since} for user {UserName} is outside journal retention - running full pull",
                since,
                user.Username);
            result = await PullFullAsync(userId, accessToken, user, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _logger.LogDebug(
                "MDBList Sync: ratings pull cursor {Since} for user {UserName} - running incremental pull ({Count} journal entries)",
                since,
                user.Username,
                journal.Entries.Count);
            result = await PullIncrementalAsync(userId, user, journal.Entries, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
        }

        result.PulledApplied += retried;
        return result;
    }

    /// <summary>
    /// What a retry of <paramref name="retry"/> applies: for each stored item
    /// whose Jellyfin rating is still the one it had when the save was refused,
    /// MDBList's rating for it now (0 if the list no longer has it). Anything
    /// else is a change made in Jellyfin since, which the push sends. No other
    /// item is in it.
    /// </summary>
    /// <param name="snapshot">The library snapshot.</param>
    /// <param name="data">MDBList's ratings list.</param>
    /// <param name="retry">The stored retry items, keyed by canonical id.</param>
    /// <returns>Each item to apply and the rating to write.</returns>
    internal static List<(SnapshotItem Record, int Rating)> PlanRetry(LibrarySnapshot snapshot, SyncItemsResult data, IReadOnlyDictionary<string, RetryItem> retry)
    {
        var remote = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in data.Movies)
        {
            var ids = entry.Movie?.Ids;
            var match = ids is null || ids.IsEmpty ? null : snapshot.FindMovie(ids);
            var key = match is null ? null : CanonicalKey(match);
            if (key is not null)
            {
                remote[key] = entry.Rating ?? 0;
            }
        }

        foreach (var entry in data.Episodes)
        {
            var showIds = entry.Episode?.Show?.Ids;
            var match = showIds is null || showIds.IsEmpty
                ? null
                : snapshot.FindEpisode(showIds, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids);
            var key = match is null ? null : CanonicalKey(match);
            if (key is not null)
            {
                remote[key] = entry.Rating ?? 0;
            }
        }

        var plan = new List<(SnapshotItem Record, int Rating)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in snapshot.Movies.Concat(snapshot.Episodes))
        {
            var key = CanonicalKey(record);
            if (key is not null && retry.TryGetValue(key, out var item) && seen.Add(key)
                && ToApiRating(record.Rating) == (item.LocalRating ?? 0))
            {
                plan.Add((record, remote.GetValueOrDefault(key)));
            }
        }

        return plan;
    }

    /// <summary>
    /// Whether an item's Jellyfin rating differs from the one last synced -- a
    /// change not sent yet, which a pull mustn't overwrite: the next push
    /// sends it. The activity-triggered pull runs without a push first.
    /// </summary>
    /// <param name="localRating">The item's rating in Jellyfin (1-10, 0 for none).</param>
    /// <param name="syncedRating">The rating last synced for it, or null if none was.</param>
    /// <returns>True if Jellyfin has a change not sent yet.</returns>
    internal static bool IsUnsentLocalChange(int localRating, int? syncedRating)
    {
        return localRating != (syncedRating ?? 0);
    }

    /// <summary>
    /// Retries the ratings Jellyfin refused in an earlier pull, and only them (see
    /// <see cref="PlanRetry"/>). A second refusal isn't kept: one rating that
    /// is always refused would otherwise be fetched for on every pull.
    /// </summary>
    private async Task<int> PullRetryAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, Dictionary<string, RetryItem> retry, CancellationToken cancellationToken)
    {
        var data = await _apiClient.FetchSyncItemsAsync(accessToken, Endpoint, mediatype: null, since: null, extended: null, JournalPageSize, cancellationToken)
            .ConfigureAwait(false);

        var known = await _stateStore.GetKnownItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        var changes = new PulledRatingChanges(known);
        var applied = 0;
        try
        {
            foreach (var (record, rating) in PlanRetry(snapshot, data, retry))
            {
                if (ApplyRating(user, record, rating, changes))
                {
                    applied++;
                }
            }
        }
        finally
        {
            await PersistPulledStateAsync(userId, changes, CancellationToken.None).ConfigureAwait(false);
        }

        await _stateStore.RemoveRetryItemsAsync(userId, Category, retry.Keys.ToList(), cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("MDBList Sync: ratings pull for user {UserName} retried {Count} items, applied {Applied}", user.Username, retry.Count, applied);
        return applied;
    }

    private async Task<PullResult> PullFullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, CancellationToken cancellationToken)
    {
        var changes = new PulledRatingChanges(await _stateStore.GetKnownItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false));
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
        // Stored before the cursor moves, so an interrupted run can't move it
        // without them
        await _stateStore.AddRetryItemsAsync(userId, Category, changes.Retry, cancellationToken).ConfigureAwait(false);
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
        var changes = new PulledRatingChanges(await _stateStore.GetKnownItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false));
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
        // The cursor moves past a rating Jellyfin refused to save: the next pull
        // retries that item alone. Stored first, so an interrupted run can't
        // move the cursor without it.
        await _stateStore.AddRetryItemsAsync(userId, Category, changes.Retry, cancellationToken).ConfigureAwait(false);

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
        var key = CanonicalKey(match);
        if (!alreadyMatches)
        {
            // Rated in Jellyfin and not sent yet: local wins, the push sends it
            var synced = key is null
                ? null
                : changes.Upserts.TryGetValue(key, out var upserted) ? upserted.Rating
                : changes.Removed.Contains(key) ? 0
                : changes.Known.TryGetValue(key, out var known) ? known.Rating : null;
            if (IsUnsentLocalChange(localRating, synced))
            {
                _logger.LogDebug("MDBList Sync: ratings pull skipped {Type} '{Title}' - rated in Jellyfin since the last sync, sent on the next one", match.Type, match.Title);
                return false;
            }

            // A save Jellyfin refused (logged), or an item gone since the
            // snapshot: not recorded as synced, so nothing is pushed back. A
            // refused save is retried alone by the next pull (an incremental
            // one has moved past it).
            var outcome = SetRating(user, match.ItemId, rating, expected: localRating);
            if (outcome != WriteOutcome.Saved)
            {
                if (outcome == WriteOutcome.Failed && key is not null)
                {
                    changes.Retry[key] = new RetryItem { LocalRating = localRating };
                }

                return false;
            }

            changes.Current[match.ItemId] = rating;
        }

        // Record what this change makes MDBList and Jellyfin agree on, for the
        // known-items state: without it the next push diffs a pulled rating as
        // a new local one and pushes it back -- undoing a later remote change.
        // Also when it already matched (e.g. applied by an earlier, interrupted
        // pull), so a retry heals the record.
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

    /// <summary>
    /// Whether an item's rating in Jellyfin differs from the one a pull
    /// decided on -- rated in Jellyfin after the snapshot, during the sync.
    /// </summary>
    /// <param name="expected">The rating the decision was based on (1-10, 0 for none).</param>
    /// <param name="current">The item's rating in Jellyfin now.</param>
    /// <returns>True if it changed since.</returns>
    internal static bool RatingChangedSince(int expected, double? current)
    {
        return ToApiRating(current) != expected;
    }

    /// <summary>
    /// Writes a pulled rating to the item, read fresh from the library.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="rating">The rating to write (1-10, 0 for none).</param>
    /// <param name="expected">The rating the decision to write was based on: written only if Jellyfin still has it. Null to write regardless.</param>
    /// <returns>What happened.</returns>
    internal WriteOutcome SetRating(User user, Guid itemId, int rating, int? expected = null)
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

        // Rated in Jellyfin after the snapshot, during this sync: newer, so
        // it wins, and the next push sends it. Narrows the window to this
        // read and the save below; doesn't close it.
        if (expected.HasValue && RatingChangedSince(expected.Value, userData.Rating))
        {
            _logger.LogDebug("MDBList Sync: ratings pull skipped item {ItemId} - rated in Jellyfin during this sync, sent on the next one", itemId);
            return WriteOutcome.ChangedLocally;
        }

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

            // Sent as the nested episode's "ids", so MDBList rates the episode
            // with that id even where the library numbers it differently from TMDb
            EpisodeIds = record.EpisodeIds,
            Season = record.Season,
            Episode = record.EpisodeNumber,
            Rating = rating,
        };
    }

    private static JsonNode? GetRatingValue(KnownSyncItem item)
    {
        return item.Rating.HasValue ? JsonValue.Create(item.Rating.Value) : null;
    }

    internal static Dictionary<string, KnownSyncItem> CurrentRatedItems(LibrarySnapshot snapshot)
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
    private sealed class PulledRatingChanges(Dictionary<string, KnownSyncItem> known)
    {
        /// <summary>
        /// Gets the known items as the run started, to tell a rating changed
        /// in Jellyfin and not sent yet (see <see cref="IsUnsentLocalChange"/>).
        /// </summary>
        public Dictionary<string, KnownSyncItem> Known { get; } = known;

        public Dictionary<string, KnownSyncItem> Upserts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets each item's rating as this pull left it, for later entries in the
        /// same batch.
        /// </summary>
        public Dictionary<Guid, int> Current { get; } = new();

        /// <summary>
        /// Gets the ratings Jellyfin refused to save, for the next pull to retry alone.
        /// </summary>
        public Dictionary<string, RetryItem> Retry { get; } = new(StringComparer.Ordinal);
    }
}
