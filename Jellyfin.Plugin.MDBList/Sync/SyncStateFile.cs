using System.Collections.Generic;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// Root of the persisted sync-state file, keyed by Jellyfin user id (as a
/// string) from day one -- multi-user support later is then a UI change,
/// not a state migration.
/// </summary>
public class SyncStateFile
{
    /// <summary>
    /// Gets the per-user sync state, keyed by <c>Guid.ToString()</c>.
    /// </summary>
    public Dictionary<string, UserSyncState> Users { get; } = new();

    /// <summary>
    /// Brings state saved by an older version up to date. That is seen from
    /// the state itself: an older version put back for a while leaves its own
    /// kind of state behind, but not a version number to tell it by.
    /// </summary>
    /// <returns>The same file.</returns>
    internal SyncStateFile Migrated()
    {
        foreach (var user in Users.Values)
        {
            user.Watched.MigrateKnownItems();
            user.Ratings.MigrateKnownItems();
        }

        return this;
    }
}
