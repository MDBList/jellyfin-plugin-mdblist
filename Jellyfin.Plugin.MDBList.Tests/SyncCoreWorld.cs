using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MdbListSync.Tests;

/// <summary>
/// An in-memory library and MDBList with the real sync between them.
/// </summary>
internal sealed class SyncCoreWorld
{
    private readonly Dictionary<SyncKind, Store> _stores = new() { [SyncKind.Watched] = new(), [SyncKind.Ratings] = new() };

    public SyncCoreWorld()
    {
        Library = new FakeLibrary(this);
        MdbList = new FakeMdbList(this);
    }

    /// <summary>Initializes a new instance of the <see cref="SyncCoreWorld"/> class: another library, with the same MDBList account.</summary>
    public SyncCoreWorld(SyncCoreWorld other)
    {
        Library = new FakeLibrary(this);
        MdbList = other.MdbList;
    }

    public static JsonNode Data { get; } = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sync_scenarios.json")))!;

    public DateTime Time { get; set; } = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    public FakeLibrary Library { get; }

    public FakeMdbList MdbList { get; }

    public string Now => TitleRules.Date(Time)!;

    public static string? Text(JsonNode? value) => value?.ToString().TrimEnd('Z');

    public Dictionary<string, SeenCopy> Seen(SyncKind kind) => _stores[kind].State.Seen;

    public Dictionary<string, QueuedChange> Queue(SyncKind kind) => _stores[kind].State.Queue;

    /// <summary>State from an earlier version, in a library synced before.</summary>
    public Task RememberAsync(SyncKind kind, string title, string value)
    {
        return _stores[kind].SaveAsync(new StateChanges { SyncedAt = Now, Seen = { [title] = new SeenCopy(title, value) } });
    }

    public async Task<List<string>> SyncAsync()
    {
        MdbList.Sent.Clear();
        await RunAsync();
        return MdbList.Sent;
    }

    public async Task RunAsync()
    {
        foreach (var kind in _stores.Keys)
        {
            // 5 seconds early, as the API does: our own changes come back too
            var serverTime = TitleRules.Date(Time.AddSeconds(-5))!;
            var sync = new TitleSync(kind, MdbList.For(kind), _stores[kind], new Log());
            await sync.SyncAsync(Library, Library.Read(kind), serverTime, CancellationToken.None);
        }
    }

    /// <summary>The server says an item was saved, for every episode in its file.</summary>
    /// <param name="name">The item.</param>
    /// <param name="certain">Whether it says the user set or cleared it.</param>
    /// <param name="only">Just one kind.</param>
    /// <param name="send">Whether it's sent too, or that fails.</param>
    /// <param name="ignoreThumbs">Whether ratings of 1 and 10 aren't to be sent.</param>
    public async Task SavedAsync(string name, bool certain = true, SyncKind? only = null, bool send = true, bool ignoreThumbs = false)
    {
        foreach (var kind in _stores.Keys.Where(kind => (only ?? kind) == kind))
        {
            var sync = new TitleSync(kind, MdbList.For(kind), _stores[kind], new Log());
            var queued = await sync.QueueAsync(Library.InFile(name).Select(item => Library.ToTitle(kind, item)), certain, Now, CancellationToken.None, ignoreThumbs);
            if (send)
            {
                await sync.SendAsync(queued, CancellationToken.None);
            }
        }
    }

    /// <summary>The server says several items were saved, before any is sent.</summary>
    public async Task SavedAsync(IReadOnlyList<string> names, SyncKind kind)
    {
        var sync = new TitleSync(kind, MdbList.For(kind), _stores[kind], new Log());
        var queued = new List<IReadOnlyList<QueuedChange>>();
        foreach (var name in names)
        {
            queued.Add(await sync.QueueAsync([Library.ToTitle(kind, name)], true, Now, CancellationToken.None));
        }

        foreach (var changes in queued)
        {
            await sync.SendAsync(changes, CancellationToken.None);
        }
    }

