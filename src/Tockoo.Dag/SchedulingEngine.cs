using Tockoo.Contracts;

namespace Tockoo.Dag;

public sealed record RetryTimer(string JobId, int Attempt, TimeSpan Delay);

/// <summary>
/// The scheduling rules: a pure state machine without I/O, clock or randomness, so it is safe inside a replayed orchestrator.
/// Feed it events with <see cref="Apply"/>, then call <see cref="Plan"/> to learn what to persist and dispatch.
/// </summary>
public sealed class SchedulingEngine
{
    private sealed class Job(JobDefinition def)
    {
        public JobDefinition Def { get; } = def;
        public JobState State = JobState.Pending;
        public int Attempt;
        /// <summary>Attempts used from the automatic budget; a manual retry starts a new budget.</summary>
        public int AutoUsed;
        public bool Unknown;
        public JobChange Snapshot() => new(Def.Id, State, Attempt, AutoUsed, Unknown);
    }

    private readonly RunInput _input;
    private readonly List<Job> _jobs;
    private readonly Dictionary<string, Job> _byId;
    private readonly Dictionary<string, JobChange> _persisted;
    private readonly List<RetryTimer> _timers = [];
    private bool _cancelRequested, _cancelSent;
    private long _sequence;
    private RunState _persistedRun = RunState.Pending;

    public SchedulingEngine(RunInput input)
    {
        _input = input;
        _jobs = [.. input.Dag.Jobs.Select(j => new Job(j))];
        _byId = _jobs.ToDictionary(j => j.Def.Id, StringComparer.Ordinal);
        foreach (var s in input.Seeds ?? [])
        {
            var j = _byId[s.JobId];
            (j.State, j.Attempt, j.AutoUsed, j.Unknown) = (s.State, s.Attempt, s.AutoAttemptsUsed, s.OutcomeUnknown);
        }
        _persisted = _jobs.ToDictionary(j => j.Def.Id, j => j.Snapshot());
        // A pending retry timer does not survive a restart from snapshot; run the retry now.
        foreach (var j in _jobs.Where(j => j.State == JobState.RetryScheduled)) j.State = JobState.Pending;
        foreach (var e in input.PendingEvents ?? []) Apply(e);
    }

    public RunState RunState { get; private set; } = RunState.Running;
    public JobState StateOf(string jobId) => _byId[jobId].State;
    public int AttemptOf(string jobId) => _byId[jobId].Attempt;

    /// <summary>Retry delays requested since the last call; the host turns them into durable timers.</summary>
    public IReadOnlyList<RetryTimer> TakeTimers() { var t = _timers.ToArray(); _timers.Clear(); return t; }

    public void RetryDue(string jobId, int attempt)
    {
        var j = _byId[jobId];
        if (j.State == JobState.RetryScheduled && j.Attempt == attempt) j.State = JobState.Pending;
    }

    /// <summary>Applies an event. Stale, duplicate or inapplicable events change nothing.</summary>
    public void Apply(RunEvent e)
    {
        if (e.Kind == RunEventKinds.CancelRun) { Cancel(); return; }
        if (e.JobId is null || !_byId.TryGetValue(e.JobId, out var j) || e.Attempt != j.Attempt) return;
        switch (e.Kind)
        {
            case RunEventKinds.JobCompleted when j.State.IsInFlight() && e.Outcome is { } outcome:
                Complete(j, outcome);
                break;
            case RunEventKinds.LeaseChanged when j.State.IsInFlight():
                j.Unknown = e.LeaseLost;
                if (_cancelRequested && e.LeaseLost) j.State = JobState.Cancelled;
                break;
            case RunEventKinds.RetryJob when !_cancelRequested && (j.State == JobState.Failed || (j.State.IsInFlight() && j.Unknown)):
                (j.State, j.AutoUsed, j.Unknown) = (JobState.Pending, 0, false);
                break;
            case RunEventKinds.SkipJob when !_cancelRequested && CanSkip(j.State):
                (j.State, j.Unknown) = (JobState.Skipped, false);
                break;
        }
    }

    public static bool CanSkip(JobState s) =>
        s is JobState.Pending or JobState.Ready or JobState.Blocked or JobState.RetryScheduled or JobState.Failed;

    private void Complete(Job j, AttemptOutcome outcome)
    {
        j.Unknown = false;
        if (outcome == AttemptOutcome.Succeeded) { j.State = JobState.Succeeded; return; }
        if (_cancelRequested || outcome == AttemptOutcome.Cancelled) { j.State = JobState.Cancelled; return; }
        var retryable = outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut
            || (outcome == AttemptOutcome.Unknown && j.Def.Idempotent);
        if (retryable && j.AutoUsed < j.Def.Retry.MaxAttempts)
        {
            j.State = JobState.RetryScheduled;
            var r = j.Def.Retry;
            var seconds = Math.Min(r.InitialDelaySeconds * Math.Pow(r.BackoffMultiplier, j.AutoUsed - 1), r.MaxDelaySeconds);
            _timers.Add(new(j.Def.Id, j.Attempt, TimeSpan.FromSeconds(seconds)));
        }
        else
        {
            j.State = JobState.Failed;
            j.Unknown = outcome == AttemptOutcome.Unknown;
        }
    }

