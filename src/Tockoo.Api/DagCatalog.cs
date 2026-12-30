using System.Text.Json;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Dispatch;
using Tockoo.Persistence;

namespace Tockoo.Api;

public sealed class ValidationException(IReadOnlyList<string> errors) : Exception("The definition is not valid.")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

public sealed class DagPolicyOptions
{
    /// <summary>Command policy per node. A listed node overrides what its agent advertises.</summary>
    public Dictionary<string, CommandPolicy> Nodes { get; set; } = [];
    /// <summary>Also accept nodes that are not listed here but have registered themselves.</summary>
    public bool AcceptRegisteredNodes { get; set; } = true;
    public int MaxJobs { get; set; } = 500;
}

/// <summary>Definition lifecycle: Draft, Validated, Published, Retired. Published content never changes.</summary>
public sealed class DagCatalog(IDagDefinitionRepository store, IDagValidator validator, INodeRegistry nodes, IRunRepository runs, DagPolicyOptions policy)
{
    public Task<IReadOnlyList<DagRecord>> ListAsync(string? dagId, CancellationToken ct) => store.ListAsync(dagId, ct);

    public async Task<DagRecord> GetAsync(string dagId, string revision, CancellationToken ct) =>
        await store.GetAsync(dagId, revision, ct) ?? throw new NotFoundException($"'{dagId}' has no revision '{revision}'.");

    public async Task<IReadOnlyList<string>> CheckAsync(DagDefinition dag, CancellationToken ct)
    {
        var known = new Dictionary<string, CommandPolicy>(policy.Nodes, StringComparer.Ordinal);
        if (policy.AcceptRegisteredNodes)
            foreach (var n in await nodes.ListAsync(ct))
            {
                var c = JsonSerializer.Deserialize<NodeCapabilities>(n.CapabilitiesJson, SchedulerJson.Options)!;
                known.TryAdd(n.NodeId, new() { AllowedRoots = [.. c.AllowedRoots], AllowedExtensions = [.. c.AllowedExtensions] });
            }
        return validator.Validate(dag, known);
    }

    /// <summary>Also checks the DAGs this one starts after. Only for publishing: a run started by hand does not need them.</summary>
    public async Task<IReadOnlyList<string>> CheckAllAsync(DagDefinition dag, CancellationToken ct)
    {
        var errors = (await CheckAsync(dag, ct)).ToList();
        if (dag.StartAfter is null || DagLinks.Check(dag).Count > 0) return errors;
        var others = (await LatestAsync(ct)).Where(d => !d.DagId.Equals(dag.DagId, StringComparison.OrdinalIgnoreCase)).ToList();
        errors.AddRange(dag.StartAfter.Where(l => !others.Exists(o => o.DagId.Equals(l.DagId, StringComparison.OrdinalIgnoreCase))).Select(l => $"startAfter: '{l.DagId}' has no published revision."));
        // Mistakes in other DAGs are not this one's fault.
        if (DagLinks.FindCycle([dag, .. others.Where(o => DagLinks.Check(o).Count == 0)]) is { } cycle && cycle.Contains(dag.DagId)) errors.Add(DagLinks.CycleText(cycle));
        return errors;
    }

    /// <summary>The newest published definition of every DAG.</summary>
    public async Task<IReadOnlyList<DagDefinition>> LatestAsync(CancellationToken ct) => [.. (await store.ListAsync(null, ct))
        .GroupBy(r => r.DagId, StringComparer.OrdinalIgnoreCase).Select(Latest).OfType<DagRecord>().Select(r => DagParser.Parse(r.Json))];

    public async Task<DagRecord> SaveDraftAsync(string json, string actor, CancellationToken ct)
    {
        var dag = DagParser.Parse(json);
        // Names become file and blob paths, so even drafts need valid ones.
        var naming = validator.Validate(dag, new Dictionary<string, CommandPolicy>()).Where(e => e.StartsWith("dagId") || e.StartsWith("revision")).ToList();
        if (naming.Count > 0) throw new ValidationException(naming);
        var existing = await store.GetAsync(dag.DagId, dag.Revision, ct);
        if (existing is { Status: DefinitionStatus.Published or DefinitionStatus.Retired })
            throw new ConflictException($"Revision {dag.Revision} is {existing.Status} and can no longer be changed. Use a new revision.");
        var canonical = DagParser.Canonicalize(dag);
        await store.SaveAsync(new(dag.DagId, dag.Revision, canonical, DagParser.Hash(canonical), DefinitionStatus.Draft, existing?.CreatedUtc ?? DateTime.UtcNow, null, existing?.ETag), ct);
        await runs.AuditAsync(actor, "SaveDraft", $"{dag.DagId}/{dag.Revision}", null, ct);
        return await GetAsync(dag.DagId, dag.Revision, ct);
    }

    public async Task<DagRecord> MoveAsync(string dagId, string revision, DefinitionStatus to, string actor, CancellationToken ct)
    {
        var record = await GetAsync(dagId, revision, ct);
        if (record.Status == to) return record;
        var allowed = (record.Status, to) is (DefinitionStatus.Draft, DefinitionStatus.Validated) or (DefinitionStatus.Draft or DefinitionStatus.Validated, DefinitionStatus.Published)
            or (DefinitionStatus.Published, DefinitionStatus.Retired);
        if (!allowed) throw new ConflictException($"A definition cannot go from {record.Status} to {to}.");
        if (to != DefinitionStatus.Retired && await CheckAllAsync(DagParser.Parse(record.Json), ct) is { Count: > 0 } errors) throw new ValidationException(errors);
        await store.SaveAsync(record with { Status = to, PublishedUtc = to == DefinitionStatus.Published ? DateTime.UtcNow : record.PublishedUtc }, ct);
        await runs.AuditAsync(actor, to.ToString(), $"{dagId}/{revision}", new { record.ContentHash }, ct);
        return await GetAsync(dagId, revision, ct);
    }

    public static DagRecord? Latest(IEnumerable<DagRecord> records) =>
        records.Where(r => r.Status == DefinitionStatus.Published).OrderBy(r => r.PublishedUtc).ThenBy(r => r.Revision, StringComparer.Ordinal).LastOrDefault();

    public async Task<string> StartRunAsync(string dagId, string? revision, string actor, string key, CancellationToken ct)
    {
        var record = revision is null
            ? Latest(await store.ListAsync(dagId, ct)) ?? throw new NotFoundException($"'{dagId}' has no published revision.")
            : await GetAsync(dagId, revision, ct);
        if (record.Status != DefinitionStatus.Published) throw new ConflictException($"Revision {record.Revision} is {record.Status}; only published revisions can run.");
        var dag = DagParser.Parse(record.Json);
        await EnsureRunnableAsync(dag, ct);
        return await runs.CreateRunAsync(new(actor, key, "StartRun", $"{dagId}/{revision ?? "latest"}"), dag, ct);
    }

    /// <summary>Files and blobs can be edited outside the publishing API, so definitions are checked once more before anything starts.</summary>
    public async Task EnsureRunnableAsync(DagDefinition dag, CancellationToken ct)
    {
        if (await CheckAsync(dag, ct) is { Count: > 0 } errors) throw new ValidationException(errors);
    }
}
