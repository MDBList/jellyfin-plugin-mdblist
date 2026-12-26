using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace MdbListSync;

/// <summary>
/// A change made in the library that MDBList doesn't have yet.
/// </summary>
public sealed class QueuedChange : ITitle
{
    /// <summary>Gets "movie" or "episode".</summary>
    public string Type { get; init; } = string.Empty;

    /// <summary>Gets the movie's ids, or the show's for an episode, by provider.</summary>
    public Dictionary<string, string> Ids { get; init; } = new();

    /// <summary>Gets the season number (episodes only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Season { get; init; }

    /// <summary>Gets the episode number (episodes only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Episode { get; init; }

    /// <summary>Gets the episode's own ids, if known.</summary>
    public Dictionary<string, string> EpisodeIds { get; init; } = new();

    /// <summary>Gets the new value, null when cleared: see <see cref="SeenCopy"/>.</summary>
    public string? Value { get; init; }

    /// <summary>Gets when it was changed, UTC.</summary>
    public string At { get; init; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether MDBList rejected this change once.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RejectedOnce { get; set; }

    /// <summary>Gets what it's queued under: a title has one change waiting, the last.</summary>
    [JsonIgnore]
    internal string Key => KeyOf(this);

    internal static string KeyOf(ITitle title)
    {
        // Two files can have the same numbers, but different episodes' ids
        var own = title.EpisodeIds.OrderBy(id => id.Key, System.StringComparer.Ordinal).Select(id => $"|{id.Key}:{id.Value}").FirstOrDefault();
        return TitleRules.Key(title) + own;
    }

    internal static QueuedChange Of(ITitle title, string? value, string at) => new()
    {
        Type = title.Type,
        Ids = new Dictionary<string, string>(title.Ids),
        Season = title.Season,
        Episode = title.Episode,
        EpisodeIds = new Dictionary<string, string>(title.EpisodeIds),
        Value = value,
        At = at,
    };

    internal bool IsSameAs(QueuedChange? other) => other is not null && Value == other.Value && At == other.At;

    internal SyncTitle ToTitle() => new() { Type = Type, Ids = Ids, Season = Season, Episode = Episode, EpisodeIds = EpisodeIds };
}
