using System;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// An item's watched state in Jellyfin, as a pull compares and writes it.
/// </summary>
/// <param name="Played">Whether it's marked played.</param>
/// <param name="PlayCount">Its play count.</param>
/// <param name="LastPlayed">Its last-played date, if any.</param>
internal readonly record struct LocalWatchState(bool Played, int PlayCount, DateTime? LastPlayed);
