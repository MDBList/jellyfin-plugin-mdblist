using System.Collections.Generic;
using System.Linq;
using MdbListSync;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// One category's persisted sync state for one user.
/// </summary>
public class CategoryState
{
    /// <summary>
    /// Gets or sets the time the next read of MDBList's changes starts from --
    /// null means no sync ever finished, so the next one reads the full list.
    /// </summary>
    public string? SyncedAt { get; set; }

    /// <summary>
    /// Gets what each library item had when last seen, watched and ratings only.
    /// </summary>
    public Dictionary<string, SeenCopy> Seen { get; } = new();

    /// <summary>
    /// Gets the changes made in Jellyfin that MDBList doesn't have yet.
    /// </summary>
    public Dictionary<string, QueuedChange> Queue { get; } = new();

    /// <summary>
    /// Gets the last-pushed identity + value for every item of the collection,
    /// keyed by canonical id (see <see cref="Library.ItemKeys"/>). Up to
    /// 1.0.0.24 also of watched and rated ones.
    /// </summary>
    public Dictionary<string, KnownSyncItem> KnownItems { get; } = new();

    /// <summary>
    /// Turns the known items of 1.0.0.24 and earlier -- what was last sent or
    /// pulled, without which library item had it -- into items seen. As no
    /// library item has their key, the next sync asks MDBList about all.
    /// Removals still to be sent are queued, but not very many: the older
    /// version was holding those back.
    /// </summary>
    internal void MigrateKnownItems()
    {
        var removals = KnownItems.Values.Count(item => item.RemovalPending) <= TitleRules.RemovalLimit(KnownItems.Count);
        foreach (var item in KnownItems.Values)
        {
            var change = item.ToChange(SyncedAt);
            if (TitleRules.Key(change) is not { } title)
            {
                continue;
            }

            Seen[title] = new SeenCopy(title, change.Value);
            if (removals && item.RemovalPending)
            {
                Queue[change.Key] = QueuedChange.Of(change, null, change.At);
            }
        }

        KnownItems.Clear();
    }
}
