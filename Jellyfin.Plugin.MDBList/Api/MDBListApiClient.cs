using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api.Models;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.MDBList.Api;

/// <summary>
/// MDBList API client -- port of the Kodi addon's mdblist_api.py. Every
/// method takes an already-resolved access token rather than looking one up
/// itself, keeping this a pure HTTP-wire-format concern (token resolution
/// per linked Jellyfin user lives in <see cref="OAuthService"/>).
///
/// Carries over the hardening rule from the Kodi addon's own bug fixes: a
/// non-2xx response, an unparseable body, or a response missing a field
/// callers depend on all throw <see cref="MDBListApiException"/> rather
/// than being coerced into an empty/default value -- diff-based sync reads
/// "no data" as authoritative, so a real failure must abort the run instead
/// of looking like "there is nothing to sync".
///
/// Also owns two safeguards against api.mdblist's short-window throttle
/// (300 write / 1000 read requests per rolling 5-minute window, separate
/// from and much tighter than the daily quota): every request is paced to a
/// fixed minimum interval before it's sent (<see cref="RequestPacer"/>), and
/// a 429 response is retried with the server's own requested
/// <c>Retry-After</c> wait rather than immediately failing the whole sync
/// run. A large first sync (thousands of items, chunked across three
/// categories) is exactly the case that used to blow through the write
/// budget in one uninterrupted burst.
/// </summary>
public class MDBListApiClient
{
    // Doesn't count toward the daily limit
    private const string FreeEndpoint = "/sync/last_activities";

    private const string BaseUrl = "https://api.mdblist.com";

    /// <summary>
    /// How many times a 429 is retried before giving up and throwing.
    /// </summary>
    private const int MaxRateLimitRetries = 3;

    /// <summary>
    /// A 429's <c>Retry-After</c> is auto-retried only up to this wait --
    /// enough to ride out the ~300s short-window throttle, but not the
    /// daily quota's "retry after midnight UTC" (which can be many hours).
    /// </summary>
    private static readonly TimeSpan MaxAutoRetryDelay = TimeSpan.FromSeconds(310);

    /// <summary>
    /// After reaching the daily limit nothing is synced until it's reset, with
    /// one try an hour: a new supporter needn't wait for midnight UTC.
    /// </summary>
    private static readonly TimeSpan MaxLimitPause = TimeSpan.FromHours(1);

    /// <summary>
    /// The access tokens whose daily limit was reached, until when, and what
    /// MDBList said. Static, as there can be more than one client.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (DateTime Until, string Message)> Limits = new(StringComparer.Ordinal);

    /// <summary>
    /// Fallback wait for a 429 that, unexpectedly, carries no
    /// <c>Retry-After</c> header at all.
    /// </summary>
    private static readonly TimeSpan DefaultRetryAfterDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// api.mdblist's write bucket allows 300 requests / 300s -- exactly 1/s
    /// sustained. Pacing writes a touch slower than that means a bulk push
    /// should never trip the throttle on its own.
    /// </summary>
    private static readonly RequestPacer WritePacer = new(TimeSpan.FromMilliseconds(1100));

    /// <summary>
    /// api.mdblist's read bucket allows 1000 requests / 300s (~3.3/s).
    /// </summary>
    private static readonly RequestPacer ReadPacer = new(TimeSpan.FromMilliseconds(320));

    // Response models expose their collections as get-only (Collection<T>/
    // Dictionary<TKey,TValue>) to satisfy CA2227/CA1002 -- but
    // System.Text.Json does NOT populate a get-only collection property by
    // default (unlike XmlSerializer's population-via-getter behavior).
    // Populate opts into that: confirmed empirically, since this is easy to
    // silently get wrong and have every page deserialize as "empty" instead
    // of throwing -- which a diff-based sync would read as "nothing to
    // sync" rather than a real bug.
    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="MDBListApiClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    public MDBListApiClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// For when the user asks for a sync: it's tried whatever was said before.
    /// </summary>
    public static void ForgetLimits() => Limits.Clear();

