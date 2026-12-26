using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Sync;
using MdbListSync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// State saved by 1.0.0.24 and earlier carries over, so nothing is sent again
/// and what was still to be done is.
/// </summary>
public sealed class OlderStateTests : IDisposable
{
    private const string Watched = """{"Type": "movie", "Ids": {"tmdb": 603, "imdb": "tt0133093"}, "WatchedAt": "2026-11-01T20:00:00"}""";
    private const string SyncedAt = "2026-11-30T00:00:00Z";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-older-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();

    private string FilePath => Path.Combine(_directory, "sync_state.json");

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)] // An older version put back after a newer one had saved the state
    public async Task KnownItems_BecomeItemsSeen(int schemaVersion)
    {
        using var store = await StoreAsync(schemaVersion: schemaVersion, categories: $$"""
            "Watched": {"SyncedAt": "{{SyncedAt}}", "RetryItems": {"a": {"Unwatch": true} }, "Unmatched": ["b"], "KnownItems": {"movie:tmdb:603": {{Watched}} } },
            "Ratings": {"SyncedAt": "{{SyncedAt}}", "KnownItems": {"episode:tmdb:1396:1:2":
                {"Type": "episode", "Ids": {"tmdb": 1396}, "EpisodeIds": {"tvdb": 349235}, "Season": 1, "Episode": 2, "Rating": 7} } },
            "Collection": {"KnownItems": {"movie:tmdb:603": {"Type": "movie", "Ids": {"tmdb": 603}, "CollectedAt": "2026-10-01T00:00:00"} } }
            """);

        var (watched, queue, syncedAt) = await store.GetSyncStateAsync(_userId, SyncCategory.Watched, CancellationToken.None);
        Assert.Equal(("movie:tmdb:603", new SeenCopy("movie:tmdb:603", "2026-11-01T20:00:00")), (Assert.Single(watched).Key, Assert.Single(watched).Value));
        Assert.Empty(queue);
        Assert.Equal(SyncedAt, syncedAt);

        var (ratings, _, _) = await store.GetSyncStateAsync(_userId, SyncCategory.Ratings, CancellationToken.None);
        Assert.Equal(new SeenCopy("episode:tmdb:1396:1:2", "7"), Assert.Single(ratings).Value);

        Assert.Single(await store.GetKnownItemsAsync(_userId, SyncCategory.Collection, CancellationToken.None));
    }

    [Fact]
    public async Task ARemovalStillToBeSent_IsQueued()
    {
        using var store = await StoreAsync($$"""
            "Watched": {"SyncedAt": "{{SyncedAt}}", "KnownItems": {"movie:tmdb:603": {{Watched[..^1]}}, "RemovalPending": true} } }
            """);

        var (_, queue, _) = await store.GetSyncStateAsync(_userId, SyncCategory.Watched, CancellationToken.None);

        var change = Assert.Single(queue).Value;
        Assert.Equal((null, "2026-11-30T00:00:00", "tt0133093"), (change.Value, change.At, change.Ids["imdb"]));
    }

    [Theory]
    [InlineData(15, 15)]
    [InlineData(16, 0)] // held back by the older version: likely a library that wasn't read right
    public async Task ManyRemovalsHeldBack_AreNotQueued(int removals, int queued)
    {
        var items = Enumerable.Range(1, 40).Select(n => $$"""
            "movie:tmdb:{{n}}": {"Type": "movie", "Ids": {"tmdb": {{n}}}, "WatchedAt": "2026-11-01T20:00:00", "RemovalPending": {{(n <= removals ? "true" : "false")}}}
            """);
        using var store = await StoreAsync($$"""
            "Watched": {"SyncedAt": "{{SyncedAt}}", "KnownItems": { {{string.Join(',', items)}} } }
            """);

        var (seen, queue, _) = await store.GetSyncStateAsync(_userId, SyncCategory.Watched, CancellationToken.None);

        Assert.Equal((40, queued), (seen.Count, queue.Count));
    }

    [Fact]
    public async Task TheNewState_IsSavedAndNotConvertedAgain()
    {
        var change = new QueuedChange { Type = "movie", Ids = new() { ["tmdb"] = "949" }, Value = "2026-11-02T20:00:00", At = "2026-11-02T20:00:01" };
        using (var store = await StoreAsync($$"""
            "Watched": {"SyncedAt": "{{SyncedAt}}", "KnownItems": {"movie:tmdb:603": {{Watched}} } }
            """))
        {
            var changes = new StateChanges { Queued = [change], Seen = { ["a"] = new SeenCopy("movie:tmdb:949", null, true, true) } };
            await store.SaveSyncStateAsync(_userId, SyncCategory.Watched, changes, CancellationToken.None);
        }

        using var reloaded = SyncStateStore.ForFile(FilePath);
        var (seen, queue, syncedAt) = await reloaded.GetSyncStateAsync(_userId, SyncCategory.Watched, CancellationToken.None);

        Assert.Equal(["a", "movie:tmdb:603"], seen.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new SeenCopy("movie:tmdb:949", null, true, true), seen["a"]);
        Assert.True(change.IsSameAs(Assert.Single(queue).Value));
        Assert.Equal(SyncedAt, syncedAt);
    }

    private async Task<SyncStateStore> StoreAsync(string categories, int schemaVersion = 1)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, $$"""{"SchemaVersion": {{schemaVersion}}, "Users": {"{{_userId}}": { {{categories}} } } }""");
        return SyncStateStore.ForFile(FilePath);
    }
}
