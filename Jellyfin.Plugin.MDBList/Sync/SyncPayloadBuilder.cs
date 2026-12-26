using System;
using System.Collections.Concurrent;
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
using MdbListSync;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Makes MDBList's collection match the library -- port of sync_payload.py.
/// Unlike a watch or rating, which stay when a file is deleted (see
/// <see cref="TwoWaySync"/>), an item gone from the library is a removal here.
/// </summary>
public class SyncPayloadBuilder
{
    private const int BatchSize = 100;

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

    // Additions MDBList rejected. Not sent again after every library scan, only
    // by a run that may remove (daily or "Sync now"). Static, as Emby makes
    // more than one of this class; a restart tries them once more.
    private static readonly ConcurrentDictionary<(Guid UserId, SyncCategory Category, string Key), bool> _rejected = new();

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
    /// Pushes a batch of items with a value field (collected_at).
    /// Persists each chunk's known-items state immediately after it pushes
    /// successfully, so a later chunk's failure doesn't undo already-pushed
    /// progress -- see <see cref="SyncStateStore.MergeKnownItemsAsync"/>.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="category">The sync category, for persisting progress.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The push endpoint, e.g. "/sync/collection".</param>
    /// <param name="fieldName">The wire field name for the value, e.g. "collected_at".</param>
    /// <param name="items">The items to push.</param>
    /// <param name="getValue">Extracts the value to send for one item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="addFields">Optional: adds further fields to an item's entry (e.g. collection media info).</param>
    /// <returns>The number of rejected items.</returns>
    public async Task<int> PushItemsAsync(
        Guid userId,
        SyncCategory category,
        string accessToken,
        string endpoint,
        string fieldName,
        IReadOnlyCollection<KnownSyncItem> items,
        Func<KnownSyncItem, JsonNode?> getValue,
        CancellationToken cancellationToken,
        Action<KnownSyncItem, JsonObject>? addFields = null)
    {
        var skipped = 0;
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

            var reply = await _apiClient.WriteBatchAsync(accessToken, endpoint, new JsonObject { ["movies"] = movies }, cancellationToken).ConfigureAwait(false);
            var accepted = Accepted(batch, reply);
            await PersistPushedChunkAsync(userId, category, accepted, cancellationToken).ConfigureAwait(false);
            RememberRejected(userId, category, batch.Except(accepted));
            skipped += batch.Count - accepted.Count;
        }

        var episodeEntries = items.Where(item => item.Type == "episode").ToList();
        foreach (var batch in Chunk(episodeEntries))
        {
            var shows = BuildShowsPayload(batch, fieldName, getValue, addFields);
            var reply = await _apiClient.WriteBatchAsync(accessToken, endpoint, new JsonObject { ["shows"] = shows }, cancellationToken).ConfigureAwait(false);
            var accepted = Accepted(batch, reply);
            await PersistPushedChunkAsync(userId, category, accepted, cancellationToken).ConfigureAwait(false);
            RememberRejected(userId, category, batch.Except(accepted));
            skipped += batch.Count - accepted.Count;
        }

