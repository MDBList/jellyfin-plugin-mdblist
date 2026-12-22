namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// What a pull's write to an item's watched state did.
/// </summary>
internal enum WriteOutcome
{
    /// <summary>Written.</summary>
    Saved,

    /// <summary>Not written: the item is no longer in the library.</summary>
    Missing,

    /// <summary>Not written: the item changed in Jellyfin since the decision was made.</summary>
    ChangedLocally,

    /// <summary>
    /// Not written: as <see cref="ChangedLocally"/>, but the write was a watch
    /// and the item is unwatched both then and now (only its position or date
    /// moved), so no push carries that watch to make up for it.
    /// </summary>
    ChangedLocallyStillUnwatched,

    /// <summary>Not written: Jellyfin refused the save (logged).</summary>
    Failed,
}
