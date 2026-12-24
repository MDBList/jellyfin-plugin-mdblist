using System.Collections.Generic;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// The last-pushed identity + value for one item in a category's
/// known-items bucket -- port of the item dicts in sync_state.py. Storing
/// the full identity (not just a lookup key) means a removal payload can
/// still be built even after the item has left the Jellyfin library
/// snapshot entirely (e.g. the file was deleted, not just marked unwatched).
/// </summary>
public class KnownSyncItem
{
    /// <summary>
    /// Gets or sets the item type: "movie" or "episode".
    /// </summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the movie's own ids, or the parent show's ids for an episode.
    /// </summary>
    public MediaIds Ids { get; set; } = new();

    /// <summary>
    /// Gets or sets the episode's own provider ids (see
    /// <see cref="Library.SnapshotItem.EpisodeIds"/>); pushed as the nested
    /// episode's "ids" so MDBList resolves it by id before by number.
    /// </summary>
    public MediaIds? EpisodeIds { get; set; }

    /// <summary>
    /// Gets or sets the season number (episodes only).
    /// </summary>
    public int? Season { get; set; }

    /// <summary>
    /// Gets or sets the episode number (episodes only).
    /// </summary>
    public int? Episode { get; set; }

    /// <summary>
    /// Gets or sets when this item was last watched (watched category only).
    /// </summary>
    public string? WatchedAt { get; set; }

    /// <summary>
    /// Gets or sets the rating (ratings category only).
    /// </summary>
    public int? Rating { get; set; }

    /// <summary>
    /// Gets or sets when this item was collected (collection category only).
    /// </summary>
    public string? CollectedAt { get; set; }

    /// <summary>
    /// Gets or sets the media info of the item's versions (collection category
    /// only), stored so a quality change re-pushes the item. Null in state
    /// written before media info existed, which re-pushes it once.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MediaCopy>? Copies { get; set; }

    /// <summary>
    /// Gets or sets when the item was first found gone from the library (UTC,
    /// ISO 8601), or null while it's there. Watched and ratings only: MDBList
    /// keeps such an item, and it isn't sent again if it returns unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MissingSince { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the item was seen in the library
    /// unwatched/unrated, and its removal from MDBList is still to be sent --
    /// also if its file is deleted first. Watched and ratings only.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemovalPending { get; set; }

    /// <summary>
    /// Copies the item with other library marks; stored items are shared, so
    /// they're never changed in place.
    /// </summary>
    /// <param name="missingSince">See <see cref="MissingSince"/>.</param>
    /// <param name="removalPending">See <see cref="RemovalPending"/>.</param>
    /// <returns>The copy.</returns>
    internal KnownSyncItem WithMarks(string? missingSince, bool removalPending)
    {
        var copy = (KnownSyncItem)MemberwiseClone();
        copy.MissingSince = missingSince;
        copy.RemovalPending = removalPending;
        return copy;
    }
}
