using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using MdbListSync;

namespace Jellyfin.Plugin.MDBList.Sync;

/// <summary>
/// What one run read from MDBList for a user. The same answer has both watches
/// and ratings, so syncing the second one needn't ask again.
/// </summary>
internal sealed class SyncReads(string accessToken, MDBListApiClient apiClient)
{
    private const int PageSize = 1000;

    private readonly Dictionary<string, SyncStateResult> _states = new(StringComparer.Ordinal);
    private JournalResult? _journal;
    private string _since = string.Empty;

    /// <summary>
    /// Reads MDBList's changes.
    /// </summary>
    /// <param name="since">From when.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The changes, or null when they no longer go back that far.</returns>
    public async Task<IEnumerable<JournalEntry>?> JournalAsync(string since, CancellationToken cancellationToken)
    {
        var order = string.CompareOrdinal(since, _since);
        if (_journal is null || order < 0 || (_journal.RequiresFullSync && order != 0))
        {
            _journal = await apiClient.FetchJournalAsync(accessToken, since, PageSize, cancellationToken).ConfigureAwait(false);
            _since = since;
        }

        var from = TitleRules.Date(since);
        return _journal.RequiresFullSync ? null : _journal.Entries.Where(entry => string.CompareOrdinal(TitleRules.Date(entry.ActionAt), from) >= 0);
    }

    /// <summary>
    /// Asks what MDBList has for some titles.
    /// </summary>
    /// <param name="type">"movie" or "episode".</param>
    /// <param name="provider">"imdb" (movies only), "tmdb" or "tvdb".</param>
    /// <param name="ids">Their ids from that provider, at most 100.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Those MDBList knows.</returns>
    public async Task<SyncStateResult> StateAsync(string type, string provider, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        var key = $"{type} {provider} {string.Join(' ', ids)}";
        if (!_states.TryGetValue(key, out var state))
        {
            state = await apiClient.FetchSyncStateAsync(accessToken, type, provider, ids, cancellationToken).ConfigureAwait(false);
            _states[key] = state;
        }

        return state;
    }
}
