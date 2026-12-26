using System.Collections.Generic;
using System.Linq;

namespace MdbListSync;

/// <summary>
/// Changes to the remembered state.
/// </summary>
internal sealed class StateChanges
{
    /// <summary>Gets the library items seen, null for one to forget.</summary>
    public Dictionary<string, SeenCopy?> Seen { get; } = new();

    /// <summary>Gets the changes to queue, each unless a later one is waiting.</summary>
    public List<QueuedChange> Queued { get; init; } = [];

    /// <summary>Gets the changes MDBList has now, or doesn't need.</summary>
    public List<QueuedChange> Done { get; init; } = [];

    internal List<QueuedChange> Rejected { get; } = [];

    /// <summary>Gets the time the next sync's changes start from, null to leave it.</summary>
    public string? SyncedAt { get; init; }

    /// <summary>What differs between two states of the library items seen.</summary>
    /// <param name="before">The one saved.</param>
    /// <param name="after">The one now.</param>
    /// <param name="syncedAt">The time the next sync's changes start from.</param>
    /// <returns>The changes.</returns>
    public static StateChanges Between(Dictionary<string, SeenCopy> before, Dictionary<string, SeenCopy> after, string syncedAt)
    {
        var changes = new StateChanges { SyncedAt = syncedAt };
        foreach (var key in before.Keys.Union(after.Keys))
        {
            if (before.GetValueOrDefault(key) != after.GetValueOrDefault(key))
            {
                changes.Seen[key] = after.GetValueOrDefault(key);
            }
        }

        return changes;
    }

    /// <summary>Makes the changes.</summary>
    /// <param name="seen">What each library item had.</param>
    /// <param name="queue">The changes to send.</param>
    public void Apply(Dictionary<string, SeenCopy> seen, Dictionary<string, QueuedChange> queue)
    {
        foreach (var (key, copy) in Seen)
        {
            if (copy is null)
            {
                seen.Remove(key);
            }
            else
            {
                seen[key] = copy;
            }
        }

        foreach (var change in Queued)
        {
            if (!queue.TryGetValue(change.Key, out var waiting) || string.CompareOrdinal(change.At, waiting.At) >= 0)
            {
                queue[change.Key] = change;
            }
        }

        foreach (var change in Rejected)
        {
            if (queue.TryGetValue(change.Key, out var waiting) && change.IsSameAs(waiting))
            {
                waiting.RejectedOnce = true;
            }
        }

        // Not one queued since: only what was sent is done
        foreach (var change in Done)
        {
            if (change.IsSameAs(queue.GetValueOrDefault(change.Key)))
            {
                queue.Remove(change.Key);
            }
        }
    }
}
