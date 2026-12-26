using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MDBList.Api.Models;

/// <summary>
/// What MDBList has for some titles, from /sync/state. Those it doesn't know
/// are left out.
/// </summary>
public class SyncStateResult
{
    /// <summary>
    /// Gets the titles.
    /// </summary>
    [JsonPropertyName("items")]
    public Collection<SyncStateEntry> Items { get; } = new();
}
