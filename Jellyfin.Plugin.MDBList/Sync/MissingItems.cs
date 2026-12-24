using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// What to do with the remembered items missing from a category's current
/// state -- see <see cref="SyncPayloadBuilder.SplitMissing"/>.
/// </summary>
internal sealed class MissingItems
{
    /// <summary>
    /// Gets the items to remove from MDBList.
    /// </summary>
    public List<KnownSyncItem> ToRemove { get; } = [];

    /// <summary>
    /// Gets the old keys of titles still current under another key, to forget
    /// once the new key is recorded.
    /// </summary>
    public List<string> Rekeyed { get; } = [];

    /// <summary>
    /// Gets the keys to forget now, without a removal.
    /// </summary>
    public List<string> Forget { get; } = [];

    /// <summary>
    /// Gets the items whose marks changed, to store.
    /// </summary>
    public Dictionary<string, KnownSyncItem> Marked { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets how many items were found gone from the library for the first time.
    /// </summary>
    public int NewlyGone { get; set; }

    /// <summary>
    /// Gets or sets how many items went from the library lately, which may
    /// still be an offline drive.
    /// </summary>
    public int RecentlyGone { get; set; }

    /// <summary>
    /// Gets or sets how many items have been gone from the library for longer.
    /// </summary>
    public int LongGone { get; set; }
}
