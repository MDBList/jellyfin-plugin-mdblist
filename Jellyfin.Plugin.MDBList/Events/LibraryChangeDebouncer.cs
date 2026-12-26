using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MDBList.Events;

/// <summary>
/// Debounces <c>ItemAdded</c>/<c>ItemUpdated</c>/<c>ItemRemoved</c> into a
/// single sync run -- port of the same idea as Trakt's
/// LibraryManagerEventsHelper. A library scan emits one event per item;
/// without collapsing them, a 500-item scan would trigger 500 separate
/// syncs instead of one. Each new event just resets a single timer rather
/// than tracking which items changed -- a full push-and-reconcile after the
/// quiet period is cheap (one local snapshot query) and already correctly
/// handles adds and removes in one pass, so there's no need to build a
/// per-item payload here the way the live watched/ratings push does.
/// </summary>
public sealed class LibraryChangeDebouncer : IDisposable
{
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(10);

    // Titles can keep being added one by one: each sync takes a few of the 1000
    // API calls a free account has a day, so those within this time share one
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);

    // How long to wait for a sync already in progress, which may have read the
    // library before the change
    private static readonly TimeSpan BusyWait = TimeSpan.FromMinutes(30);

    private readonly SyncOrchestrator _orchestrator;
    private readonly ILogger<LibraryChangeDebouncer> _logger;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private DateTime _nextAt = DateTime.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryChangeDebouncer"/> class.
    /// </summary>
    /// <param name="orchestrator">Instance of the <see cref="SyncOrchestrator"/>.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{LibraryChangeDebouncer}"/> interface.</param>
    public LibraryChangeDebouncer(SyncOrchestrator orchestrator, ILogger<LibraryChangeDebouncer> logger)
    {
        _orchestrator = orchestrator;
        _logger = logger;
        _timer = new Timer(OnTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Records a library change, (re)starting the debounce window.
    /// </summary>
    /// <param name="item">The added/updated/removed item.</param>
    public void NotifyChange(BaseItem item)
    {
        if (item is not (Movie or Episode))
        {
            return;
        }

        var linkedUsers = Plugin.Instance?.Configuration.Users;
        if (linkedUsers is null || !linkedUsers.Any(u => u.SyncAfterLibraryScan))
        {
            return;
        }

        lock (_gate)
        {
            _timer.Change(DelayUntil(_nextAt, DateTime.UtcNow), Timeout.InfiniteTimeSpan);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
    }

    /// <summary>
    /// How long after a library change to sync: once it's quiet, but not too
    /// soon after the last such sync.
    /// </summary>
    /// <param name="nextAt">When the next one may start.</param>
    /// <param name="now">The change's time.</param>
    /// <returns>The delay.</returns>
    internal static TimeSpan DelayUntil(DateTime nextAt, DateTime now)
    {
        return nextAt - now > DebounceWindow ? nextAt - now : DebounceWindow;
    }

    private void OnTimerElapsed(object? state)
    {
        lock (_gate)
        {
            _nextAt = DateTime.UtcNow + MinInterval;
        }

        _ = Task.Run(async () =>
        {
            // Each linked user has their own SyncAfterLibraryScan toggle,
            // so this can't just run the whole batch (RunAllLinkedUsersAsync)
            // -- it has to filter first, then sync each opted-in user in turn.
            var users = Plugin.Instance?.Configuration.Users.Where(u => u.SyncAfterLibraryScan).ToList() ?? [];
            foreach (var config in users)
            {
                try
                {
                    // allowRemovals: false -- a scan/library-change event is
                    // precisely the incident vector this guards against (a
                    // network mount or scan-in-progress state can make
                    // items legitimately, transiently disappear from a
                    // query); removals still wait for the daily full sync or
                    // manual "Sync now".
                    await _orchestrator.RunAsync(config.JellyfinUserId, allowRemovals: false, BusyWait, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "MDBList: library-change-triggered sync failed for user {UserId}", config.JellyfinUserId);
                }
            }
        });
    }
}
