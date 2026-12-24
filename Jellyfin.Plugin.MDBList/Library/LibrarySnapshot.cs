using System;
using System.Collections.Generic;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.MDBList.Library;

/// <summary>
/// A full local-library snapshot, indexed by every provider id a movie
/// carries (or a parent show carries, for episodes) -- port of
/// library_snapshot.py's build_snapshot(). Read-only: builds no writes, only
/// a snapshot to match remote sync state against.
/// </summary>
public class LibrarySnapshot
{
    private readonly Dictionary<string, SnapshotItem> _movieIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SnapshotItem> _episodeIndex = new(StringComparer.Ordinal);
    private readonly List<SnapshotItem> _movies = [];
    private readonly List<SnapshotItem> _episodes = [];
    private readonly List<string> _suspectEpisodeRanges = [];

    // Highest local episode number per show-id + season, under every
    // provider id the show carries -- see IsImplausibleEpisode.
    private readonly Dictionary<string, int> _seasonMaxEpisode = new(StringComparer.Ordinal);

    /// <summary>
    /// The widest multi-episode range a single file may cover. Real
    /// multi-episode files span a handful of numbers; anything wider is a
    /// misparsed file name (e.g. "S01E06-E4079526") and would otherwise
    /// expand into millions of phantom episodes on every sync.
    /// </summary>
    internal const int MaxEpisodeRangeSpan = 10;

    /// <summary>
    /// Gets every movie in the snapshot, whether or not it mapped to any
    /// provider id (unmappable movies are counted in
    /// <see cref="UnmappableMovieCount"/> but not included here, since
    /// nothing can be matched against them).
    /// </summary>
    public IReadOnlyList<SnapshotItem> Movies => _movies;

    /// <summary>
    /// Gets every episode in the snapshot.
    /// </summary>
    public IReadOnlyList<SnapshotItem> Episodes => _episodes;

    /// <summary>
    /// Gets the count of movies skipped for lacking any usable provider id.
    /// </summary>
    public int UnmappableMovieCount { get; private set; }

    /// <summary>
    /// Gets the count of episodes skipped for lacking a parent show with a
    /// usable provider id, or a season/episode number.
    /// </summary>
    public int UnmappableEpisodeCount { get; private set; }

    /// <summary>
    /// Gets a description of each episode file whose IndexNumberEnd was
    /// implausible (before IndexNumber, or more than
    /// <see cref="MaxEpisodeRangeSpan"/> past it) and was treated as a single
    /// episode instead.
    /// </summary>
    public IReadOnlyList<string> SuspectEpisodeRanges => _suspectEpisodeRanges;

    /// <summary>
    /// Whether a remembered episode could not have come from any real file in
    /// this library: its show and season are here, but its number lies more
    /// than <see cref="MaxEpisodeRangeSpan"/> past the season's highest local
    /// episode. Such entries were left in sync state by older versions that
    /// expanded misparsed multi-episode ranges (e.g. "S01E06-E4079526") into
    /// millions of phantom episodes. A show or season not in the library at
    /// all is never judged implausible -- there is nothing to compare against.
    /// </summary>
    /// <param name="showIds">The parent show's ids.</param>
    /// <param name="season">The season number.</param>
    /// <param name="episode">The episode number.</param>
    /// <returns>True when the episode can only be a leftover phantom.</returns>
    internal bool IsImplausibleEpisode(Api.Models.MediaIds showIds, int? season, int? episode)
    {
        if (season is null || episode is null)
        {
            return false;
        }

        int? max = null;
        foreach (var key in ItemKeys.AllEpisodeIndexKeys(showIds, season, 0))
        {
            if (_seasonMaxEpisode.TryGetValue(SeasonKey(key), out var value) && (max is null || value > max))
            {
                max = value;
            }
        }

        return max is not null && (long)episode.Value - max.Value > MaxEpisodeRangeSpan;
    }

    /// <summary>
    /// Records that the library holds episode <paramref name="number"/> of a
    /// show's season, for <see cref="IsImplausibleEpisode"/>.
    /// </summary>
    /// <param name="showIds">The parent show's ids.</param>
    /// <param name="season">The season number.</param>
    /// <param name="number">The episode number.</param>
    internal void RegisterSeasonEpisode(Api.Models.MediaIds showIds, int? season, int number)
    {
        foreach (var key in ItemKeys.AllEpisodeIndexKeys(showIds, season, 0))
        {
            var seasonKey = SeasonKey(key);
            if (!_seasonMaxEpisode.TryGetValue(seasonKey, out var current) || number > current)
            {
                _seasonMaxEpisode[seasonKey] = number;
            }
        }
    }

