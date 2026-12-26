namespace MdbListSync;

/// <summary>
/// What MDBList has for a title now.
/// </summary>
/// <param name="Title">The title.</param>
/// <param name="Value">Its value, or null when it has none.</param>
/// <param name="At">When that was changed, if known.</param>
internal sealed record RemoteChange(SyncTitle Title, string? Value, string? At = null);
