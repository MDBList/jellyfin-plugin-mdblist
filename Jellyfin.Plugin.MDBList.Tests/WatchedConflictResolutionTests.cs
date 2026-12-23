using System;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="WatchedSync.ShouldApplyRemoteWatched"/>, the
/// last-write-wins matrix behind pull-side conflict resolution: local newer
/// / remote newer / exact tie / missing timestamps, crossed with add vs
/// remove.
/// </summary>
public class WatchedConflictResolutionTests
{
    private static readonly DateTime Earlier = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Add_RemoteNewerThanLocal_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Earlier, remoteTs: Later));
    }

    [Fact]
    public void Add_LocalNewerThanRemote_DoesNotApply()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Add_ExactTie_RemoteWins()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void Add_LocalNotYetWatched_AlwaysApplies()
    {
        // Not watched here: no local watch to conflict with, whatever localTs
        // holds -- e.g. a play started after the remote watch and stopped
        // partway, which Jellyfin counts and dates but doesn't mark played
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: false, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_ItemPlayedPartwayOnly_IsAlreadyUnwatched()
    {
        // A partial play leaves a play count and a newer date, but nothing to unwatch
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: false, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void LaterOf_TakesTheNewerDate()
    {
        Assert.Equal(Later, WatchedSync.LaterOf(Later, Earlier));
        Assert.Equal(Later, WatchedSync.LaterOf(Earlier, Later));
        Assert.Equal(Later, WatchedSync.LaterOf(null, Later));
        Assert.Equal(Earlier, WatchedSync.LaterOf(Earlier, null));
        Assert.Null(WatchedSync.LaterOf(null, null));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "2026-01-01")]
    [InlineData("2026-01-01", null)]
    public void Add_MissingTimestampOnEitherSide_Applies(string? localTsRaw, string? remoteTsRaw)
    {
        var localTs = localTsRaw is null ? (DateTime?)null : DateTime.Parse(localTsRaw, System.Globalization.CultureInfo.InvariantCulture);
        var remoteTs = remoteTsRaw is null ? (DateTime?)null : DateTime.Parse(remoteTsRaw, System.Globalization.CultureInfo.InvariantCulture);

        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs, remoteTs));
    }

    [Fact]
    public void Remove_RemoteNewerThanLocal_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: Later));
    }

    [Fact]
    public void Remove_LocalNewerThanRemote_DoesNotApply()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_ExactTie_RemoteWins()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_AlreadyUnwatchedLocally_IsNoOp()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: false, localTs: null, remoteTs: Later));
    }

    [Fact]
    public void Remove_MissingRemoteTimestamp_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: null));
    }

    [Fact]
    public void AlreadyWatchedAt_SameSecond_IsNoOp()
    {
        Assert.True(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: Earlier.AddMilliseconds(400), remoteTs: Earlier));
    }

    [Fact]
    public void AlreadyWatchedAt_DifferentTimestamp_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: Earlier, remoteTs: Earlier.AddSeconds(1)));
    }

    [Fact]
    public void AlreadyWatchedAt_NotWatchedLocally_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: false, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void AlreadyWatchedAt_MissingTimestamp_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: null, remoteTs: Earlier));
    }
}
