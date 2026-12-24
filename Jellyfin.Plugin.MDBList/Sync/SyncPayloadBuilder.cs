using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Shared push/diff skeleton -- port of sync_payload.py. Used by
/// WatchedSync/RatingsSync/CollectionSync so the three don't duplicate the
/// same diff-then-push-then-persist body.
/// </summary>
public class SyncPayloadBuilder
{
    private const int BatchSize = 100;

    /// <summary>
    /// Magnitude circuit-breaker on removals -- see
    /// <see cref="DiffAndReconcileAsync"/>. Fixed, not user-configurable:
    /// there's a single correct answer here, not a per-user preference.
    /// Same shape/defaults as the Kodi addon and trakt-list's removal
    /// safety pattern, for ecosystem-wide consistency. Internal (not
    /// private) so <see cref="WatchedSync"/>'s pull-side full reconcile can
    /// apply the same guard against its own diff-based removal.
    /// </summary>
    internal const double RemovalMaxFraction = 0.30;

    /// <summary>Trip threshold = max(this, knownCount * RemovalMaxFraction).</summary>
    internal const int RemovalMinBatch = 15;

    /// <summary>
    /// The fewest implausible episodes one show season must leave in sync
    /// state before they're taken for a misparsed range and dropped without a
    /// removal -- see <see cref="FindPhantomKeys"/>.
    /// </summary>
    internal const int PhantomRunMin = 100;

    private static readonly JsonSerializerOptions IdsSerializerOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// How long items gone from the library count as possibly an offline drive
    /// (see <see cref="MissingItems.RecentlyGone"/>); after that they're
    /// taken as deleted, so they don't hold back removals for good.
    /// </summary>
    internal static readonly TimeSpan RecentlyGoneWindow = TimeSpan.FromDays(3);

