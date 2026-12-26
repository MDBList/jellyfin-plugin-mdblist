using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MdbListSync;

/// <summary>
/// A title, with its copies in the library.
/// </summary>
internal sealed class SyncTitle : ITitle
{
    /// <inheritdoc />
    public required string Type { get; init; }

    /// <inheritdoc />
    public required Dictionary<string, string> Ids { get; init; }

    /// <inheritdoc />
    public int? Season { get; init; }

    /// <inheritdoc />
    public int? Episode { get; init; }

    /// <inheritdoc />
    public Dictionary<string, string> EpisodeIds { get; init; } = new();

    /// <summary>Gets the display name, for logging.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the library items with this title.</summary>
    public List<LibraryCopy> Copies { get; init; } = [];

    /// <inheritdoc />
    public override string ToString()
    {
        var numbers = Type == "movie" ? string.Empty : string.Create(CultureInfo.InvariantCulture, $" S{Season}E{Episode}");
        return $"{Type} '{Name}'{numbers} ({string.Join(", ", Ids.Select(id => id.Key + ":" + id.Value))})";
    }
}
