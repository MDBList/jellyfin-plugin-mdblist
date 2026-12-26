using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// What connects the shared sync logic to Jellyfin and MDBList. The logic
/// itself is tested by the SyncCore tests.
/// </summary>
public sealed class TwoWaySyncTests : IDisposable
{
    private static readonly DateTime Watched = new(2026, 11, 1, 20, 0, 0, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-sync-" + Guid.NewGuid().ToString("N"));
    private readonly HttpStub _http = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // Jellyfin clears the played flag when a play starts, and counts and dates
    // it then; its own "mark unplayed" resets both
    [Theory]
    [InlineData(true, 1, 0, true, false, true)] // watched
    [InlineData(true, 1, 0, false, false, true)] // marked watched without a date
    [InlineData(true, 2, 6000, true, true, true)] // played with a resume position
    [InlineData(false, 2, 6000, true, true, false)] // stopped partway
    [InlineData(false, 2, 0, true, true, false)] // started just now
    [InlineData(false, 0, 0, false, false, false)] // marked unplayed, or never played
    [InlineData(false, 0, 0, true, false, false)] // the played flag cleared alone
    public void ToTitle_TellsAPlayStoppedPartwayFromAWatch(bool played, int playCount, long position, bool dated, bool partial, bool watched)
    {
        var copy = UserDataLibrary.ToTitle(SyncKind.Watched, Movie(played, playCount, position, dated ? Watched : null)).Copies[0];

        Assert.Equal(partial, copy.Partial);
        Assert.Equal(!watched ? null : dated ? "2026-11-01T20:00:00" : string.Empty, copy.Value);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, null)]
    [InlineData(7.5, "8")]
    [InlineData(10.0, "10")]
    public void ToTitle_RoundsRatings(double? rating, string? value)
    {
        Assert.Equal(value, UserDataLibrary.ToTitle(SyncKind.Ratings, Movie(rating: rating)).Copies[0].Value);
    }

    [Fact]
    public void ToTitle_AReplacedFileIsAnotherCopy()
    {
        var id = Guid.NewGuid();
        var copies = new[] { Watched, Watched.AddTicks(5), Watched.AddDays(1) }
            .Select(created => UserDataLibrary.ToTitle(SyncKind.Watched, new SnapshotItem { Type = "movie", ItemId = id, Ids = new MediaIds { Tmdb = 1 }, DateCreated = created }).Copies[0].Id)
            .ToList();

        Assert.Equal(copies[0], copies[1]);
        Assert.NotEqual(copies[0], copies[2]);
    }

    [Fact]
    public void ToChanges_ReadsTheJournal()
    {
        var ids = new MediaIds { Tmdb = 603 };
        JournalEntry Row(string category, string type, string status, int? rating = null, string? valueAt = null) => new()
        {
            Category = category, ItemType = type, Status = status, Ids = ids, Rating = rating, ValueAt = valueAt, ActionAt = "2026-12-01T10:00:00.123Z",
        };
        JournalEntry[] journal =
        [
            Row("watched", "movie", "active", valueAt: "2026-11-01T20:00:00Z"),
            Row("watched", "movie", "active"),
            Row("watched", "movie", "removed"),
            Row("watched", "show", "active"),
            Row("rated", "movie", "active", rating: 8),
            Row("rated", "movie", "removed"),
        ];

        Assert.Equal(
            [("2026-11-01T20:00:00", "2026-12-01T10:00:00"), ("2026-12-01T10:00:00", "2026-12-01T10:00:00"), (null, "2026-12-01T10:00:00")],
            TwoWaySync.ToChanges(SyncKind.Watched, journal).Select(change => (change.Value, change.At)));
        Assert.Equal(["8", null], TwoWaySync.ToChanges(SyncKind.Ratings, journal).Select(change => change.Value));
    }

