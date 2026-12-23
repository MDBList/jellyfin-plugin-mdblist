using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Configuration;
using Jellyfin.Plugin.MDBList.Library;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Single-flight coordination plus the periodic full-run and cheap
/// activity-gated pull -- port of sync_orchestrator.py.
///
/// Kodi needed a *file* lock because "Sync now" ran in a separate OS
/// process (RunScript) from the service, so a plain in-process lock there
/// couldn't see it. Jellyfin plugins are one process/one DI container, so
/// this collapses to a single <see cref="SemaphoreSlim"/> -- a live push and
/// a scheduled pull both go through <see cref="TryLock"/> so neither can
/// race the other's writes to the same item.
///
/// Watched, ratings, and collection sync are all wired in. Collection is
/// push-only -- see <see cref="CollectionSync"/> -- so it has no place in
/// CheckActivityAsync's pull-gating logic below, only in the full run.
/// </summary>
public sealed class SyncOrchestrator : IDisposable
{
    private const string LibraryScanTaskKey = "RefreshLibrary";

    private static readonly string[] WatchedActivityKeys = ["watched_at", "season_watched_at", "episode_watched_at"];
    private static readonly string[] RatingActivityKeys = ["rated_at"];
    private static readonly SyncCategory[] AllCategories = [SyncCategory.Watched, SyncCategory.Ratings, SyncCategory.Collection];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ITaskManager _taskManager;
    private readonly OAuthService _oauthService;
    private readonly MDBListApiClient _apiClient;
    private readonly SyncStateStore _stateStore;
    private readonly WatchedSync _watchedSync;
    private readonly RatingsSync _ratingsSync;
    private readonly CollectionSync _collectionSync;
    private readonly ILogger<SyncOrchestrator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncOrchestrator"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="taskManager">Instance of the <see cref="ITaskManager"/> interface.</param>
    /// <param name="oauthService">Instance of the <see cref="OAuthService"/>.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="watchedSync">Instance of the <see cref="WatchedSync"/>.</param>
    /// <param name="ratingsSync">Instance of the <see cref="RatingsSync"/>.</param>
    /// <param name="collectionSync">Instance of the <see cref="CollectionSync"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{SyncOrchestrator}"/> interface.</param>
    public SyncOrchestrator(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ITaskManager taskManager,
        OAuthService oauthService,
        MDBListApiClient apiClient,
        SyncStateStore stateStore,
        WatchedSync watchedSync,
        RatingsSync ratingsSync,
        CollectionSync collectionSync,
        ILogger<SyncOrchestrator> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _taskManager = taskManager;
        _oauthService = oauthService;
        _apiClient = apiClient;
        _stateStore = stateStore;
        _watchedSync = watchedSync;
        _ratingsSync = ratingsSync;
        _collectionSync = collectionSync;
        _logger = logger;
    }

    /// <summary>
    /// Attempts to acquire the sync lock without blocking.
    /// </summary>
    /// <returns>
    /// A disposable that releases the lock when acquired; null if a sync is
    /// already in progress. Dispose the non-null result when done -- it
    /// holds the lock for the caller's whole operation, not just the check.
    /// </returns>
    public IDisposable? TryLock()
    {
        return _gate.Wait(0) ? new Releaser(_gate) : null;
    }

    /// <summary>
    /// Waits for the sync lock -- for a live push that arrives while a sync
    /// holds it, which would otherwise be lost until the next full run.
    /// </summary>
    /// <param name="timeout">How long to wait before giving up.</param>
    /// <returns>
    /// A disposable that releases the lock; null if it wasn't free in time.
    /// </returns>
    public async Task<IDisposable?> WaitLockAsync(TimeSpan timeout)
    {
        return await _gate.WaitAsync(timeout).ConfigureAwait(false) ? new Releaser(_gate) : null;
    }

    /// <summary>
    /// Full run for one linked user: rebuilds the library snapshot
    /// unconditionally and does push-then-pull for every enabled category.
    /// The expensive path -- covers pushing anything the live listener
    /// missed (e.g. while Jellyfin was down) and acts as a periodic full
    /// reconciliation. Safe to call from multiple trigger points;
    /// overlapping calls (for this user or any other) are skipped rather
    /// than queued.
    /// </summary>
    /// <param name="userId">The linked Jellyfin user to sync.</param>
    /// <param name="allowRemovals">
    /// Gates whether this run may push removals at all -- required, not
    /// defaulted, so every call site has to consciously pick a trust tier.
    /// Only a deliberate periodic timer or manual "Sync now" should pass
    /// true; anything triggered by a library change/scan event should pass
    /// false. See <see cref="SyncPayloadBuilder.DiffAndReconcileAsync"/> and
    /// removal_safety_pattern.md.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a run actually executed.</returns>
    public async Task<bool> RunAsync(Guid userId, bool allowRemovals, CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.LogDebug("MDBList Sync: run already in progress, skipping");
            return false;
        }

