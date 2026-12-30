using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tockoo.Contracts;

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

/// <summary>
/// What to do once nothing more can run but a failed job is still holding back hard dependants. Complete ends the run, so the next
/// scheduled one can start; its failed jobs can still be retried. WaitForIntervention keeps it open for an operator.
/// </summary>
public enum FailurePolicy { WaitForIntervention, Complete }

/// <summary>What a schedule does when an earlier run of the same DAG has not finished.</summary>
public enum OverlapPolicy { Skip, Start }

/// <summary>What a schedule does about start times that passed while no scheduler was running.</summary>
public enum MissedPolicy { RunOnce, Skip }

/// <summary>Starts the DAG by the clock. The newest published revision decides; a DAG without a schedule only starts by hand.</summary>
public sealed record ScheduleDefinition
{
    /// <summary>Five fields: minute, hour, day of month, month, day of week.</summary>
    public required string Cron { get; init; }
    /// <summary>IANA or Windows time zone name.</summary>
    public string TimeZone { get; init; } = "UTC";
    public OverlapPolicy IfRunning { get; init; } = OverlapPolicy.Skip;
    public MissedPolicy IfMissed { get; init; } = MissedPolicy.RunOnce;
}

/// <summary>Succeeded: every job of the other DAG's run succeeded. Finished: it ended, with or without failures, but was not cancelled.</summary>
public enum StartCondition { Succeeded, Finished }

/// <summary>Another DAG whose run must end first. With several, each must have ended a run that has not been used yet.</summary>
public sealed record StartAfterDefinition
{
    public required string DagId { get; init; }
    public StartCondition When { get; init; } = StartCondition.Succeeded;
}

public sealed record DagDefinition
{
    public int SchemaVersion { get; init; } = 1;
    public required string DagId { get; init; }
    public required string Revision { get; init; }
    public string? Description { get; init; }
    public int MaxParallelJobs { get; init; } = 4;
    public FailurePolicy FailurePolicy { get; init; } = FailurePolicy.Complete;
    public ScheduleDefinition? Schedule { get; init; }
    public IReadOnlyList<StartAfterDefinition>? StartAfter { get; init; }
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
