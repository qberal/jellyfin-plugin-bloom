using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>A movie of one library, as seen by the version planner.</summary>
/// <param name="Id">Item id.</param>
/// <param name="Federated">Whether it comes from a friend.</param>
/// <param name="Keys">Provider keys ("tmdb:27205"...).</param>
/// <param name="Width">Video width (0 if unknown).</param>
/// <param name="PrimaryVersionId">Version it is currently attached to.</param>
/// <param name="Audience">The users who see it (null: everyone).</param>
public sealed record VersionCandidate(Guid Id, bool Federated, IReadOnlyList<string> Keys, int Width, Guid? PrimaryVersionId, IReadOnlyCollection<Guid>? Audience = null);

/// <summary>
/// Decides which copies of a movie are shown as one movie with several versions: ours first (played by
/// default), then our friends'. Only friends' copies are ever attached: our own movies are never merged
/// with each other, and a friend's copy is never the one a local copy is attached to.
/// </summary>
public static class VersionPlanner
{
    /// <summary>
    /// Plans the versions of one library.
    /// </summary>
    /// <param name="movies">Every movie of the library, alternate versions included.</param>
    /// <param name="enabled">Whether versions are grouped at all (false: every friend's copy stands alone).</param>
    /// <returns>For every friend's copy, the movie it is a version of (null: stands alone).</returns>
    public static Dictionary<Guid, Guid?> Plan(IReadOnlyList<VersionCandidate> movies, bool enabled)
    {
        var plan = movies.Where(m => m.Federated).ToDictionary(m => m.Id, _ => (Guid?)null);
        if (!enabled)
        {
            return plan;
        }

        foreach (var group in Groups(movies).Where(g => g.Count > 1 && g.Any(m => m.Federated)))
        {
            var primary = PickPrimary(group);

            // Jellyfin hides a version behind its movie even from a user who can't see that movie: a copy is only
            // attached to a movie seen by everyone who sees the copy.
            foreach (var copy in group.Where(m => m.Federated && m.Id != primary.Id && Covers(primary.Audience, m.Audience)))
            {
                plan[copy.Id] = primary.Id;
            }
        }

        return plan;
    }

    /// <summary>
    /// Lists the copies of each movie that only friends have and that is shown as one item: the one played by default
    /// first, then the others from the best to the worst.
    /// </summary>
    /// <param name="movies">Every movie of the library, alternate versions included.</param>
    /// <param name="plan">The plan of <see cref="Plan"/>.</param>
    /// <returns>For every copy of such a movie, all its copies in order.</returns>
    public static Dictionary<Guid, List<Guid>> FriendsOnlyGroups(IReadOnlyList<VersionCandidate> movies, IReadOnlyDictionary<Guid, Guid?> plan)
    {
        var byId = movies.ToDictionary(m => m.Id);
        var result = new Dictionary<Guid, List<Guid>>();
        foreach (var group in plan.Where(p => p.Value is not null).GroupBy(p => p.Value!.Value))
        {
            if (!byId.TryGetValue(group.Key, out var primary) || !primary.Federated)
            {
                continue;
            }

            var members = group.Select(p => byId[p.Key]).OrderByDescending(m => m.Width).ThenBy(m => m.Id).Select(m => m.Id).Prepend(primary.Id).ToList();
            foreach (var id in members)
            {
                result[id] = members;
            }
        }

        return result;
    }

