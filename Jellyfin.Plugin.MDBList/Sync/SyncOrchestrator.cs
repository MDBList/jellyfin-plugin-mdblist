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
using MdbListSync;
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
    private static readonly string[] ResumeActivityKeys = ["paused_at", "episode_paused_at"];

    private static readonly TimeSpan FullSyncInterval = TimeSpan.FromHours(24);

    // How long the scheduled full sync waits for another run to finish.
    private static readonly TimeSpan ScheduledRunLockWait = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ITaskManager _taskManager;
    private readonly OAuthService _oauthService;
    private readonly MDBListApiClient _apiClient;
    private readonly SyncStateStore _stateStore;
    private readonly TwoWaySync _twoWaySync;
    private readonly CollectionSync _collectionSync;
    private readonly ResumeSync _resumeSync;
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
    /// <param name="twoWaySync">Instance of the <see cref="TwoWaySync"/>.</param>
    /// <param name="collectionSync">Instance of the <see cref="CollectionSync"/>.</param>
    /// <param name="resumeSync">Instance of the <see cref="ResumeSync"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{SyncOrchestrator}"/> interface.</param>
    public SyncOrchestrator(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ITaskManager taskManager,
        OAuthService oauthService,
        MDBListApiClient apiClient,
        SyncStateStore stateStore,
        TwoWaySync twoWaySync,
        CollectionSync collectionSync,
        ResumeSync resumeSync,
        ILogger<SyncOrchestrator> logger)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _taskManager = taskManager;
        _oauthService = oauthService;
        _apiClient = apiClient;
        _stateStore = stateStore;
        _twoWaySync = twoWaySync;
        _collectionSync = collectionSync;
        _resumeSync = resumeSync;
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
    /// overlapping calls (for this user or any other) wait or are skipped,
    /// see <paramref name="wait"/>.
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
    /// <param name="wait">How long to wait for a sync already in progress; zero to skip this one then.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How the run ended.</returns>
    public async Task<SyncRunOutcome> RunAsync(Guid userId, bool allowRemovals, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var handle = await WaitLockAsync(wait).ConfigureAwait(false);
        if (handle is null)
        {
            _logger.LogDebug("MDBList Sync: run already in progress, skipping");
            return SyncRunOutcome.Busy;
        }

        var linked = ResolveLinkedUser(userId);
        if (linked is null)
        {
            return SyncRunOutcome.Skipped;
        }

        if (allowRemovals)
        {
            // "Sync now"
            MDBListApiClient.ForgetLimits();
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
    /// <returns>
    /// Failed if any user's run failed (the others still run), else
    /// Completed if any ran, else Skipped.
    /// </returns>
    public async Task<SyncRunOutcome> RunAllLinkedUsersAsync(bool allowRemovals, CancellationToken cancellationToken)
    {
        // Wait rather than skip: an activity check or live push takes the lock too
        if (!await _gate.WaitAsync(ScheduledRunLockWait, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("MDBList Sync: another sync is still running after {Minutes} minutes, skipping this run", ScheduledRunLockWait.TotalMinutes);
            return SyncRunOutcome.Busy;
        }

        using var handle = new Releaser(_gate);
        var result = SyncRunOutcome.Skipped;
        foreach (var config in LinkedUserConfigs())
        {
            var user = _userManager.GetUserById(config.JellyfinUserId);
            if (user is null)
            {
                continue;
            }

            SyncRunOutcome outcome;
            try
            {
                outcome = await RunForUserAsync(user, config, allowRemovals, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not an API error (those are handled inside), e.g. the state
                // file can't be read -- still let the other users sync
                _logger.LogError(ex, "MDBList Sync: run failed for user {User}", user.Username);
                outcome = SyncRunOutcome.Failed;
            }

            // Ordered Skipped < Completed < Failed: the worst outcome wins.
            if (outcome > result)
            {
                result = outcome;
            }
        }

        return result;
    }

    private async Task<SyncRunOutcome> RunForUserAsync(User user, UserSyncConfig config, bool allowRemovals, CancellationToken cancellationToken)
    {
        var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            return SyncRunOutcome.Skipped;
        }

        await _stateStore.ResetIfOtherLinkAsync(user.Id, config.LinkId, cancellationToken).ConfigureAwait(false);
        try
        {
            // Before the library is read: a change made since is later than this
            var activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);

            // Snapshot build and server_time fetch live inside this try: a
            // failed query must abort the whole run rather than let
            // diff-based reconciliation treat an incomplete snapshot as "the
            // library is empty" and push bulk removals.
            var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
            foreach (var range in snapshot.SuspectEpisodeRanges)
            {
                _logger.LogWarning("MDBList Sync: implausible multi-episode range on {Range}, syncing it as a single episode -- check the file name", range);
            }

            // A successful-but-empty library query isn't an error, but an
            // empty library is hardly a real one -- it may still be loading,
            // or be on a drive that isn't there -- and has nothing to sync.
            if (snapshot.Movies.Count == 0 && snapshot.Episodes.Count == 0)
            {
                _logger.LogWarning("MDBList Sync: run skipped - the library looks empty");
                var abortSummary = "sync skipped - local library looks empty";
                await _stateStore.SetLastRunSummaryAsync(user.Id, abortSummary, cancellationToken).ConfigureAwait(false);
                return SyncRunOutcome.Skipped;
            }

            // A library scan mid-flight can make a query legitimately,
            // successfully return an incomplete result -- downgrade to
            // read+add-only for this run rather than let a transient
            // mount/scan hiccup be read as a real mass removal.
            var scanRunning = IsLibraryScanRunning();
            var effectiveAllowRemovals = allowRemovals && !scanRunning;
            if (allowRemovals && scanRunning)
            {
                _logger.LogInformation("MDBList Sync: library scan in progress -- this run will not push removals");
            }

            var reads = _twoWaySync.CreateReads(accessToken);
            var watchedSummary = config.WatchedEnabled
                ? await SyncAsync(SyncKind.Watched, user, accessToken, snapshot, activities, reads, cancellationToken).ConfigureAwait(false)
                : "watched skipped";
            var ratingsSummary = config.RatingsEnabled
                ? await SyncAsync(SyncKind.Ratings, user, accessToken, snapshot, activities, reads, cancellationToken).ConfigureAwait(false)
                : "ratings skipped";

            var collectionSummary = "collection skipped";
            if (config.CollectionEnabled)
            {
                var collectionPush = await _collectionSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, config.CollectionMediaInfoEnabled, cancellationToken).ConfigureAwait(false);
                collectionSummary = string.Format(
                    CultureInfo.InvariantCulture,
                    "collection push +{0}/-{1}{2}",
                    collectionPush.PushedAdd,
                    collectionPush.PushedRemove,
                    collectionPush.SkippedRemove + collectionPush.SkippedAdd > 0 ? $" ({collectionPush.SkippedRemove + collectionPush.SkippedAdd} skipped)" : string.Empty);
            }

            var summary = $"{watchedSummary}, {ratingsSummary}, {collectionSummary}";
            if (config.ResumePointsEnabled)
            {
                summary += ", " + ResumeSummary(await _resumeSync.PullAsync(user, accessToken, snapshot, cancellationToken).ConfigureAwait(false));
            }

            _logger.LogInformation("MDBList Sync: run complete - {Summary}", summary);
            await _stateStore.SetLastRunSummaryAsync(user.Id, summary, cancellationToken).ConfigureAwait(false);

            if (effectiveAllowRemovals)
            {
                await _stateStore.SetFullSyncAtAsync(user.Id, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
            }

            return SyncRunOutcome.Completed;
        }
        catch (MDBListApiException ex)
        {
            _logger.LogError(ex, "MDBList Sync: run failed");
            await _stateStore.SetLastRunSummaryAsync(user.Id, $"run failed: {ex.Message}", cancellationToken).ConfigureAwait(false);
            return SyncRunOutcome.Failed;
        }
    }

    private bool IsLibraryScanRunning()
    {
        return _taskManager.ScheduledTasks.Any(t => t.ScheduledTask.Key == LibraryScanTaskKey && t.State == TaskState.Running);
    }

    /// <summary>
    /// Whether the daily full sync has to be done: by when the last one
    /// finished, as a timer would start over with each server restart.
    /// </summary>
    /// <param name="last">When the last one finished.</param>
    /// <param name="now">The current time.</param>
    /// <returns>True if it's due.</returns>
    internal static bool IsFullSyncDue(DateTime? last, DateTime now)
    {
        return last is null || (now - last.Value).Duration() >= FullSyncInterval;
    }

    /// <summary>
    /// Syncs watched state or ratings both ways, and sums it up.
    /// </summary>
    private async Task<string> SyncAsync(
        SyncKind kind, User user, string accessToken, LibrarySnapshot snapshot, LastActivities activities, SyncReads reads, CancellationToken cancellationToken)
    {
        var counts = await _twoWaySync.SyncAsync(kind, user, accessToken, snapshot, activities.ServerTime!, reads, cancellationToken).ConfigureAwait(false)
            ?? new SyncCounts(0, 0, 0, false);
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} push +{1}/-{2} pull {3} ({4})",
            kind == SyncKind.Watched ? "watched" : "ratings",
            counts.PushedAdd,
            counts.PushedRemove,
            counts.Applied,
            counts.Mode) + (counts.Rejected > 0 ? $" ({counts.Rejected} rejected, see log)" : string.Empty);
    }

    /// <summary>
    /// Cheap poll for one linked user: checks /sync/last_activities (a
    /// single lightweight GET) and only pays for a library snapshot
    /// rebuild + pull when a relevant bucket actually advanced since the
    /// last check. Once a day it's a full sync instead.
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

        await _stateStore.ResetIfOtherLinkAsync(user.Id, config.LinkId, cancellationToken).ConfigureAwait(false);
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

        // The daily full sync: a safety net for what these checks miss, and
        // what removes deleted titles from the collection. One that fails, or
        // can't start now, is tried again by the next check.
        if (IsFullSyncDue(await _stateStore.GetFullSyncAtAsync(user.Id, cancellationToken).ConfigureAwait(false), DateTime.UtcNow)
            && !MDBListApiClient.IsLimited(accessToken) && !IsLibraryScanRunning())
        {
            return await RunForUserAsync(user, config, allowRemovals: true, cancellationToken).ConfigureAwait(false) == SyncRunOutcome.Completed;
        }

        var seen = await _stateStore.GetLastActivitiesSeenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        var current = ToDictionary(activities);
        if (!config.ResumePointsEnabled)
        {
            // Not seen, so that turning it on pulls them
            Forget(current, ResumeActivityKeys);
        }

        // journal_at covers removals (it doesn't say which category) --
        // confirmed against api.mdblist's removal endpoints, which only
        // clear per-item state and separately bump journal_at. Without
        // checking it too, an unwatch/unrate never trips this gate.
        var journalAdvanced = AnyBucketAdvanced(seen, current, "journal_at");
        // A change that couldn't be sent when it was made is also sent now.
        var watchedChanged = config.WatchedEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, WatchedActivityKeys)
            || await _twoWaySync.HasQueuedAsync(SyncKind.Watched, user.Id, cancellationToken).ConfigureAwait(false));
        var ratingsChanged = config.RatingsEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, RatingActivityKeys)
            || await _twoWaySync.HasQueuedAsync(SyncKind.Ratings, user.Id, cancellationToken).ConfigureAwait(false));

        var resumeChanged = config.ResumePointsEnabled && AnyBucketAdvanced(seen, current, ResumeActivityKeys);

        if (!watchedChanged && !ratingsChanged && !resumeChanged)
        {
            // Advance the watermark only when there's nothing to follow up
            // on. If a pull below fails, the watermark must stay put so
            // this gets retried on the next check instead of silently
            // marked "seen" -- see the matching comment further down.
            await _stateStore.SetLastActivitiesSeenAsync(user.Id, current, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("MDBList Sync: activity check found nothing new");
            return false;
        }

        if (MDBListApiClient.IsLimited(accessToken))
        {
            _logger.LogDebug("MDBList Sync: daily limit reached, a later check does this");
            return false;
        }

        var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
        if (snapshot.Movies.Count == 0 && snapshot.Episodes.Count == 0)
        {
            // The library may still be loading: the next check looks again
            return false;
        }

        var reads = _twoWaySync.CreateReads(accessToken);
        var summaries = new List<string>();

        try
        {
            foreach (var (kind, changed) in new[] { (SyncKind.Watched, watchedChanged), (SyncKind.Ratings, ratingsChanged) })
            {
                if (changed)
                {
                    summaries.Add(await SyncAsync(kind, user, accessToken, snapshot, activities, reads, cancellationToken).ConfigureAwait(false));
                }
            }
        }
        catch (MDBListApiException ex)
        {
            _logger.LogError(ex, "MDBList Sync: activity-triggered pull failed");
            return false;
        }

        if (resumeChanged)
        {
            var applied = await _resumeSync.PullAsync(user, accessToken, snapshot, cancellationToken).ConfigureAwait(false);
            summaries.Add(ResumeSummary(applied));
            if (applied is null)
            {
                // The next check tries these again, and only these
                Forget(current, ResumeActivityKeys);
            }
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

    private static string ResumeSummary(int? applied)
    {
        return applied is null ? "resume points failed, see log" : string.Create(CultureInfo.InvariantCulture, $"resume points {applied}");
    }

    private static void Forget(Dictionary<string, string> activities, string[] keys)
    {
        foreach (var key in keys)
        {
            activities.Remove(key);
        }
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
        AddIfPresent(dict, "paused_at", activities.PausedAt);
        AddIfPresent(dict, "episode_paused_at", activities.EpisodePausedAt);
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