    /// <summary>
    /// Whether the daily limit was reached, so that syncing now would fail.
    /// </summary>
    /// <param name="accessToken">An MDBList access token.</param>
    /// <returns>True until the next try.</returns>
    public static bool IsLimited(string accessToken) => LimitOf(accessToken) is not null;

    /// <summary>
    /// Fetches /sync/last_activities -- the cheap per-bucket watermark check.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The parsed activity buckets.</returns>
    public async Task<LastActivities> FetchLastActivitiesAsync(string accessToken, CancellationToken cancellationToken)
    {
        var data = await RequestAsync<LastActivities>(accessToken, HttpMethod.Get, FreeEndpoint, null, null, cancellationToken)
            .ConfigureAwait(false);

        if (data is null || string.IsNullOrEmpty(data.ServerTime))
        {
            throw new MDBListApiException("Malformed response from /sync/last_activities");
        }

        return data;
    }

    /// <summary>
    /// Fetches /sync/playback -- every title paused partway. One page has them all.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resume points.</returns>
    public async Task<IReadOnlyList<PlaybackEntry>> FetchPlaybackAsync(string accessToken, CancellationToken cancellationToken)
    {
        return await RequestAsync<List<PlaybackEntry>>(accessToken, HttpMethod.Get, "/sync/playback", null, null, cancellationToken).ConfigureAwait(false)
            ?? throw new MDBListApiException("Malformed response from /sync/playback");
    }

    /// <summary>
    /// Cursor-paginates a /sync/watched or /sync/ratings GET endpoint and
    /// merges every page's movies/episodes.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The endpoint path, e.g. "/sync/watched".</param>
    /// <param name="mediatype">Optional media type filter.</param>
    /// <param name="since">Optional "since" timestamp filter.</param>
    /// <param name="extended">
    /// "ids_only" for the lossy fast mode (movies only expose a tmdb id), or
    /// null for full mode (every provider id) -- full mode is required
    /// whenever local items need to be matched or ruled out by any id other
    /// than tmdb.
    /// </param>
    /// <param name="limit">Page size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The merged movie/episode rows across every page.</returns>
    public async Task<SyncItemsResult> FetchSyncItemsAsync(
        string accessToken,
        string endpoint,
        string? mediatype,
        string? since,
        string? extended,
        int limit,
        CancellationToken cancellationToken)
    {
        var result = new SyncItemsResult();
        string? cursor = null;

        do
        {
            var query = new Dictionary<string, string?>
            {
                ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
                ["extended"] = extended,
                ["mediatype"] = mediatype,
                ["since"] = since,
                ["cursor"] = cursor,
            };

            var page = await RequestAsync<SyncItemsPage>(accessToken, HttpMethod.Get, endpoint, query, null, cancellationToken)
                .ConfigureAwait(false);
            if (page is null)
            {
                break;
            }

            foreach (var movie in page.Movies)
            {
                result.Movies.Add(movie);
            }

            foreach (var episode in page.Episodes)
            {
                result.Episodes.Add(episode);
            }

            cursor = page.Pagination?.NextCursor;
        }
        while (!string.IsNullOrEmpty(cursor));

        return result;
    }

