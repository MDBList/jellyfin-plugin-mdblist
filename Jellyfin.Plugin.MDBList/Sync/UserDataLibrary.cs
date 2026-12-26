using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Library;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Jellyfin's library, as the two-way sync sees and changes it. For one sync.
/// </summary>
internal sealed class UserDataLibrary : ISyncLibrary
{
    private readonly SyncKind _kind;
    private readonly User _user;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger _logger;

    // Each item's state as this sync left it
    private readonly Dictionary<Guid, WatchState> _written = new();

    public UserDataLibrary(SyncKind kind, User user, ILibraryManager libraryManager, IUserDataManager userDataManager, ILogger logger)
    {
        _kind = kind;
        _user = user;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// A library item as a title with one copy.
    /// </summary>
    /// <param name="kind">What to read of it.</param>
    /// <param name="item">The item.</param>
    /// <returns>The title.</returns>
    public static SyncTitle ToTitle(SyncKind kind, SnapshotItem item)
    {
        var playedAt = TitleRules.Date(item.LastPlayedDate);
        var watched = kind == SyncKind.Watched;
        return new SyncTitle
        {
            Type = item.Type,
            Ids = item.Ids.ToDictionary(),
            Season = item.Season,
            Episode = item.EpisodeNumber,
            EpisodeIds = item.EpisodeIds?.ToDictionary() ?? new Dictionary<string, string>(),
            Name = item.Title,
            Copies =
            [
                new LibraryCopy
                {
                    // Not the id alone: a file replaced at the same path keeps it
                    Id = string.Create(CultureInfo.InvariantCulture, $"{item.ItemId:N}|{item.DateCreated.Ticks / TimeSpan.TicksPerSecond}"),
                    Value = watched ? (item.Played ? playedAt ?? string.Empty : null) : ToRating(item.Rating),

                    // Jellyfin clears the played flag whenever a play starts,
                    // and counts and dates the play then. Its own "mark
                    // unplayed" resets both.
                    Partial = watched && item.PlayCount > 0 && playedAt is not null && (!item.Played || item.PlaybackPositionTicks > 0),
                    PlayedAt = playedAt,
                    Group = item.Type == "episode" ? item.ItemId.ToString("N") : null,
                    Item = item,
                },
            ],
        };
    }

    /// <inheritdoc />
    public bool TryChange(SyncTitle title, LibraryCopy copy, string? value, out string? stored)
    {
        stored = null;
        var record = (SnapshotItem)copy.Item!;
        var item = UserDataWriter.RetrieveFreshItem(_libraryManager, record.ItemId);
        if (item is null)
        {
            _logger.LogDebug("MDBList Sync: skipped {Title} - no longer in the library", title);
            return false;
        }

        // GetUserData can hand back Jellyfin's cached instance: what's changed
        // on it is put back if the save fails, or the cache would show it
        var data = _userDataManager.GetUserData(_user, item) ?? new UserItemData { Key = item.GetUserDataKeys().First() };
        var (played, playCount, lastPlayed, rating, position) = (data.Played, data.PlayCount, data.LastPlayedDate, data.Rating, data.PlaybackPositionTicks);

        // The decision was made on what the library had then: a change made
        // since is newer, and the next sync decides again. Narrows the window
        // to this read and the save below; doesn't close it.
        var changed = _kind == SyncKind.Ratings
            ? ToRating(rating) != copy.Value
            : new WatchState(played, playCount, TitleRules.Date(lastPlayed)) != _written.GetValueOrDefault(record.ItemId, WatchState.Of(record));
        if (changed)
        {
            _logger.LogDebug("MDBList Sync: skipped {Title} - changed in Jellyfin during this sync", title);
            return false;
        }

        if (_kind == SyncKind.Ratings)
        {
            // Unrated is null: 0 would read back as a rating
            data.Rating = value is null ? null : double.Parse(value, CultureInfo.InvariantCulture);
        }
        else
        {
            data.Played = value is not null;
            data.PlayCount = value is null ? 0 : Math.Max(playCount, 1);

            // Never moved back: an item played partway since the watch keeps
            // that date, and an unwatched one its last
            if (TitleRules.ParseDate(value) is { } watchedAt && !(lastPlayed > watchedAt))
            {
                data.LastPlayedDate = watchedAt;

                // Finished elsewhere: nothing left to continue here
                data.PlaybackPositionTicks = 0;
            }
        }

        if (!UserDataWriter.TrySave(_userDataManager, _logger, _user, item, data))
        {
            (data.Played, data.PlayCount, data.LastPlayedDate, data.Rating, data.PlaybackPositionTicks) = (played, playCount, lastPlayed, rating, position);
            return false;
        }

        if (_kind == SyncKind.Ratings)
        {
            stored = value;
            return true;
        }

        // As Jellyfin stored it, so the next sync sees nothing new
        data = _userDataManager.GetUserData(_user, item) ?? data;
        var date = TitleRules.Date(data.LastPlayedDate);
        _written[record.ItemId] = new WatchState(data.Played, data.PlayCount, date);
        stored = value is null ? null : date ?? string.Empty;
        return true;
    }

    private static string? ToRating(double? rating)
    {
        var rounded = (int)Math.Round(rating ?? 0, MidpointRounding.AwayFromZero);
        return rounded > 0 ? rounded.ToString(CultureInfo.InvariantCulture) : null;
    }

    private readonly record struct WatchState(bool Played, int PlayCount, string? LastPlayed)
    {
        public static WatchState Of(SnapshotItem item) => new(item.Played, item.PlayCount, TitleRules.Date(item.LastPlayedDate));
    }
}
