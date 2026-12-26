namespace MdbListSync;

/// <summary>
/// The media server's log.
/// </summary>
internal interface ISyncLog
{
    /// <summary>Logs a detail.</summary>
    /// <param name="message">The message.</param>
    void Debug(string message);

    /// <summary>Logs something the user may have to look at.</summary>
    /// <param name="message">The message.</param>
    void Warn(string message);
}