        var linked = ResolveLinkedUser(userId);
        if (linked is null)
        {
            return false;
        }

        return await RunForUserAsync(linked.Value.User, linked.Value.Config, allowRemovals, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Full run for every linked user in turn, one at a time under a single
    /// hold of the sync lock -- the scheduled-task equivalent of calling
    /// <see cref="RunAsync"/> once per user.
    /// </summary>
    /// <param name="allowRemovals">See <see cref="RunAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if at least one user's run actually executed.</returns>
    public async Task<bool> RunAllLinkedUsersAsync(bool allowRemovals, CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.LogDebug("MDBList Sync: run already in progress, skipping");
            return false;
        }

        var anyRan = false;
        foreach (var config in LinkedUserConfigs())
        {
            var user = _userManager.GetUserById(config.JellyfinUserId);
            if (user is null)
            {
                continue;
            }

            try
            {
                anyRan |= await RunForUserAsync(user, config, allowRemovals, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not an API error (those are handled inside), e.g. the state
                // file can't be read -- still let the other users sync
                _logger.LogError(ex, "MDBList Sync: run failed for user {User}", user.Username);
            }
        }

        return anyRan;
    }

    private async Task<bool> RunForUserAsync(User user, UserSyncConfig config, bool allowRemovals, CancellationToken cancellationToken)
    {
        var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            return false;
        }

        try
        {
            // Snapshot build and server_time fetch live inside this try: a
            // failed query must abort the whole run rather than let
            // diff-based reconciliation treat an incomplete snapshot as "the
            // library is empty" and push bulk removals.
            var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
            foreach (var range in snapshot.SuspectEpisodeRanges)
            {
                _logger.LogWarning("MDBList Sync: implausible multi-episode range on {Range}, syncing it as a single episode -- check the file name", range);
            }

            // Companion guard to the removal circuit-breaker in
            // SyncPayloadBuilder: a successful-but-empty library query isn't
            // an MDBListApiException, so it isn't caught by the catch below
            // -- but a totally empty library next to remembered known-items
            // is never a real user action. Treat it the same as a fetch
            // failure: abort the whole run rather than let any category
            // (including pull(), which the circuit-breaker doesn't cover)
            // read it as authoritative.
            var hasLocalMedia = snapshot.Movies.Count > 0 || snapshot.Episodes.Count > 0;
            if (!hasLocalMedia && await AnyCategoryHasKnownItemsAsync(user.Id, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogError(
                    "MDBList Sync: run aborted - library snapshot is empty but remote state is not; "
                        + "treating as an unreliable read rather than a real removal");
                var abortSummary = "sync skipped - local library looks empty";
                await _stateStore.SetLastRunSummaryAsync(user.Id, abortSummary, cancellationToken).ConfigureAwait(false);
                return false;
            }

            // A library scan mid-flight can make a query legitimately,
            // successfully return an incomplete result -- downgrade to
            // read+add-only for this run rather than let a transient
            // mount/scan hiccup be read as a real mass removal.
            var scanRunning = _taskManager.ScheduledTasks.Any(t => t.ScheduledTask.Key == LibraryScanTaskKey && t.State == TaskState.Running);
            var effectiveAllowRemovals = allowRemovals && !scanRunning;
            if (allowRemovals && scanRunning)
            {
                _logger.LogInformation("MDBList Sync: library scan in progress -- this run will not push removals");
            }

            var activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);

            var watchedSummary = "watched skipped";
            if (config.WatchedEnabled)
            {
                PushResult watchedPush;
                PullResult watchedPull;
                var watchedCursor = await _stateStore.GetSyncedAtAsync(user.Id, SyncCategory.Watched, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(watchedCursor))
                {
                    // First sync: pull first so the push only sends what MDBList
                    // doesn't already have -- see WatchedSync.SeedPullAsync. Keyed
                    // on the cursor alone, not known items: a live push before
                    // the first sync already adds a known item, and skipping the
                    // seed then would push the whole local history. The seed
                    // pull sets the cursor, so it only runs once. The push diffs
                    // LastPlayedDate too, so it needs the snapshot re-read after
                    // the pull wrote to user data.
                    watchedPull = await _watchedSync.SeedPullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken).ConfigureAwait(false);
                    snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
                    watchedPush = await _watchedSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    watchedPush = await _watchedSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                    watchedPull = await _watchedSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, effectiveAllowRemovals, cancellationToken)
                        .ConfigureAwait(false);
                }

                watchedSummary = string.Format(
                    CultureInfo.InvariantCulture,
                    "watched push +{0}/-{1}{2} pull {3}{4} ({5})",
                    watchedPush.PushedAdd,
                    watchedPush.PushedRemove,
                    watchedPush.SkippedRemove > 0 ? $" ({watchedPush.SkippedRemove} skipped)" : string.Empty,
                    watchedPull.PulledApplied,
                    watchedPull.SkippedRemove > 0 ? $" ({watchedPull.SkippedRemove} unwatch skipped)" : string.Empty,
                    watchedPull.Mode);
            }