    private readonly MDBListApiClient _apiClient;
    private readonly SyncStateStore _stateStore;
    private readonly ILogger<SyncPayloadBuilder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncPayloadBuilder"/> class.
    /// </summary>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{SyncPayloadBuilder}"/> interface.</param>
    public SyncPayloadBuilder(MDBListApiClient apiClient, SyncStateStore stateStore, ILogger<SyncPayloadBuilder> logger)
    {
        _apiClient = apiClient;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <summary>
    /// Pushes a batch of items with a value field (watched_at/rating/collected_at).
    /// Persists each chunk's known-items state immediately after it pushes
    /// successfully, so a later chunk's failure doesn't undo already-pushed
    /// progress -- see <see cref="SyncStateStore.MergeKnownItemsAsync"/>.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="category">The sync category, for persisting progress.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The push endpoint, e.g. "/sync/watched".</param>
    /// <param name="fieldName">The wire field name for the value, e.g. "watched_at".</param>
    /// <param name="items">The items to push.</param>
    /// <param name="getValue">Extracts the value to send for one item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="addFields">Optional: adds further fields to an item's entry (e.g. collection media info).</param>
    /// <param name="trackUnmatched">Whether to record which items MDBList answers not_found for (see <see cref="SyncStateStore.UpdateUnmatchedAsync"/>).</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task PushItemsAsync(
        Guid userId,
        SyncCategory category,
        string accessToken,
        string endpoint,
        string fieldName,
        IReadOnlyCollection<KnownSyncItem> items,
        Func<KnownSyncItem, JsonNode?> getValue,
        CancellationToken cancellationToken,
        Action<KnownSyncItem, JsonObject>? addFields = null,
        bool trackUnmatched = false)
    {
        var movieEntries = items.Where(item => item.Type == "movie").ToList();
        foreach (var batch in Chunk(movieEntries))
        {
            var movies = new JsonArray();
            foreach (var item in batch)
            {
                var entry = new JsonObject { ["ids"] = SerializeIds(item.Ids) };
                entry[fieldName] = getValue(item);
                addFields?.Invoke(item, entry);
                movies.Add(entry);
            }

            var body = await _apiClient.PushSyncItemsAsync(accessToken, endpoint, new JsonObject { ["movies"] = movies }, cancellationToken)
                .ConfigureAwait(false);
            await PersistPushedChunkAsync(userId, category, batch, trackUnmatched ? body : null, cancellationToken).ConfigureAwait(false);
        }

        var episodeEntries = items.Where(item => item.Type == "episode").ToList();
        foreach (var batch in Chunk(episodeEntries))
        {
            var shows = BuildShowsPayload(batch, fieldName, getValue, addFields);
            var body = await _apiClient.PushSyncItemsAsync(accessToken, endpoint, new JsonObject { ["shows"] = shows }, cancellationToken)
                .ConfigureAwait(false);
            await PersistPushedChunkAsync(userId, category, batch, trackUnmatched ? body : null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The canonical ids of a pushed chunk's items that MDBList's reply lists
    /// under not_found: movies by any shared id, episodes by show id with
    /// season and number, or their whole show or season.
    /// </summary>
    /// <param name="body">The push response body.</param>
    /// <param name="chunk">The items pushed.</param>
    /// <returns>The canonical ids MDBList couldn't identify.</returns>
    internal static HashSet<string> NotFoundKeys(string? body, IReadOnlyCollection<KnownSyncItem> chunk)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        JsonObject? notFound;
        try
        {
            notFound = string.IsNullOrEmpty(body) ? null : (JsonNode.Parse(body) as JsonObject)?["not_found"] as JsonObject;
        }
        catch (JsonException)
        {
            return keys;
        }

        if (notFound is null)
        {
            return keys;
        }

        static IEnumerable<JsonObject> Entries(JsonObject notFound, string name) =>
            (notFound[name] as JsonArray)?.OfType<JsonObject>() ?? [];

        foreach (var item in chunk)
        {
            bool hit;
            if (item.Type == "movie")
            {
                hit = Entries(notFound, "movies").Any(entry => IdsOverlap(item.Ids, entry["ids"]));
            }
            else
            {
                hit = Entries(notFound, "shows").Any(entry => IdsOverlap(item.Ids, entry["ids"]))
                    || Entries(notFound, "seasons").Any(entry =>
                        IdsOverlap(item.Ids, entry["show"]?["ids"]) && NumberOf(entry["number"]) == item.Season)
                    || Entries(notFound, "episodes").Any(entry =>
                        IdsOverlap(item.Ids, entry["show"]?["ids"]) && NumberOf(entry["season"]) == item.Season && NumberOf(entry["number"]) == item.Episode);
            }

            var key = hit ? CanonicalKeyOf(item) : null;
            if (key is not null)
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    private static bool IdsOverlap(MediaIds ids, JsonNode? other)
    {
        if (other is not JsonObject remote)
        {
            return false;
        }

        (string Name, string? Value)[] local =
        [
            ("imdb", ids.Imdb),
            ("tmdb", ids.Tmdb?.ToString(CultureInfo.InvariantCulture)),
            ("tvdb", ids.Tvdb?.ToString(CultureInfo.InvariantCulture)),
            ("trakt", ids.Trakt?.ToString(CultureInfo.InvariantCulture)),
            ("mdblist", ids.Mdblist),
            ("kitsu", ids.Kitsu?.ToString(CultureInfo.InvariantCulture)),
        ];
        return local.Any(id => id.Value is not null && ValueOf(remote[id.Name]) == id.Value);
    }

    private static string? ValueOf(JsonNode? node)
    {
        return node is JsonValue value
            ? value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()
            : null;
    }

    private static int? NumberOf(JsonNode? node)
    {
        return int.TryParse(ValueOf(node), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    /// <summary>
    /// Pushes a batch of items to a "/remove" endpoint -- identity only, no
    /// value field. Persists each chunk's removal immediately after it
    /// pushes successfully -- see <see cref="PushItemsAsync"/>.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="category">The sync category, for persisting progress.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The removal endpoint, e.g. "/sync/watched/remove".</param>
    /// <param name="items">The items to remove.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task PushItemsRemoveAsync(
        Guid userId,
        SyncCategory category,
        string accessToken,
        string endpoint,
        IReadOnlyCollection<KnownSyncItem> items,
        CancellationToken cancellationToken)
    {
        var movieEntries = items.Where(item => item.Type == "movie").ToList();
        foreach (var batch in Chunk(movieEntries))
        {
            var movies = new JsonArray();
            foreach (var item in batch)
            {
                movies.Add(new JsonObject { ["ids"] = SerializeIds(item.Ids) });
            }

            await _apiClient.PushSyncItemsAsync(accessToken, endpoint, new JsonObject { ["movies"] = movies }, cancellationToken)
                .ConfigureAwait(false);
            await PersistRemovedChunkAsync(userId, category, batch, cancellationToken).ConfigureAwait(false);
        }

        var episodeEntries = items.Where(item => item.Type == "episode").ToList();
        foreach (var batch in Chunk(episodeEntries))
        {
            var shows = BuildShowsPayload(batch, fieldName: null, getValue: null);
            await _apiClient.PushSyncItemsAsync(accessToken, endpoint, new JsonObject { ["shows"] = shows }, cancellationToken)
                .ConfigureAwait(false);
            await PersistRemovedChunkAsync(userId, category, batch, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drops the phantom items (see <see cref="FindPhantomKeys"/>) from both
    /// the stored state, in one write, and the in-memory <paramref name="known"/>
    /// map the diff then runs on. Never pushes anything to MDBList.
    /// </summary>
    /// <param name="stateStore">The sync state store.</param>
    /// <param name="userId">The Emby user.</param>
    /// <param name="category">The sync category.</param>
    /// <param name="known">The remembered items; phantoms are removed from it.</param>
    /// <param name="currentItems">The current state.</param>
    /// <param name="isPhantom">The phantom test.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many items were dropped.</returns>
    internal static async Task<int> PrunePhantomsAsync(
        SyncStateStore stateStore,
        Guid userId,
        SyncCategory category,
        Dictionary<string, KnownSyncItem> known,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<KnownSyncItem, bool> isPhantom,
        CancellationToken cancellationToken)
    {
        var phantomKeys = FindPhantomKeys(known, currentItems, isPhantom);
        if (phantomKeys.Count == 0)
        {
            return 0;
        }

        await stateStore.MergeKnownItemsAsync(userId, category, new Dictionary<string, KnownSyncItem>(), phantomKeys, cancellationToken)
            .ConfigureAwait(false);
        foreach (var key in phantomKeys)
        {
            known.Remove(key);
        }

        return phantomKeys.Count;
    }

    /// <summary>
    /// The remembered keys that are gone from the current state and that
    /// <paramref name="isPhantom"/> flags as impossible, counted per show
    /// season: only a season with at least <see cref="PhantomRunMin"/> of them
    /// is dropped. A misparsed range leaves a long run of numbers; real
    /// episodes deleted past the season's local end are far fewer, and are
    /// left to the diff to remove from MDBList (a removal of one MDBList never
    /// stored is harmless).
    /// </summary>
    /// <param name="known">The remembered items.</param>
    /// <param name="currentItems">The current state.</param>
    /// <param name="isPhantom">The phantom test.</param>
    /// <returns>The keys to drop.</returns>
    internal static List<string> FindPhantomKeys(
        IReadOnlyDictionary<string, KnownSyncItem> known,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<KnownSyncItem, bool> isPhantom)
    {
        var bySeason = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, item) in known)
        {
            if (!currentItems.ContainsKey(key) && isPhantom(item))
            {
                var season = ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, 0) ?? key;
                if (!bySeason.TryGetValue(season, out var keys))
                {
                    keys = new List<string>();
                    bySeason[season] = keys;
                }

                keys.Add(key);
            }
        }

        return bySeason.Values.Where(keys => keys.Count >= PhantomRunMin).SelectMany(keys => keys).ToList();
    }

    private async Task PersistPushedChunkAsync(Guid userId, SyncCategory category, IReadOnlyCollection<KnownSyncItem> chunk, string? trackedBody, CancellationToken cancellationToken)
    {
        var upserts = new Dictionary<string, KnownSyncItem>(StringComparer.Ordinal);
        foreach (var item in chunk)
        {
            var key = CanonicalKeyOf(item);
            if (key is not null)
            {
                upserts[key] = item;
            }
        }

        if (upserts.Count > 0)
        {
            await _stateStore.MergeKnownItemsAsync(userId, category, upserts, [], cancellationToken).ConfigureAwait(false);
        }

        if (trackedBody is not null && upserts.Count > 0)
        {
            // Recorded as pushed either way, so it isn't re-sent every sync
            var unmatched = NotFoundKeys(trackedBody, chunk);
            var found = upserts.Keys.Where(key => !unmatched.Contains(key)).ToList();
            await _stateStore.UpdateUnmatchedAsync(userId, category, unmatched, found, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PersistRemovedChunkAsync(Guid userId, SyncCategory category, IReadOnlyCollection<KnownSyncItem> chunk, CancellationToken cancellationToken)
    {
        var removedKeys = new List<string>();
        foreach (var item in chunk)
        {
            var key = CanonicalKeyOf(item);
            if (key is not null)
            {
                removedKeys.Add(key);
            }
        }

        if (removedKeys.Count > 0)
        {
            await _stateStore.MergeKnownItemsAsync(userId, category, new Dictionary<string, KnownSyncItem>(), removedKeys, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? CanonicalKeyOf(KnownSyncItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.Episode);
    }

    /// <summary>
    /// Diffs <paramref name="currentItems"/> against the stored known-items
    /// map, pushes the deltas, and persists the new known-items map -- port
    /// of diff_and_reconcile.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="category">The sync category.</param>
    /// <param name="currentItems">The full current state, keyed by canonical id.</param>
    /// <param name="pushAdd">
    /// Called with newly-active items to push -- expected to persist each
    /// pushed chunk's known-items state as it goes (see
    /// <see cref="PushItemsAsync"/>), not just report success at the end.
    /// </param>
    /// <param name="pushRemove">Called with newly-removed items to push (see <paramref name="pushAdd"/>).</param>
    /// <param name="valueChanged">
    /// Optional: also add an item whose key is already known but whose value
    /// differs (e.g. a rating change, an updated watch date, or a collected
    /// item's media info -- see CollectionSync.MediaChanged).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="allowRemovals">
    /// Gates whether this call may push removals at all -- defaults to
    /// false so a call site that forgets to think about it stays safe;
    /// only a deliberate periodic timer, manual "Sync now", or an explicit
    /// human-confirmed override should pass true (see SyncOrchestrator).
    /// Even when true, a removal batch larger than
    /// max(RemovalMinBatch, knownCount * RemovalMaxFraction) is skipped and
    /// logged rather than pushed -- and, ahead of that check, a totally-empty
    /// current read next to a known baseline bigger than that same threshold
    /// is always skipped regardless of batch size. Tied to the threshold
    /// rather than an absolute veto so a user with a small category can
    /// still clear it completely on a trusted run. This exists because a diff-based "clean"
    /// reconcile with no floor once wiped a real user's entire remote
    /// collection when the local library briefly (and wrongly) read back
    /// near-empty -- see the Kodi addon incident and trakt-list's
    /// removal_safety_pattern.md. A skipped batch isn't persisted anywhere
    /// -- it's simply re-diffed from scratch next run, so once the library
    /// reads back correctly the very next qualifying run pushes it normally.
    /// </param>
    /// <param name="isPhantom">
    /// Optional: identifies remembered items that can't correspond to anything
    /// real (see <see cref="LibrarySnapshot.IsImplausibleEpisode"/>). They are
    /// dropped from sync state before diffing, without a remote removal --
    /// MDBList never stored them -- so they neither flood the removal push
    /// nor keep tripping the removal circuit-breaker on every run.
    /// </param>
    /// <param name="findInLibrary">
    /// Optional: looks up a remembered item in the library by any of its ids.
    /// A title still current under another key (e.g. its metadata gained a
    /// TMDb id) is never removed: only its old key is forgotten.
    /// </param>
    /// <param name="keepDeleted">
    /// For watched and ratings: an item that's gone from the library is never
    /// removed from MDBList, as deleting a file doesn't undo having watched or
    /// rated it. It stays in sync state marked as missing: if it returns
    /// unchanged (an offline drive) nothing is sent, and if it returns
    /// unwatched (a new copy) that isn't taken for an unwatch. False
    /// (collection), an item gone from the library is a removal.
    /// </param>
    /// <returns>How many items were pushed as added/removed/skipped.</returns>
    public async Task<PushResult> DiffAndReconcileAsync(
        Guid userId,
        SyncCategory category,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<IReadOnlyCollection<KnownSyncItem>, Task> pushAdd,
        Func<IReadOnlyCollection<KnownSyncItem>, Task> pushRemove,
        Func<KnownSyncItem, KnownSyncItem, bool>? valueChanged,
        CancellationToken cancellationToken,
        bool allowRemovals = false,
        Func<KnownSyncItem, bool>? isPhantom = null,
        Func<KnownSyncItem, SnapshotItem?>? findInLibrary = null,
        bool keepDeleted = false)
    {
        var known = await _stateStore.GetKnownItemsAsync(userId, category, cancellationToken).ConfigureAwait(false);

        if (isPhantom is not null)
        {
            var dropped = await PrunePhantomsAsync(_stateStore, userId, category, known, currentItems, isPhantom, cancellationToken)
                .ConfigureAwait(false);
            if (dropped > 0)
            {
                _logger.LogWarning(
                    "MDBList Sync: {Category} dropped {Count} phantom episodes from sync state (left by a misparsed multi-episode file name)",
                    category,
                    dropped);
            }
        }

        var toAdd = new List<KnownSyncItem>();
        foreach (var (key, item) in currentItems)
        {
            if (!known.TryGetValue(key, out var knownItem) || (valueChanged?.Invoke(knownItem, item) ?? false))
            {
                toAdd.Add(item);
            }
        }

        var missing = SplitMissing(known, currentItems, findInLibrary, keepDeleted, DateTime.UtcNow);
        var toRemove = missing.ToRemove;
        var knownCount = known.Count - missing.LongGone;
        var threshold = Math.Max(RemovalMinBatch, (int)(knownCount * RemovalMaxFraction));

        if (missing.RecentlyGone > threshold)
        {
            // Part of the library may be offline: an item that only matches
            // another, unwatched copy wasn't cleared (see below)
            foreach (var key in missing.Marked.Where(m => m.Value.RemovalPending).Select(m => m.Key).ToList())
            {
                missing.Marked.Remove(key);
            }
        }

        if (missing.Marked.Count > 0 || missing.Forget.Count > 0)
        {
            await _stateStore.MergeKnownItemsAsync(userId, category, missing.Marked, missing.Forget, cancellationToken).ConfigureAwait(false);
        }

        if (missing.NewlyGone > 0)
        {
            _logger.LogInformation(
                "MDBList Sync: {Category} - {Count} items are no longer in the library; MDBList keeps them",
                category,
                missing.NewlyGone);
        }

        if (toAdd.Count > 0)
        {
            await pushAdd(toAdd).ConfigureAwait(false);
        }

        if (missing.Rekeyed.Count > 0)
        {
            // Only now that the new keys are recorded: a failed push must
            // leave one of them known, or a later unwatch would be lost
            await _stateStore.MergeKnownItemsAsync(userId, category, new Dictionary<string, KnownSyncItem>(), missing.Rekeyed, cancellationToken)
                .ConfigureAwait(false);
        }

        var pushedRemove = 0;
        var skippedRemove = 0;
        if (toRemove.Count > 0)
        {
            if (!allowRemovals)
            {
                // Routine, not suspicious -- this call site's trigger
                // (library-change debounce, service start) simply never
                // removes, by policy.
                skippedRemove = toRemove.Count;
                _logger.LogDebug(
                    "MDBList Sync: {Category} removal skipped ({Count} items) - this trigger doesn't allow removals",
                    category,
                    toRemove.Count);
            }
            else if (missing.RecentlyGone > threshold)
            {
                // Part of the library may be offline, so what's left of it
                // isn't trusted either: an item can match another, unwatched
                // copy of the title.
                skippedRemove = toRemove.Count;
                _logger.LogWarning(
                    "MDBList Sync: {Category} removal skipped ({Count} items) - {GoneCount} of {KnownCount} known items went missing "
                        + "from the library lately (threshold {Threshold}); it may be incomplete",
                    category,
                    toRemove.Count,
                    missing.RecentlyGone,
                    knownCount,
                    threshold);
            }
            else if (currentItems.Count == 0 && knownCount > threshold)
            {
                // Extra guard ahead of the magnitude check below, tied to
                // the same threshold rather than an absolute veto: a
                // totally-empty current read next to a known baseline
                // bigger than the threshold is never a real mass
                // unwatch/unrate/uncollect, but a user whose whole category
                // is smaller than the threshold must still be able to
                // clear it completely on a trusted run. Same handling as a
                // fetch failure: hold every known item and re-diff fresh
                // next run. See removal_safety_pattern.md.
                skippedRemove = toRemove.Count;
                _logger.LogWarning(
                    "MDBList Sync: {Category} removal skipped - current-items read is empty while {KnownCount} known items are on file "
                        + "(threshold {Threshold}); treating as an unreliable read rather than a real removal",
                    category,
                    knownCount,
                    threshold);
            }
            else if (toRemove.Count > threshold)
            {
                // The circuit breaker actually tripped -- this is the
                // notable case, worth a louder log level.
                skippedRemove = toRemove.Count;
                _logger.LogWarning(
                    "MDBList Sync: {Category} removal skipped - {Count} of {KnownCount} known items would be removed "
                        + "(threshold {Threshold}); local library may be incomplete",
                    category,
                    toRemove.Count,
                    knownCount,
                    threshold);
            }
            else
            {
                await pushRemove(toRemove).ConfigureAwait(false);
                pushedRemove = toRemove.Count;
            }
        }

        return new PushResult { PushedAdd = toAdd.Count, PushedRemove = pushedRemove, SkippedRemove = skippedRemove };
    }

    /// <summary>
    /// Sorts out the remembered items missing from the current state.
    /// </summary>
    /// <param name="known">The remembered items.</param>
    /// <param name="currentItems">The current state.</param>
    /// <param name="findInLibrary">See <see cref="DiffAndReconcileAsync"/>.</param>
    /// <param name="keepDeleted">Whether MDBList keeps an item that is gone from the library.</param>
    /// <param name="now">The current time, UTC.</param>
    /// <returns>What to do with each.</returns>
    internal static MissingItems SplitMissing(
        IReadOnlyDictionary<string, KnownSyncItem> known,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<KnownSyncItem, SnapshotItem?>? findInLibrary,
        bool keepDeleted,
        DateTime now)
    {
        var result = new MissingItems();
        var recentFrom = Timestamp(now - RecentlyGoneWindow);
        foreach (var (key, item) in known)
        {
            if (currentItems.ContainsKey(key))
            {
                if (item.MissingSince is not null || item.RemovalPending)
                {
                    result.Marked[key] = item.WithMarks(null, false);
                }

                continue;
            }

            var match = findInLibrary?.Invoke(item);
            if (match is not null && IsSameTitle(item, match)
                && LibraryKeyOf(match) is { } libraryKey && currentItems.ContainsKey(libraryKey))
            {
                result.Rekeyed.Add(key);
            }
            else if (!keepDeleted || item.RemovalPending)
            {
                result.ToRemove.Add(item);
            }
            else if (match is null)
            {
                if (item.MissingSince is null)
                {
                    result.Marked[key] = item.WithMarks(Timestamp(now), false);
                    result.NewlyGone++;
                }

                if (item.MissingSince is null || string.CompareOrdinal(item.MissingSince, recentFrom) >= 0)
                {
                    result.RecentlyGone++;
                }
                else
                {
                    result.LongGone++;
                }
            }
            else if (item.MissingSince is not null)
            {
                // Deleted, and back as a new copy that was never watched
                result.Forget.Add(key);
            }
            else
            {
                result.Marked[key] = item.WithMarks(null, true);
                result.ToRemove.Add(item);
            }
        }

        return result;
    }

    // Fixed format, so timestamps compare as text
    private static string Timestamp(DateTime value)
    {
        return value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether MDBList took the remembered item for the title the library has
    /// now. It identifies an episode by its own ids first, and a movie or show
    /// by the first of the ids below it was sent, so only a different value
    /// there (a wrong match corrected since) means another title.
    /// </summary>
    private static bool IsSameTitle(KnownSyncItem item, SnapshotItem match)
    {
        if (item.EpisodeIds is { } known && match.EpisodeIds is { } current
            && ((known.Tmdb is not null && known.Tmdb == current.Tmdb) || (known.Tvdb is not null && known.Tvdb == current.Tvdb)))
        {
            return true;
        }

        var (sent, now) = (item.Ids, match.Ids);
        if (!string.IsNullOrEmpty(sent.Mdblist))
        {
            return string.IsNullOrEmpty(now.Mdblist) || sent.Mdblist == now.Mdblist;
        }

        if (!string.IsNullOrEmpty(sent.Imdb))
        {
            return string.IsNullOrEmpty(now.Imdb) || sent.Imdb == now.Imdb;
        }

        if (sent.Tmdb is not null)
        {
            return now.Tmdb is null || sent.Tmdb == now.Tmdb;
        }

        if (sent.Trakt is not null)
        {
            return now.Trakt is null || sent.Trakt == now.Trakt;
        }

        return true;
    }

    private static string? LibraryKeyOf(SnapshotItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.EpisodeNumber);
    }

    /// <summary>
    /// Groups flat episode items by parent show into the nested
    /// <c>{"ids", "seasons": [{"number", "episodes": [{"number", ...}]}]}</c>
    /// shape every /sync/* endpoint expects -- port of build_shows_payload.
    /// Episodes with their own provider ids also carry them as "ids".
    /// </summary>
    /// <param name="episodeItems">The episode items to group.</param>
    /// <param name="fieldName">The wire field name for the value, or null for removals.</param>
    /// <param name="getValue">Extracts the value to send for one item, or null for removals.</param>
    /// <param name="addFields">Optional: adds further fields to an episode's entry.</param>
    /// <returns>The "shows" array.</returns>
    internal static JsonArray BuildShowsPayload(
        IReadOnlyCollection<KnownSyncItem> episodeItems,
        string? fieldName,
        Func<KnownSyncItem, JsonNode?>? getValue,
        Action<KnownSyncItem, JsonObject>? addFields = null)
    {
        var showsByKey = new Dictionary<string, (JsonNode Ids, Dictionary<int, JsonArray> Seasons)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var item in episodeItems)
        {
            if (item.Season is null || item.Episode is null)
            {
                continue;
            }

            var key = IdsGroupKey(item.Ids);
            if (!showsByKey.TryGetValue(key, out var show))
            {
                show = (SerializeIds(item.Ids), new Dictionary<int, JsonArray>());
                showsByKey[key] = show;
                order.Add(key);
            }

            if (!show.Seasons.TryGetValue(item.Season.Value, out var episodes))
            {
                episodes = new JsonArray();
                show.Seasons[item.Season.Value] = episodes;
            }

            var entry = new JsonObject { ["number"] = item.Episode.Value };
            if (item.EpisodeIds is { IsEmpty: false })
            {
                // Lets MDBList resolve the exact episode by id (TVDB/TMDb) even
                // when the library numbers it differently from TMDb.
                entry["ids"] = SerializeIds(item.EpisodeIds);
            }

            if (fieldName is not null && getValue is not null)
            {
                entry[fieldName] = getValue(item);
            }

            addFields?.Invoke(item, entry);
            episodes.Add(entry);
        }

        var result = new JsonArray();
        foreach (var key in order)
        {
            var (ids, seasons) = showsByKey[key];
            var seasonsArray = new JsonArray();
            foreach (var seasonNumber in seasons.Keys.OrderBy(n => n))
            {
                seasonsArray.Add(new JsonObject { ["number"] = seasonNumber, ["episodes"] = seasons[seasonNumber] });
            }

            result.Add(new JsonObject { ["ids"] = ids, ["seasons"] = seasonsArray });
        }

        return result;
    }

    private static string IdsGroupKey(Api.Models.MediaIds ids)
    {
        return string.Join(
            '|',
            ids.Imdb ?? string.Empty,
            ids.Tmdb?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ids.Tvdb?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ids.Trakt?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ids.Mdblist ?? string.Empty);
    }

    private static JsonNode SerializeIds(Api.Models.MediaIds ids)
    {
        return JsonSerializer.SerializeToNode(ids, IdsSerializerOptions)!;
    }

    private static IEnumerable<List<T>> Chunk<T>(List<T> items)
    {
        for (var i = 0; i < items.Count; i += BatchSize)
        {
            yield return items.GetRange(i, Math.Min(BatchSize, items.Count - i));
        }
    }
}
