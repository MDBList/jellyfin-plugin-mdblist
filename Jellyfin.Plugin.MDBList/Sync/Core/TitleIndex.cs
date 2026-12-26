using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MdbListSync;

/// <summary>
/// Finds titles by those of another service, or of an earlier version of the
/// library.
/// </summary>
/// <typeparam name="T">What is indexed.</typeparam>
internal sealed class TitleIndex<T>
    where T : class, ITitle
{
    private readonly Dictionary<string, List<T>> _byKey = new(StringComparer.Ordinal);

    public TitleIndex(IEnumerable<T> titles)
    {
        foreach (var title in titles)
        {
            foreach (var key in TitleRules.IdKeys(title).Concat(TitleRules.EpisodeIdKeys(title)))
            {
                if (!_byKey.TryGetValue(key, out var found))
                {
                    _byKey[key] = found = [];
                }

                if (!found.Contains(title))
                {
                    found.Add(title);
                }
            }
        }
    }

    /// <summary>Titles that are this one, as copies in the library are.</summary>
    public List<T> Same(ITitle title)
    {
        return Find(TitleRules.IdKeys(title)).Where(other => TitleRules.IsSame(other, title)).ToList();
    }

    /// <summary>
    /// Titles with nothing against them being this one: they share an id and
    /// contradict none, and an episode has the same numbers too.
    /// </summary>
    public List<T> Exact(ITitle title)
    {
        return Find(TitleRules.IdKeys(title))
            .Where(other => !TitleRules.Contradicts(other.Ids, title.Ids)
                && ((other.EpisodeIds.Count == 0 && title.EpisodeIds.Count == 0) || TitleRules.SameIds(other.EpisodeIds, title.EpisodeIds)))
            .ToList();
    }

    /// <summary>
    /// Every title that is this one. Without an exact one, an episode's own ids
    /// go first, as its numbers can differ between metadata sources.
    /// </summary>
    public List<T> Find(ITitle title)
    {
        var exact = Exact(title);
        if (exact.Count > 0)
        {
            return exact;
        }

        var byEpisodeId = Find(TitleRules.EpisodeIdKeys(title));
        return byEpisodeId.Count > 0
            ? byEpisodeId
            : Find(TitleRules.IdKeys(title)).Where(other => TitleRules.SameIds(other.Ids, title.Ids)).ToList();
    }

    private List<T> Find(IEnumerable<string> keys)
    {
        return keys.SelectMany(key => _byKey.GetValueOrDefault(key) ?? []).Distinct().ToList();
    }
}
