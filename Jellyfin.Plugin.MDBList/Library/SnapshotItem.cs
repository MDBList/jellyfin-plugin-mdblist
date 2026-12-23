using System;
using Jellyfin.Plugin.MDBList.Api.Models;

namespace Jellyfin.Plugin.MDBList.Library;

/// <summary>
/// One movie or episode row in a <see cref="LibrarySnapshot"/> -- port of
/// the record dict shape in library_snapshot.py.
/// </summary>
public class SnapshotItem
{
    /// <summary>
    /// Gets the item type: "movie" or "episode".
    /// </summary>
    public required string Type { get; init; }

    /// <summary>
    /// Gets the Jellyfin item id.
    /// </summary>
    public required Guid ItemId { get; init; }

    /// <summary>
    /// Gets the item's display title, for logging.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Gets the provider ids to match against: the movie's own ids, or the
    /// parent show's ids for an episode (matches the actual MDBList API
    /// contract, which keys episode rows by show ids + season/episode, not
    /// by any id the episode itself might carry).
    /// </summary>
    public required MediaIds Ids { get; init; }

    /// <summary>
    /// Gets the episode's own provider ids (TVDB/TMDb episode ids), when the
    /// library has them -- sent alongside season/episode numbers so MDBList can
    /// resolve the exact episode even when the library numbers it differently
    /// (TVDB-ordered anime). Null for movies and for the extra numbers of a
    /// multi-episode file.
    /// </summary>
    public MediaIds? EpisodeIds { get; init; }

    /// <summary>
    /// Gets the season number (episodes only).
    /// </summary>
    public int? Season { get; init; }

    /// <summary>
    /// Gets the episode number (episodes only).
    /// </summary>
    public int? EpisodeNumber { get; init; }

    /// <summary>
    /// Gets a value indicating whether this item is marked played.
    /// </summary>
    public bool Played { get; init; }

    /// <summary>
    /// Gets the play count.
    /// </summary>
    public int PlayCount { get; init; }

    /// <summary>
    /// Gets when this item was last played, UTC.
    /// </summary>
    public DateTime? LastPlayedDate { get; init; }

    /// <summary>
    /// Gets the resume position: above 0 when the last play stopped partway.
    /// </summary>
    public long PlaybackPositionTicks { get; init; }

    /// <summary>
    /// Gets the user's rating (0-10), or null if unrated.
    /// </summary>
    public double? Rating { get; init; }

    /// <summary>
    /// Gets when this item was added to the library, UTC -- used as the
    /// "collected at" timestamp for collection sync.
    /// </summary>
    public DateTime DateCreated { get; init; }

    /// <summary>
    /// Gets when this item was last saved -- with <see cref="DateModified"/>,
    /// what MediaInfoReader checks its cache against.
    /// </summary>
    public DateTime DateLastSaved { get; init; }

    /// <summary>
    /// Gets when this item's file last changed.
    /// </summary>
    public DateTime DateModified { get; init; }
}
