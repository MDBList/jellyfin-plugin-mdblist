using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MdbListSync;

/// <summary>
/// The two-way sync of watched state or ratings, for one user -- see README.md.
/// </summary>
internal sealed class TitleSync
{
    private const int BatchSize = 100;

    // How many titles are asked about in one sync: more are quicker to find in
    // the full list
    private const int MaxAsked = 1000;

    // What MDBList can be asked by, in the order it looks up what it's sent:
    // the answer has to be for the title a change would go to
    private static readonly (string Type, string Provider)[] _lookups =
        [("movie", "imdb"), ("movie", "tmdb"), ("movie", "tvdb"), ("episode", "tmdb"), ("episode", "tvdb")];

    private readonly SyncKind _kind;
    private readonly ISyncService _service;
    private readonly ISyncStore _store;
    private readonly ISyncLog _log;

    /// <summary>
    /// Initializes a new instance of the <see cref="TitleSync"/> class.
    /// </summary>
    /// <param name="kind">What to sync.</param>
    /// <param name="service">MDBList.</param>
    /// <param name="store">The remembered state.</param>
    /// <param name="log">The log.</param>
    public TitleSync(SyncKind kind, ISyncService service, ISyncStore store, ISyncLog log)
    {
        _kind = kind;
        _service = service;
        _store = store;
        _log = log;
    }

    /// <summary>
    /// Queues a change just made in the library, so it isn't lost whatever
    /// happens to sending it.
    /// </summary>
    /// <param name="items">What was changed, each as a title with one copy: every episode of a file.</param>
    /// <param name="certain">
    /// Whether the user set or cleared it. If not, the item was saved for some
    /// reason, and it's a change only if it has another value than before.
    /// </param>
    /// <param name="at">When it was changed, UTC.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="ignoreThumbs">Whether a rating of 1 or 10, or clearing that, is a thumb that isn't to be sent.</param>
    /// <returns>What was queued, for <see cref="SendAsync(IReadOnlyList{QueuedChange}, CancellationToken)"/>.</returns>
    public async Task<IReadOnlyList<QueuedChange>> QueueAsync(IEnumerable<SyncTitle> items, bool certain, string at, CancellationToken cancellationToken, bool ignoreThumbs = false)
    {
        var (seen, queue, _) = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        var changes = new StateChanges();
        var waiting = new TitleIndex<QueuedChange>(queue.Values);
        foreach (var item in items)
        {
            if (TitleRules.Key(item) is not { } key)
            {
                continue;
            }

            var copy = item.Copies[0];
            var copyKey = TitleRules.CopyKey(item, copy);
            var last = LastValue(seen, copyKey, key);
            var thumb = ignoreThumbs && (copy.Value ?? last) is null or "1" or "10";
            if (!thumb && !certain && copy.Value == last)
            {
                continue;
            }

            // Remembered also if it isn't sent, or the next sync would take it
            // for a new rating. That still asks about one it hasn't seen before.
            changes.Seen[copyKey] = thumb ? (seen.GetValueOrDefault(copyKey) ?? new SeenCopy(key, null, Ask: true)) with { Value = copy.Value, Live = null }
                : new SeenCopy(key, copy.Value);
            var replaced = thumb ? [] : waiting.Same(item);
            var titles = TitleRules.IdKeys(item).ToHashSet(StringComparer.Ordinal);
            foreach (var (other, had) in seen.Where(had => had.Key != copyKey && titles.Contains(had.Value.Title)))
            {
                // If it replaces one MDBList never got, that may have nothing to
                // say about it: the next sync has to ask for other copies
                changes.Seen[other] = replaced.Count > 0 ? had with { Live = copy.Value, Ask = true, Removed = copy.Value is null } : had with { Live = copy.Value };
            }

            if (!thumb)
            {
                // One of a copy with other ids is queued under another key
                var change = QueuedChange.Of(item, copy.Value, at);
                changes.Queued.Add(change);
                changes.Done.AddRange(replaced.Where(old => old.Key != change.Key && string.CompareOrdinal(old.At, at) <= 0));
            }
        }

        if (changes.Seen.Count > 0)
        {
            await _store.SaveAsync(changes).ConfigureAwait(false);
        }

        return changes.Queued;
    }