        return skipped;
    }

    /// <summary>
    /// Pushes a batch of items to a "/remove" endpoint -- identity only, no
    /// value field. Persists each chunk's removal immediately after it
    /// pushes successfully -- see <see cref="PushItemsAsync"/>.
    /// </summary>
    /// <param name="userId">The Jellyfin user.</param>
    /// <param name="category">The sync category, for persisting progress.</param>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The removal endpoint, e.g. "/sync/collection/remove".</param>
    /// <param name="items">The items to remove.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rejected items.</returns>
    public async Task<int> PushItemsRemoveAsync(
        Guid userId,
        SyncCategory category,
        string accessToken,
        string endpoint,
        IReadOnlyCollection<KnownSyncItem> items,
        CancellationToken cancellationToken)
    {
        var skipped = 0;
        var movieEntries = items.Where(item => item.Type == "movie").ToList();
        foreach (var batch in Chunk(movieEntries))
        {
            var movies = new JsonArray();
            foreach (var item in batch)
            {
                movies.Add(new JsonObject { ["ids"] = SerializeIds(item.Ids) });
            }

            var reply = await _apiClient.WriteBatchAsync(accessToken, endpoint, new JsonObject { ["movies"] = movies }, cancellationToken).ConfigureAwait(false);
            var accepted = Accepted(batch, reply);
            await PersistRemovedChunkAsync(userId, category, accepted, cancellationToken).ConfigureAwait(false);
            skipped += batch.Count - accepted.Count;
        }

        var episodeEntries = items.Where(item => item.Type == "episode").ToList();
        foreach (var batch in Chunk(episodeEntries))
        {
            var shows = BuildShowsPayload(batch, fieldName: null, getValue: null);
            var reply = await _apiClient.WriteBatchAsync(accessToken, endpoint, new JsonObject { ["shows"] = shows }, cancellationToken).ConfigureAwait(false);
            var accepted = Accepted(batch, reply);
            await PersistRemovedChunkAsync(userId, category, accepted, cancellationToken).ConfigureAwait(false);
            skipped += batch.Count - accepted.Count;
        }

        return skipped;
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

    private List<KnownSyncItem> Accepted(IEnumerable<KnownSyncItem> batch, JsonObject reply)
    {
        var titles = batch.ToDictionary(item => item.ToChange(null));
        // An invalid optional media field does not reject membership.
        if (reply["errors"] is JsonArray errors)
        {
            for (var i = errors.Count - 1; i >= 0; i--)
            {
                if (errors[i] is JsonObject error && error["field"] is not null)
                {
                    _logger.LogWarning("MDBList rejected collection media field {Field}", error["field"]!.ToString());
                    errors.RemoveAt(i);
                }
            }
        }

        var rejected = WriteResult.Rejected(reply, titles.Keys);
        foreach (var title in rejected)
        {
            _logger.LogWarning("MDBList collection write rejected for {Key}", title.Key);
        }

        return titles.Where(pair => !rejected.Contains(pair.Key)).Select(pair => pair.Value).ToList();
    }

    private static void RememberRejected(Guid userId, SyncCategory category, IEnumerable<KnownSyncItem> items)
    {
        foreach (var key in items.Select(CanonicalKeyOf).OfType<string>())
        {
            _rejected[(userId, category, key)] = true;
        }
    }

    private async Task PersistPushedChunkAsync(Guid userId, SyncCategory category, IReadOnlyCollection<KnownSyncItem> chunk, CancellationToken cancellationToken)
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
    /// <see cref="TitleRules.RemovalLimit"/> is skipped and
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
    /// <returns>How many items were pushed as added/removed/skipped.</returns>
    public async Task<PushResult> DiffAndReconcileAsync(
        Guid userId,
        SyncCategory category,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<IReadOnlyCollection<KnownSyncItem>, Task<int>> pushAdd,
        Func<IReadOnlyCollection<KnownSyncItem>, Task<int>> pushRemove,
        Func<KnownSyncItem, KnownSyncItem, bool>? valueChanged,
        CancellationToken cancellationToken,
        bool allowRemovals = false,
        Func<KnownSyncItem, bool>? isPhantom = null,
        Func<KnownSyncItem, SnapshotItem?>? findInLibrary = null)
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
        if (allowRemovals)
        {
            foreach (var rejected in _rejected.Keys.Where(rejected => rejected.UserId == userId && rejected.Category == category))
            {
                _rejected.TryRemove(rejected, out _);
            }
        }

        var waiting = false;
        foreach (var (key, item) in currentItems)
        {
            if (_rejected.ContainsKey((userId, category, key)))
            {
                waiting = true;
                continue;
            }

            if (!known.TryGetValue(key, out var knownItem) || (valueChanged?.Invoke(knownItem, item) ?? false))
            {
                toAdd.Add(item);
            }
        }

        var (toRemove, rekeyed) = SplitGone(known, currentItems, findInLibrary);
        var threshold = TitleRules.RemovalLimit(known.Count);

        var rejectedAdd = toAdd.Count == 0 ? 0 : await pushAdd(toAdd).ConfigureAwait(false);
        if (rekeyed.Count > 0 && rejectedAdd == 0 && !waiting)
        {
            // Only now that the new keys are recorded: a failed push must
            // leave one of them known, or a later removal would be lost
            await _stateStore.MergeKnownItemsAsync(userId, category, new Dictionary<string, KnownSyncItem>(), rekeyed, cancellationToken)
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
            else if (currentItems.Count == 0 && known.Count > threshold)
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
                    known.Count,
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
                    known.Count,
                    threshold);
            }
            else
            {
                skippedRemove = await pushRemove(toRemove).ConfigureAwait(false);
                pushedRemove = toRemove.Count - skippedRemove;
            }
        }

        return new PushResult { PushedAdd = toAdd.Count - rejectedAdd, PushedRemove = pushedRemove, SkippedRemove = skippedRemove, SkippedAdd = rejectedAdd };
    }

    /// <summary>
    /// Splits the remembered items that aren't current anymore into those to
    /// remove from MDBList and those the library now has under another key.
    /// </summary>
    /// <param name="known">The remembered items.</param>
    /// <param name="currentItems">The current state.</param>
    /// <param name="findInLibrary">Looks up a remembered item in the library by any of its ids.</param>
    /// <returns>The items to remove, and the old keys to forget.</returns>
    internal static (List<KnownSyncItem> ToRemove, List<string> Rekeyed) SplitGone(
        IReadOnlyDictionary<string, KnownSyncItem> known,
        IReadOnlyDictionary<string, KnownSyncItem> currentItems,
        Func<KnownSyncItem, SnapshotItem?>? findInLibrary)
    {
        var toRemove = new List<KnownSyncItem>();
        var rekeyed = new List<string>();
        foreach (var (key, item) in known)
        {
            if (currentItems.ContainsKey(key))
            {
                continue;
            }

            var match = findInLibrary?.Invoke(item);
            if (match is not null && IsSameTitle(item, match)
                && LibraryKeyOf(match) is { } libraryKey && currentItems.ContainsKey(libraryKey))
            {
                rekeyed.Add(key);
            }
            else
            {
                toRemove.Add(item);
            }
        }

        return (toRemove, rekeyed);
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
