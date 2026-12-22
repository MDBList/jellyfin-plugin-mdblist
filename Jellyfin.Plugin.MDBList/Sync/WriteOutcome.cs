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

    /// <summary>Not written: Jellyfin refused the save (logged).</summary>
    Failed,
}
