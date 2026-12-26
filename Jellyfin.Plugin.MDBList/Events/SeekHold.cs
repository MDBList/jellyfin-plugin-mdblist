using System;

namespace Jellyfin.Plugin.MDBList.Events;

/// <summary>
/// Holds a seek until playback goes on from there: skipping through a video is
/// one seek, not one for each stop on the way.
/// </summary>
internal sealed class SeekHold
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(3);

    // Skip buttons move by 10 seconds or more
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(5);

    private long? _position;
    private DateTime? _since;

    /// <summary>
    /// Takes a progress tick that's away from where playback was last pushed.
    /// </summary>
    /// <param name="positionTicks">The tick's position.</param>
    /// <param name="now">The tick's time.</param>
    /// <returns>Whether the seek is over, and is to be sent.</returns>
    public bool IsOver(long? positionTicks, DateTime now)
    {
        if (_since is not { } since || PlaybackScrobbleService.IsSeek(_position, since, positionTicks, now, Tolerance))
        {
            (_position, _since) = (positionTicks, now);
            return false;
        }

        if (now - since < Quiet)
        {
            return false;
        }

        Drop();
        return true;
    }

    /// <summary>
    /// Forgets a seek that's held, as something else has the position or it's
    /// back where it was.
    /// </summary>
    public void Drop() => _since = null;
}