            var ratingsSummary = "ratings skipped";
            if (config.RatingsEnabled)
            {
                var ratingsPush = await _ratingsSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                var ratingsPull = await _ratingsSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken)
                    .ConfigureAwait(false);
                ratingsSummary = string.Format(
                    CultureInfo.InvariantCulture,
                    "ratings push +{0}/-{1}{2} pull {3} ({4})",
                    ratingsPush.PushedAdd,
                    ratingsPush.PushedRemove,
                    ratingsPush.SkippedRemove > 0 ? $" ({ratingsPush.SkippedRemove} skipped)" : string.Empty,
                    ratingsPull.PulledApplied,
                    ratingsPull.Mode);
            }

            var collectionSummary = "collection skipped";
            if (config.CollectionEnabled)
            {
                var collectionPush = await _collectionSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, config.CollectionMediaInfoEnabled, cancellationToken).ConfigureAwait(false);
                collectionSummary = string.Format(
                    CultureInfo.InvariantCulture,
                    "collection push +{0}/-{1}{2}",
                    collectionPush.PushedAdd,
                    collectionPush.PushedRemove,
                    collectionPush.SkippedRemove > 0 ? $" ({collectionPush.SkippedRemove} skipped)" : string.Empty);
            }

            var summary = $"{watchedSummary}, {ratingsSummary}, {collectionSummary}";
            _logger.LogInformation("MDBList Sync: run complete - {Summary}", summary);
            await _stateStore.SetLastRunSummaryAsync(user.Id, summary, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (MDBListApiException ex)
        {
            _logger.LogError(ex, "MDBList Sync: run failed");
            await _stateStore.SetLastRunSummaryAsync(user.Id, $"run failed: {ex.Message}", cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// True if any of the three sync categories carries a known-items
    /// baseline for this user -- used by the empty-snapshot abort guard.
    /// </summary>
    private async Task<bool> AnyCategoryHasKnownItemsAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var category in AllCategories)
        {
            var known = await _stateStore.GetKnownItemsAsync(userId, category, cancellationToken).ConfigureAwait(false);
            if (known.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Cheap poll for one linked user: checks /sync/last_activities (a
    /// single lightweight GET) and only pays for a library snapshot
    /// rebuild + pull when a relevant bucket actually advanced since the
    /// last check.
    /// </summary>
    /// <param name="userId">The linked Jellyfin user to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a pull actually ran.</returns>
    public async Task<bool> CheckActivityAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.LogDebug("MDBList Sync: activity check skipped, a run is already in progress");
            return false;
        }

        var linked = ResolveLinkedUser(userId);
        if (linked is null)
        {
            return false;
        }

        return await CheckActivityForUserAsync(linked.Value.User, linked.Value.Config, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cheap poll for every linked user in turn, one at a time under a
    /// single hold of the sync lock -- the scheduled-task equivalent of
    /// calling <see cref="CheckActivityAsync"/> once per user.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if at least one user's pull actually ran.</returns>
    public async Task<bool> CheckAllActivityAsync(CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.LogDebug("MDBList Sync: activity check skipped, a run is already in progress");
            return false;
        }

        var anyRan = false;
        foreach (var config in LinkedUserConfigs())
        {
            var user = _userManager.GetUserById(config.JellyfinUserId);
            if (user is null)
            {
                continue;
            }

            try
            {
                anyRan |= await CheckActivityForUserAsync(user, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // E.g. the state file can't be read -- still check the other users
                _logger.LogError(ex, "MDBList Sync: activity check failed for user {User}", user.Username);
            }
        }

        return anyRan;
    }

    private async Task<bool> CheckActivityForUserAsync(User user, UserSyncConfig config, CancellationToken cancellationToken)
    {
        var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            return false;
        }

        LastActivities activities;
        try
        {
            activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (MDBListApiException ex)
        {
            _logger.LogDebug(ex, "MDBList Sync: activity check failed");
            return false;
        }

        var seen = await _stateStore.GetLastActivitiesSeenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        var current = ToDictionary(activities);

        // journal_at covers removals (it doesn't say which category) --
        // confirmed against api.mdblist's removal endpoints, which only
        // clear per-item state and separately bump journal_at. Without
        // checking it too, an unwatch/unrate never trips this gate.
        var journalAdvanced = AnyBucketAdvanced(seen, current, "journal_at");
        var watchedChanged = config.WatchedEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, WatchedActivityKeys));
        var ratingsChanged = config.RatingsEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, RatingActivityKeys));

        if (!watchedChanged && !ratingsChanged)
        {
            // Advance the watermark only when there's nothing to follow up
            // on. If a pull below fails, the watermark must stay put so
            // this gets retried on the next check instead of silently
            // marked "seen" -- see the matching comment further down.
            await _stateStore.SetLastActivitiesSeenAsync(user.Id, current, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("MDBList Sync: activity check found nothing new");
            return false;
        }

        var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
        var summaries = new List<string>();

        try
        {
            if (watchedChanged)
            {
                // trusted: false -- this is the frequent activity poll, not
                // the deliberate reconciliation backstop -- per
                // removal_safety_pattern.md's Trusted Runs section it must
                // never remove, only apply adds/updates.
                var watchedPull = await _watchedSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, trusted: false, cancellationToken)
                    .ConfigureAwait(false);
                summaries.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "watched pull {0}{1} ({2})",
                    watchedPull.PulledApplied,
                    watchedPull.SkippedRemove > 0 ? $" ({watchedPull.SkippedRemove} unwatch skipped)" : string.Empty,
                    watchedPull.Mode));
            }

            if (ratingsChanged)
            {
                var ratingsPull = await _ratingsSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken)
                    .ConfigureAwait(false);
                summaries.Add(string.Format(CultureInfo.InvariantCulture, "ratings pull {0} ({1})", ratingsPull.PulledApplied, ratingsPull.Mode));
            }
        }
        catch (MDBListApiException ex)
        {
            _logger.LogError(ex, "MDBList Sync: activity-triggered pull failed");
            return false;
        }

        var summary = "activity check: " + string.Join(", ", summaries);
        _logger.LogInformation("MDBList Sync: {Summary}", summary);
        await _stateStore.SetLastRunSummaryAsync(user.Id, summary, cancellationToken).ConfigureAwait(false);

        // Only reached on success, so a failed pull above leaves the
        // watermark where it was.
        await _stateStore.SetLastActivitiesSeenAsync(user.Id, current, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
    }

    private (User User, UserSyncConfig Config)? ResolveLinkedUser(Guid userId)
    {
        var linkedUserConfig = Plugin.Instance?.Configuration.Users.FirstOrDefault(u => u.JellyfinUserId == userId);
        if (linkedUserConfig is null)
        {
            return null;
        }

        var user = _userManager.GetUserById(linkedUserConfig.JellyfinUserId);
        return user is null ? null : (user, linkedUserConfig);
    }

    /// <summary>
    /// Snapshots the currently-linked users, so a slow per-user run can't
    /// be affected by a config save that adds/removes an entry mid-loop.
    /// </summary>
    private static List<UserSyncConfig> LinkedUserConfigs()
    {
        return Plugin.Instance?.Configuration.Users.ToList() ?? [];
    }

    private static bool AnyBucketAdvanced(Dictionary<string, string> seen, Dictionary<string, string> current, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (current.TryGetValue(key, out var currentValue)
                && !string.IsNullOrEmpty(currentValue)
                && (!seen.TryGetValue(key, out var seenValue) || seenValue != currentValue))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, string> ToDictionary(LastActivities activities)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        AddIfPresent(dict, "watchlisted_at", activities.WatchlistedAt);
        AddIfPresent(dict, "watched_at", activities.WatchedAt);
        AddIfPresent(dict, "season_watched_at", activities.SeasonWatchedAt);
        AddIfPresent(dict, "episode_watched_at", activities.EpisodeWatchedAt);
        AddIfPresent(dict, "rated_at", activities.RatedAt);
        AddIfPresent(dict, "journal_at", activities.JournalAt);
        AddIfPresent(dict, "collected_at", activities.CollectedAt);
        AddIfPresent(dict, "dropped_at", activities.DroppedAt);
        AddIfPresent(dict, "server_time", activities.ServerTime);
        return dict;
    }

    private static void AddIfPresent(Dictionary<string, string> dict, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            dict[key] = value;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            _semaphore.Release();
        }
    }
}
