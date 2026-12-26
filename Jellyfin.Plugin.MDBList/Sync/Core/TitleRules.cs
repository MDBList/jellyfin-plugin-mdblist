using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace MdbListSync;

/// <summary>
/// What a sync decides, on plain values only.
/// </summary>
internal static class TitleRules
{
    private const string DateFormat = "yyyy-MM-ddTHH:mm:ss";

    // More removals from the collection than this in one sync are held:
    // they're more likely a library that wasn't read right
    private const int RemovalMinBatch = 15;
    private const double RemovalMaxFraction = 0.30;

    // Dates this close are the same watch
    private const int ToleranceSeconds = 60;

    // The order MDBList looks a title up in: the first id both sides have
    // decides whether they are the same title
    private static readonly string[] _lookupOrder = ["mdblist", "imdb", "tmdb", "trakt", "tvdb"];

    private static readonly string[] _keyOrder = ["tmdb", "imdb", "tvdb", "trakt", "mdblist"];

    public static int RemovalLimit(int count)
    {
        return Math.Max(RemovalMinBatch, (int)(count * RemovalMaxFraction));
    }

    // --- titles

    public static bool SameIds(Dictionary<string, string> ids, Dictionary<string, string> other)
    {
        foreach (var provider in _lookupOrder)
        {
            if (ids.TryGetValue(provider, out var a) && other.TryGetValue(provider, out var b))
            {
                return a == b;
            }
        }

        return false;
    }

    public static bool Contradicts(Dictionary<string, string> ids, Dictionary<string, string> other)
    {
        // As MDBList does, a TVDB id only counts without a better one
        var same = other.Any(id => id.Key is "imdb" or "tmdb" && ids.GetValueOrDefault(id.Key) == id.Value);
        return other.Any(id => ids.TryGetValue(id.Key, out var value) && value != id.Value && !(same && id.Key == "tvdb"));
    }

    /// <summary>
    /// Whether both have an episode id of the same provider, and none is the
    /// same: the numbers alone don't make them one episode.
    /// </summary>
    public static bool IsOtherEpisode(ITitle title, ITitle other)
    {
        var shared = other.EpisodeIds.Where(id => title.EpisodeIds.ContainsKey(id.Key)).ToList();
        return shared.Count > 0 && shared.All(id => title.EpisodeIds[id.Key] != id.Value);
    }

    /// <summary>Whether titles that share a key, see <see cref="IdKeys"/>, are one: nothing says they aren't.</summary>
    public static bool IsSame(ITitle title, ITitle other) => !Contradicts(title.Ids, other.Ids) && !IsOtherEpisode(title, other);

    /// <summary>One key per id, an episode's with its numbers.</summary>
    public static IEnumerable<string> IdKeys(ITitle title)
    {
        var suffix = title.Type == "movie" ? string.Empty : string.Create(CultureInfo.InvariantCulture, $":{title.Season}:{title.Episode}");
        return title.Ids.Select(id => $"{title.Type}:{id.Key}:{id.Value}{suffix}");
    }

    public static IEnumerable<string> EpisodeIdKeys(ITitle title)
    {
        return title.EpisodeIds.Select(id => $"id:{id.Key}:{id.Value}");
    }

    /// <summary>The key a title is remembered under; null without an id MDBList looks titles up by.</summary>
    public static string? Key(ITitle title)
    {
        var provider = _keyOrder.FirstOrDefault(title.Ids.ContainsKey);
        if (provider is null)
        {
            return null;
        }

        return title.Type == "movie"
            ? $"movie:{provider}:{title.Ids[provider]}"
            : string.Create(CultureInfo.InvariantCulture, $"episode:{provider}:{title.Ids[provider]}:{title.Season}:{title.Episode}");
    }

    /// <summary>The key a library item is remembered under; episodes in one file each have their own.</summary>
    public static string CopyKey(ITitle title, LibraryCopy copy)
    {
        return title.Type == "movie" ? copy.Id : string.Create(CultureInfo.InvariantCulture, $"{copy.Id}|{title.Season}:{title.Episode}");
    }

    /// <summary>
    /// The library's titles: items that share an id become one, unless their
    /// other ids contradict it. Those MDBList can't look up are left out.
    /// </summary>
    public static List<SyncTitle> GroupTitles(IEnumerable<SyncTitle> items)
    {
        var index = new Dictionary<string, List<SyncTitle>>(StringComparer.Ordinal);
        var titles = new List<SyncTitle>();
        var merged = new HashSet<SyncTitle>();
        foreach (var item in items)
        {
            var matches = IdKeys(item).SelectMany(key => index.GetValueOrDefault(key) ?? []).Distinct()
                .Where(match => !merged.Contains(match) && IsSame(match, item)).ToList();
            var title = matches.FirstOrDefault();
            if (title is null)
            {
                title = new SyncTitle
                {
                    Type = item.Type,
                    Ids = new Dictionary<string, string>(item.Ids),
                    Season = item.Season,
                    Episode = item.Episode,
                    EpisodeIds = new Dictionary<string, string>(item.EpisodeIds),
                    Name = item.Name,
                };
                titles.Add(title);
            }

            foreach (var other in matches.Skip(1).Prepend(item))
            {
                if (!IsSame(title, other))
                {
                    continue;
                }

                title.Copies.AddRange(other.Copies);
                AddMissing(title.Ids, other.Ids);
                AddMissing(title.EpisodeIds, other.EpisodeIds);
                merged.Add(other);
            }

            foreach (var key in IdKeys(title))
            {
                if (!index.TryGetValue(key, out var found))
                {
                    index[key] = found = [];
                }

                if (!found.Contains(title))
                {
                    found.Add(title);
                }
            }
        }

        return titles.Where(title => !merged.Contains(title) && Key(title) is not null).ToList();
    }

