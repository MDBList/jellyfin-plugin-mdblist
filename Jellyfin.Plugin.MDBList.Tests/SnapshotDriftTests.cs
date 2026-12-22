using System;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="WatchedSync.HasChangedSince"/>: a pull decides against
/// a library snapshot, and must not write over a watched state the user
/// changed in Jellyfin after it was taken (Emby issue #10).
/// </summary>
public class SnapshotDriftTests
{
    private static readonly DateTime Watched = new(2026, 1, 1, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RemovedOnMdbList = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Rewatched = new(2026, 1, 3, 21, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Unchanged_IsNotDrift()
    {
        var state = new LocalWatchState(true, 1, Watched);

        Assert.False(WatchedSync.HasChangedSince(state, state));
    }

    [Fact]
    public void SubSecondDateDifference_IsNotDrift()
    {
        // MDBList's precision is the second; a storage round trip that drops
        // the fraction mustn't block every write
        var expected = new LocalWatchState(true, 1, Watched.AddMilliseconds(400));
        var current = new LocalWatchState(true, 1, Watched);

        Assert.False(WatchedSync.HasChangedSince(expected, current));
    }

    [Fact]
    public void RewatchedAfterSnapshot_IsDrift_SoAnOlderRemoteRemovalIsSkipped()
    {
        var snapshot = new LocalWatchState(true, 1, Watched);
        var now = new LocalWatchState(true, 2, Rewatched);

        // Against the snapshot the remote removal wins...
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, snapshot.PlayCount, snapshot.LastPlayed, RemovedOnMdbList));

        // ...but the item was re-watched since, so the write is skipped
        Assert.True(WatchedSync.HasChangedSince(snapshot, now));
    }

    [Fact]
    public void UnwatchedAfterSnapshot_IsDrift_SoARemoteWatchIsSkipped()
    {
        // Deciding again on the fresh state would apply the remote watch (an
        // unwatch has no timestamp to win with); skipping keeps the unwatch
        var snapshot = new LocalWatchState(true, 1, Watched);
        var now = new LocalWatchState(false, 0, Watched);

        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, now.PlayCount, now.LastPlayed, RemovedOnMdbList));
        Assert.True(WatchedSync.HasChangedSince(snapshot, now));
    }

    [Fact]
    public void MarkedPlayedAfterSnapshot_IsDrift()
    {
        var snapshot = new LocalWatchState(false, 0, null);
        var now = new LocalWatchState(true, 1, Rewatched);

        Assert.True(WatchedSync.HasChangedSince(snapshot, now));
    }

    [Fact]
    public void PlayedFlagAloneChanged_IsDrift()
    {
        Assert.True(WatchedSync.HasChangedSince(new LocalWatchState(false, 0, Watched), new LocalWatchState(true, 0, Watched)));
    }

    [Fact]
    public void DateAppearedOrCleared_IsDrift()
    {
        Assert.True(WatchedSync.HasChangedSince(new LocalWatchState(true, 1, null), new LocalWatchState(true, 1, Watched)));
        Assert.True(WatchedSync.HasChangedSince(new LocalWatchState(true, 1, Watched), new LocalWatchState(true, 1, null)));
    }

    [Fact]
    public void PullsOwnEarlierWrite_IsTheBaseline_NotDrift()
    {
        // Watched, then unwatched, in one batch: the second entry is checked
        // against the state the first one left, which is what Jellyfin now has
        var afterFirstEntry = new LocalWatchState(true, 1, RemovedOnMdbList);

        Assert.False(WatchedSync.HasChangedSince(afterFirstEntry, new LocalWatchState(true, 1, RemovedOnMdbList)));
    }
}