    public string State()
    {
        return string.Join('\n', Library.Items.Select(item => $"{item.Key}: {item.Value.Watched} {item.Value.Rating}")
            .Concat(MdbList.Values.Where(value => value.Value is not null).Select(value => $"{value.Key}: {value.Value}")).Order(StringComparer.Ordinal));
    }

    internal sealed class LibraryItem
    {
        public required string Type { get; init; }

        public required string File { get; init; }

        public required string Id { get; init; }

        public Dictionary<string, string> Ids { get; set; } = new();

        public Dictionary<string, string> EpisodeIds { get; set; } = new();

        public int? Season { get; init; }

        public int? Episode { get; init; }

        public string? Watched { get; set; }

        public string? Rating { get; set; }

        /// <summary>Gets or sets when it was started and stopped partway.</summary>
        public string? Resumed { get; set; }

        public string? this[SyncKind kind]
        {
            get => kind == SyncKind.Watched ? Watched : Rating;
            set => _ = kind == SyncKind.Watched ? Watched = value : Rating = value;
        }
    }

    /// <summary>
    /// The library. As in Jellyfin and Emby, episodes in one file share their
    /// watched state and rating, and starting a play clears the watched state.
    /// </summary>
    internal sealed class FakeLibrary(SyncCoreWorld world) : ISyncLibrary
    {
        private readonly Dictionary<string, LibraryItem> _gone = new();
        private SyncKind _kind;
        private int _nextId;

