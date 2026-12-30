using Tockoo.Contracts;

namespace Tockoo.Dag;

/// <summary>The upstream DAGs that count for a DAG, or why its startAfter is ignored.</summary>
public sealed record ResolvedLinks(IReadOnlyList<StartAfterDefinition> Upstreams, string? Problem);

/// <summary>Rules for DAGs that start after other DAGs.</summary>
public static class DagLinks
{
    /// <summary>Problems that can be seen without knowing the other DAGs.</summary>
    public static IReadOnlyList<string> Check(DagDefinition dag)
    {
        if (dag.StartAfter is not { } list) return [];
        if (list.Count is 0 or > 50 || list.Any(l => l?.DagId is null)) return ["startAfter: list 1 to 50 DAGs, or leave it out."];
        var errors = list.GroupBy(l => l.DagId, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => $"startAfter: '{g.Key}' is listed more than once.").ToList();
        if (list.Any(l => l.DagId.Equals(dag.DagId, StringComparison.OrdinalIgnoreCase))) errors.Add("startAfter: a DAG cannot start after itself.");
        if (dag.Schedule is not null) errors.Add("startAfter: use either schedule or startAfter, not both.");
        return errors;
    }

    /// <summary>Returns DAGs that wait for each other in a circle, or null. DAGs that are not in the list are ignored.</summary>
    public static IReadOnlyList<string>? FindCycle(IEnumerable<DagDefinition> dags)
    {
        var all = dags.ToDictionary(d => d.DagId, StringComparer.OrdinalIgnoreCase);
        return DagGraph.FindCycle(all.Values.ToDictionary(d => d.DagId,
            d => (d.StartAfter ?? []).Where(l => all.ContainsKey(l.DagId)).Select(l => all[l.DagId].DagId).ToHashSet()));
    }

    /// <summary>
    /// What each DAG with a startAfter waits for. Publishing refuses bad ones, but files and blobs can be edited by hand, and one
    /// mistake must not stop the other DAGs.
    /// </summary>
    public static IReadOnlyDictionary<string, ResolvedLinks> Resolve(IEnumerable<DagDefinition> latest)
    {
        var result = new Dictionary<string, ResolvedLinks>(StringComparer.OrdinalIgnoreCase);
        var good = new Dictionary<string, DagDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in latest.Where(d => d.StartAfter is not null))
            if (Check(d) is { Count: > 0 } errors) result[d.DagId] = new([], string.Join(" ", errors));
            else good[d.DagId] = d;
        while (FindCycle(good.Values) is { } cycle)
            foreach (var id in cycle.Distinct())
            {
                good.Remove(id);
                result[id] = new([], CycleText(cycle));
            }
        foreach (var d in good.Values) result[d.DagId] = new(d.StartAfter!, null);
        return result;
    }

    public static string CycleText(IReadOnlyList<string> cycle) => $"startAfter: these DAGs wait for each other: {string.Join(" -> ", cycle)}.";
}
