using System.Collections.Generic;

namespace MdbListSync;

/// <summary>
/// What identifies a movie or an episode.
/// </summary>
internal interface ITitle
{
    /// <summary>Gets "movie" or "episode".</summary>
    string Type { get; }

    /// <summary>Gets the movie's ids, or the show's for an episode, by provider.</summary>
    Dictionary<string, string> Ids { get; }

    /// <summary>Gets the season number (episodes only).</summary>
    int? Season { get; }

    /// <summary>Gets the episode number (episodes only).</summary>
    int? Episode { get; }

    /// <summary>Gets the episode's own ids, if known.</summary>
    Dictionary<string, string> EpisodeIds { get; }
}
