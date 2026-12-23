using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// One category's persisted sync state for one user: the incremental-pull
/// cursor and the last-pushed known-items map.
/// </summary>
public class CategoryState
{
    /// <summary>
    /// Gets or sets the cursor to resume an incremental pull from -- null
    /// means no pull has ever succeeded, so the next pull must be a full one.
    /// </summary>
    public string? SyncedAt { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a full pull held removals the
    /// trigger couldn't apply -- the next trusted pull then runs a full
    /// reconcile instead of an incremental one.
    /// </summary>
    public bool FullReconcilePending { get; set; }

    /// <summary>
    /// Gets the last-pushed identity + value for every known item, keyed by
    /// canonical id (see <see cref="Library.ItemKeys"/>).
    /// </summary>
    public Dictionary<string, KnownSyncItem> KnownItems { get; } = new();

    /// <summary>
    /// Gets the items a pull couldn't apply, keyed by canonical id, for the
    /// next pull to retry on their own.
    /// </summary>
    public Dictionary<string, RetryItem> RetryItems { get; } = new();

    /// <summary>
    /// Gets the canonical ids of items MDBList answered not_found for when
    /// they were pushed: it can't list them, so their absence from its list
    /// says nothing.
    /// </summary>
    public HashSet<string> Unmatched { get; } = new(StringComparer.Ordinal);
}