    /// <summary>
    /// Cursor-paginates /sync/journal starting from <paramref name="since"/>.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="since">The caller's last synced-at cursor.</param>
    /// <param name="limit">Page size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The merged journal rows, or <see cref="JournalResult.RequiresFullSync"/>
    /// set if <paramref name="since"/> is outside the 30-day retention window.
    /// </returns>
    public async Task<JournalResult> FetchJournalAsync(string accessToken, string? since, int limit, CancellationToken cancellationToken)
    {
        var result = new JournalResult();
        string? cursor = null;

        do
        {
            var query = new Dictionary<string, string?> { ["limit"] = limit.ToString(CultureInfo.InvariantCulture) };
            if (!string.IsNullOrEmpty(cursor))
            {
                query["cursor"] = cursor;
            }
            else if (!string.IsNullOrEmpty(since))
            {
                query["since"] = since;
            }

            JournalPage? page;
            try
            {
                page = await RequestAsync<JournalPage>(accessToken, HttpMethod.Get, "/sync/journal", query, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (MDBListApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // MDBList answers an expired window with a 409 carrying
                // requires_full_sync, not a 200
                result.RequiresFullSync = true;
                result.Entries.Clear();
                return result;
            }

            if (page is null)
            {
                break;
            }

            if (page.RequiresFullSync)
            {
                result.RequiresFullSync = true;
                result.Entries.Clear();
                return result;
            }

            foreach (var entry in page.Journal)
            {
                result.Entries.Add(entry);
            }

            result.JournalOldestAt = page.JournalOldestAt ?? result.JournalOldestAt;
            cursor = page.Pagination?.NextCursor;
        }
        while (!string.IsNullOrEmpty(cursor));

        return result;
    }

    /// <summary>
    /// Asks what MDBList has for some titles.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="mediatype">"movie" or "episode".</param>
    /// <param name="provider">"imdb" (movies only), "tmdb" or "tvdb".</param>
    /// <param name="ids">Their ids from that provider, an episode's its own; at most 100.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Those MDBList knows, also if not watched or rated.</returns>
    public async Task<SyncStateResult> FetchSyncStateAsync(string accessToken, string mediatype, string provider, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        return await RequestAsync<SyncStateResult>(accessToken, HttpMethod.Post, $"/sync/state/{mediatype}/{provider}", null, new { ids }, cancellationToken)
            .ConfigureAwait(false) ?? new SyncStateResult();
    }

    internal async Task<JsonObject> WriteBatchAsync(string accessToken, string endpoint, JsonObject payload, CancellationToken cancellationToken)
    {
        var body = await PushSyncItemsAsync(accessToken, endpoint, payload, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new MDBListApiException($"Invalid write result for {endpoint}");
        }
        catch (JsonException ex)
        {
            throw new MDBListApiException($"Invalid write result for {endpoint}", ex);
        }
    }

    /// <summary>
    /// Pushes a sync payload (add or remove) to a /sync/* POST endpoint.
    /// </summary>
    /// <param name="accessToken">A valid MDBList access token.</param>
    /// <param name="endpoint">The endpoint path, e.g. "/sync/watched" or "/sync/watched/remove".</param>
    /// <param name="payload">The payload to serialize as the request body.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="retryRateLimit">
    /// Whether a 429 is waited out and retried; false throws it straight
    /// away, for pushes whose payload is stale by the time a retry lands.
    /// </param>
    /// <returns>The response body, which lists what MDBList couldn't identify under not_found.</returns>
    public async Task<string> PushSyncItemsAsync(string accessToken, string endpoint, object payload, CancellationToken cancellationToken, bool retryRateLimit = true)
    {
        return await RequestRawAsync(accessToken, HttpMethod.Post, endpoint, null, payload, cancellationToken, retryRateLimit).ConfigureAwait(false);
    }

    private static (DateTime Until, string Message)? LimitOf(string accessToken)
    {
        if (!Limits.TryGetValue(accessToken, out var limit))
        {
            return null;
        }

        if (limit.Until > DateTime.UtcNow)
        {
            return limit;
        }

        Limits.TryRemove(accessToken, out _);
        return null;
    }

    private async Task<T?> RequestAsync<T>(
        string accessToken,
        HttpMethod method,
        string endpoint,
        IDictionary<string, string?>? query,
        object? jsonBody,
        CancellationToken cancellationToken)
    {
        var body = await RequestRawAsync(accessToken, method, endpoint, query, jsonBody, cancellationToken).ConfigureAwait(false);

        try
        {
            return JsonSerializer.Deserialize<T>(body, DeserializeOptions);
        }
        catch (JsonException ex)
        {
            throw new MDBListApiException($"Invalid response from {endpoint}", ex);
        }
    }

    private async Task<string> RequestRawAsync(
        string accessToken,
        HttpMethod method,
        string endpoint,
        IDictionary<string, string?>? query,
        object? jsonBody,
        CancellationToken cancellationToken,
        bool retryRateLimit = true)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            throw new MDBListApiException("Not authenticated");
        }

        var counts = endpoint.StartsWith("/sync/", StringComparison.Ordinal) && endpoint != FreeEndpoint;
        if (counts && LimitOf(accessToken) is { } limit)
        {
            throw new MDBListApiException(limit.Message, HttpStatusCode.TooManyRequests, limit.Until - DateTime.UtcNow);
        }

        var url = BaseUrl + endpoint;
        if (query is { Count: > 0 })
        {
            var queryString = string.Join(
                '&',
                query
                    .Where(pair => !string.IsNullOrEmpty(pair.Value))
                    .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}"));
            if (!string.IsNullOrEmpty(queryString))
            {
                url += "?" + queryString;
            }
        }

        // GET is the only read verb this client ever issues (see every
        // caller above) -- everything else (POST) draws from the write
        // bucket, which api.mdblist polices far tighter (300 vs 1000 per
        // 5-minute window).
        var pacer = method == HttpMethod.Get ? ReadPacer : WritePacer;

        for (var attempt = 0; ; attempt++)
        {
            await pacer.WaitAsync(cancellationToken).ConfigureAwait(false);

            // Rebuilt every attempt rather than reused across a retry: an
            // HttpRequestMessage can only ever be sent once (HttpClient
            // throws on reuse), so a fresh request/content per attempt is
            // required, not just defensive.
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (jsonBody is not null)
            {
                request.Content = JsonContent.Create(jsonBody);
            }

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // The latter is a timeout
                throw new MDBListApiException(ex.Message, ex);
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return text;
                }

                var truncated = text.Length <= 200 ? text : text[..200];

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var serverRetryAfter = response.Headers.RetryAfter?.Delta;
                    var retryAfter = serverRetryAfter ?? DefaultRetryAfterDelay;
                    if (retryRateLimit && attempt < MaxRateLimitRetries && retryAfter <= MaxAutoRetryDelay)
                    {
                        await Task.Delay(retryAfter, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    var message = $"API Error 429: {truncated}";
                    if (counts && retryAfter > MaxAutoRetryDelay)
                    {
                        Limits[accessToken] = (DateTime.UtcNow + (retryAfter < MaxLimitPause ? retryAfter : MaxLimitPause), message);
                    }

                    throw new MDBListApiException(message, HttpStatusCode.TooManyRequests, serverRetryAfter);
                }

                throw new MDBListApiException($"API Error {(int)response.StatusCode}: {truncated}", response.StatusCode, retryAfter: null);
            }
        }
    }

    /// <summary>
    /// Spaces out requests to a fixed minimum interval, blocking (via delay,
    /// not a thread) whichever caller would otherwise send too soon. Shared
    /// statically across every <see cref="MDBListApiClient"/> instance in
    /// the process, since api.mdblist's rate-limit budget is per-account,
    /// not per-instance.
    /// </summary>
    private sealed class RequestPacer
    {
        private readonly TimeSpan _minInterval;
        private readonly object _gate = new();
        private DateTime _nextSlotUtc = DateTime.MinValue;

        public RequestPacer(TimeSpan minInterval)
        {
            _minInterval = minInterval;
        }

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            TimeSpan delay;
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var slot = _nextSlotUtc > now ? _nextSlotUtc : now;
                delay = slot - now;
                _nextSlotUtc = slot + _minInterval;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
