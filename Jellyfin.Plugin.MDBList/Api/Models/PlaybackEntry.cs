using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MDBList.Api.Models;

/// <summary>
/// One row from GET /sync/playback: a movie or episode paused partway.
/// </summary>
public class PlaybackEntry
{
    /// <summary>
    /// Gets or sets how far it was played, in percent. MDBList sends it as text.
    /// </summary>
    [JsonPropertyName("progress")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public double? Progress { get; set; }

    /// <summary>
    /// Gets or sets when it was paused.
    /// </summary>
    [JsonPropertyName("paused_at")]
    public string? PausedAt { get; set; }

    /// <summary>
    /// Gets or sets the movie, null for an episode.
    /// </summary>
    [JsonPropertyName("movie")]
    public MovieRef? Movie { get; set; }

    /// <summary>
    /// Gets or sets the episode, null for a movie. Its show is in <see cref="Show"/>.
    /// </summary>
    [JsonPropertyName("episode")]
    public EpisodeRef? Episode { get; set; }

    /// <summary>
    /// Gets or sets the episode's show.
    /// </summary>
    [JsonPropertyName("show")]
    public ShowRef? Show { get; set; }
}
