using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Library;
using MdbListSync;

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
    /// Gets or sets when this item was last watched. Up to 1.0.0.24.
    /// </summary>
    public string? WatchedAt { get; set; }

    /// <summary>
    /// Gets or sets the rating. Up to 1.0.0.24.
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
    /// Gets or sets a value indicating whether a watch or rating was cleared in
    /// the library and its removal from MDBList was still to be sent. Up to 1.0.0.24.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemovalPending { get; set; }

    /// <summary>
    /// The item with what it had, as a change of the two-way sync.
    /// </summary>
    /// <param name="syncedAt">When it was last synced.</param>
    /// <returns>The change.</returns>
    internal QueuedChange ToChange(string? syncedAt) => new()
    {
        Type = Type,
        Ids = Ids.ToDictionary(),
        Season = Season,
        Episode = Episode,
        EpisodeIds = EpisodeIds?.ToDictionary() ?? new Dictionary<string, string>(),
        Value = Rating?.ToString(CultureInfo.InvariantCulture) ?? WatchedAt ?? string.Empty,
        At = TitleRules.Date(syncedAt),
    };
}
