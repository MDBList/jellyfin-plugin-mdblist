using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// A full watched pull unwatches only titles MDBList's list really doesn't
/// have: not a second library entry of a listed title, matched by another id.
/// </summary>
public class FullPullRemovalTests
{
    [Fact]
    public void SecondEntryOfAListedTitle_IsListed()
    {
        var data = new SyncItemsResult();
        data.Movies.Add(new SyncMovieEntry { Movie = new MovieRef { Ids = new MediaIds { Tmdb = 77, Imdb = "tt0209144" } } });
        var keys = WatchedSync.RemoteIndexKeys(data);

        var byImdb = new SnapshotItem { Type = "movie", ItemId = Guid.NewGuid(), Ids = new MediaIds { Imdb = "tt0209144" } };
        var gone = new SnapshotItem { Type = "movie", ItemId = Guid.NewGuid(), Ids = new MediaIds { Tmdb = 99 } };

        Assert.True(WatchedSync.IsListedRemotely(byImdb, keys));
        Assert.False(WatchedSync.IsListedRemotely(gone, keys));
    }

    [Fact]
    public void EpisodeListedUnderAnotherShowId_IsListed()
    {
        var data = new SyncItemsResult();
        data.Episodes.Add(new SyncEpisodeEntry
        {
            Episode = new EpisodeRef { Season = 1, Number = 2, Show = new ShowRef { Ids = new MediaIds { Tmdb = 1396, Tvdb = 81189 } } },
        });
        var keys = WatchedSync.RemoteIndexKeys(data);

        var byTvdb = new SnapshotItem { Type = "episode", ItemId = Guid.NewGuid(), Ids = new MediaIds { Tvdb = 81189 }, Season = 1, EpisodeNumber = 2 };
        var otherEpisode = new SnapshotItem { Type = "episode", ItemId = Guid.NewGuid(), Ids = new MediaIds { Tvdb = 81189 }, Season = 1, EpisodeNumber = 3 };

        Assert.True(WatchedSync.IsListedRemotely(byTvdb, keys));
        Assert.False(WatchedSync.IsListedRemotely(otherEpisode, keys));
    }

    [Fact]
    public void NotFoundKeys_MatchesMoviesByAnySharedId()
    {
        KnownSyncItem[] chunk =
        [
            new() { Type = "movie", Ids = new MediaIds { Tmdb = 555 } },
            new() { Type = "movie", Ids = new MediaIds { Tmdb = 77 } },
        ];

        var keys = SyncPayloadBuilder.NotFoundKeys("""{"not_found": {"movies": [{"ids": {"tmdb": 555}}]}}""", chunk);

        Assert.Equal(["movie:tmdb:555"], keys.ToList());
    }

    [Fact]
    public void NotFoundKeys_MatchesEpisodesByShowSeasonAndNumber()
    {
        KnownSyncItem[] chunk =
        [
            new() { Type = "episode", Ids = new MediaIds { Tvdb = 1 }, Season = 1, Episode = 2 },
            new() { Type = "episode", Ids = new MediaIds { Tvdb = 1 }, Season = 1, Episode = 3 },
            new() { Type = "episode", Ids = new MediaIds { Tvdb = 9 }, Season = 2, Episode = 1 },
        ];
        const string Body = """
            {"not_found": {
              "episodes": [{"season": 1, "number": 2, "show": {"ids": {"tvdb": 1}}}],
              "shows": [{"ids": {"tvdb": "9"}}]
            }}
            """;

        var keys = SyncPayloadBuilder.NotFoundKeys(Body, chunk);

        Assert.Equal(["episode:tvdb:1:1:2", "episode:tvdb:9:2:1"], keys.OrderBy(k => k, StringComparer.Ordinal).ToList());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"updated": {"movies": 1}}""")]
    public void NotFoundKeys_WithoutNotFound_IsEmpty(string body)
    {
        Assert.Empty(SyncPayloadBuilder.NotFoundKeys(body, [new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1 } }]));
    }

    [Fact]
    public async Task Unmatched_RoundTripsThroughTheStateFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mdblist-unmatched-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(directory, "sync_state.json");
            var userId = Guid.NewGuid();
            await SyncStateStore.ForFile(path).UpdateUnmatchedAsync(userId, SyncCategory.Watched, ["movie:tmdb:555", "movie:tmdb:77"], [], CancellationToken.None);
            await SyncStateStore.ForFile(path).UpdateUnmatchedAsync(userId, SyncCategory.Watched, [], ["movie:tmdb:77"], CancellationToken.None);

            var unmatched = await SyncStateStore.ForFile(path).GetUnmatchedAsync(userId, SyncCategory.Watched, CancellationToken.None);

            Assert.Equal(["movie:tmdb:555"], unmatched.ToList());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
