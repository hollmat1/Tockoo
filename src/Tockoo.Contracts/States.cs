namespace Tockoo.Contracts;

public enum JobState { Pending, Ready, Dispatched, Running, RetryScheduled, Failed, Succeeded, Blocked, Skipped, Cancelled }

public enum RunState { Pending, Running, WaitingForIntervention, Succeeded, CompletedWithFailures, Failed, Cancelled }

/// <summary>How a single attempt ended. <see cref="Unknown"/> means nobody can prove whether the command finished.</summary>
public enum AttemptOutcome { Succeeded, Failed, TimedOut, Cancelled, Rejected, Unknown }

public enum DefinitionStatus { Draft, Validated, Published, Retired }

public static class StateExtensions
{
    public static bool IsTerminal(this RunState s) =>
        s is RunState.Succeeded or RunState.CompletedWithFailures or RunState.Failed or RunState.Cancelled;

    public static bool IsInFlight(this JobState s) => s is JobState.Dispatched or JobState.Running;
}

/// <summary>Messages delivered to a run's orchestration through the transactional outbox.</summary>
public static class RunEventKinds
{
    public const string Start = "Start";
    public const string JobCompleted = "JobCompleted";
    public const string LeaseChanged = "LeaseChanged";
    public const string RetryJob = "RetryJob";
    public const string SkipJob = "SkipJob";
    public const string CancelRun = "CancelRun";
    public const string Resume = "Resume";
}

public sealed record RunEvent(string Kind, string? JobId = null, int Attempt = 0, AttemptOutcome? Outcome = null, bool LeaseLost = false);

/// <summary>State a run resumes from when its orchestration is (re)started.</summary>
public sealed record JobSeed(string JobId, JobState State, int Attempt, int AutoAttemptsUsed = 0, bool OutcomeUnknown = false);

/// <param name="StartEventId">Outbox position of the start event; later operator events have a higher number.</param>
public sealed record RunInput(string RunId, int Generation, DagDefinition Dag, IReadOnlyList<JobSeed>? Seeds = null, IReadOnlyList<RunEvent>? PendingEvents = null, long StartEventId = 0);

public sealed record JobChange(string JobId, JobState State, int Attempt, int AutoAttemptsUsed, bool OutcomeUnknown);

/// <summary>Everything one scheduling step wants persisted; applied in a single database transaction.</summary>
public sealed record SchedulingPlan(
    string RunId, int Generation, long Sequence, RunState RunState,
    IReadOnlyList<JobChange> Changes, IReadOnlyList<string> Dispatch, bool CancelInFlight);