    /// <summary>
    /// Lists the friends to name on the posters of each series only friends have. Jellyfin shows such a series once,
    /// with one copy's poster and the others' seasons merged in: each copy's badge names its own friend first, then the
    /// others. Not a friend some of the users who see that copy don't see: its name would tell them it exists.
    /// </summary>
    /// <param name="series">Every series of the library (their provider keys, audiences and whether they are a friend's).</param>
    /// <param name="friendOf">The friend a series comes from.</param>
    /// <param name="friendOrder">Friends in the order they are named after the copy's own.</param>
    /// <returns>For every copy of such a series that more than one friend has, the friends to name.</returns>
    public static Dictionary<Guid, List<string>> SharedSeries(IReadOnlyList<VersionCandidate> series, Func<Guid, string?> friendOf, IReadOnlyList<string> friendOrder)
    {
        var rank = friendOrder.Select((id, i) => (id, i)).DistinctBy(p => p.id).ToDictionary(p => p.id, p => p.i, StringComparer.Ordinal);
        var result = new Dictionary<Guid, List<string>>();
        foreach (var group in Groups(series).Where(g => g.Count > 1 && g.All(s => s.Federated)))
        {
            foreach (var copy in group)
            {
                if (friendOf(copy.Id) is not string own)
                {
                    continue;
                }

                var friends = group
                    .Where(other => Covers(other.Audience, copy.Audience))
                    .Select(other => friendOf(other.Id))
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id == own ? -1 : rank.GetValueOrDefault(id, int.MaxValue))
                    .ThenBy(id => id, StringComparer.Ordinal)
                    .ToList();
                if (friends.Count > 1)
                {
                    result[copy.Id] = friends;
                }
            }
        }

        return result;
    }

    private static VersionCandidate PickPrimary(List<VersionCandidate> group)
    {
        var ids = group.Select(m => m.Id).ToHashSet();
        var locals = group.Where(m => !m.Federated).ToList();
        if (locals.Count > 0)
        {
            // Our movie (not one of its own versions), the best one if we have several.
            return locals
                .OrderBy(m => m.PrimaryVersionId is Guid p && ids.Contains(p) ? 1 : 0)
                .ThenByDescending(m => m.Width)
                .ThenBy(m => m.Id)
                .First();
        }

        // Only friends have it. The copy shown must be seen by everyone who sees one of the copies (a friend everyone
        // sees before one only some users see); failing that, by as many users as possible.
        var seenByAll = group.Where(m => group.All(o => Covers(m.Audience, o.Audience))).ToList();
        var eligible = seenByAll.Count > 0
            ? seenByAll
            : group.GroupBy(m => m.Audience?.Count ?? int.MaxValue).OrderByDescending(g => g.Key).First().ToList();

        // Keep the current choice when there is one, so nothing moves around.
        var current = eligible.FirstOrDefault(m => m.PrimaryVersionId is null && group.Any(o => o.PrimaryVersionId == m.Id));
        return current ?? eligible.OrderByDescending(m => m.Width).ThenBy(m => m.Id).First();
    }

    /// <summary>
    /// Whether everyone who sees a copy seen by <paramref name="inner"/> also sees one seen by <paramref name="outer"/>.
    /// </summary>
    /// <param name="outer">Users who see the first copy (null: everyone).</param>
    /// <param name="inner">Users who see the second copy (null: everyone).</param>
    /// <returns>Whether the first is seen by all who see the second.</returns>
    public static bool Covers(IReadOnlyCollection<Guid>? outer, IReadOnlyCollection<Guid>? inner)
        => outer is null || (inner is not null && inner.All(outer.Contains));

    /// <summary>
    /// Groups movies (or series) sharing a provider id (directly or through another copy).
    /// </summary>
    /// <param name="movies">Movies or series.</param>
    /// <returns>The groups, one per movie or series.</returns>
    internal static IEnumerable<List<VersionCandidate>> Groups(IReadOnlyList<VersionCandidate> movies)
    {
        var parent = Enumerable.Range(0, movies.Count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < movies.Count; i++)
        {
            foreach (var key in movies[i].Keys)
            {
                if (byKey.TryGetValue(key, out var other))
                {
                    parent[Find(i)] = Find(other);
                }
                else
                {
                    byKey[key] = i;
                }
            }
        }

        return Enumerable.Range(0, movies.Count)
            .GroupBy(Find)
            .Select(g => g.Select(i => movies[i]).ToList());
    }
}
