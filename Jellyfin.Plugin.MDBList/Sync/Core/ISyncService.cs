using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MdbListSync;

/// <summary>
/// MDBList, for one account and kind.
/// </summary>
internal interface ISyncService
{
    /// <summary>Reads the changes since a time.</summary>
    /// <param name="since">The time, as MDBList gave it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The changes, or null when they no longer go back that far.</returns>
    Task<IReadOnlyList<RemoteChange>?> ReadChangesAsync(string since, CancellationToken cancellationToken);

    /// <summary>Reads the full list.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Every title watched or rated there.</returns>
    Task<IReadOnlyList<RemoteChange>> ReadAllAsync(CancellationToken cancellationToken);

    /// <summary>Asks what MDBList has for some titles.</summary>
    /// <param name="type">"movie" or "episode".</param>
    /// <param name="provider">"imdb" (movies only), "tmdb" or "tvdb".</param>
    /// <param name="ids">Their ids from that provider, an episode's its own; at most 100.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>By id, those it knows: with a null value if it has none.</returns>
    Task<IReadOnlyDictionary<string, (string? Value, string? At)>> AskAsync(string type, string provider, IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    /// <summary>Sends titles.</summary>
    /// <param name="payload">The titles.</param>
    /// <param name="remove">Whether to remove their watch or rating, rather than add it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that ends when MDBList has them.</returns>
    Task<JsonObject> SendAsync(JsonObject payload, bool remove, CancellationToken cancellationToken);
}