    // AllEpisodeIndexKeys yields "{provider}:{id}:{season}:{episode}"; drop
    // the trailing episode part to get a per-season key.
    private static string SeasonKey(string episodeIndexKey)
    {
        return episodeIndexKey.Substring(0, episodeIndexKey.LastIndexOf(':'));
    }

    /// <summary>
    /// Resolves the last episode number a file covers. A missing, backwards
    /// or implausibly wide IndexNumberEnd collapses to the start number.
    /// </summary>
    /// <param name="startNumber">The file's IndexNumber.</param>
    /// <param name="indexNumberEnd">The file's IndexNumberEnd, if any.</param>
    /// <returns>The last episode number to register, and whether the given end was rejected.</returns>
    internal static (int EndNumber, bool Rejected) ResolveEpisodeRangeEnd(int startNumber, int? indexNumberEnd)
    {
        if (indexNumberEnd is not { } end || end == startNumber)
        {
            return (startNumber, false);
        }

        if (end < startNumber || (long)end - startNumber > MaxEpisodeRangeSpan)
        {
            return (startNumber, true);
        }

        return (end, false);
    }

    /// <summary>
    /// Builds a snapshot of one Jellyfin user's movie and episode library.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="user">The Jellyfin user whose watched/rating state to read.</param>
    /// <returns>The built snapshot.</returns>
    public static LibrarySnapshot Build(ILibraryManager libraryManager, IUserDataManager userDataManager, User user)
    {
        var snapshot = new LibrarySnapshot();
        snapshot.AddMovies(libraryManager, userDataManager, user);
        snapshot.AddEpisodes(libraryManager, userDataManager, user);
        return snapshot;
    }

    /// <summary>
    /// Looks up a movie by any id it carries.
    /// </summary>
    /// <param name="ids">The ids to match against.</param>
    /// <returns>The matched item, or null.</returns>
    public SnapshotItem? FindMovie(Api.Models.MediaIds ids)
    {
        return ItemKeys.FindMovieMatch(_movieIndex, ids);
    }

    /// <summary>
    /// Looks up an episode by its own ids first, falling back to its parent
    /// show's ids plus season/episode number.
    /// </summary>
    /// <param name="showIds">The parent show's ids.</param>
    /// <param name="season">The season number.</param>
    /// <param name="episode">The episode number.</param>
    /// <param name="episodeIds">The episode's own ids, if the remote entry carries any.</param>
    /// <returns>The matched item, or null.</returns>
    public SnapshotItem? FindEpisode(Api.Models.MediaIds showIds, int? season, int? episode, Api.Models.MediaIds? episodeIds)
    {
        return ItemKeys.FindEpisodeMatch(_episodeIndex, showIds, season, episode, episodeIds);
    }

    /// <summary>
    /// Looks up an item remembered in sync state.
    /// </summary>
    /// <param name="item">The remembered item.</param>
    /// <returns>The matched item, or null if it's no longer in the library.</returns>
    internal SnapshotItem? Find(Sync.KnownSyncItem item)
    {
        return item.Type == "movie"
            ? FindMovie(item.Ids)
            : FindEpisode(item.Ids, item.Season, item.Episode, item.EpisodeIds);
    }

    /// <summary>
    /// Adds one item, indexed by its ids -- for tests, which can't build a
    /// snapshot from a live library.
    /// </summary>
    /// <param name="record">The item.</param>
    internal void AddForTests(SnapshotItem record)
    {
        if (record.Type == "movie")
        {
            _movies.Add(record);
            foreach (var key in ItemKeys.AllMovieIndexKeys(record.Ids))
            {
                _movieIndex[key] = record;
            }

            return;
        }

        _episodes.Add(record);
        foreach (var key in ItemKeys.AllEpisodeIndexKeys(record.Ids, record.Season, record.EpisodeNumber))
        {
            _episodeIndex[key] = record;
        }

        if (record.EpisodeIds is not null)
        {
            foreach (var key in ItemKeys.AllEpisodeIdIndexKeys(record.EpisodeIds))
            {
                _episodeIndex[key] = record;
            }
        }
    }

