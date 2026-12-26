namespace MdbListSync;

/// <summary>
/// The media server's library, for one user and kind.
/// </summary>
internal interface ISyncLibrary
{
    /// <summary>
    /// Gives an item a value, unless it was changed in the library since it
    /// was read. When it fails, the next sync tries again.
    /// </summary>
    /// <param name="title">The title, for logging.</param>
    /// <param name="copy">The item.</param>
    /// <param name="value">The value, null to clear it.</param>
    /// <param name="stored">What the library has now: a watch can keep a later date of its own.</param>
    /// <returns>Whether the library has it now.</returns>
    bool TryChange(SyncTitle title, LibraryCopy copy, string? value, out string? stored);
}
