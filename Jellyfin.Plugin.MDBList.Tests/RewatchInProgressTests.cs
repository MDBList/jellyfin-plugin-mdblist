using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// A title MDBList has as watched that's started again and not finished is
/// neither a new watch (Jellyfin dates a play when it starts) nor an unwatch: the
/// push keeps the watch it last synced.
/// </summary>
public class RewatchInProgressTests
{
    private const string SyncedWatch = "2026-01-01T20:00:00";
    private static readonly DateTime Watched = new(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RewatchStarted = new(2026, 1, 5, 21, 0, 0, DateTimeKind.Utc);

    private static SnapshotItem Movie(bool played, int playCount, DateTime? lastPlayed, long position = 0)
    {
        return new SnapshotItem
        {
            Type = "movie",
            ItemId = Guid.NewGuid(),
            Title = "Movie 77",
            Ids = new MediaIds { Tmdb = 77 },
            Played = played,
            PlayCount = playCount,
            LastPlayedDate = lastPlayed,
            PlaybackPositionTicks = position,
        };
    }

    private static KnownSyncItem Known(string? watchedAt = SyncedWatch)
    {
        return new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 77 }, WatchedAt = watchedAt };
    }

    [Fact]
    public void RewatchStarted_KeepsTheSyncedWatch()
    {
        // Jellyfin clears the played flag when any play starts, and counts and
        // dates the play then (seen on 10.11: Played false, PlayCount 2)
        Assert.True(WatchedSync.IsRewatchInProgress(Movie(false, 2, RewatchStarted), Known()));
    }

    [Fact]
    public void RewatchStoppedPartway_KeepsTheSyncedWatch()
    {
        Assert.True(WatchedSync.IsRewatchInProgress(Movie(false, 2, RewatchStarted, position: 600_000_000), Known()));
    }

    [Fact]
    public void PlayedWithAResumePosition_KeepsTheSyncedWatch()
    {
        Assert.True(WatchedSync.IsRewatchInProgress(Movie(true, 2, RewatchStarted, position: 600_000_000), Known()));
    }

    [Fact]
    public void RewatchFinished_IsANewWatch()
    {
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(true, 2, RewatchStarted), Known()));
    }

    [Fact]
    public void MarkedUnplayed_IsAnUnwatch()
    {
        // "Mark unplayed" resets the play count and the date
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 0, null), Known()));
    }

    [Fact]
    public void PlayedFlagClearedWithoutANewPlay_IsAnUnwatch()
    {
        // e.g. a client that only clears the flag: no play since the synced watch
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 1, Watched), Known()));
    }

    [Fact]
    public void NeverSynced_IsDecidedByThePlayedFlagAlone()
    {
        // A first play stopped partway isn't a watch
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 1, RewatchStarted), known: null));
    }

    [Fact]
    public void CurrentWatchedItems_KeepTheSyncedWatchOfARewatchInProgress()
    {
        var snapshot = new LibrarySnapshot();
        snapshot.AddForTests(Movie(false, 2, RewatchStarted));
        var known = new Dictionary<string, KnownSyncItem> { ["movie:tmdb:77"] = Known() };

        var current = WatchedSync.CurrentWatchedItems(snapshot, known);

        // Unchanged from what was synced: the push neither removes it nor sends a new date
        Assert.Same(known["movie:tmdb:77"], current["movie:tmdb:77"]);
    }

    [Fact]
    public void CurrentWatchedItems_LeaveOutAFirstPlayStoppedPartway()
    {
        var snapshot = new LibrarySnapshot();
        snapshot.AddForTests(Movie(false, 1, RewatchStarted, position: 600_000_000));

        Assert.Empty(WatchedSync.CurrentWatchedItems(snapshot, new Dictionary<string, KnownSyncItem>()));
    }
}