    private void AddMovies(ILibraryManager libraryManager, IUserDataManager userDataManager, User user)
    {
        var query = new InternalItemsQuery
        {
            User = user,
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            IsVirtualItem = false,
        };

        foreach (var item in libraryManager.GetItemList(query))
        {
            var ids = MediaIdMapper.MapMovieIds(item.ProviderIds);
            if (ids.IsEmpty)
            {
                UnmappableMovieCount++;
                continue;
            }

            var userData = userDataManager.GetUserData(user, item);
            var record = new SnapshotItem
            {
                Type = "movie",
                ItemId = item.Id,
                Title = item.Name,
                Ids = ids,
                Played = userData?.Played ?? false,
                PlayCount = userData?.PlayCount ?? 0,
                LastPlayedDate = userData?.LastPlayedDate,
                PlaybackPositionTicks = userData?.PlaybackPositionTicks ?? 0,
                Rating = userData?.Rating,
                DateCreated = item.DateCreated,
                DateLastSaved = item.DateLastSaved,
                DateModified = item.DateModified,
            };

            _movies.Add(record);
            foreach (var key in ItemKeys.AllMovieIndexKeys(ids))
            {
                _movieIndex[key] = record;
            }
        }
    }

    private void AddEpisodes(ILibraryManager libraryManager, IUserDataManager userDataManager, User user)
    {
        var query = new InternalItemsQuery
        {
            User = user,
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
        };

        foreach (var item in libraryManager.GetItemList(query))
        {
            if (item is not Episode episode || episode.Series is null
                || episode.ParentIndexNumber is null || episode.IndexNumber is null)
            {
                UnmappableEpisodeCount++;
                continue;
            }

            var showIds = MediaIdMapper.MapShowIds(episode.Series.ProviderIds);
            if (showIds.IsEmpty)
            {
                UnmappableEpisodeCount++;
                continue;
            }

            var userData = userDataManager.GetUserData(user, episode);
            var season = episode.ParentIndexNumber;
            var startNumber = episode.IndexNumber.Value;

            // The file's own provider ids (if any) describe one specific
            // episode, even when IndexNumberEnd below covers a range (a
            // multi-episode file) -- only meaningful for the first number
            // in that range, not indexed per-number like the show-id keys.
            var episodeIds = MediaIdMapper.MapShowIds(episode.ProviderIds);

            // A multi-episode file (IndexNumberEnd set) covers a numeric
            // range -- register one record per number so each syncs
            // independently, matching how MDBList tracks watched/rated
            // state per episode number, not per file.
            // A misparsed name can set an absurd end (seen: 6-4,079,526), so
            // an implausible range falls back to a single episode.
            var (endNumber, rangeRejected) = ResolveEpisodeRangeEnd(startNumber, episode.IndexNumberEnd);
            if (rangeRejected)
            {
                _suspectEpisodeRanges.Add(
                    $"'{episode.Series.Name}' S{season}E{startNumber}-E{episode.IndexNumberEnd} ('{episode.Name}', {episode.Path})");
            }

            RegisterSeasonEpisode(showIds, season, endNumber);

            for (var number = startNumber; number <= endNumber; number++)
            {
                var record = new SnapshotItem
                {
                    Type = "episode",
                    ItemId = episode.Id,
                    Title = episode.Name,
                    Ids = showIds,
                    EpisodeIds = number == startNumber && !episodeIds.IsEmpty ? episodeIds : null,
                    Season = season,
                    EpisodeNumber = number,
                    Played = userData?.Played ?? false,
                    PlayCount = userData?.PlayCount ?? 0,
                    LastPlayedDate = userData?.LastPlayedDate,
                    PlaybackPositionTicks = userData?.PlaybackPositionTicks ?? 0,
                    Rating = userData?.Rating,
                    DateCreated = episode.DateCreated,
                    DateLastSaved = episode.DateLastSaved,
                    DateModified = episode.DateModified,
                };

                _episodes.Add(record);
                foreach (var key in ItemKeys.AllEpisodeIndexKeys(showIds, season, number))
                {
                    _episodeIndex[key] = record;
                }

                if (number == startNumber && !episodeIds.IsEmpty)
                {
                    foreach (var key in ItemKeys.AllEpisodeIdIndexKeys(episodeIds))
                    {
                        _episodeIndex[key] = record;
                    }
                }
            }
        }
    }
}
