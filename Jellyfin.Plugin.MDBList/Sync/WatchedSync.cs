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
/// Watched-status two-way sync -- port of watched_sync.py.
///
/// Push: membership diff, plus a value-changed check on WatchedAt so a
/// rewatch that only updates LastPlayedDate (Played unchanged) is still
/// re-pushed by the full diff, not just by the live single-item push from
/// <see cref="PushSingleAsync"/>.
///
/// Pull: real last-write-wins conflict resolution using UTC timestamps on
/// both sides (Jellyfin's LastPlayedDate is already Kind=Utc -- confirmed
/// in Phase 3 -- so unlike the Kodi addon, no naive-local-time conversion is
/// needed here). Remote wins an exact tie in both directions.
/// </summary>
public class WatchedSync
{
    private const SyncCategory Category = SyncCategory.Watched;
    private const string Endpoint = "/sync/watched";
    private const string RemoveEndpoint = "/sync/watched/remove";
    private const string FieldName = "watched_at";
    private const string JournalCategory = "watched";
    private const int JournalPageSize = 1000;

    private readonly SyncPayloadBuilder _payloadBuilder;
    private readonly SyncStateStore _stateStore;
    private readonly MDBListApiClient _apiClient;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<WatchedSync> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WatchedSync"/> class.
    /// </summary>
    /// <param name="payloadBuilder">Instance of the <see cref="SyncPayloadBuilder"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{WatchedSync}"/> interface.</param>
    public WatchedSync(
        SyncPayloadBuilder payloadBuilder,
        SyncStateStore stateStore,
        MDBListApiClient apiClient,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ILogger<WatchedSync> logger)
    {
        _payloadBuilder = payloadBuilder;
        _stateStore = stateStore;
        _apiClient = apiClient;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// Full membership diff against the whole snapshot.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="snapshot">The current library snapshot.</param>
    /// <param name="allowRemovals">See <see cref="SyncPayloadBuilder.DiffAndReconcileAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were pushed as added/removed/skipped.</returns>
    public async Task<PushResult> PushAsync(Guid userId, string accessToken, LibrarySnapshot snapshot, bool allowRemovals, CancellationToken cancellationToken)
    {
        var known = await _stateStore.GetKnownItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        var current = CurrentWatchedItems(snapshot, known);

        return await _payloadBuilder.DiffAndReconcileAsync(
            userId,
            Category,
            current,
            items => _payloadBuilder.PushItemsAsync(userId, Category, accessToken, Endpoint, FieldName, items, GetWatchedAtValue, cancellationToken, trackUnmatched: true),
            items => _payloadBuilder.PushItemsRemoveAsync(userId, Category, accessToken, RemoveEndpoint, items, cancellationToken),
            valueChanged: (known, item) => known.WatchedAt != item.WatchedAt,
            cancellationToken,
            allowRemovals,
            isPhantom: item => item.Type == "episode" && snapshot.IsImplausibleEpisode(item.Ids, item.Season, item.Episode),
            findInLibrary: snapshot.Find,
            keepDeleted: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Immediate push for one item, triggered by a live <c>UserDataSaved</c>
    /// notification (Jellyfin's native watched toggle, not just our own
    /// pull-applied writes -- those are filtered out by the caller before
    /// this is reached).
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="record">The single item's current state.</param>
    /// <param name="userCleared">
    /// Whether the user marked the item unwatched just now, rather than it being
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

        // Started again and not finished: still the watch MDBList has
        if (IsRewatchInProgress(record, knownItem))
        {
            return PushOutcome.NoOp;
        }

        if (record.Played)
        {
            var item = BuildKnownItem(record);
            if (knownItem is not null && knownItem.WatchedAt == item.WatchedAt)
            {
                return PushOutcome.NoOp;
            }

            await _payloadBuilder.PushItemsAsync(userId, Category, accessToken, Endpoint, FieldName, [item], GetWatchedAtValue, cancellationToken, trackUnmatched: true).ConfigureAwait(false);
            _logger.LogDebug("MDBList Sync: live push marked {Item} watched", Describe(record));
            return PushOutcome.Added;
        }

        if (knownItem is null)
        {
            return PushOutcome.NoOp;
        }

        if (knownItem.MissingSince is not null && !userCleared)
        {
            // Deleted, and back as a new copy that starts unwatched: not a
            // change to send (see SyncPayloadBuilder.SplitMissing)
            await _stateStore.MergeKnownItemsAsync(userId, Category, new Dictionary<string, KnownSyncItem>(), [key], cancellationToken).ConfigureAwait(false);
            return PushOutcome.NoOp;
        }

        await _payloadBuilder.PushItemsRemoveAsync(userId, Category, accessToken, RemoveEndpoint, [knownItem], cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("MDBList Sync: live push marked {Item} unwatched", Describe(record));
        return PushOutcome.Removed;
    }

    /// <summary>
    /// First sync for this user (no known items yet): a full pull with no
    /// removal reconcile, run BEFORE the first push so it records what MDBList
    /// already has. Without it the first push re-sends the whole local
    /// history, and every LastPlayedDate that differs from MDBList's stored
    /// timestamp is written as a fresh watch (which e.g. un-drops shows).
    /// Anything watched only locally just hasn't been pushed yet -- not
    /// unwatched remotely -- hence no removal reconcile.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="user">The resolved Jellyfin user, for writing user data.</param>
    /// <param name="snapshot">The current library snapshot, to match remote entries against.</param>
    /// <param name="serverTime">See <see cref="PullAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were actually changed.</returns>
    public async Task<PullResult> SeedPullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, CancellationToken cancellationToken)
    {
        _logger.LogDebug("MDBList Sync: watched pull for user {UserName} seeding first sync - running full pull", user.Username);
        return await PullFullAsync(userId, accessToken, user, snapshot, serverTime, trusted: false, cancellationToken, seed: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Pulls remote watched-status changes into Jellyfin -- an incremental
    /// journal read if a cursor exists, otherwise (or if the cursor is
    /// outside the 30-day journal retention window) a full reconciliation.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="user">The resolved Jellyfin user, for writing user data.</param>
    /// <param name="snapshot">The current library snapshot, to match remote entries against.</param>
    /// <param name="serverTime">
    /// /sync/last_activities' own server_time -- a safety-margined
    /// timestamp meant to be persisted as the next watermark, rather than
    /// the device's own clock, which can drift and under-cover the next
    /// incremental window.
    /// </param>
    /// <param name="trusted">
    /// Forwarded to the full-reconcile removal guard -- see
    /// <see cref="ShouldHoldPullRemovals"/> and removal_safety_pattern.md's
    /// Trusted Runs section. Defaults to false so a call site that forgets
    /// to think about it stays safe; only the caller's own trusted-removal
    /// signal (the same one gating push) should pass true.
    /// <see cref="PullIncrementalAsync"/> doesn't need this: it applies
    /// explicit per-item journal events, not a "known minus current-read"
    /// diff, so it isn't the failure mode this pattern guards against.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were actually changed, and which mode ran.</returns>
    public async Task<PullResult> PullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, bool trusted, CancellationToken cancellationToken)
    {
        var since = await _stateStore.GetSyncedAtAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(since))
        {
            _logger.LogDebug("MDBList Sync: watched pull for user {UserName} has no cursor - running full pull", user.Username);
            // Never synced: anything watched only locally just hasn't been
            // pushed yet, so this is a seed pull too -- no removal reconcile.
            return await PullFullAsync(userId, accessToken, user, snapshot, serverTime, trusted: false, cancellationToken, seed: true).ConfigureAwait(false);
        }

        // Items an earlier pull couldn't apply are retried alone, on a
        // trusted run: an unwatch retry reads "not on MDBList's list", the
        // same shape as a full pull's removals
        var retried = 0;
        if (trusted)
        {
            var retry = await _stateStore.GetRetryItemsAsync(userId, Category, cancellationToken).ConfigureAwait(false);
            if (retry.Count > 0)
            {
                retried = await PullRetryAsync(userId, accessToken, user, snapshot, serverTime, retry, cancellationToken).ConfigureAwait(false);
            }
        }

        PullResult result;
        if (trusted && await _stateStore.GetFullReconcilePendingAsync(userId, Category, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("MDBList Sync: watched pull for user {UserName} has held removals from an earlier run - running full pull", user.Username);
            result = await PullFullAsync(userId, accessToken, user, snapshot, serverTime, trusted, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var journal = await _apiClient.FetchJournalAsync(accessToken, since, JournalPageSize, cancellationToken).ConfigureAwait(false);
            if (journal.RequiresFullSync)
            {
                _logger.LogDebug(
                    "MDBList Sync: watched pull cursor {Since} for user {UserName} is outside journal retention - running full pull",
                    since,
                    user.Username);
                result = await PullFullAsync(userId, accessToken, user, snapshot, serverTime, trusted, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _logger.LogDebug(
                    "MDBList Sync: watched pull cursor {Since} for user {UserName} - running incremental pull ({Count} journal entries)",
                    since,
                    user.Username,
                    journal.Entries.Count);
                result = await PullIncrementalAsync(userId, user, journal.Entries, snapshot, serverTime, cancellationToken).ConfigureAwait(false);
            }
        }

        result.PulledApplied += retried;
        return result;
    }

    /// <summary>
    /// Every id key MDBList's list names: each entry under all of its ids, as
    /// the library snapshot indexes them.
    /// </summary>
    /// <param name="data">MDBList's watched list.</param>
    /// <returns>The index keys.</returns>
    internal static HashSet<string> RemoteIndexKeys(SyncItemsResult data)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.Movies)
        {
            if (entry.Movie?.Ids is { } ids)
            {
                keys.UnionWith(ItemKeys.AllMovieIndexKeys(ids));
            }
        }

        foreach (var entry in data.Episodes)
        {
            if (entry.Episode?.Show?.Ids is { } showIds)
            {
                keys.UnionWith(ItemKeys.AllEpisodeIndexKeys(showIds, entry.Episode.Season, entry.Episode.Number));
            }

            if (entry.Episode?.Ids is { } episodeIds)
            {
                keys.UnionWith(ItemKeys.AllEpisodeIdIndexKeys(episodeIds));
            }
        }

        return keys;
    }

    /// <summary>
    /// Whether any of the item's ids is on MDBList's list -- not just the one
    /// the list was matched to the library by.
    /// </summary>
    /// <param name="record">The library item.</param>
    /// <param name="remoteKeys">See <see cref="RemoteIndexKeys"/>.</param>
    /// <returns>True if the list has the item.</returns>
    internal static bool IsListedRemotely(SnapshotItem record, HashSet<string> remoteKeys)
    {
        if (record.Type == "movie")
        {
            return ItemKeys.AllMovieIndexKeys(record.Ids).Any(remoteKeys.Contains);
        }

        return ItemKeys.AllEpisodeIndexKeys(record.Ids, record.Season, record.EpisodeNumber).Any(remoteKeys.Contains)
            || (record.EpisodeIds is not null && ItemKeys.AllEpisodeIdIndexKeys(record.EpisodeIds).Any(remoteKeys.Contains));
    }

    /// <summary>
    /// What a retry of <paramref name="retry"/> applies: a watch for each
    /// stored item on MDBList's list, and an unwatch for each stored refused
    /// unwatch the list no longer has. No other item is in it, and no item
    /// whose watched state changed in Jellyfin since it was stored (see
    /// <see cref="RetryStillApplies"/>).
    /// </summary>
    /// <param name="snapshot">The library snapshot.</param>
    /// <param name="data">MDBList's watched list.</param>
    /// <param name="retry">The stored retry items, keyed by canonical id.</param>
    /// <returns>Each item to apply, whether it's a watch, and the remote watch date.</returns>
    internal static List<(SnapshotItem Record, bool Watch, string? WatchedAt)> PlanRetry(LibrarySnapshot snapshot, SyncItemsResult data, IReadOnlyDictionary<string, RetryItem> retry)
    {
        var plan = new List<(SnapshotItem Record, bool Watch, string? WatchedAt)>();
        var listed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in data.Movies)
        {
            var ids = entry.Movie?.Ids;
            var match = ids is null || ids.IsEmpty ? null : snapshot.FindMovie(ids);
            var key = match is null ? null : CanonicalKey(match);
            if (key is not null && retry.TryGetValue(key, out var item) && listed.Add(key) && RetryStillApplies(match!, item))
            {
                plan.Add((match!, true, entry.LastWatchedAt));
            }
        }

        foreach (var entry in data.Episodes)
        {
            var showIds = entry.Episode?.Show?.Ids;
            var match = showIds is null || showIds.IsEmpty
                ? null
                : snapshot.FindEpisode(showIds, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids);
            var key = match is null ? null : CanonicalKey(match);
            if (key is not null && retry.TryGetValue(key, out var item) && listed.Add(key) && RetryStillApplies(match!, item))
            {
                plan.Add((match!, true, entry.LastWatchedAt));
            }
        }

        foreach (var record in snapshot.Movies.Concat(snapshot.Episodes))
        {
            var key = CanonicalKey(record);
            if (key is not null && retry.TryGetValue(key, out var item) && item.Unwatch && listed.Add(key) && RetryStillApplies(record, item))
            {
                plan.Add((record, false, null));
            }
        }

        return plan;
    }

    /// <summary>
    /// Whether Jellyfin still has the item as it was when the pulled change
    /// was stored for a retry. A change since -- a rewatch, an unwatch -- is
    /// newer than the stored one, and the push sends it. Without this check,
    /// a retried unwatch, dated by the server at the retry, would clear a
    /// rewatch MDBList's list doesn't show (not sent, or listed under ids the
    /// library doesn't match). An entry stored before the state was recorded
    /// can't be checked: its watch is retried as before (the remote date
    /// still loses to a newer local play), its unwatch is dropped.
    /// </summary>
    /// <param name="record">The library item, as this run's snapshot has it.</param>
    /// <param name="item">The stored retry item.</param>
    /// <returns>True if the retry may apply.</returns>
    internal static bool RetryStillApplies(SnapshotItem record, RetryItem item)
    {
        if (item.LocalPlayCount is not { } playCount)
        {
            return !item.Unwatch;
        }

        var stored = new LocalWatchState(item.LocalPlayed ?? playCount > 0, playCount, item.LocalLastPlayed);
        return !HasChangedSince(stored, new LocalWatchState(record.Played, record.PlayCount, record.LastPlayedDate));
    }

    /// <summary>
    /// A retry item for a pulled watched change that couldn't be applied,
    /// carrying the state Jellyfin had then.
    /// </summary>
    /// <param name="unwatch">Whether the change was an unwatch.</param>
    /// <param name="state">Jellyfin's state when the change couldn't be applied.</param>
    /// <returns>The retry item.</returns>
    private static RetryItem WatchedRetry(bool unwatch, LocalWatchState state)
    {
        return new RetryItem { Unwatch = unwatch, LocalPlayed = state.Played, LocalPlayCount = state.PlayCount, LocalLastPlayed = state.LastPlayed };
    }

    /// <summary>
    /// Retries the items an earlier pull couldn't apply, and only them (see
    /// <see cref="PlanRetry"/>). A second refusal isn't kept: one item that
    /// is always refused would otherwise be fetched for on every trusted run.
    /// </summary>
    private async Task<int> PullRetryAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, Dictionary<string, RetryItem> retry, CancellationToken cancellationToken)
    {
        var data = await _apiClient.FetchSyncItemsAsync(accessToken, Endpoint, mediatype: null, since: null, extended: null, JournalPageSize, cancellationToken)
            .ConfigureAwait(false);

        var changes = new PulledStateChanges();
        var applied = 0;
        try
        {
            foreach (var (record, watch, watchedAt) in PlanRetry(snapshot, data, retry))
            {
                if (ApplyWatched(user, record, watch ? "active" : "removed", watch ? watchedAt : serverTime ?? NowIso(), changes))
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
        _logger.LogDebug("MDBList Sync: watched pull for user {UserName} retried {Count} items, applied {Applied}", user.Username, retry.Count, applied);
        return applied;
    }

    private async Task<PullResult> PullFullAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, bool trusted, CancellationToken cancellationToken, bool seed = false)
    {
        var changes = new PulledStateChanges();
        try
        {
            return await PullFullCoreAsync(userId, accessToken, user, snapshot, serverTime, trusted, seed, changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also on a later item's failure: what earlier items already
            // changed in Jellyfin must still be recorded (see ApplyWatched).
            await PersistPulledStateAsync(userId, changes, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<PullResult> PullFullCoreAsync(Guid userId, string accessToken, User user, LibrarySnapshot snapshot, string? serverTime, bool trusted, bool seed, PulledStateChanges changes, CancellationToken cancellationToken)
    {
        // extended=null (full, not ids_only): ids_only only exposes a
        // movie's tmdb id (and an episode's parent show's tmdb id). A local
        // item identified only by imdb/tvdb carries no tmdb id at all, so it
        // could never be matched below with that alone -- full mode gives
        // every provider id.
        var data = await _apiClient.FetchSyncItemsAsync(accessToken, Endpoint, mediatype: null, since: null, extended: null, JournalPageSize, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogDebug(
            "MDBList Sync: watched full pull for user {UserName} fetched {MovieCount} movies, {EpisodeCount} episodes from MDBList",
            user.Username,
            data.Movies.Count,
            data.Episodes.Count);

        var applied = 0;
        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in data.Movies)
        {
            var ids = entry.Movie?.Ids;
            if (ids is null || ids.IsEmpty)
            {
                continue;
            }

            var (appliedOk, key) = ApplyMovieEntry(user, snapshot, ids, "active", entry.LastWatchedAt, changes);
            if (key is not null)
            {
                matchedKeys.Add(key);
            }

            if (appliedOk)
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

            var (appliedOk, key) = ApplyEpisodeEntry(user, snapshot, showIds, entry.Episode?.Season, entry.Episode?.Number, entry.Episode?.Ids, "active", entry.LastWatchedAt, changes);
            if (key is not null)
            {
                matchedKeys.Add(key);
            }

            if (appliedOk)
            {
                applied++;
            }
        }

        // The full list above is authoritative: anything locally watched but
        // not in it was unwatched remotely -- the fallback for when the
        // journal's 30-day retention window has lapsed, so there's no
        // incremental removal feed to rely on instead.
        //
        // This is the same "known minus current-read = remove" shape
        // DiffAndReconcileAsync guards against on push, just mirrored to the
        // opposite direction: a successful-but-degraded /sync/watched
        // response would otherwise read as "everything was unwatched
        // remotely" and wipe local state. Same three guards (trust,
        // empty-vs-threshold, magnitude), same constants -- see
        // removal_safety_pattern.md.
        var locallyWatched = new List<(SnapshotItem Record, string Key)>();
        foreach (var movie in snapshot.Movies)
        {
            var key = movie.Played ? ItemKeys.CanonicalMovieKey(movie.Ids) : null;
            if (key is not null)
            {
                locallyWatched.Add((movie, key));
            }
        }

        foreach (var episode in snapshot.Episodes)
        {
            var key = episode.Played ? ItemKeys.CanonicalEpisodeKey(episode.Ids, episode.Season, episode.EpisodeNumber) : null;
            if (key is not null)
            {
                locallyWatched.Add((episode, key));
            }
        }

        // A seed pull (see SeedPullAsync) never unwatches: anything watched
        // only locally hasn't been pushed yet.
        if (seed)
        {
            locallyWatched.Clear();
        }

        // A title in the library twice (e.g. one entry with only a TMDb id,
        // one with only an IMDb id) is matched to just one of them above:
        // any of its ids on the list counts it as listed, so the other isn't
        // unwatched.
        // A title MDBList answered not_found for when it was pushed isn't on
        // the list because MDBList can't list it, not because it was unwatched.
        var remoteKeys = RemoteIndexKeys(data);
        var unmatched = await _stateStore.GetUnmatchedAsync(userId, Category, cancellationToken).ConfigureAwait(false);
        var candidateRemovals = locallyWatched
            .Where(w => !matchedKeys.Contains(w.Key) && !IsListedRemotely(w.Record, remoteKeys) && !unmatched.Contains(w.Key))
            .ToList();
        var holdRemovals = candidateRemovals.Count > 0
            && ShouldHoldPullRemovals(data.Movies.Count + data.Episodes.Count, candidateRemovals.Count, locallyWatched.Count, trusted);

        if (holdRemovals)
        {
            foreach (var (record, _) in candidateRemovals)
            {
                _logger.LogDebug("MDBList Sync: watched pull held removal of {Item} - watched in Jellyfin, not on MDBList", Describe(record));
            }
        }

        if (candidateRemovals.Count > 0 && !holdRemovals)
        {
            // The removal timestamp is the server-provided watermark, not
            // "now": if the item was genuinely rewatched between when the
            // server generated this snapshot and now, its local timestamp
            // needs to be newer than server_time (not a later client-side
            // "now") to correctly win the conflict-resolution check in
            // ApplyWatched.
            var removalAt = serverTime ?? NowIso();
            foreach (var (record, _) in candidateRemovals)
            {
                if (ApplyWatched(user, record, "removed", removalAt, changes))
                {
                    applied++;
                }
            }
        }

        await PersistPulledStateAsync(userId, changes, cancellationToken).ConfigureAwait(false);

        // The watermark advances even when removals are held: the adds above
        // are applied, and later untrusted runs can follow the journal
        // incrementally. Leaving it unset made every activity-gated pull
        // re-run this full pull (and hold again) until a trusted run came
        // along. The held removals aren't dropped -- the pending flag makes
        // the next trusted run (see PullAsync) redo this full reconcile.
        //
        // Set before the cursor moves, so an interrupted run can't leave the
        // cursor past what still needs deciding. Only held removals need
        // another full pull; an item this pull couldn't apply is retried alone.
        await _stateStore.AddRetryItemsAsync(userId, Category, changes.Retry, cancellationToken).ConfigureAwait(false);
        await _stateStore.SetFullReconcilePendingAsync(userId, Category, holdRemovals, cancellationToken).ConfigureAwait(false);
        await _stateStore.SetSyncedAtAsync(userId, Category, serverTime ?? NowIso(), cancellationToken).ConfigureAwait(false);

        return holdRemovals
            ? new PullResult { PulledApplied = applied, Mode = "full", SkippedRemove = candidateRemovals.Count }
            : new PullResult { PulledApplied = applied, Mode = "full" };
    }

    /// <summary>
    /// Same shape as <see cref="SyncPayloadBuilder.DiffAndReconcileAsync"/>'s
    /// removal guard, applied to the pull-direction full reconcile: held
    /// when the trigger isn't trusted for removals, when a totally-empty
    /// remote read sits next to a known-watched baseline bigger than the
    /// threshold, or when the removal batch itself is larger than
    /// max(<see cref="SyncPayloadBuilder.RemovalMinBatch"/>, knownCount *
    /// <see cref="SyncPayloadBuilder.RemovalMaxFraction"/>). The empty-read
    /// check is tied to the threshold rather than an absolute veto, same
    /// reasoning as DiffAndReconcileAsync -- a user whose whole watched
    /// library is smaller than the threshold must still be able to clear it
    /// completely on a trusted run.
    /// </summary>
    private bool ShouldHoldPullRemovals(int remoteCount, int candidateCount, int knownCount, bool trusted)
    {
        var threshold = Math.Max(SyncPayloadBuilder.RemovalMinBatch, (int)(knownCount * SyncPayloadBuilder.RemovalMaxFraction));

        if (!trusted)
        {
            _logger.LogDebug(
                "MDBList Sync: watched pull removal held ({Count} items) - this trigger doesn't allow removals",
                candidateCount);
            return true;
        }

        if (remoteCount == 0 && knownCount > threshold)
        {
            _logger.LogWarning(
                "MDBList Sync: watched pull removal held - remote full list came back empty while {KnownCount} items are locally "
                    + "watched (threshold {Threshold}); treating as an unreliable read rather than a real removal",
                knownCount,
                threshold);
            return true;
        }

        if (candidateCount > threshold)
        {
            _logger.LogWarning(
                "MDBList Sync: watched pull removal held - {Count} of {KnownCount} locally watched items would be unwatched "
                    + "(threshold {Threshold}); remote read may be incomplete",
                candidateCount,
                knownCount,
                threshold);
            return true;
        }

        return false;
    }

    private async Task<PullResult> PullIncrementalAsync(
        Guid userId,
        User user,
        IReadOnlyCollection<JournalEntry> entries,
        LibrarySnapshot snapshot,
        string? serverTime,
        CancellationToken cancellationToken)
    {
        var changes = new PulledStateChanges();
        try
        {
            return await PullIncrementalCoreAsync(userId, user, entries, snapshot, serverTime, changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also on a later item's failure: what earlier items already
            // changed in Jellyfin must still be recorded (see ApplyWatched).
            await PersistPulledStateAsync(userId, changes, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<PullResult> PullIncrementalCoreAsync(
        Guid userId,
        User user,
        IReadOnlyCollection<JournalEntry> entries,
        LibrarySnapshot snapshot,
        string? serverTime,
        PulledStateChanges changes,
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

            // value_at is the actual watched timestamp and is what
            // conflict resolution must compare against -- but it's only
            // ever set on add/active rows; a removal row has no "value" to
            // speak of and only carries action_at (confirmed against
            // api.mdblist's _remove_movies/_remove_shows/etc., which write
            // the journal row with action_at but no value_at at all).
            // Falling back to action_at there keeps last-write-wins working
            // for removals instead of silently skipping the conflict check.
            var remoteAt = entry.ValueAt ?? entry.ActionAt;

            if (entry.ItemType == "movie")
            {
                var (appliedOk, _) = ApplyMovieEntry(user, snapshot, entry.Ids, entry.Status, remoteAt, changes);
                if (appliedOk)
                {
                    applied++;
                }
            }
            else if (entry.ItemType == "episode")
            {
                var (appliedOk, _) = ApplyEpisodeEntry(user, snapshot, entry.Ids, entry.Season, entry.Episode, entry.EpisodeIds, entry.Status, remoteAt, changes);
                if (appliedOk)
                {
                    applied++;
                }
            }
            else
            {
                // show/season-level rows have no directly writable Jellyfin field; skipped
                skippedType++;
            }
        }

        if (skippedType > 0)
        {
            _logger.LogDebug(
                "MDBList Sync: watched incremental pull for user {UserName} skipped {Count} journal entries with unhandled item type",
                user.Username,
                skippedType);
        }

        await PersistPulledStateAsync(userId, changes, cancellationToken).ConfigureAwait(false);
        // The cursor moves past entries left unapplied (a refused save, or a
        // remote watch no push makes up for): the next trusted run retries
        // just those items. Stored first, so an interrupted run can't move
        // the cursor without them.
        await _stateStore.AddRetryItemsAsync(userId, Category, changes.Retry, cancellationToken).ConfigureAwait(false);

        await _stateStore.SetSyncedAtAsync(userId, Category, serverTime ?? NowIso(), cancellationToken).ConfigureAwait(false);

        return new PullResult { PulledApplied = applied, Mode = "incremental" };
    }

    private (bool Applied, string? Key) ApplyMovieEntry(User user, LibrarySnapshot snapshot, MediaIds ids, string? status, string? remoteAt, PulledStateChanges changes)
    {
        var match = snapshot.FindMovie(ids);
        if (match is null)
        {
            return (false, null);
        }

        return (ApplyWatched(user, match, status, remoteAt, changes), ItemKeys.CanonicalMovieKey(match.Ids));
    }

    private (bool Applied, string? Key) ApplyEpisodeEntry(User user, LibrarySnapshot snapshot, MediaIds showIds, int? season, int? episode, MediaIds? episodeIds, string? status, string? remoteAt, PulledStateChanges changes)
    {
        var match = snapshot.FindEpisode(showIds, season, episode, episodeIds);
        if (match is null)
        {
            _logger.LogDebug(
                "MDBList Sync: watched pull found no local match for show tmdb={Tmdb} imdb={Imdb} tvdb={Tvdb} S{Season}E{Episode} episodeTmdb={EpisodeTmdb} episodeTvdb={EpisodeTvdb}",
                showIds.Tmdb,
                showIds.Imdb,
                showIds.Tvdb,
                season,
                episode,
                episodeIds?.Tmdb,
                episodeIds?.Tvdb);
            return (false, null);
        }

        var key = ItemKeys.CanonicalEpisodeKey(match.Ids, match.Season, match.EpisodeNumber);
        return (ApplyWatched(user, match, status, remoteAt, changes), key);
    }

    /// <summary>
    /// Last-write-wins using Jellyfin's LastPlayedDate vs the remote
    /// timestamp -- the one sync category where Jellyfin tracks a
    /// comparable local timestamp, so real conflict resolution (not just
    /// remote-wins) applies. An exact tie resolves the same way in both
    /// branches below -- remote wins -- one consistent rule rather than
    /// local winning on removal but losing on activation.
    /// </summary>
    private bool ApplyWatched(User user, SnapshotItem record, string? status, string? remoteAt, PulledStateChanges changes)
    {
        // This pull may already have changed the item (watched, then unwatched,
        // in one batch): compare against that, not the pre-pull snapshot.
        var local = changes.Current.TryGetValue(record.ItemId, out var current)
            ? current
            : new LocalWatchState(record.Played, record.PlayCount, record.LastPlayedDate);
        // Watched is the played flag, not the play count: Jellyfin counts a
        // play when it starts, so a play stopped partway leaves a count on an
        // item that isn't watched -- and its date mustn't outweigh a watch
        // MDBList has from somewhere else.
        var (localWatched, localPlayCount, localTs) = (local.Played, local.PlayCount, local.LastPlayed);
        var remoteTs = ParseTimestamp(remoteAt);
        var removed = status == "removed";
        var key = CanonicalKey(record);

        if (!ShouldApplyRemoteWatched(removed, localWatched, localTs, remoteTs))
        {
            if (removed && !localWatched && key is not null)
            {
                // Already unwatched here (e.g. by an earlier, interrupted pull):
                // still record it as synced
                changes.Removed.Add(key);
                changes.Upserts.Remove(key);
            }

            return false;
        }

        // Record what this change makes MDBList and Jellyfin agree on, for the
        // known-items state: without it the next push diffs a pulled watch as a
        // new local one and pushes it back -- undoing a later remote unwatch.
        // A save Jellyfin refused (logged), or an item gone since the snapshot,
        // leaves both sides as they were: not recorded as synced, so nothing
        // is pushed back. A refused save is retried once, alone, on the next
        // trusted run (an incremental pull has moved past it). An
        // item whose watched state changed in Jellyfin after the snapshot is
        // skipped too: that change is newer than anything decided here, and
        // the push sends it -- a watch or a new date (the diff compares
        // dates), or an unwatch. The one change no push carries is a remote
        // watch skipped for an item still unwatched here, whose position or
        // date only moved: a retry decides that again, where an item not
        // marked played lets the remote watch apply.
        // wrong -- a remote unwatch comes back dated by the server, newer than
        // the local play, and a local unwatch carries no date to win with.
        if (removed)
        {
            var (outcome, savedLastPlayed, found) = SetWatched(user, record, local, played: false, playCount: 0, lastPlayedDate: null);
            if (outcome != WriteOutcome.Saved)
            {
                if (outcome is WriteOutcome.Failed && key is not null)
                {
                    changes.Retry[key] = WatchedRetry(unwatch: true, found);
                }

                return false;
            }

            // As Jellyfin stored it, read back: later entries for the item compare against it
            changes.Current[record.ItemId] = new LocalWatchState(false, 0, savedLastPlayed);
            if (key is not null)
            {
                changes.Removed.Add(key);
                changes.Upserts.Remove(key);
            }
        }
        else if (IsAlreadyWatchedAt(localWatched, localTs, remoteTs))
        {
            // Already exactly this in Jellyfin: skip the write, or every full
            // pull rewrites the user data of the whole watched library
            if (key is not null)
            {
                changes.Upserts[key] = BuildKnownItem(record, localTs);
                changes.Removed.Remove(key);
            }

            return false;
        }
        else
        {
            var (outcome, savedLastPlayed, found) = SetWatched(user, record, local, played: true, playCount: Math.Max(localPlayCount, 1), lastPlayedDate: LaterOf(remoteTs, localTs));
            if (outcome != WriteOutcome.Saved)
            {
                if (key is not null && (outcome is WriteOutcome.Failed || outcome is WriteOutcome.ChangedLocallyStillUnwatched))
                {
                    changes.Retry[key] = WatchedRetry(unwatch: false, found);
                }

                return false;
            }

            changes.Current[record.ItemId] = new LocalWatchState(true, Math.Max(localPlayCount, 1), savedLastPlayed);
            if (key is not null)
            {
                // Built from what Jellyfin now reports, the same way the next
                // push reads the library, so that push sees nothing new to send.
                changes.Upserts[key] = BuildKnownItem(record, savedLastPlayed);
                changes.Removed.Remove(key);
            }
        }

        return true;
    }

    /// <summary>
    /// The conflict-resolution decision at the heart of <see cref="ApplyWatched"/>,
    /// pulled out as a pure function so the matrix (local newer / remote
    /// newer / exact tie / missing timestamps, crossed with add vs remove)
    /// is unit-testable without a live <c>IUserDataManager</c>. An exact tie
    /// resolves the same way in both branches -- remote wins -- rather than
    /// local winning on removal but losing on activation.
    /// </summary>
    /// <param name="removed">Whether the remote row is a removal.</param>
    /// <param name="localWatched">
    /// Whether the local item is marked played. Not its play count, which
    /// Jellyfin raises when a play starts: an item played partway isn't
    /// watched, and the date of that play mustn't keep a remote watch from
    /// applying.
    /// </param>
    /// <param name="localTs">The local item's <c>LastPlayedDate</c>, if any.</param>
    /// <param name="remoteTs">The remote row's effective timestamp, if any.</param>
    /// <returns>True if the remote state should be applied locally.</returns>
    internal static bool ShouldApplyRemoteWatched(bool removed, bool localWatched, DateTime? localTs, DateTime? remoteTs)
    {
        if (removed)
        {
            if (!localWatched)
            {
                return false;
            }

            return !(localTs.HasValue && remoteTs.HasValue && localTs > remoteTs);
        }

        return !(localWatched && localTs.HasValue && remoteTs.HasValue && localTs > remoteTs);
    }

    /// <summary>
    /// The later of two dates, either of which may be missing: the date a
    /// pulled watch writes. A remote watch applied over an item played
    /// partway since keeps that newer date, so the item doesn't seem played
    /// longer ago than it was.
    /// </summary>
    /// <param name="a">One date.</param>
    /// <param name="b">The other.</param>
    /// <returns>The later one, or whichever is given.</returns>
    internal static DateTime? LaterOf(DateTime? a, DateTime? b)
    {
        return a is { } x && b is { } y ? (x >= y ? x : y) : a ?? b;
    }

    /// <summary>
    /// Whether a remote watch is already exactly what Jellyfin has -- watched,
    /// with the same LastPlayedDate to the second (MDBList's precision) -- so
    /// applying it would be a no-op write.
    /// </summary>
    /// <param name="localWatched">Whether the local item is marked played.</param>
    /// <param name="localTs">The local item's <c>LastPlayedDate</c>, if any.</param>
    /// <param name="remoteTs">The remote row's timestamp, if any.</param>
    /// <returns>True if nothing would change locally.</returns>
    internal static bool IsAlreadyWatchedAt(bool localWatched, DateTime? localTs, DateTime? remoteTs)
    {
        return localWatched
            && localTs.HasValue
            && remoteTs.HasValue
            && localTs.Value.Ticks / TimeSpan.TicksPerSecond == remoteTs.Value.Ticks / TimeSpan.TicksPerSecond;
    }

    /// <summary>
    /// Whether an item's watched state differs from what a pull decided on --
    /// e.g. re-watched, or marked unwatched, in Jellyfin after the snapshot.
    /// The date is compared to the second, MDBList's precision.
    /// </summary>
    /// <param name="expected">The state the pull's decision was based on.</param>
    /// <param name="current">The item's state in Jellyfin now.</param>
    /// <returns>True if the item changed since.</returns>
    internal static bool HasChangedSince(LocalWatchState expected, LocalWatchState current)
    {
        return expected.Played != current.Played
            || expected.PlayCount != current.PlayCount
            || expected.LastPlayed?.Ticks / TimeSpan.TicksPerSecond != current.LastPlayed?.Ticks / TimeSpan.TicksPerSecond;
    }

    /// <summary>
    /// Updates an item's watched state using a freshly retrieved item instance.
    /// </summary>
    /// <param name="user">The Jellyfin user.</param>
    /// <param name="record">The item, as the snapshot saw it.</param>
    /// <param name="expected">The state the decision to write was based on: written only if Jellyfin still has it.</param>
    /// <param name="played">Whether the item is played.</param>
    /// <param name="playCount">The play count to record.</param>
    /// <param name="lastPlayedDate">The last played timestamp, or null to leave it.</param>
    /// <returns>
    /// What happened, the item's LastPlayedDate as Jellyfin stored it (read
    /// back after saving), and the state Jellyfin had before the write: what a
    /// retry of a write not done applies against.
    /// </returns>
    internal (WriteOutcome Outcome, DateTime? LastPlayedDate, LocalWatchState Found) SetWatched(User user, SnapshotItem record, LocalWatchState expected, bool played, int playCount, DateTime? lastPlayedDate)
    {
        var itemId = record.ItemId;
        // Gone since the snapshot (deleted, or replaced by an upgrade under a
        // new id): nothing was written, so not saved -- recording its key as
        // synced would let a later push remove the watch from MDBList for a
        // replacement item that was never marked watched
        var item = UserDataWriter.RetrieveFreshItem(_libraryManager, itemId);
        if (item is null)
        {
            _logger.LogDebug("MDBList Sync: watched pull skipped {Item} - no longer in the library", Describe(record));
            return (WriteOutcome.Missing, lastPlayedDate, expected);
        }

        // GetUserData can hand back Jellyfin's cached instance: what's changed
        // on it is put back if the save fails, or the cache would show it
        var userData = _userDataManager.GetUserData(user, item) ?? new UserItemData { Key = item.GetUserDataKeys().First() };
        var (oldPlayed, oldPlayCount, oldLastPlayed) = (userData.Played, userData.PlayCount, userData.LastPlayedDate);
        var found = new LocalWatchState(oldPlayed, oldPlayCount, oldLastPlayed);

        // The decision was made against the snapshot (or this pull's own
        // earlier write); a change in Jellyfin since then is newer, so it wins
        // over the remote one -- deciding again on the fresh state instead
        // would let an older remote watch undo an unwatch, which carries no
        // timestamp to win with (Emby issue #10). Read from the freshly
        // retrieved item, so Jellyfin 12's stale cached UserData can't hide a
        // change. Narrows the window to this read and the save below; doesn't
        // close it.
        if (HasChangedSince(expected, found))
        {
            _logger.LogDebug("MDBList Sync: watched pull skipped {Item} - changed in Jellyfin since the library snapshot", Describe(record));
            var stillUnwatched = played && !expected.Played && !oldPlayed;
            return (stillUnwatched ? WriteOutcome.ChangedLocallyStillUnwatched : WriteOutcome.ChangedLocally, lastPlayedDate, found);
        }

        userData.Played = played;
        userData.PlayCount = playCount;

        // Only overwrite when we have a real value -- on removal this
        // leaves the date of the last play in place (Jellyfin's own "mark
        // unplayed" clears it). With the play count at 0 the item reads as
        // unwatched either way.
        if (lastPlayedDate.HasValue)
        {
            userData.LastPlayedDate = lastPlayedDate;
        }

        if (!UserDataWriter.TrySave(_userDataManager, _logger, user, item, userData))
        {
            (userData.Played, userData.PlayCount, userData.LastPlayedDate) = (oldPlayed, oldPlayCount, oldLastPlayed);
            return (WriteOutcome.Failed, lastPlayedDate, found);
        }

        return (WriteOutcome.Saved, _userDataManager.GetUserData(user, item)?.LastPlayedDate ?? userData.LastPlayedDate, found);
    }

    private async Task PersistPulledStateAsync(Guid userId, PulledStateChanges changes, CancellationToken cancellationToken)
    {
        if (changes.Upserts.Count == 0 && changes.Removed.Count == 0)
        {
            return;
        }

        await _stateStore.MergeKnownItemsAsync(userId, Category, changes.Upserts, changes.Removed.ToList(), cancellationToken).ConfigureAwait(false);
        changes.Upserts.Clear();
        changes.Removed.Clear();
    }

    private static DateTime? ParseTimestamp(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
    }

    private static string NowIso()
    {
        return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static string Describe(SnapshotItem record)
    {
        return $"{record.Type} '{record.Title}' ({CanonicalKey(record)})";
    }

    private static string? CanonicalKey(SnapshotItem record)
    {
        return record.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(record.Ids)
            : ItemKeys.CanonicalEpisodeKey(record.Ids, record.Season, record.EpisodeNumber);
    }

    private static KnownSyncItem BuildKnownItem(SnapshotItem record)
    {
        return BuildKnownItem(record, record.LastPlayedDate);
    }

    private static KnownSyncItem BuildKnownItem(SnapshotItem record, DateTime? lastPlayedDate)
    {
        return new KnownSyncItem
        {
            Type = record.Type,
            Ids = record.Ids,
            EpisodeIds = record.EpisodeIds,
            Season = record.Season,
            Episode = record.EpisodeNumber,
            WatchedAt = lastPlayedDate?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    private static JsonNode? GetWatchedAtValue(KnownSyncItem item)
    {
        return item.WatchedAt is null ? null : JsonValue.Create(item.WatchedAt);
    }

    /// <summary>
    /// Whether a title MDBList has as watched was started again since and not
    /// finished: a play was counted after the synced watch, and the item isn't
    /// marked played or has a resume position. Jellyfin clears the played flag
    /// whenever a play starts, and counts and dates the play then, so a rewatch
    /// stopped partway looks unwatched. It isn't an unwatch -- Jellyfin's own
    /// "mark unplayed" resets the play count and date, which this doesn't
    /// match -- and isn't a new watch either. The synced watch stands until
    /// the play finishes or the item is unwatched.
    /// </summary>
    /// <param name="record">The item's current state.</param>
    /// <param name="known">What was last synced for it, if anything.</param>
    /// <returns>True if the synced watch should be kept as it is.</returns>
    internal static bool IsRewatchInProgress(SnapshotItem record, KnownSyncItem? known)
    {
        if (known is null || record.PlayCount <= 0 || (record.Played && record.PlaybackPositionTicks <= 0) || record.LastPlayedDate is not { } lastPlayed)
        {
            return false;
        }

        // Known dates are UTC to the second, in this fixed format: compared as text
        var lastPlayedSecond = lastPlayed.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        return known.WatchedAt is null || string.CompareOrdinal(lastPlayedSecond, known.WatchedAt) > 0;
    }

    /// <summary>
    /// The items to have as watched on MDBList: each one marked played, and
    /// each one started again and not finished, at the watch last synced for
    /// it (see <see cref="IsRewatchInProgress"/>).
    /// </summary>
    /// <param name="snapshot">The library snapshot.</param>
    /// <param name="known">The items last synced, keyed by canonical id.</param>
    /// <returns>The watched items, keyed by canonical id.</returns>
    internal static Dictionary<string, KnownSyncItem> CurrentWatchedItems(LibrarySnapshot snapshot, IReadOnlyDictionary<string, KnownSyncItem> known)
    {
        var items = new Dictionary<string, KnownSyncItem>(StringComparer.Ordinal);

        foreach (var record in snapshot.Movies.Concat(snapshot.Episodes))
        {
            var key = CanonicalKey(record);
            if (key is null)
            {
                continue;
            }

            known.TryGetValue(key, out var knownItem);
            if (IsRewatchInProgress(record, knownItem))
            {
                items[key] = knownItem!;
            }
            else if (record.Played)
            {
                items[key] = BuildKnownItem(record);
            }
        }

        return items;
    }

    /// <summary>
    /// Known-items changes from one pull run: items it made watched in Jellyfin
    /// (upserts) and unwatched (removed).
    /// </summary>
    private sealed class PulledStateChanges
    {
        public Dictionary<string, KnownSyncItem> Upserts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Gets each item's watched state as this pull left it, for later
        /// entries in the same batch.
        /// </summary>
        public Dictionary<Guid, LocalWatchState> Current { get; } = new();

        /// <summary>
        /// Gets the items left for the next trusted run to retry alone: a save
        /// Jellyfin refused, or a remote watch skipped for an item still
        /// unwatched in Jellyfin (see ApplyWatched).
        /// </summary>
        public Dictionary<string, RetryItem> Retry { get; } = new(StringComparer.Ordinal);
    }
}