        public SortedDictionary<string, LibraryItem> Items { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Refuse { get; } = [];

        public HashSet<string> Broken { get; } = [];

        /// <summary>
        /// Gets or sets a value indicating whether copies of a title share their
        /// watched state and rating, as when the server keeps those under its ids.
        /// </summary>
        public bool Shared { get; set; }

        /// <summary>
        /// Gets the episodes a file lost as a copy of another episode in it was
        /// cleared: with <see cref="Shared"/>, that clears the whole file.
        /// </summary>
        public HashSet<(string Name, SyncKind Kind)> ClearedAlong { get; } = [];

        public HashSet<string> PartwayDates { get; } = [];

        public static Dictionary<string, string> Ids(JsonNode? ids)
        {
            return ids?.AsObject().ToDictionary(id => id.Key, id => id.Value!.ToString()) ?? new();
        }

        public LibraryItem Add(string name, string title = "matrix", string? watched = null, string? rating = null, string? file = null, JsonNode? ids = null)
        {
            var data = Data["titles"]![title]!;
            var all = Ids(data["ids"]);
            var item = Items[name] = new LibraryItem
            {
                Type = data["type"]!.ToString(),
                File = file ?? name,
                Id = (++_nextId).ToString(CultureInfo.InvariantCulture),
                Ids = ids is null ? new() { ["tmdb"] = all["tmdb"] } : Ids(ids),
                Season = (int?)data["season"],
                Episode = (int?)data["episode"],
                Watched = watched,
                Rating = rating,
            };
            return item;
        }

        public void Update(JsonObject changes)
        {
            foreach (var (name, change) in changes)
            {
                if (change is null)
                {
                    Delete(name);
                    continue;
                }

                if (!Items.TryGetValue(name, out var item))
                {
                    item = Items[name] = new LibraryItem
                    {
                        Type = change["type"]!.ToString(),
                        File = change["file"]?.ToString() ?? name,
                        Id = (++_nextId).ToString(CultureInfo.InvariantCulture),
                        Season = (int?)change["season"],
                        Episode = (int?)change["episode"],
                    };
                }

                foreach (var (field, value) in change.AsObject())
                {
                    switch (field)
                    {
                        case "ids": item.Ids = Ids(value); break;
                        case "episode_ids": item.EpisodeIds = Ids(value); break;
                        case "watched": SetWatched(name, Text(value)); break;
                        case "rating": SetRating(name, Text(value)); break;
                    }
                }

                if ((bool?)change["resume"] == true)
                {
                    item.Resumed = item.Watched;
                }
            }
        }

        public void SetWatched(string name, string? value)
        {
            NoteCleared(name, SyncKind.Watched, value);
            foreach (var item in Together(name).Select(other => Items[other]))
            {
                (item.Watched, item.Resumed) = (value, null);
            }
        }

        public void SetRating(string name, string? value)
        {
            NoteCleared(name, SyncKind.Ratings, value);
            foreach (var item in Together(name).Select(other => Items[other]))
            {
                item.Rating = value;
            }
        }

        /// <summary>The server clears the watched state and moves the date.</summary>
        public void PlayPartway(string name)
        {
            PartwayDates.Add(world.Now);
            foreach (var item in Together(name).Select(other => Items[other]))
            {
                (item.Watched, item.Resumed) = (null, world.Now);
            }
        }

        public void Delete(string name)
        {
            _gone[name] = Items[name];
            Items.Remove(name);
        }

        public void Restore(string name) => Items[name] = _gone[name];

        public List<SyncTitle> Read(SyncKind kind)
        {
            _kind = kind;
            return Items.Keys.Select(name => ToTitle(kind, name)).ToList();
        }

        public SyncTitle ToTitle(SyncKind kind, string name)
        {
            var item = Items[name];
            var watched = kind == SyncKind.Watched;
            var copy = new LibraryCopy
            {
                Id = item.Id,
                Value = item[kind],
                Partial = watched && item.Resumed is not null,
                PlayedAt = watched ? item.Resumed ?? item.Watched : null,
                Group = item.Type == "episode" ? item.File : null,
                Item = name,
            };
            return new SyncTitle
            {
                Type = item.Type,
                Ids = new(item.Ids),
                Season = item.Season,
                Episode = item.Episode,
                EpisodeIds = new(item.EpisodeIds),
                Name = name,
                Copies = [copy],
            };
        }

        public bool TryChange(SyncTitle title, LibraryCopy copy, string? value, out string? stored)
        {
            stored = null;
            var name = (string)copy.Item!;
            if (Broken.Contains(name))
            {
                throw new InvalidOperationException("broken");
            }

            if (Refuse.Contains(name) || !Items.TryGetValue(name, out var item) || item[_kind] != copy.Value)
            {
                return false;
            }

            if (_kind == SyncKind.Ratings)
            {
                SetRating(name, value);
            }
            else
            {
                // A date is never moved back
                var later = string.CompareOrdinal(item.Resumed, value) > 0 ? item.Resumed : value;
                SetWatched(name, value is null ? null : later);
            }

            stored = item[_kind];
            return true;
        }

        private void NoteCleared(string name, SyncKind kind, string? value)
        {
            foreach (var other in Together(name).Except(InFile(name)))
            {
                _ = value is null ? ClearedAlong.Add((other, kind)) : ClearedAlong.Remove((other, kind));
            }

            foreach (var own in InFile(name))
            {
                ClearedAlong.Remove((own, kind));
            }
        }

        // A file's state is kept under the ids of its first episode
        public List<string> Together(string name)
        {
            return !Shared ? InFile(name) : Items.Keys.Where(other => KeptAs(other) == KeptAs(name)).ToList();

            string KeptAs(string item) => TitleRules.Key(ToTitle(SyncKind.Watched, InFile(item)[0]))!;
        }

        public List<string> InFile(string name)
        {
            return Items.Where(item => item.Value.File == Items[name].File).Select(item => item.Key).ToList();
        }
    }

    internal sealed class FakeMdbList(SyncCoreWorld world)
    {
        private readonly Dictionary<(string Title, SyncKind Kind), string> _changedAt = new();

        public Dictionary<(string Title, SyncKind Kind), string?> Values { get; } = new();

        public List<string> Sent { get; } = [];

        /// <summary>Gets or sets a value indicating whether its lists come back empty.</summary>
        public bool Empty { get; set; }

        /// <summary>Gets or sets what happens in the library while its changes are read.</summary>
        public Action<SyncKind>? OnRead { get; set; }

        /// <summary>Gets or sets which payloads it fails to take.</summary>
        public Predicate<JsonObject>? Fails { get; set; }

