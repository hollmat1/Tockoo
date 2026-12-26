using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scheduler.Contracts;

public static class SchedulerJson
{
    /// <summary>Strict web-style options: unknown members are rejected so a typo in a DAG cannot be silently ignored.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public enum DependencyType { Hard, Soft }

/// <summary>What to do once nothing more can run but a failed job is still holding back hard dependants.</summary>
public enum FailurePolicy { WaitForIntervention, Complete }

public sealed record DagDefinition
{
    public int SchemaVersion { get; init; } = 1;
    public required string DagId { get; init; }
    public required string Revision { get; init; }
    public string? Description { get; init; }
    public int MaxParallelJobs { get; init; } = 4;
    public FailurePolicy FailurePolicy { get; init; } = FailurePolicy.WaitForIntervention;
    public IReadOnlyList<JobDefinition> Jobs { get; init; } = [];
}

public sealed record JobDefinition
{
    public required string Id { get; init; }
    public required string Node { get; init; }
    public required string Executable { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public int TimeoutSeconds { get; init; } = 3600;
    public RetryPolicy Retry { get; init; } = new();
    /// <summary>Non-secret environment values. Secrets must never appear in a DAG.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public IReadOnlyList<int> AllowedExitCodes { get; init; } = [0];
    /// <summary>True when re-running after an unknown outcome is safe. False requires an operator decision.</summary>
    public bool Idempotent { get; init; }
    public IReadOnlyList<DependencyDefinition> DependsOn { get; init; } = [];
}

public sealed record RetryPolicy
{
    public int MaxAttempts { get; init; } = 1;
    public int InitialDelaySeconds { get; init; } = 30;
    public double BackoffMultiplier { get; init; } = 2;
    public int MaxDelaySeconds { get; init; } = 3600;
}

public sealed record DependencyDefinition
{
    public required string JobId { get; init; }
    public DependencyType Type { get; init; } = DependencyType.Hard;
    /// <summary>Soft edges only: treat a skipped upstream as finished. Default is no.</summary>
    public bool AcceptSkipped { get; init; }
}
