using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace MdbListSync;

/// <summary>Per-title rejections in an otherwise successful sync POST.</summary>
internal static class WriteResult
{
    // An unresolved show covers its episodes. For a numbered episode the
    // API returns the show's ids, whereas a direct refusal uses episode ids.
    public static HashSet<QueuedChange> Rejected(JsonObject reply, IReadOnlyCollection<QueuedChange> batch)
    {
        var rejected = new HashSet<QueuedChange>();
        if (reply["errors"] is JsonArray errors)
        {
            foreach (var error in errors)
            {
                Match((error as JsonObject)?["type"]?.ToString(), error);
            }
        }
        else if (reply["errors"] is not null || reply["error"] is not null)
        {
            rejected.UnionWith(batch);
        }

        if (reply["not_found"] is JsonObject missing)
        {
            foreach (var (group, rows) in missing)
            {
                if (rows is JsonArray entries)
                {
                    foreach (var row in entries)
                    {
                        Match(group.TrimEnd('s'), row);
                    }
                }
                else if (rows?.ToString() != "0")
                {
                    rejected.UnionWith(batch);
                }
            }
        }
        else if (reply["not_found"] is not null)
        {
            rejected.UnionWith(batch);
        }

        return rejected;

        void Match(string? type, JsonNode? row)
        {
            if (row is not JsonObject entry)
            {
                rejected.UnionWith(batch);
                return;
            }

            var ids = ((entry["show"] as JsonObject)?["ids"] ?? entry["ids"]) as JsonObject;
            var season = entry["season_number"] ?? entry[type == "season" ? "number" : "season"];
            var episode = entry["episode_number"] ?? (type == "episode" ? entry["number"] : null);
            var matches = batch.Where(item =>
                (season is null || item.Season?.ToString(CultureInfo.InvariantCulture) == season.ToString()) &&
                (episode is null || item.Episode?.ToString(CultureInfo.InvariantCulture) == episode.ToString()) &&
                ids is not null && ids.Any(id => id.Value is not null &&
                    (type == "episode" && season is null ? item.EpisodeIds : item.Ids)
                        .GetValueOrDefault(id.Key) == id.Value.ToString())).ToList();

            // Without a usable identity no member is safe to acknowledge.
            rejected.UnionWith(matches.Count == 0 ? batch : matches);
        }
    }
}
