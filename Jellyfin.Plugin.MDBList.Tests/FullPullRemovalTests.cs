using System;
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
}