    private void Cancel()
    {
        _cancelRequested = true;
        foreach (var j in _jobs)
        {
            // In-flight commands stay until their agent confirms, unless nobody is there to confirm.
            if (j.State.IsInFlight() ? j.Unknown : j.State is not (JobState.Succeeded or JobState.Failed or JobState.Skipped))
                j.State = JobState.Cancelled;
        }
    }

    /// <summary>Makes the next <see cref="Plan"/> report the run state again, for when the last plan could not close the run.</summary>
    public void RepeatRunState() => _persistedRun = RunState.Pending;

    /// <summary>Recomputes eligibility and returns the changes to persist, or null when nothing changed.</summary>
    public SchedulingPlan? Plan()
    {
        var dispatch = new List<string>();
        if (!_cancelRequested)
        {
            Evaluate();
            var slots = _input.Dag.MaxParallelJobs - _jobs.Count(j => j.State.IsInFlight());
            foreach (var j in _jobs.Where(j => j.State == JobState.Ready).Take(Math.Max(0, slots)))
            {
                j.State = JobState.Dispatched;
                j.Attempt++;
                j.AutoUsed++;
                dispatch.Add(j.Def.Id);
            }
        }
        RunState = ComputeRunState();

        var changes = _jobs.Select(j => j.Snapshot()).Where(s => _persisted[s.JobId] != s).ToList();
        var cancel = _cancelRequested && !_cancelSent;
        if (changes.Count == 0 && RunState == _persistedRun && !cancel) return null;
        foreach (var c in changes) _persisted[c.JobId] = c;
        _persistedRun = RunState;
        _cancelSent |= cancel;
        return new(_input.RunId, _input.Generation, ++_sequence, RunState, changes, dispatch, cancel);
    }

    private void Evaluate()
    {
        // Blocked spreads along chains, so repeat until stable. This ends because each pass settles at least one level of the graph.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var j in _jobs.Where(j => j.State is JobState.Pending or JobState.Ready or JobState.Blocked))
            {
                var next = j.Def.DependsOn.Any(IsBlocking) ? JobState.Blocked
                    : j.Def.DependsOn.All(IsSatisfied) ? JobState.Ready : JobState.Pending;
                if (next == j.State) continue;
                j.State = next;
                changed = true;
            }
        }
    }

    private bool IsSatisfied(DependencyDefinition d) => _byId[d.JobId].State switch
    {
        JobState.Succeeded => true,
        JobState.Failed => d.Type == DependencyType.Soft,
        JobState.Skipped => d is { Type: DependencyType.Soft, AcceptSkipped: true },
        _ => false,
    };

    private bool IsBlocking(DependencyDefinition d) =>
        _byId[d.JobId].State is JobState.Failed or JobState.Skipped or JobState.Blocked or JobState.Cancelled && !IsSatisfied(d);

    /// <summary>A block is final when a skipped job causes it; a failed cause can still be retried.</summary>
    private bool IsPermanentlyBlocked(Job j, Dictionary<string, bool> memo)
    {
        if (memo.TryGetValue(j.Def.Id, out var known)) return known;
        return memo[j.Def.Id] = j.State == JobState.Blocked && j.Def.DependsOn.Any(d =>
            IsBlocking(d) && (_byId[d.JobId].State == JobState.Skipped || IsPermanentlyBlocked(_byId[d.JobId], memo)));
    }

    private RunState ComputeRunState()
    {
        var active = _jobs.Any(j => j.State is JobState.Pending or JobState.Ready or JobState.RetryScheduled || j.State.IsInFlight());
        if (_cancelRequested) return active ? RunState.Running : RunState.Cancelled;

        var memo = new Dictionary<string, bool>();
        var recoverable = _jobs.Any(j => j.State == JobState.Blocked && !IsPermanentlyBlocked(j, memo));
        var unknown = _jobs.Any(j => j.Unknown);
        var needsOperator = _jobs.Any(j => j.State.IsInFlight() && j.Unknown)
            || (_input.Dag.FailurePolicy == FailurePolicy.WaitForIntervention && (recoverable || unknown));
        if (needsOperator) return RunState.WaitingForIntervention;
        if (active) return RunState.Running;

        if (_jobs.All(j => j.State == JobState.Succeeded)) return RunState.Succeeded;
        return _jobs.Any(j => j.State == JobState.Blocked) || _jobs.All(j => j.State != JobState.Succeeded)
            ? RunState.Failed : RunState.CompletedWithFailures;
    }
}
