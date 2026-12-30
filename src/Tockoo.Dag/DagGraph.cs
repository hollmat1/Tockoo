using Tockoo.Contracts;

namespace Tockoo.Dag;

public sealed record PathStep(string JobId, DependencyType? Via);
public sealed record BreadcrumbResult(IReadOnlyList<IReadOnlyList<PathStep>> Paths, bool Truncated);

public static class DagGraph
{
    /// <summary>Returns the jobs that form a cycle, or null. Works by repeatedly removing jobs without unresolved upstreams.</summary>
    public static IReadOnlyList<string>? FindCycle(DagDefinition dag) => FindCycle(dag.Jobs.ToDictionary(j => j.Id, j => j.DependsOn.Select(d => d.JobId).ToHashSet()));

    /// <summary>The same for any graph, given as the upstreams of every node. The dictionary is used up.</summary>
    internal static IReadOnlyList<string>? FindCycle(Dictionary<string, HashSet<string>> left)
    {
        while (true)
        {
            var free = left.Where(p => !p.Value.Overlaps(left.Keys)).Select(p => p.Key).ToList();
            if (free.Count == 0) break;
            free.ForEach(f => left.Remove(f));
        }
        if (left.Count == 0) return null;
        // Every remaining job has a remaining upstream, so walking upstream must revisit a job.
        var path = new List<string> { left.Keys.First() };
        while (true)
        {
            var next = left[path[^1]].First(left.ContainsKey);
            var at = path.IndexOf(next);
            path.Add(next);
            if (at >= 0) { path.Reverse(); return path[..(path.Count - at)]; }
        }
    }

    /// <summary>Every root-to-job path. The number of paths can grow exponentially, so it is capped and says so.</summary>
    public static BreadcrumbResult Breadcrumbs(DagDefinition dag, string jobId, int limit = 200)
    {
        var jobs = dag.Jobs.ToDictionary(j => j.Id);
        var paths = new List<IReadOnlyList<PathStep>>();
        var truncated = false;
        void Walk(string id, List<PathStep> tail)
        {
            if (truncated) return;
            var job = jobs[id];
            if (job.DependsOn.Count == 0)
            {
                if (paths.Count >= limit) { truncated = true; return; }
                paths.Add([new PathStep(id, null), .. Enumerable.Reverse(tail)]);
                return;
            }
            foreach (var d in job.DependsOn)
            {
                tail.Add(new PathStep(id, d.Type));
                Walk(d.JobId, tail);
                tail.RemoveAt(tail.Count - 1);
            }
        }
        if (jobs.ContainsKey(jobId)) Walk(jobId, []);
        return new(paths, truncated);
    }
}
