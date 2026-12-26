using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MDBList.Api.Models;

/// <summary>
/// What MDBList has for one title.
/// </summary>
public class SyncStateEntry
{
    /// <summary>
    /// Gets or sets the id it was asked by, as it was sent.
    /// </summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets when it was last watched, null when it wasn't.
    /// </summary>
    [JsonPropertyName("last_watched_at")]
    public string? LastWatchedAt { get; set; }

    /// <summary>
    /// Gets or sets the rating, null when it has none.
    /// </summary>
    [JsonPropertyName("rating")]
    public int? Rating { get; set; }

    /// <summary>
    /// Gets or sets when it was rated.
    /// </summary>
    [JsonPropertyName("rated_at")]
    public string? RatedAt { get; set; }
}
