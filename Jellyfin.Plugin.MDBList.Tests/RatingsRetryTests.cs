using System.Collections.Generic;
using Jellyfin.Plugin.MDBList.Sync;
using Xunit;
using static Jellyfin.Plugin.MDBList.Tests.PullRetryTests;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// A refused rating is retried alone by the next pull, and no pull writes
/// over a rating changed in Jellyfin and not sent yet.
/// </summary>
public class RatingsRetryTests
{
    [Fact]
    public void PlanRetry_TakesOnlyTheStoredItem()
    {
        var refused = Movie(77);
        var other = Movie(88, rating: 4);
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = new() { LocalRating = 0 } };

        var only = Assert.Single(RatingsSync.PlanRetry(Snapshot(refused, other), Listed((77, 8), (88, 9)), retry));

        Assert.Same(refused, only.Record);
        Assert.Equal(8, only.Rating);
    }

    [Fact]
    public void PlanRetry_SkipsAnItemRatedInJellyfinSince()
    {
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = new() { LocalRating = 0 } };

        Assert.Empty(RatingsSync.PlanRetry(Snapshot(Movie(77, rating: 3)), Listed((77, 8)), retry));
    }

    [Fact]
    public void PlanRetry_ItemNoLongerRatedOnMdbList_IsUnrated()
    {
        var retry = new Dictionary<string, RetryItem> { ["movie:tmdb:77"] = new() { LocalRating = 6 } };

        var only = Assert.Single(RatingsSync.PlanRetry(Snapshot(Movie(77, rating: 6)), Listed(), retry));

        Assert.Equal(0, only.Rating);
    }

    [Theory]
    [InlineData(9, 6, true)] // re-rated in Jellyfin, not pushed yet
    [InlineData(0, 6, true)] // un-rated in Jellyfin, not pushed yet
    [InlineData(7, null, true)] // rated in Jellyfin, never pushed
    [InlineData(6, 6, false)] // unchanged since the last sync
    [InlineData(0, null, false)] // never rated
    public void IsUnsentLocalChange_ComparesWithTheLastSyncedRating(int local, int? synced, bool unsent)
    {
        Assert.Equal(unsent, RatingsSync.IsUnsentLocalChange(local, synced));
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(6, 6.0, false)]
    [InlineData(0, 6.0, true)] // rated during the sync
    [InlineData(6, null, true)] // un-rated during the sync
    public void RatingChangedSince_ComparesWithTheRatingThePullDecidedOn(int expected, double? current, bool changed)
    {
        Assert.Equal(changed, RatingsSync.RatingChangedSince(expected, current));
    }
}
