namespace MdbListSync;

/// <summary>
/// One library item of a title.
/// </summary>
internal sealed class LibraryCopy
{
    /// <summary>Gets what identifies the item; it changes when the file is replaced.</summary>
    public required string Id { get; init; }

    /// <summary>Gets or sets what the library has for it now.</summary>
    public string? Value { get; set; }

    /// <summary>
    /// Gets a value indicating whether it was started and stopped partway. The
    /// server then already moved its date, and may show it as unwatched, but
    /// that is neither a new watch nor an unwatch.
    /// </summary>
    public bool Partial { get; init; }

    /// <summary>Gets when it was last played, also if that isn't a watch.</summary>
    public string? PlayedAt { get; init; }

    /// <summary>
    /// Gets what episodes in one file share: the server has one watched state
    /// and rating for all of them.
    /// </summary>
    public string? Group { get; init; }

    /// <summary>Gets whatever the library adapter needs to change it.</summary>
    public object? Item { get; init; }
}