        public string? Watched(string title) => Values.GetValueOrDefault((title, SyncKind.Watched));

        public string? Rating(string title) => Values.GetValueOrDefault((title, SyncKind.Ratings));

        public void Change(string title, SyncKind kind, string? value, string? at = null)
        {
            var current = Values.GetValueOrDefault((title, kind));
            if (value == current)
            {
                return; // nothing changed, so nothing is journaled
            }

            if (kind == SyncKind.Watched && value is not null && current is not null && string.CompareOrdinal(value, current) <= 0)
            {
                return; // an older play only adds history
            }

            Values[(title, kind)] = value;
            _changedAt[(title, kind)] = at ?? world.Now;
        }

        /// <summary>Gets the ids it was asked about.</summary>
        public List<string> Asked { get; } = [];

        public ISyncService For(SyncKind kind) => new Service(this, kind);

        private static SyncTitle Title(string name)
        {
            var title = Data["titles"]![name]!;
            return new SyncTitle
            {
                Type = title["type"]!.ToString(),
                Ids = FakeLibrary.Ids(title["ids"]),
                Season = (int?)title["season"],
                Episode = (int?)title["episode"],
                EpisodeIds = FakeLibrary.Ids(title["episode_ids"]),
            };
        }

        // The API sends half stars rounded up
        private static string? Reported(SyncKind kind, string? value)
        {
            return kind == SyncKind.Watched || value is null ? value
                : ((int)(double.Parse(value, CultureInfo.InvariantCulture) + 0.5)).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// As the API resolves what it's sent: an episode by its own ids, or
        /// else by its show and numbers; the next id if one isn't known.
        /// </summary>
        private static string? Find(JsonNode ids, int? season, int? episode, JsonNode? episodeIds)
        {
            foreach (var provider in new[] { "tmdb", "tvdb" })
            {
                if (episodeIds?[provider] is { } id && FindBy("episode_ids", provider, id.ToString()) is { } name)
                {
                    return name;
                }
            }

            string[] providers = season is null ? ["mdblist", "imdb", "tmdb", "trakt", "tvdb"] : ["mdblist", "tmdb", "trakt", "tvdb", "imdb"];
            foreach (var provider in providers)
            {
                if (ids[provider] is { } id && FindBy("ids", provider, id.ToString(), season is not null) is not null)
                {
                    return FindBy("ids", provider, id.ToString(), season is not null, season, episode);
                }
            }

            return null;
        }

        private static string? FindBy(string field, string provider, string id, bool? show = null, int? season = null, int? episode = null)
        {
            return Data["titles"]!.AsObject().FirstOrDefault(title => title.Value![field]?[provider]?.ToString() == id
                && (show is null || show == title.Value["season"] is not null)
                && (season is null || ((int?)title.Value["season"] == season && (int?)title.Value["episode"] == episode))).Key;
        }

        private sealed class Service(FakeMdbList mdblist, SyncKind kind) : ISyncService
        {
            public Task<IReadOnlyList<RemoteChange>?> ReadChangesAsync(string since, CancellationToken cancellationToken)
            {
                mdblist.OnRead?.Invoke(kind);
                if (mdblist.IsExpired(since))
                {
                    return Task.FromResult<IReadOnlyList<RemoteChange>?>(null);
                }

                return Task.FromResult<IReadOnlyList<RemoteChange>?>(mdblist._changedAt
                    .Where(change => change.Key.Kind == kind && string.CompareOrdinal(change.Value, since) > 0)
                    .OrderBy(change => change.Value, StringComparer.Ordinal)
                    .Select(change => new RemoteChange(
                        Title(change.Key.Title), Reported(kind, mdblist.Values[change.Key]), change.Value))
                    .ToList());
            }

            public Task<IReadOnlyList<RemoteChange>> ReadAllAsync(CancellationToken cancellationToken)
            {
                return Task.FromResult<IReadOnlyList<RemoteChange>>(mdblist.Empty ? [] : mdblist.Values
                    .Where(value => value.Key.Kind == kind && value.Value is not null)
                    .Select(value => new RemoteChange(Title(value.Key.Title), Reported(kind, value.Value), mdblist.ChangedAt(value.Key))).ToList());
            }

            // Only by an episode's own ids. One it knows but has nothing for
            // is answered too; one it doesn't know isn't.
            public Task<IReadOnlyDictionary<string, (string? Value, string? At)>> AskAsync(string type, string provider, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
            {
                var answers = new Dictionary<string, (string? Value, string? At)>();
                foreach (var id in ids)
                {
                    mdblist.Asked.Add($"{type} {provider} {id}");
                    if ((type == "movie" ? FindBy("ids", provider, id, false) : FindBy("episode_ids", provider, id)) is { } name)
                    {
                        var value = mdblist.Values.GetValueOrDefault((name, kind));
                        answers[id] = (Reported(kind, value), value is null ? null : mdblist.ChangedAt((name, kind)));
                    }
                }

                return Task.FromResult<IReadOnlyDictionary<string, (string? Value, string? At)>>(answers);
            }

            public Task<JsonObject> SendAsync(JsonObject payload, bool remove, CancellationToken cancellationToken)
            {
                if (mdblist.Fails?.Invoke(payload) == true)
                {
                    throw new InvalidOperationException("down");
                }

                foreach (var movie in payload["movies"]?.AsArray() ?? [])
                {
                    Write(movie!["ids"]!, null, null, movie, remove);
                }

                foreach (var show in payload["shows"]?.AsArray() ?? [])
                {
                    foreach (var season in show!["seasons"]!.AsArray())
                    {
                        foreach (var episode in season!["episodes"]!.AsArray())
                        {
                            Write(show["ids"]!, (int)season["number"]!, (int)episode!["number"]!, episode, remove);
                        }
                    }
                }

                return Task.FromResult(new JsonObject());
            }

            private void Write(JsonNode ids, int? season, int? episode, JsonNode entry, bool remove)
            {
                var name = Find(ids, season, episode, season is null ? null : entry["ids"]);
                if (name is null)
                {
                    return;
                }

                var watched = kind == SyncKind.Watched;
                mdblist.Sent.Add($"{(remove ? "un" : string.Empty)}{(watched ? "watch" : "rate")} {name}");
                mdblist.Change(name, kind, remove ? null : entry[watched ? "watched_at" : "rating"]!.ToString());
            }
        }

        // Its lists have a watch's own date, not when it was added
        private string? ChangedAt((string Title, SyncKind Kind) key) => key.Kind == SyncKind.Watched ? Values[key] : _changedAt.GetValueOrDefault(key);

        private bool IsExpired(string since)
        {
            return string.CompareOrdinal(since, TitleRules.Date(world.Time.AddDays(-30))) < 0;
        }
    }

    /// <summary>Keeps the state as JSON, as the file does.</summary>
    private sealed class Store : ISyncStore
    {
        private string _seen = "{}";
        private string _queue = "{}";
        private string? _syncedAt;

        public (Dictionary<string, SeenCopy> Seen, Dictionary<string, QueuedChange> Queue, string? SyncedAt) State =>
            (JsonSerializer.Deserialize<Dictionary<string, SeenCopy>>(_seen)!, JsonSerializer.Deserialize<Dictionary<string, QueuedChange>>(_queue)!, _syncedAt);

        public Task<(Dictionary<string, SeenCopy> Seen, Dictionary<string, QueuedChange> Queue, string? SyncedAt)> ReadAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(State);
        }

        public Task SaveAsync(StateChanges changes)
        {
            var (seen, queue, _) = State;
            changes.Apply(seen, queue);
            (_seen, _queue, _syncedAt) = (JsonSerializer.Serialize(seen), JsonSerializer.Serialize(queue), changes.SyncedAt ?? _syncedAt);
            return Task.CompletedTask;
        }
    }

    private sealed class Log : ISyncLog
    {
        public void Debug(string message)
        {
        }

        public void Warn(string message)
        {
        }
    }
}