    [Fact]
    public async Task Sync_ReadsMdblistAndWritesBothSides()
    {
        var user = new User("test-user", "a", "b");
        var record = Movie(true, 1, 0, Watched);
        var item = new TestMovie { Id = record.ItemId, Name = "A" };
        var env = new FakeJellyfinEnv(user, record.ItemId, item, item);
        env.SetInstanceUserData(item, new UserItemData { Key = "a", Played = true, PlayCount = 1, LastPlayedDate = Watched });
        var other = new SnapshotItem
        {
            Type = "episode", ItemId = Guid.NewGuid(), Ids = new MediaIds { Tvdb = 81189 }, EpisodeIds = new MediaIds { Tvdb = 349232 },
            Season = 1, EpisodeNumber = 1, Played = true, PlayCount = 1, LastPlayedDate = Watched,
        };
        var snapshot = new LibrarySnapshot();
        snapshot.Add(record);
        snapshot.Add(other);
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), env.LibraryManager, env.UserDataManager, NullLogger<TwoWaySync>.Instance);

        // First the full list, which has the movie watched later
        _http.Replies["/sync/watched?"] = """{"movies": [{"last_watched_at": "2026-11-20T20:00:00Z", "movie": {"ids": {"tmdb": 603, "imdb": "tt0133093"}}}], "episodes": []}""";
        var first = await sync.SyncAsync(SyncKind.Watched, user, "t", snapshot, "2026-12-01T00:00:00Z", sync.CreateReads("t"), CancellationToken.None);

        Assert.Equal(new SyncCounts(1, 0, 1, true), first);
        Assert.Equal(new DateTime(2026, 11, 20, 20, 0, 0, DateTimeKind.Utc), env.LastSavedUserData!.LastPlayedDate);
        Assert.Equal(
            """/sync/watched {"shows":[{"ids":{"tvdb":81189},"seasons":[{"number":1,"episodes":[{"number":1,"ids":{"tvdb":349232},"watched_at":"2026-11-01T20:00:00"}]}]}]}""",
            Assert.Single(_http.Posts));

        // Then only what changed: the movie unwatched there
        _http.Replies["/sync/journal?"] = """{"journal": [{"category": "watched", "item_type": "movie", "status": "removed", "action_at": "2026-12-02T10:00:00Z", "ids": {"tmdb": 603}}]}""";
        snapshot = new LibrarySnapshot();
        snapshot.Add(new SnapshotItem
        {
            Type = "movie", ItemId = record.ItemId, Ids = record.Ids, Played = true, PlayCount = 1, LastPlayedDate = env.LastSavedUserData.LastPlayedDate,
        });
        snapshot.Add(other);
        var second = await sync.SyncAsync(SyncKind.Watched, user, "t", snapshot, "2026-12-03T00:00:00Z", sync.CreateReads("t"), CancellationToken.None);

        Assert.Equal(new SyncCounts(0, 0, 1, false), second);
        Assert.False(env.LastSavedUserData.Played);
        Assert.Contains("since=2026-12-01", _http.Gets[^1], StringComparison.Ordinal);
        Assert.Single(_http.Posts);
    }

    [Fact]
    public async Task Sync_AsksAboutAddedTitles()
    {
        // In the order MDBList looks up what it's sent, and by the next id if
        // one isn't found; the full list is read for those not found by any
        var user = new User("test-user", "a", "b");
        var env = new FakeJellyfinEnv(user, Guid.NewGuid(), null, null);
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        await store.SaveSyncStateAsync(user.Id, SyncCategory.Ratings, new StateChanges { SyncedAt = "2026-12-01T00:00:00Z" }, CancellationToken.None);
        var snapshot = new LibrarySnapshot();
        void Add(string type, MediaIds ids, double rating, MediaIds? episodeIds = null, int? episode = null) => snapshot.Add(new SnapshotItem
        {
            Type = type, ItemId = Guid.NewGuid(), Ids = ids, Rating = rating, EpisodeIds = episodeIds, Season = episode is null ? null : 1, EpisodeNumber = episode,
        });
        Add("movie", new MediaIds { Imdb = "tt1", Tmdb = 603 }, 8);
        Add("movie", new MediaIds { Imdb = "tt2", Tmdb = 949 }, 7);
        Add("movie", new MediaIds { Tvdb = 5 }, 5);
        Add("episode", new MediaIds { Tvdb = 81189 }, 6, new MediaIds { Tvdb = 349232 }, 1);
        Add("episode", new MediaIds { Tvdb = 81189 }, 4, null, 2);
        Add("episode", new MediaIds { Tvdb = 81189 }, 3, new MediaIds { Tvdb = 349234 }, 3);
        _http.Replies["/sync/journal?"] = """{"journal": []}""";
        _http.Replies["/sync/ratings?"] = """{"episodes": [{"rating": 4, "rated_at": "2026-11-01T20:00:00Z", "episode": {"season": 1, "number": 2, "show": {"ids": {"tvdb": 81189}}}}, {"rating": 3, "rated_at": "2026-11-01T20:00:00Z", "episode": {"season": 1, "number": 3, "show": {"ids": {"tvdb": 81189}}}}]}""";
        _http.Replies["/sync/state/movie/imdb"] = """{"items": [{"id": "tt1", "watched": false, "last_watched_at": null, "rating": 8, "rated_at": "2026-11-01T20:00:00Z"}], "not_found": ["tt2"]}""";
        _http.Replies["/sync/state/movie/tmdb"] = """{"items": [{"id": "949", "rating": null}]}""";
        _http.Replies["/sync/state/movie/tvdb"] = """{"items": [{"id": "5", "rating": 5}]}""";
        _http.Replies["/sync/state/episode/tvdb"] = """{"items": [], "not_found": ["349232", "349234"]}""";
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), env.LibraryManager, env.UserDataManager, NullLogger<TwoWaySync>.Instance);

        var counts = await sync.SyncAsync(SyncKind.Ratings, user, "t", snapshot, "2026-12-02T00:00:00Z", sync.CreateReads("t"), CancellationToken.None);

        Assert.Equal(new SyncCounts(2, 0, 0, false), counts);
        Assert.Equal(
            [
                """/sync/state/movie/imdb {"ids":["tt1","tt2"]}""",
                """/sync/state/movie/tmdb {"ids":["949"]}""",
                """/sync/state/movie/tvdb {"ids":["5"]}""",
                """/sync/state/episode/tvdb {"ids":["349232","349234"]}""",
                """/sync/ratings {"movies":[{"ids":{"imdb":"tt2","tmdb":949},"rating":7}]}""",
                """/sync/ratings {"shows":[{"ids":{"tvdb":81189},"seasons":[{"number":1,"episodes":[{"number":1,"ids":{"tvdb":349232},"rating":6}]}]}]}""",
            ],
            _http.Posts);
        Assert.False(await sync.HasQueuedAsync(SyncKind.Ratings, user.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ALongListThatFailsHalfway_ChangesNothing_AndIsReadAgain()
    {
        // MDBList has the same rating as the library, but says so on its second
        // page: without that, the library's would be sent
        const string Ids = """ "ids": {"tmdb": 603} """;
        var user = new User("test-user", "a", "b");
        var env = new FakeJellyfinEnv(user, Guid.NewGuid(), null, null);
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), env.LibraryManager, env.UserDataManager, NullLogger<TwoWaySync>.Instance);
        var id = Guid.NewGuid();
        async Task<SyncCounts?> SyncAsync(double rating, string serverTime)
        {
            var snapshot = new LibrarySnapshot();
            snapshot.Add(new SnapshotItem { Type = "movie", ItemId = id, Ids = new MediaIds { Tmdb = 603 }, Rating = rating });
            return await sync.SyncAsync(SyncKind.Ratings, user, "t", snapshot, serverTime, sync.CreateReads("t"), CancellationToken.None);
        }

        async Task FailsThenWorksAsync(double rating, string? before, string serverTime)
        {
            _http.Broken = "cursor=p2";
            await Assert.ThrowsAsync<MDBListApiException>(() => SyncAsync(rating, serverTime));
            Assert.Equal(before, (await store.GetSyncStateAsync(user.Id, SyncCategory.Ratings, CancellationToken.None)).SyncedAt);
            _http.Broken = null;
            Assert.Equal(new SyncCounts(0, 0, 0, before is null), await SyncAsync(rating, serverTime));
            Assert.Equal(serverTime, (await store.GetSyncStateAsync(user.Id, SyncCategory.Ratings, CancellationToken.None)).SyncedAt);
            Assert.Empty(_http.Posts);
        }

        // The full list, of a first sync
        _http.Replies["/sync/ratings?"] = """{"movies": [{"rating": 3, "rated_at": "2026-11-01T20:00:00Z", "movie": {"ids": {"tmdb": 949}}}], "pagination": {"next_cursor": "p2"}}""";
        _http.Replies["/sync/ratings?limit=1000&cursor=p2"] = $$$"""{"movies": [{"rating": 8, "rated_at": "2026-11-01T20:00:00Z", "movie": { {{{Ids}}} }}]}""";
        await FailsThenWorksAsync(8, null, "2026-12-01T00:00:00Z");

        // The changes since
        const string Row = """ "category": "rated", "item_type": "movie", "status": "active" """;
        _http.Replies["/sync/journal?"] = $$$"""{"journal": [{ {{{Row}}}, "rating": 4, "ids": {"tmdb": 949}, "action_at": "2026-12-02T10:00:00Z"}], "pagination": {"next_cursor": "p2"}}""";
        _http.Replies["/sync/journal?limit=1000&cursor=p2"] = $$$"""{"journal": [{ {{{Row}}}, "rating": 5, {{{Ids}}}, "action_at": "2026-12-02T11:00:00Z"}]}""";
        await FailsThenWorksAsync(5, "2026-12-01T00:00:00Z", "2026-12-03T00:00:00Z");
        Assert.Equal(2, _http.Gets.Count(path => path.StartsWith("/sync/journal?limit=1000&since=2026-12-01", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WatchedAndRatings_ShareWhatOneRunReads()
    {
        const string Row = """{"category": "rated", "item_type": "movie", "rating": 8, "ids": {"tmdb": 603}, "action_at": "2026-12-0""";
        _http.Replies["/sync/journal?"] = $$"""{"journal": [{{Row}}1T00:00:00.5Z"}, {{Row}}2T00:00:00.5Z"}]}""";
        _http.Replies["/sync/state/movie/tmdb"] = """{"items": [{"id": "603", "rating": 8}]}""";
        var reads = new SyncReads("t", new MDBListApiClient(_http));

        Assert.Equal(2, (await reads.JournalAsync("2026-12-01T00:00:00Z", CancellationToken.None))!.Count());
        Assert.Single((await reads.JournalAsync("2026-12-02T00:00:00Z", CancellationToken.None))!);
        Assert.Single(_http.Gets);
        await reads.JournalAsync("2026-11-30T00:00:00Z", CancellationToken.None);
        Assert.Equal(2, _http.Gets.Count);

        await reads.StateAsync("movie", "tmdb", ["603"], CancellationToken.None);
        await reads.StateAsync("movie", "tmdb", ["603"], CancellationToken.None);
        await reads.StateAsync("movie", "tmdb", ["949"], CancellationToken.None);
        Assert.Equal(2, _http.Posts.Count);

        // One that goes back too far says nothing about a later one
        _http.Replies["/sync/journal?"] = """{"requires_full_sync": true}""";
        reads = new SyncReads("t", new MDBListApiClient(_http));
        Assert.Null(await reads.JournalAsync("2026-10-01T00:00:00Z", CancellationToken.None));
        Assert.Null(await reads.JournalAsync("2026-10-01T00:00:00Z", CancellationToken.None));
        Assert.Equal(3, _http.Gets.Count);
        await reads.JournalAsync("2026-12-01T00:00:00Z", CancellationToken.None);
        Assert.Equal(4, _http.Gets.Count);
    }

    [Fact]
    public async Task AfterTheDailyLimit_NothingThatCountsIsSentUntilTheUserAsks()
    {
        const string Token = "over-its-limit";
        var client = new MDBListApiClient(_http);
        Task Journal(string token) => client.FetchJournalAsync(token, null, 1000, CancellationToken.None);
        _http.Replies["/sync/journal?"] = """{"journal": []}""";
        _http.Replies["/sync/last_activities"] = """{"server_time": "2026-12-01T00:00:00Z"}""";

        _http.RetryAfter = 40000;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.True((await Assert.ThrowsAsync<MDBListApiException>(() => Journal(Token))).IsRateLimited);
        }

        Assert.Single(_http.Gets);
        Assert.True(MDBListApiClient.IsLimited(Token));

        // Another account isn't held back, nor is what doesn't count
        _http.RetryAfter = null;
        Assert.False(MDBListApiClient.IsLimited("t"));
        await Journal("t");
        await client.FetchLastActivitiesAsync(Token, CancellationToken.None);
        Assert.Equal(3, _http.Gets.Count);

        MDBListApiClient.ForgetLimits();
        await Journal(Token);
        Assert.Equal(4, _http.Gets.Count);
    }

    [Fact]
    public async Task Collection_OnlyPersistsAcceptedAddsAndRemovals()
    {
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var user = Guid.NewGuid();
        var builder = new SyncPayloadBuilder(new MDBListApiClient(_http), store, NullLogger<SyncPayloadBuilder>.Instance);
        var a = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1 } };
        var b = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 2 } };
        _http.Replies["/sync/collection"] = """{"errors":[{"field":"resolution","ids":{"tmdb":1}},{"type":"movie","ids":{"tmdb":2}}]}""";
        Assert.Equal(1, await builder.PushItemsAsync(user, SyncCategory.Collection, "t", "/sync/collection", "collected_at", [a, b], _ => null, CancellationToken.None));
        Assert.Equal("movie:tmdb:1", Assert.Single(await store.GetKnownItemsAsync(user, SyncCategory.Collection, CancellationToken.None)).Key);

        _http.Replies["/sync/collection/remove"] = """{"errors":[{"type":"movie","ids":{"tmdb":1}}]}""";
        Assert.Equal(1, await builder.PushItemsRemoveAsync(user, SyncCategory.Collection, "t", "/sync/collection/remove", [a], CancellationToken.None));
        Assert.Single(await store.GetKnownItemsAsync(user, SyncCategory.Collection, CancellationToken.None));
    }

    [Fact]
    public async Task Collection_RejectedItemIsTriedAgainOnlyByATrustedRun()
    {
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var user = Guid.NewGuid();
        var old = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt2" } };
        var movie = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt2", Tmdb = 2 } };
        await store.MergeKnownItemsAsync(user, SyncCategory.Collection, new Dictionary<string, KnownSyncItem> { ["movie:imdb:tt2"] = old }, [], CancellationToken.None);
        var found = new SnapshotItem { ItemId = default, Type = "movie", Ids = movie.Ids };
        _http.Replies["/sync/collection"] = """{"errors":[{"type":"movie","ids":{"tmdb":2}}]}""";

        // A new builder each time, as Emby makes them
        async Task<List<string>> RunAsync(bool allowRemovals)
        {
            var builder = new SyncPayloadBuilder(new MDBListApiClient(_http), store, NullLogger<SyncPayloadBuilder>.Instance);
            await builder.DiffAndReconcileAsync(
                user,
                SyncCategory.Collection,
                new Dictionary<string, KnownSyncItem> { ["movie:tmdb:2"] = movie },
                items => builder.PushItemsAsync(user, SyncCategory.Collection, "t", "/sync/collection", "collected_at", items, _ => null, CancellationToken.None),
                _ => throw new InvalidOperationException("nothing is gone"),
                valueChanged: null,
                CancellationToken.None,
                allowRemovals,
                findInLibrary: _ => found);
            return (await store.GetKnownItemsAsync(user, SyncCategory.Collection, CancellationToken.None)).Keys.ToList();
        }

        Assert.Equal(["movie:imdb:tt2"], await RunAsync(false));
        Assert.Equal(["movie:imdb:tt2"], await RunAsync(false));
        Assert.Single(_http.Posts);

        await RunAsync(true);
        Assert.Equal(2, _http.Posts.Count);

        // MDBList knows it now
        _http.Replies["/sync/collection"] = "{}";
        Assert.Equal(["movie:imdb:tt2"], await RunAsync(false));
        Assert.Equal(["movie:tmdb:2"], await RunAsync(true));
        Assert.Equal(3, _http.Posts.Count);
    }

    [Fact]
    public async Task PartialWrite_RetriesOnlyRejectedMovieOnceAcrossRestart()
    {
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var userId = Guid.NewGuid();
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), null!, null!, NullLogger<TwoWaySync>.Instance);
        var other = Movie(rating: 6);
        other.Ids.Tmdb = 604;
        var queued = await sync.QueueAsync(SyncKind.Ratings, userId, [Movie(rating: 8), other], true, Watched);
        _http.Replies["/sync/ratings"] = """{"errors":[{"type":"movie","ids":{"tmdb":604},"error":"Movie not found"}]}""";
        await sync.SendAsync(SyncKind.Ratings, userId, "t", queued, CancellationToken.None);

        using var reopened = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var pending = (await reopened.GetSyncStateAsync(userId, SyncCategory.Ratings, CancellationToken.None)).Queue;
        var retry = Assert.Single(pending).Value;
        Assert.True(retry.RejectedOnce);
        Assert.Equal("604", retry.Ids["tmdb"]);
        var next = new TwoWaySync(reopened, new MDBListApiClient(_http), null!, null!, NullLogger<TwoWaySync>.Instance);
        await next.SendAsync(SyncKind.Ratings, userId, "t", [retry], CancellationToken.None);
        Assert.False(await next.HasQueuedAsync(SyncKind.Ratings, userId, CancellationToken.None));
        Assert.DoesNotContain("603", _http.Posts.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public static void MissingEpisode_OnlyRejectsItsOwnNumber()
    {
        var first = new QueuedChange { Type = "episode", Ids = new() { ["tmdb"] = "1" }, Season = 2, Episode = 3 };
        var other = new QueuedChange { Type = "episode", Ids = first.Ids, Season = 2, Episode = 4 };
        var reply = System.Text.Json.Nodes.JsonNode.Parse("""{"not_found":{"episodes":[{"show":{"ids":{"tmdb":1}},"season":2,"number":3}]}}""")!;
        Assert.Same(first, Assert.Single(WriteResult.Rejected(reply.AsObject(), [first, other])));
    }

    [Fact]
    public async Task RapidEdits_QueueInOrderEvenWhenFirstSaveWaits()
    {
        var edits = new Jellyfin.Plugin.MDBList.Events.LiveQueue();
        var user = Guid.NewGuid();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), null!, null!, NullLogger<TwoWaySync>.Instance);
        var first = edits.EnqueueAsync(user, async () =>
        {
            await release.Task;
            return await sync.QueueAsync(SyncKind.Watched, user, [Movie(true, 1, lastPlayed: Watched)], true, Watched);
        });
        var second = edits.EnqueueAsync(user, () => sync.QueueAsync(SyncKind.Watched, user, [Movie()], true, Watched));
        await edits.EnqueueAsync(Guid.NewGuid(), () => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);
        release.SetResult(true);
        var latest = await second.WaitAsync(TimeSpan.FromSeconds(5));
        await sync.SendAsync(SyncKind.Watched, user, "t", await first, CancellationToken.None);
        await sync.SendAsync(SyncKind.Watched, user, "t", latest, CancellationToken.None);
        Assert.StartsWith("/sync/watched/remove ", Assert.Single(_http.Posts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQueuedChange_IsSentOnce()
    {
        using var store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        var userId = Guid.NewGuid();
        var sync = new TwoWaySync(store, new MDBListApiClient(_http), null!, null!, NullLogger<TwoWaySync>.Instance);
        var item = Movie(rating: 8);

        var queued = await sync.QueueAsync(SyncKind.Ratings, userId, [item], false, Watched);
        Assert.True(await sync.HasQueuedAsync(SyncKind.Ratings, userId, CancellationToken.None));
        await sync.SendAsync(SyncKind.Ratings, userId, "t", queued, CancellationToken.None);
        await sync.SendAsync(SyncKind.Ratings, userId, "t", queued, CancellationToken.None);
        Assert.Equal("""/sync/ratings {"movies":[{"ids":{"tmdb":603},"rating":8}]}""", Assert.Single(_http.Posts));

        // Saved again for another reason
        Assert.Empty(await sync.QueueAsync(SyncKind.Ratings, userId, [item], false, Watched));
    }

    private static SnapshotItem Movie(bool played = false, int playCount = 0, long position = 0, DateTime? lastPlayed = null, double? rating = null)
    {
        return new SnapshotItem
        {
            Type = "movie", ItemId = Guid.NewGuid(), Ids = new MediaIds { Tmdb = 603 }, Played = played, PlayCount = playCount,
            PlaybackPositionTicks = position, LastPlayedDate = lastPlayed, Rating = rating,
        };
    }

    private sealed class HttpStub : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string> Replies { get; } = new();

        public List<string> Posts { get; } = [];

        public List<string> Gets { get; } = [];

        public int? RetryAfter { get; set; }

        /// <summary>Gets or sets a part of the address MDBList fails for.</summary>
        public string? Broken { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            var reply = "{}";
            if (request.Method == HttpMethod.Get)
            {
                Gets.Add(path);
                reply = Replies.Where(r => path.StartsWith(r.Key, StringComparison.Ordinal)).MaxBy(r => r.Key.Length).Value;
            }
            else
            {
                Posts.Add($"{path} {await request.Content!.ReadAsStringAsync(cancellationToken)}");
                reply = Replies.GetValueOrDefault(path, reply);
            }

            if (RetryAfter is { } seconds)
            {
                var refusal = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("limit") };
                refusal.Headers.Add("Retry-After", seconds.ToString(CultureInfo.InvariantCulture));
                return refusal;
            }

            if (Broken is not null && path.Contains(Broken, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("down") };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }
}
