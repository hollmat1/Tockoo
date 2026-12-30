using System.Text.RegularExpressions;
using Tockoo.Contracts;

namespace Tockoo.Dag;

public interface IDagValidator
{
    /// <summary>Returns every problem found; an empty list means the definition is valid.</summary>
    IReadOnlyList<string> Validate(DagDefinition dag, IReadOnlyDictionary<string, CommandPolicy> nodes);
}

public sealed partial class DagValidator(int maxJobs = 500, int maxEdges = 5000) : IDagValidator
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvPattern();

    public IReadOnlyList<string> Validate(DagDefinition dag, IReadOnlyDictionary<string, CommandPolicy> nodes)
    {
        var errors = new List<string>();
        if (dag.SchemaVersion != 1) errors.Add($"Unsupported schemaVersion {dag.SchemaVersion}; expected 1.");
        if (!IsId(dag.DagId)) errors.Add("dagId must be 1-100 letters, digits, '.', '_' or '-'.");
        if (!IsId(dag.Revision)) errors.Add("revision must be 1-100 letters, digits, '.', '_' or '-'.");
        if (dag.MaxParallelJobs is < 1 or > 1000) errors.Add("maxParallelJobs must be between 1 and 1000.");
        if (dag.Schedule is { } schedule && ScheduleClock.Check(schedule) is { } problem) errors.Add($"schedule: {problem}.");
        errors.AddRange(DagLinks.Check(dag));
        if (dag.Jobs is not { Count: > 0 }) { errors.Add("A DAG needs at least one job."); return errors; }
        if (dag.Jobs.Any(j => j is null || j.Arguments is null || j.DependsOn is null || j.Retry is null || j.AllowedExitCodes is null
                || j.DependsOn.Contains(null!) || j.Arguments.Contains(null!) || j.Environment?.Values.Contains(null!) == true))
        { errors.Add("Null is not allowed in jobs, arguments, dependsOn, retry, environment or allowedExitCodes."); return errors; }
        if (dag.Jobs.Count > maxJobs) errors.Add($"Too many jobs ({dag.Jobs.Count}); the limit is {maxJobs}.");
        if (dag.Jobs.Sum(j => j.DependsOn.Count) > maxEdges) errors.Add($"Too many dependencies; the limit is {maxEdges}.");

        // IDs are SQL keys under a case-insensitive collation, so case-only differences count as duplicates.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exact = dag.Jobs.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var job in dag.Jobs)
        {
            void Add(string message) => errors.Add($"Job '{job.Id}': {message}.");
            if (!IsId(job.Id)) Add("id must be 1-100 letters, digits, '.', '_' or '-'");
            if (!ids.Add(job.Id)) Add("duplicate id");
            if (job.TimeoutSeconds is < 1 or > 604800) Add("timeoutSeconds must be between 1 and 604800");
            if (job.Retry.MaxAttempts is < 1 or > 100) Add("retry.maxAttempts must be between 1 and 100");
            if (job.Retry.InitialDelaySeconds < 0 || job.Retry.MaxDelaySeconds is < 0 or > 86400) Add("retry delays must be between 0 and 86400 seconds");
            if (job.Retry.BackoffMultiplier is not (>= 1 and <= 10)) Add("retry.backoffMultiplier must be between 1 and 10");
            if (job.AllowedExitCodes.Count == 0) Add("allowedExitCodes must not be empty");
            foreach (var name in job.Environment?.Keys ?? [])
                if (!EnvPattern().IsMatch(name) || name.StartsWith("SCHEDULER_", StringComparison.OrdinalIgnoreCase)) Add($"environment name '{name}' is not allowed");
            if (!nodes.TryGetValue(job.Node, out var policy)) Add($"unknown node '{job.Node}'");
            else foreach (var e in policy.Check(job)) Add(e);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in job.DependsOn)
            {
                if (d.JobId == job.Id) Add("depends on itself");
                else if (!exact.Contains(d.JobId)) Add($"depends on unknown job '{d.JobId}'");
                if (!seen.Add(d.JobId)) Add($"lists dependency '{d.JobId}' more than once");
                if (d is { AcceptSkipped: true, Type: DependencyType.Hard }) Add($"acceptSkipped on '{d.JobId}' is only valid for soft dependencies");
            }
        }
        if (errors.Count == 0 && DagGraph.FindCycle(dag) is { } cycle) errors.Add($"Dependency cycle: {string.Join(" -> ", cycle)}.");
        return errors;
    }

    private static bool IsId(string? s) => s is not null && IdPattern().IsMatch(s);
}
