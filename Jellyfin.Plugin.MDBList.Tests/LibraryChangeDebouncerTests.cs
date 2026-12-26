using System;
using Jellyfin.Plugin.MDBList.Events;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// When a library change is synced.
/// </summary>
public class LibraryChangeDebouncerTests
{
    [Theory]
    [InlineData(null, 10)] // the first one, once it's quiet
    [InlineData(600, 600)] // right after a sync: with the others of the next 10 minutes
    [InlineData(300, 300)]
    [InlineData(4, 10)]
    [InlineData(-60, 10)]
    public void AChange_WaitsForQuietAndTheInterval(int? secondsToNext, int expected)
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var next = secondsToNext is { } seconds ? now.AddSeconds(seconds) : DateTime.MinValue;
        Assert.Equal(TimeSpan.FromSeconds(expected), LibraryChangeDebouncer.DelayUntil(next, now));
    }
}
