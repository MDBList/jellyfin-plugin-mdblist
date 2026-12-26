using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MdbListSync;

/// <summary>
/// The remembered state, for one user and kind.
/// </summary>
internal interface ISyncStore
{
    /// <summary>Reads the state.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// A copy of it: what each library item had, by <see cref="TitleRules.CopyKey"/>;
    /// the changes to send, by <see cref="QueuedChange.Key"/>; and the time the
    /// next read of MDBList's changes starts from, null before the first sync.
    /// </returns>
    Task<(Dictionary<string, SeenCopy> Seen, Dictionary<string, QueuedChange> Queue, string? SyncedAt)> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Saves what changed, in one write.</summary>
    /// <param name="changes">The changes.</param>
    /// <returns>A task that ends when they're saved.</returns>
    Task SaveAsync(StateChanges changes);
}
