using System;
using Jellyfin.Plugin.MDBList.Events;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="PlaybackScrobbleService.IsSeek"/>, which lets a seek
/// through the 15-minute floor on periodic progress pushes.
/// </summary>
public class SeekDetectionTests
{
    private static readonly DateTime SentAt = new(2026, 10, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void IsSeek_SteadyPlayback_ReturnsFalse()
    {
        var position = TimeSpan.FromMinutes(10).Ticks;
        Assert.False(PlaybackScrobbleService.IsSeek(position, SentAt, position + TimeSpan.FromMinutes(5).Ticks, SentAt.AddMinutes(5)));
    }

    [Fact]
    public void IsSeek_SmallDrift_ReturnsFalse()
    {
        var position = TimeSpan.FromMinutes(10).Ticks;
        Assert.False(PlaybackScrobbleService.IsSeek(position, SentAt, position + TimeSpan.FromSeconds(280).Ticks, SentAt.AddMinutes(5)));
    }

    [Fact]
    public void IsSeek_JumpForward_ReturnsTrue()
    {
        var position = TimeSpan.FromMinutes(10).Ticks;
        Assert.True(PlaybackScrobbleService.IsSeek(position, SentAt, TimeSpan.FromMinutes(85).Ticks, SentAt.AddSeconds(20)));
    }

    [Fact]
    public void IsSeek_JumpBack_ReturnsTrue()
    {
        var position = TimeSpan.FromMinutes(40).Ticks;
        Assert.True(PlaybackScrobbleService.IsSeek(position, SentAt, TimeSpan.FromMinutes(5).Ticks, SentAt.AddSeconds(20)));
    }

    [Fact]
    public void IsSeek_MissingPosition_ReturnsFalse()
    {
        Assert.False(PlaybackScrobbleService.IsSeek(null, SentAt, TimeSpan.FromMinutes(5).Ticks, SentAt.AddSeconds(20)));
        Assert.False(PlaybackScrobbleService.IsSeek(TimeSpan.FromMinutes(5).Ticks, SentAt, null, SentAt.AddSeconds(20)));
    }

    [Fact]
    public void SeekHold_SkippingThroughAVideo_IsOneSeek()
    {
        var hold = new SeekHold();
        var sent = 0;
        var now = SentAt;
        void Tick(double seconds) => sent += hold.IsOver(TimeSpan.FromSeconds(seconds).Ticks, now = now.AddSeconds(1)) ? 1 : 0;

        // Skipping every second or two, then playing on
        foreach (var position in new double[] { 600, 601, 640, 670, 671, 700, 660 })
        {
            Tick(position);
        }

        Assert.Equal(0, sent);
        Tick(661);
        Tick(662);
        Assert.Equal(0, sent);
        Tick(663);
        Assert.Equal(1, sent);

        // The next one is held again, also after one that was dropped
        Tick(1200);
        hold.Drop();
        Tick(1203);
        Tick(1204);
        Tick(1205);
        Assert.Equal(1, sent);
        Tick(1206);
        Assert.Equal(2, sent);
    }
}
