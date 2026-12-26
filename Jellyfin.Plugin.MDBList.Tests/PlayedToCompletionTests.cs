using System;
using Jellyfin.Plugin.MDBList.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="LiveSyncService.IsPlayedToCompletion"/>, which picks
/// the <c>PlaybackFinished</c> saves whose watch time moves to the finish.
/// </summary>
public class PlayedToCompletionTests
{
    [Fact]
    public void IsPlayedToCompletion_PlayedWithPositionReset_ReturnsTrue()
    {
        Assert.True(LiveSyncService.IsPlayedToCompletion(played: true, positionTicks: 0));
    }

    [Fact]
    public void IsPlayedToCompletion_StoppedPartwayThroughRewatch_ReturnsFalse()
    {
        Assert.False(LiveSyncService.IsPlayedToCompletion(played: true, positionTicks: TimeSpan.FromMinutes(20).Ticks));
    }

    [Fact]
    public void IsPlayedToCompletion_NotPlayed_ReturnsFalse()
    {
        Assert.False(LiveSyncService.IsPlayedToCompletion(played: false, positionTicks: 0));
    }

    [Theory]
    [InlineData(UserDataSaveReason.TogglePlayed, false, true)]
    [InlineData(UserDataSaveReason.PlaybackFinished, true, true)]
    [InlineData(UserDataSaveReason.PlaybackFinished, false, false)] // stopped partway
    [InlineData(UserDataSaveReason.PlaybackStart, false, false)] // clears the played flag
    [InlineData(UserDataSaveReason.UpdateUserData, true, false)]
    public void IsWatchedChange_TellsTheUsersOwnChanges(UserDataSaveReason reason, bool played, bool expected)
    {
        Assert.Equal(expected, LiveSyncService.IsWatchedChange(reason, new UserItemData { Key = "k", Played = played }));
    }

    [Theory]
    [InlineData(UserDataSaveReason.UpdateUserRating, null, true)]
    [InlineData(UserDataSaveReason.UpdateUserData, 5.0, true)] // rated in e.g. Infuse
    [InlineData(UserDataSaveReason.UpdateUserData, 0.0, true)] // un-rated there
    [InlineData(UserDataSaveReason.UpdateUserData, null, false)] // e.g. made a favorite
    [InlineData(UserDataSaveReason.PlaybackFinished, 5.0, false)]
    public void IsRatingSave_TellsWhichCanBeOne(UserDataSaveReason reason, double? rating, bool expected)
    {
        Assert.Equal(expected, LiveSyncService.IsRatingSave(reason, rating));
    }
}