    /// <summary>
    /// Sends changes just queued, with those queued since: marking a whole show
    /// watched is one for each episode. Should it fail, the next sync does it.
    /// </summary>
    /// <param name="changes">The changes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that ends when MDBList has them.</returns>
    public async Task SendAsync(IReadOnlyList<QueuedChange> changes, CancellationToken cancellationToken)
    {
        // Not one that was sent or replaced by a later one since
        var (_, queue, _) = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        var first = changes.Where(change => change.IsSameAs(queue.GetValueOrDefault(change.Key))).Min(change => change.At);
        if (first is not null)
        {
            // An older one failed before: a sync has to compare it with MDBList
            await SendBatchesAsync(queue.Values.Where(change => string.CompareOrdinal(change.At, first) >= 0).ToList(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Syncs the whole library.
    /// </summary>
    /// <param name="library">The library.</param>
    /// <param name="libraryItems">Every library item, each as a title with one copy.</param>
    /// <param name="serverTime">MDBList's own time from before anything is read, which the next sync's changes start from.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was done, or null when there was no library to sync.</returns>
    public async Task<SyncCounts?> SyncAsync(ISyncLibrary library, IEnumerable<SyncTitle> libraryItems, string serverTime, CancellationToken cancellationToken)
    {
        var titles = TitleRules.GroupTitles(libraryItems);
        if (titles.Count == 0)
        {
            // The server may still be loading its library: the news stays unread
            _log.Debug($"{_kind} sync skipped, the library is empty");
            return null;
        }

        var (before, queue, since) = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        var seen = new Dictionary<string, SeenCopy>(before, StringComparer.Ordinal);
        var items = Pair(titles, queue);

        var news = string.IsNullOrEmpty(since) ? null : await _service.ReadChangesAsync(since, cancellationToken).ConfigureAwait(false);
        var full = news is null;
        news ??= await _service.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        _log.Debug($"{_kind} sync since {since ?? "never"}: {news.Count} {(full ? "titles listed" : "changes")}");
        AttachNews(items, news);
        MarkGone(items, seen, news);

        var files = items.SelectMany(item => item.Title.Copies.Where(copy => copy.Group is not null).Select(copy => (Item: item, Copy: copy)))
            .ToLookup(pair => pair.Copy.Group!);
        var added = items.Where(item => item.Title.Copies.Any(copy => IsAdded(item.Title, copy, seen))).ToHashSet();
        if (!full)
        {
            await AskAsync(added, files, seen, cancellationToken).ConfigureAwait(false);
        }

        var byTitle = seen.Values.ToLookup(copy => copy.Title);
        foreach (var item in items)
        {
            Decide(item, seen, TitleRules.IdKeys(item.Title).SelectMany(key => byTitle[key]).ToList(), TitleRules.Date(serverTime));
        }

        // Queued before anything is sent, so a failure loses nothing
        var waiting = items.Select(item => item.Send).OfType<QueuedChange>().ToList();
        await _store.SaveAsync(new StateChanges
        {
            Queued = waiting,
            Done = items.SelectMany(item => item.Queued.Where(change => change != item.Send)).ToList(),
        }).ConfigureAwait(false);
        var attempted = waiting.Count;
        ExceptionDispatchInfo? failure = null;
        try
        {
            var rejected = await SendBatchesAsync(waiting, cancellationToken).ConfigureAwait(false);
            waiting.RemoveAll(rejected.Contains);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Those stay queued. The library still gets MDBList's changes.
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        var applied = Settle(library, items, files, seen, ref failure);
        await _store.SaveAsync(StateChanges.Between(before, seen, serverTime)).ConfigureAwait(false);
        failure?.Throw();
        return new SyncCounts(waiting.Count(change => change.Value is not null), waiting.Count(change => change.Value is null), applied, full) { Rejected = attempted - waiting.Count };
    }

    /// <summary>
    /// An item for each library title, and for each change still to be sent of
    /// one no longer in the library.
    /// </summary>
    private static List<Item> Pair(List<SyncTitle> titles, Dictionary<string, QueuedChange> queue)
    {
        var index = new TitleIndex<QueuedChange>(queue.Values);
        var items = titles.Select(title => new Item(title, index.Same(title))).ToList();
        var taken = items.SelectMany(item => item.Queued).ToHashSet();
        items.AddRange(queue.Values.Where(change => !taken.Contains(change)).Select(change => new Item(change.ToTitle(), [change])));
        return items;
    }

    private static void AttachNews(List<Item> items, IReadOnlyList<RemoteChange> news)
    {
        var byTitle = items.ToDictionary(item => item.Title);
        var index = new TitleIndex<SyncTitle>(byTitle.Keys);
        foreach (var change in news)
        {
            foreach (var item in index.Find(change.Title).Select(title => byTitle[title]).Where(item => IsBetterRow(item.Title, change, item.Remote)))
            {
                (item.Remote, item.Removed) = (change, change.Value is null);
            }
        }
    }

    /// <summary>
    /// Items not in the library now miss the news, so it's looked up when they
    /// or another copy of them are back.
    /// </summary>
    private static void MarkGone(List<Item> items, Dictionary<string, SeenCopy> seen, IReadOnlyList<RemoteChange> news)
    {
        var here = items.SelectMany(item => item.Title.Copies.Select(copy => TitleRules.CopyKey(item.Title, copy))).ToHashSet(StringComparer.Ordinal);
        var gone = seen.Where(copy => !here.Contains(copy.Key)).ToLookup(copy => copy.Value.Title, copy => copy.Key);
        foreach (var change in news)
        {
            foreach (var key in TitleRules.IdKeys(change.Title).SelectMany(title => gone[title]))
            {
                seen[key] = seen[key] with { Ask = true, Removed = change.Value is null };
            }
        }
    }

    /// <summary>Whether MDBList has to be asked about it: new, another title than before, or a change was missed.</summary>
    private static bool IsAdded(SyncTitle title, LibraryCopy copy, Dictionary<string, SeenCopy> seen)
    {
        return !seen.TryGetValue(TitleRules.CopyKey(title, copy), out var last) || last.Ask || last.Title != TitleRules.Key(title);
    }

    /// <summary>What an item had, or what an older version remembered its title had.</summary>
    private static string? LastValue(Dictionary<string, SeenCopy> seen, string copyKey, string titleKey)
    {
        return (seen.GetValueOrDefault(copyKey) ?? seen.GetValueOrDefault(titleKey))?.Value;
    }

    /// <summary>
    /// Asks about titles added to the library, which the changes since the last
    /// sync say nothing about. Also about the other episodes in a file when one
    /// was cleared on MDBList, now or before if the library refused it: the file
    /// is only cleared with all of them.
    /// </summary>
    private async Task AskAsync(HashSet<Item> added, ILookup<string, (Item Item, LibraryCopy Copy)> files, Dictionary<string, SeenCopy> seen, CancellationToken cancellationToken)
    {
        var others = files.Where(file => file.Any(pair => pair.Item.Removed || seen.GetValueOrDefault(TitleRules.CopyKey(pair.Item.Title, pair.Copy))?.Removed == true)).SelectMany(file => file.Select(pair => pair.Item)).Where(item => item.Remote is null);
        var asked = added.Concat(others).Distinct().ToDictionary(item => item.Title);
        if (asked.Count == 0)
        {
            return;
        }

        foreach (var (title, answer) in await ReadTitlesAsync(asked.Keys, cancellationToken).ConfigureAwait(false))
        {
            var item = asked[title];
            if ((item.Remote is null || answer.Value is not null) && IsBetterRow(title, answer, item.Remote))
            {
                (item.Remote, item.Removed) = (answer, false);
            }
        }
    }

    /// <summary>What MDBList has for some titles.</summary>
    private async Task<Dictionary<SyncTitle, RemoteChange>> ReadTitlesAsync(IReadOnlyCollection<SyncTitle> titles, CancellationToken cancellationToken)
    {
        var answers = new Dictionary<SyncTitle, RemoteChange>();
        if (titles.Count <= MaxAsked)
        {
            foreach (var (type, provider) in _lookups)
            {
                // One not found by its first id is asked about by the next
                var left = titles.Where(title => title.Type == type && !answers.ContainsKey(title))
                    .ToLookup(title => (type == "movie" ? title.Ids : title.EpisodeIds).GetValueOrDefault(provider));
                foreach (var batch in left.Select(group => group.Key).OfType<string>().Chunk(BatchSize))
                {
                    foreach (var (id, (value, at)) in await _service.AskAsync(type, provider, batch, cancellationToken).ConfigureAwait(false))
                    {
                        foreach (var title in left[id])
                        {
                            answers[title] = new RemoteChange(title, value, at);
                        }
                    }
                }
            }
        }

        // Those without an id to ask by, or that it doesn't know, and very
        // many at once, are looked for in its full list
        var others = titles.Where(title => !answers.ContainsKey(title)).ToList();
        if (others.Count > 0)
        {
            var index = new TitleIndex<SyncTitle>(others);
            foreach (var change in await _service.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var title in index.Find(change.Title).Where(title => IsBetterRow(title, change, answers.GetValueOrDefault(title))))
                {
                    answers[title] = change;
                }
            }

            foreach (var title in others)
            {
                answers.TryAdd(title, new RemoteChange(title, null, null));
            }
        }

        return answers;
    }

    /// <summary>
    /// Two of MDBList's titles can match one episode: the one with its own id
    /// goes before the one with its numbers. Otherwise it's the later one.
    /// </summary>
    private static bool IsBetterRow(SyncTitle title, RemoteChange row, RemoteChange? than)
    {
        return !TitleRules.IsOtherEpisode(title, row.Title) && (than is null || !HasEpisodeId(than) || HasEpisodeId(row));

        bool HasEpisodeId(RemoteChange other) => other.Title.EpisodeIds.Any(id => title.EpisodeIds.GetValueOrDefault(id.Key) == id.Value);
    }

    /// <summary>What to send of a title, and what its library items should have.</summary>
    private void Decide(Item item, Dictionary<string, SeenCopy> seen, List<SeenCopy> known, string now)
    {
        var change = item.Queued.MaxBy(queued => queued.At, StringComparer.Ordinal);
        var added = false;
        foreach (var copy in item.Title.Copies)
        {
            var last = seen.GetValueOrDefault(TitleRules.CopyKey(item.Title, copy));
            bool isNew;
            if (IsAdded(item.Title, copy, seen))
            {
                // One can come with what an earlier copy had, as the server
                // keeps that. It isn't news, unless the title is another one.
                added = true;
                isNew = copy.Value is not null && !(copy.Partial && item.Remote?.Value is not null)
                    && !known.Exists(other => other.Value == copy.Value)
                    && !(last?.Value == copy.Value && (item.Remote?.Value is not null || item.Removed));
            }
            else
            {
                isNew = !copy.Partial && TitleRules.IsNew(_kind, copy.Value, last!.Value) && copy.Value != last.Live;
            }

            var at = _kind == SyncKind.Watched && !string.IsNullOrEmpty(copy.Value) ? copy.Value : now;
            if (isNew && (change is null || string.CompareOrdinal(at, change.At) > 0))
            {
                change = QueuedChange.Of(item.Title, copy.Value, at);
            }
        }

        if (change is not null && TitleRules.Wins(_kind, change, item.Remote))
        {
            item.Send = change;
            item.SetTarget(change.Value);
        }
        else if (item.Remote?.Value is not null)
        {
            item.SetTarget(item.Remote.Value);
        }
        else if (item.Removed || change is { Value: null } || (added && known.Exists(copy => copy.Removed)))
        {
            item.SetTarget(null);
        }
    }

    /// <summary>
    /// Gives the library items their titles' values, and remembers what all have
    /// now. If the library fails, the rest are left for the next sync.
    /// </summary>
    /// <returns>How many were changed.</returns>
    private int Settle(ISyncLibrary library, List<Item> items, ILookup<string, (Item Item, LibraryCopy Copy)> files, Dictionary<string, SeenCopy> seen, ref ExceptionDispatchInfo? failure)
    {
        var count = 0;
        var stopped = false;
        var changed = new HashSet<LibraryCopy>();
        var refused = new HashSet<LibraryCopy>();
        foreach (var item in items.Where(item => item.HasTarget))
        {
            foreach (var copy in item.Title.Copies)
            {
                var key = TitleRules.CopyKey(item.Title, copy);
                var before = IsAdded(item.Title, copy, seen) ? null : seen[key].Value;
                if (!TitleRules.NeedsChange(_kind, copy, item.Target, before ?? seen.GetValueOrDefault(TitleRules.Key(item.Title)!)?.Value))
                {
                    continue;
                }

                // MDBList reports our own changes back too. What the item had
                // before isn't news: cleared since, it stays that way.
                if (copy.Value is null && item.Target is not null && before == item.Target)
                {
                    continue;
                }

                // The server has one state for all episodes in a file
                var file = copy.Group is null ? [(item, copy)] : files[copy.Group].ToList();
                if (item.Target is null && !file.TrueForAll(pair => pair.Item.IsCleared))
                {
                    continue;
                }

                string? stored = null;
                try
                {
                    if (stopped || !library.TryChange(item.Title, copy, item.Target, out stored))
                    {
                        refused.Add(copy);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    stopped = true;
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    refused.Add(copy);
                    continue;
                }

                count++;
                foreach (var (_, other) in file)
                {
                    other.Value = stored;
                    changed.Add(other);
                }
            }
        }

        var here = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            foreach (var copy in item.Title.Copies)
            {
                var key = TitleRules.CopyKey(item.Title, copy);
                var title = TitleRules.Key(item.Title)!;
                here.Add(key);

                // A play stopped partway has moved the date, but isn't a watch
                var value = copy.Partial && !changed.Contains(copy) && seen.GetValueOrDefault(key) is { } last && last.Title == title ? last.Value : copy.Value;
                seen[key] = new SeenCopy(title, value, refused.Contains(copy), refused.Contains(copy) && item.Target is null);
            }
        }

        // One that's gone and had nothing is as good as new when it's back. An
        // older version's says only what the title had: the library's say it now.
        var titles = items.Where(item => item.Title.Copies.Count > 0).SelectMany(item => TitleRules.IdKeys(item.Title)).ToHashSet(StringComparer.Ordinal);
        foreach (var key in seen.Where(copy => !here.Contains(copy.Key) && (copy.Value.Value is null || (copy.Key == copy.Value.Title && titles.Contains(copy.Key)))).Select(copy => copy.Key).ToList())
        {
            seen.Remove(key);
        }

        return count;
    }

    private async Task<HashSet<QueuedChange>> SendBatchesAsync(List<QueuedChange> changes, CancellationToken cancellationToken)
    {
        var rejected = new HashSet<QueuedChange>();
        // Movies first, then what was cleared
        foreach (var group in changes.GroupBy(change => (Remove: change.Value is null, change.Type)).OrderBy(group => group.Key.Remove).ThenByDescending(group => group.Key.Type, StringComparer.Ordinal))
        {
            var field = group.Key.Remove ? null : _kind == SyncKind.Watched ? "watched_at" : "rating";
            foreach (var batch in group.Chunk(BatchSize))
            {
                var reply = await _service.SendAsync(TitleRules.Payload(batch, field, ValueOf), group.Key.Remove, cancellationToken).ConfigureAwait(false);
                var failures = WriteResult.Rejected(reply, batch);
                var update = new StateChanges();
                foreach (var change in batch)
                {
                    if (failures.Contains(change))
                    {
                        rejected.Add(change);
                        _log.Warn($"{_kind} write rejected for {change.Key}: {(change.RejectedOnce ? "skipped after retry" : "will retry once")}");
                        if (!change.RejectedOnce)
                        {
                            update.Rejected.Add(change);
                            continue;
                        }
                    }

                    update.Done.Add(change);
                }

                await _store.SaveAsync(update).ConfigureAwait(false);
            }
        }

        return rejected;

        JsonNode? ValueOf(QueuedChange change)
        {
            return string.IsNullOrEmpty(change.Value) ? null
                : _kind == SyncKind.Ratings ? JsonValue.Create(int.Parse(change.Value, CultureInfo.InvariantCulture))
                : JsonValue.Create(change.Value);
        }
    }

    /// <summary>A title, what MDBList has for it if known, and what was decided.</summary>
    private sealed class Item(SyncTitle title, List<QueuedChange> queued)
    {
        public SyncTitle Title { get; } = title;

        public List<QueuedChange> Queued { get; } = queued;

        /// <summary>Gets or sets what MDBList reported for it; null when it said nothing.</summary>
        public RemoteChange? Remote { get; set; }

        /// <summary>Gets or sets a value indicating whether it was removed there since the last sync.</summary>
        public bool Removed { get; set; }

        /// <summary>Gets or sets the change to send.</summary>
        public QueuedChange? Send { get; set; }

        /// <summary>Gets a value indicating whether its library items should have <see cref="Target"/>.</summary>
        public bool HasTarget { get; private set; }

        public string? Target { get; private set; }

        /// <summary>Gets a value indicating whether it's known to have no value.</summary>
        public bool IsCleared => HasTarget ? Target is null : Remote is { Value: null };

        public void SetTarget(string? value) => (HasTarget, Target) = (true, value);
    }
}