    public static void AddMissing(Dictionary<string, string> ids, Dictionary<string, string> other)
    {
        foreach (var (provider, value) in other)
        {
            ids.TryAdd(provider, value);
        }
    }

    // --- values

    public static string? Date(DateTime? utc)
    {
        return utc?.ToString(DateFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>A date from MDBList; empty when there is none.</summary>
    public static string Date(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? Date(date.UtcDateTime)!
            : string.Empty;
    }

    public static DateTime? ParseDate(string? value)
    {
        return string.IsNullOrEmpty(value)
            ? null
            : DateTime.ParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    /// <summary>
    /// Whether a watch is a later one than another, not the same one with a
    /// slightly different date.
    /// </summary>
    public static bool IsNewer(string? date, string? than)
    {
        if (string.IsNullOrEmpty(date) || string.IsNullOrEmpty(than))
        {
            return !string.IsNullOrEmpty(date);
        }

        return (ParseDate(date)!.Value - ParseDate(than)!.Value).TotalSeconds > ToleranceSeconds;
    }

    private static bool IsAfter(string? date, string? than)
    {
        return string.CompareOrdinal(date ?? string.Empty, than ?? string.Empty) > 0;
    }

    /// <summary>Whether the library item has something it didn't have before. Losing it isn't one.</summary>
    public static bool IsNew(SyncKind kind, string? value, string? before)
    {
        return value is not null && (before is null || (kind == SyncKind.Watched ? IsNewer(value, before) : value != before));
    }

    /// <summary>
    /// Whether a change made in the library still has to be sent: the later
    /// watch wins, and otherwise the later change.
    /// </summary>
    public static bool Wins(SyncKind kind, QueuedChange change, RemoteChange? remote)
    {
        if (remote is null)
        {
            return true;
        }

        if (kind == SyncKind.Watched && change.Value is not null && remote.Value is not null)
        {
            return IsNewer(change.Value, remote.Value);
        }

        return change.Value != remote.Value && !IsAfter(remote.At, change.At);
    }

    /// <summary>
    /// Whether a library item has to be changed to have a title's value. One
    /// with a later date is left alone: MDBList can have an earlier one for the
    /// same watch. So is one being played again, unless watched since.
    /// </summary>
    public static bool NeedsChange(SyncKind kind, LibraryCopy copy, string? value, string? before)
    {
        if (kind == SyncKind.Ratings || value is null)
        {
            return copy.Value != value;
        }

        return copy.Value is not null ? IsNewer(value, copy.Value) : !copy.Partial || before is null || IsNewer(value, copy.PlayedAt);
    }

    // --- sending

    /// <summary>The /sync/* payload for titles of one type; without a field, for their removal.</summary>
    public static JsonObject Payload(IReadOnlyList<QueuedChange> titles, string? field, Func<QueuedChange, JsonNode?> valueOf)
    {
        if (titles[0].Type == "movie")
        {
            return new JsonObject { ["movies"] = Entries(titles, title => new JsonObject { ["ids"] = IdsNode(title.Ids) }) };
        }

        var shows = new JsonArray();
        foreach (var show in titles.GroupBy(title => string.Join('|', title.Ids.OrderBy(id => id.Key, StringComparer.Ordinal))))
        {
            var seasons = new JsonArray();
            foreach (var season in show.GroupBy(title => title.Season!.Value).OrderBy(season => season.Key))
            {
                var episodes = Entries(season, title =>
                {
                    var entry = new JsonObject { ["number"] = title.Episode!.Value };
                    if (title.EpisodeIds.Count > 0)
                    {
                        // MDBList finds the episode by these even where the
                        // library numbers it differently
                        entry["ids"] = IdsNode(title.EpisodeIds);
                    }

                    return entry;
                });
                seasons.Add(new JsonObject { ["number"] = season.Key, ["episodes"] = episodes });
            }

            shows.Add(new JsonObject { ["ids"] = IdsNode(show.First().Ids), ["seasons"] = seasons });
        }

        return new JsonObject { ["shows"] = shows };

        JsonArray Entries(IEnumerable<QueuedChange> entryTitles, Func<QueuedChange, JsonObject> build)
        {
            var array = new JsonArray();
            foreach (var title in entryTitles)
            {
                var entry = build(title);
                if (field is not null)
                {
                    entry[field] = valueOf(title);
                }

                array.Add(entry);
            }

            return array;
        }
    }

    private static JsonObject IdsNode(Dictionary<string, string> ids)
    {
        var node = new JsonObject();
        foreach (var (provider, value) in ids)
        {
            node[provider] = provider is not ("imdb" or "mdblist") && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : value;
        }

        return node;
    }
}
