using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.MDBList.Events;

/// <summary>Order local saves per user. Network sends wait separately on the sync lock.</summary>
internal sealed class LiveQueue
{
    private readonly Dictionary<Guid, Task> _tails = new();

    internal Task<T> EnqueueAsync<T>(Guid userId, Func<Task<T>> save)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_tails)
        {
            previous = _tails.GetValueOrDefault(userId, Task.CompletedTask);
            _tails[userId] = done.Task;
        }

        return Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                return await save().ConfigureAwait(false);
            }
            finally
            {
                lock (_tails)
                {
                    if (_tails[userId] == done.Task)
                    {
                        _tails.Remove(userId);
                    }
                }

                done.SetResult();
            }
        });
    }
}
