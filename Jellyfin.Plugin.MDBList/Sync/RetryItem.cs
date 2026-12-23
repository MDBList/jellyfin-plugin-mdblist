using System;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// An item a pull couldn't apply (Jellyfin refused the save, or it changed in
/// Jellyfin during the sync), kept for the next pull to retry on its own -- not
/// with a full pull, which would touch every item.
/// </summary>
public class RetryItem
{
    /// <summary>
    /// Gets or sets a value indicating whether the watched change was an
    /// unwatch: the retry applies it when MDBList's list no longer has the item.
    /// </summary>
    public bool Unwatch { get; set; }

    /// <summary>
    /// Gets or sets the rating Jellyfin had (MDBList's 1-10, 0 for none) when the
    /// pulled rating was refused: the retry applies only if it's still that,
    /// as anything else is a change made in Jellyfin since, which the push sends.
    /// </summary>
    public int? LocalRating { get; set; }

    /// <summary>
    /// Gets or sets whether Jellyfin had the item played when the pulled
    /// watched change couldn't be applied. With <see cref="LocalPlayCount"/>
    /// and <see cref="LocalLastPlayed"/>, the state the retry applies against:
    /// anything else is a change made in Jellyfin since, which the push sends.
    /// </summary>
    public bool? LocalPlayed { get; set; }

    /// <summary>
    /// Gets or sets Jellyfin's play count when the pulled watched change
    /// couldn't be applied; null in an entry stored before this was recorded.
    /// </summary>
    public int? LocalPlayCount { get; set; }

    /// <summary>
    /// Gets or sets Jellyfin's last-played date when the pulled watched change
    /// couldn't be applied.
    /// </summary>
    public DateTime? LocalLastPlayed { get; set; }
}
