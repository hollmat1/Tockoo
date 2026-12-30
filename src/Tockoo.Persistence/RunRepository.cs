using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Telemetry;

namespace Tockoo.Persistence;

/// <summary>The request cannot be applied to the current state (HTTP 409).</summary>
public sealed class ConflictException(string message) : Exception(message);
public sealed class NotFoundException(string message) : Exception(message);

public enum PlanResult { Applied, Superseded, MoreEvents }

/// <summary>Identifies one operator request, so repeating it returns the first result instead of acting twice.</summary>
public sealed record Operation(string Actor, string Key, string Action, string Target)
{
    public string Id => Hash($"{Actor}\n{Key}");
    public string RequestHash => Hash($"{Action}\n{Target}");
    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
}

public sealed record RunSummary(string RunId, string DagId, string Revision, string Status, bool CancelRequested, DateTime CreatedUtc,
    DateTime? StartedUtc, DateTime? EndedUtc, string CreatedBy, string? TraceParent, DateTime? ScheduledForUtc, int FailedJobs, int SucceededJobs, int TotalJobs)
{
    public string? TraceId => TraceParent?.Split('-') is { Length: 4 } p ? p[1] : null;
}
public sealed record JobRow(string JobId, string AssignedNode, string Status, DateTime? StartedUtc, DateTime? EndedUtc, int LatestAttempt,
    int AutoAttemptsUsed, bool OutcomeUnknown, int? LastExitCode, string? CorrelationId, string? TraceId, string? AttemptStatus, string? DispatchStatus);
public sealed record AttemptRow(int Attempt, string CorrelationId, string? TraceId, string? SpanId, string? ActualNode, string Status, int? ExitCode,
    DateTime QueuedUtc, DateTime? StartedUtc, DateTime? EndedUtc, string? ErrorSummary, bool LogsTruncated);
public sealed record LogRow(int Sequence, string Content, DateTime TimestampUtc);
public sealed record AuditRow(long Id, string Actor, string Action, string Target, DateTime TimestampUtc, string? Metadata);
public sealed record PendingEvent(long EventId, string RunId, string Kind, string PayloadJson, string InstanceId, int Generation);
public sealed record RunRef(string RunId, string InstanceId);

public interface IRunRepository
{
    Task<string> CreateRunAsync(Operation op, DagDefinition dag, CancellationToken ct);
    Task RetryJobAsync(Operation op, string runId, string jobId, int? expectedAttempt, bool acceptDuplicateRisk, CancellationToken ct);
    Task SkipJobAsync(Operation op, string runId, string jobId, CancellationToken ct);
    Task CancelRunAsync(Operation op, string runId, CancellationToken ct);
    Task ResumeRunAsync(Operation op, string runId, CancellationToken ct);
    Task AuditAsync(string actor, string action, string target, object? metadata, CancellationToken ct);

    Task<PlanResult> ApplyPlanAsync(SchedulingPlan plan, long seenEventId, CancellationToken ct);
    Task<int> RelayEventsAsync(Func<PendingEvent, Task> deliver, Action<PendingEvent, Exception> onError, CancellationToken ct);
    /// <summary>Starts a new orchestration generation for an unfinished run whose old instance is gone.</summary>
    Task RestartFromSnapshotAsync(string runId, int expectedGeneration, CancellationToken ct);
    Task<IReadOnlyList<RunRef>> ActiveRunsAsync(CancellationToken ct);
    Task FlagOrphanedRunAsync(string runId, string reason, CancellationToken ct);

    Task<(IReadOnlyList<RunSummary> Items, string? Next)> ListRunsAsync(string? dagId, string? status, string? search, string? cursor, int pageSize, CancellationToken ct);
    Task<IReadOnlyList<RunSummary>> LastRunsAsync(CancellationToken ct);
    Task<RunSummary?> GetRunAsync(string runId, CancellationToken ct);
    Task<DagDefinition?> GetSnapshotAsync(string runId, CancellationToken ct);
    Task<IReadOnlyList<JobRow>> GetJobsAsync(string runId, CancellationToken ct);
    Task<IReadOnlyList<AttemptRow>> GetAttemptsAsync(string runId, string jobId, CancellationToken ct);
    Task<IReadOnlyList<LogRow>> GetLogsAsync(string runId, string jobId, int attempt, string stream, int after, int take, CancellationToken ct);
    Task<IReadOnlyList<AuditRow>> GetAuditAsync(string? target, int take, CancellationToken ct);
    /// <summary>Deletes expired data and returns the orchestration instances that went with it.</summary>
    Task<IReadOnlyList<string>> PurgeAsync(TimeSpan runs, TimeSpan logs, TimeSpan audit, CancellationToken ct);
}

public sealed class RunRepository(Database db) : IRunRepository
{
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, SchedulerJson.Options);
    private static T Parse<T>(string json) => JsonSerializer.Deserialize<T>(json, SchedulerJson.Options)!;

    private const string OperatorKinds = $"('{RunEventKinds.RetryJob}','{RunEventKinds.SkipJob}','{RunEventKinds.CancelRun}')";
    internal const string TerminalStates = "('Succeeded','CompletedWithFailures','Failed','Cancelled')";

    public static Task AddEventAsync(SqlConnection c, SqlTransaction tx, string runId, RunEvent e) => c.ExecuteAsync(
        "INSERT Tockoo_RunEvents(RunId, Kind, PayloadJson, CreatedUtc) VALUES(@runId, @Kind, @json, SYSUTCDATETIME())", new { runId, e.Kind, json = Json(e) }, tx);

    // ---- operator operations -------------------------------------------------------------------------------------

    private Task<T> OperateAsync<T>(Operation op, object? metadata, Func<SqlConnection, SqlTransaction, Task<T>> work, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        // A second copy of the same request waits here until the first has committed.
        await LockAsync(c, tx, "op-" + op.Id);
        var prior = await c.QuerySingleOrDefaultAsync<(string RequestHash, string ResultJson)?>(
            "SELECT RequestHash, ResultJson FROM Tockoo_IdempotencyRecords WHERE OperationId = @Id", new { op.Id }, tx);
        if (prior is { } p)
            return p.RequestHash == op.RequestHash ? Parse<T>(p.ResultJson) : throw new ConflictException("This Idempotency-Key was already used for a different request.");
        var result = await work(c, tx);
        await c.ExecuteAsync("INSERT Tockoo_IdempotencyRecords VALUES(@Id, @RequestHash, @json, SYSUTCDATETIME())", new { op.Id, op.RequestHash, json = Json(result) }, tx);
        await InsertAuditAsync(c, tx, op.Actor, op.Action, op.Target, metadata);
        return result;
    }, ct);

    /// <summary>Holds a named lock until the transaction ends. Unlike key-range locks on missing rows, two holders cannot deadlock on insert.</summary>
    internal static Task LockAsync(SqlConnection c, SqlTransaction tx, string name) => c.ExecuteAsync(
        "DECLARE @r int; EXEC @r = sp_getapplock @name, 'Exclusive', 'Transaction', 20000; IF @r < 0 THROW 50000, 'Timed out waiting for a concurrent request.', 1;", new { name }, tx);

    internal static Task InsertAuditAsync(SqlConnection c, SqlTransaction? tx, string actor, string action, string target, object? metadata) => c.ExecuteAsync(
        "INSERT Tockoo_AuditEvents(Actor, Action, Target, TimestampUtc, Metadata) VALUES(@actor, @action, @target, SYSUTCDATETIME(), @json)",
        new { actor, action, target, json = metadata is null ? null : Json(metadata) }, tx);

    public Task AuditAsync(string actor, string action, string target, object? metadata, CancellationToken ct) =>
        db.QueryAsync(async c => { await InsertAuditAsync(c, null, actor, action, target, metadata); return 0; }, ct);

    public async Task<string> CreateRunAsync(Operation op, DagDefinition dag, CancellationToken ct)
    {
        var hash = DagParser.Hash(DagParser.Canonicalize(dag));
        using var span = SchedulerTelemetry.Source.StartActivity("run.start", ActivityKind.Producer);
        var created = false;
        var id = await OperateAsync(op, new { dag.Revision, hash }, async (c, tx) =>
        {
            var runId = await InsertRunAsync(c, tx, dag, op.Actor, null, span);
            created = true;
            return runId;
        }, ct);
        if (created) SchedulerTelemetry.RunsStarted.Add(1, new KeyValuePair<string, object?>("dag.id", dag.DagId));
        return id;
    }

    /// <summary>Writes a new run with its jobs and start event. The caller owns the transaction.</summary>
    internal static async Task<string> InsertRunAsync(SqlConnection c, SqlTransaction tx, DagDefinition dag, string actor, DateTime? scheduledFor, Activity? span)
    {
        var json = DagParser.Canonicalize(dag);
        var hash = DagParser.Hash(json);
        await LockAsync(c, tx, $"pin-{DagParser.Hash($"{dag.DagId}/{dag.Revision}".ToLowerInvariant())}");
        var pinned = await c.QuerySingleOrDefaultAsync<string>(
            "SELECT ContentHash FROM Tockoo_DagRevisionPins WHERE DagId = @DagId AND Revision = @Revision", new { dag.DagId, dag.Revision }, tx);
        if (pinned is null) await c.ExecuteAsync("INSERT Tockoo_DagRevisionPins VALUES(@DagId, @Revision, @hash)", new { dag.DagId, dag.Revision, hash }, tx);
        else if (pinned != hash)
            throw new ConflictException($"Revision {dag.Revision} of '{dag.DagId}' has changed since it was first run. Published revisions are immutable; use a new revision.");

        var runId = Guid.CreateVersion7().ToString("N");
        span?.SetTag("run.id", runId).SetTag("dag.id", dag.DagId).SetTag("dag.revision", dag.Revision);
        await c.ExecuteAsync("""
            INSERT Tockoo_DagRuns(RunId, DagId, Revision, ContentHash, SnapshotJson, DtfxInstanceId, Generation, AppliedSequence, Status, CreatedUtc, CreatedBy, TraceParent, ScheduledForUtc)
            VALUES(@runId, @DagId, @Revision, @hash, @json, @runId, 0, 0, 'Pending', SYSUTCDATETIME(), @actor, @trace, @scheduledFor)
            """, new { runId, dag.DagId, dag.Revision, hash, json, actor, trace = span?.Id, scheduledFor }, tx);
        await c.ExecuteAsync("INSERT Tockoo_JobRuns(RunId, JobId, AssignedNode, Status, LatestAttempt, AutoAttemptsUsed, OutcomeUnknown) VALUES(@runId, @Id, @Node, 'Pending', 0, 0, 0)",
            dag.Jobs.Select(j => new { runId, j.Id, j.Node }), tx);
        await c.ExecuteAsync("INSERT Tockoo_RunEvents(RunId, Kind, PayloadJson, CreatedUtc) VALUES(@runId, 'Start', @input, SYSUTCDATETIME())",
            new { runId, input = Json(new RunInput(runId, 0, dag)) }, tx);
        return runId;
    }

    private sealed record RunRow(string DagId, string Status, int Generation, long AppliedSequence, string SnapshotJson, string? TraceParent, bool CancelRequested);

    private static async Task<RunRow> LockRunAsync(SqlConnection c, SqlTransaction tx, string runId) =>
        await c.QuerySingleOrDefaultAsync<RunRow>("SELECT DagId, Status, Generation, AppliedSequence, SnapshotJson, TraceParent, CancelRequested FROM Tockoo_DagRuns WITH (UPDLOCK) WHERE RunId = @runId", new { runId }, tx)
        ?? throw new NotFoundException($"Run '{runId}' does not exist.");

    private static async Task<(JobState State, int Attempt, bool Unknown)> JobAsync(SqlConnection c, SqlTransaction tx, string runId, string jobId)
    {
        var j = await c.QuerySingleOrDefaultAsync<(string, int, bool)?>("SELECT Status, LatestAttempt, OutcomeUnknown FROM Tockoo_JobRuns WHERE RunId = @runId AND JobId = @jobId", new { runId, jobId }, tx)
            ?? throw new NotFoundException($"Job '{jobId}' does not exist in this run.");
        return (Enum.Parse<JobState>(j.Item1), j.Item2, j.Item3);
    }

    private static void Trace(string name, RunRow run, string runId, string? jobId = null, int? attempt = null) =>
        SchedulerTelemetry.Start(name, run.TraceParent, ActivityKind.Internal, runId, jobId, attempt)?.Dispose();

    public Task RetryJobAsync(Operation op, string runId, string jobId, int? expectedAttempt, bool acceptDuplicateRisk, CancellationToken ct) => OperateAsync(op, new { expectedAttempt, acceptDuplicateRisk }, async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, runId);
        var (state, attempt, unknown) = await JobAsync(c, tx, runId, jobId);
        if (expectedAttempt is { } x && x != attempt) throw new ConflictException($"Job is on attempt {attempt}, not {x}. Refresh and try again.");
        if (run.CancelRequested) throw new ConflictException("The run was cancelled. Start a new run instead.");
        if (state != JobState.Failed && !(state.IsInFlight() && unknown)) throw new ConflictException($"Only failed jobs can be retried; this one is {state}.");
        if (unknown && !acceptDuplicateRisk)
            throw new ConflictException("The outcome of the last attempt is unknown and it may still be running or have finished. Confirm the duplicate risk to retry.");
        Trace("operator.retry", run, runId, jobId, attempt);
        if (Enum.Parse<RunState>(run.Status).IsTerminal())
            await RestartAsync(c, tx, runId, run, new RunEvent(RunEventKinds.RetryJob, jobId, attempt));
        else await AddEventAsync(c, tx, runId, new RunEvent(RunEventKinds.RetryJob, jobId, attempt));
        return true;
    }, ct);

    public Task SkipJobAsync(Operation op, string runId, string jobId, CancellationToken ct) => OperateAsync(op, null, async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, runId);
        var (state, attempt, _) = await JobAsync(c, tx, runId, jobId);
        if (Enum.Parse<RunState>(run.Status).IsTerminal() || run.CancelRequested) throw new ConflictException("The run has already ended.");
        if (!SchedulingEngine.CanSkip(state)) throw new ConflictException($"A job that is {state} cannot be skipped.");
        Trace("operator.skip", run, runId, jobId, attempt);
        await AddEventAsync(c, tx, runId, new RunEvent(RunEventKinds.SkipJob, jobId, attempt));
        return true;
    }, ct);

    public Task CancelRunAsync(Operation op, string runId, CancellationToken ct) => OperateAsync(op, null, async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, runId);
        if (Enum.Parse<RunState>(run.Status).IsTerminal()) throw new ConflictException("The run has already ended.");
        Trace("operator.cancel", run, runId);
        await c.ExecuteAsync("UPDATE Tockoo_DagRuns SET CancelRequested = 1 WHERE RunId = @runId", new { runId }, tx);
        await AddEventAsync(c, tx, runId, new RunEvent(RunEventKinds.CancelRun));
        return true;
    }, ct);

    public Task ResumeRunAsync(Operation op, string runId, CancellationToken ct) => OperateAsync(op, null, async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, runId);
        if (Enum.Parse<RunState>(run.Status).IsTerminal()) throw new ConflictException("The run has already ended. Retry a failed job to reopen it.");
        await AddEventAsync(c, tx, runId, new RunEvent(RunEventKinds.Resume));
        return true;
    }, ct);

    // ---- orchestration side --------------------------------------------------------------------------------------

    public Task<PlanResult> ApplyPlanAsync(SchedulingPlan plan, long seenEventId, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, plan.RunId);
        // An instance replaced by a newer generation (restart or provider cutover) must not touch the run again.
        if (run.Generation != plan.Generation) return PlanResult.Superseded;
        var terminal = plan.RunState.IsTerminal();
        if (run.AppliedSequence >= plan.Sequence)
            return terminal && !Enum.Parse<RunState>(run.Status).IsTerminal() ? PlanResult.MoreEvents : PlanResult.Applied;

        var runId = plan.RunId;
        // Do not close a run while an accepted operator action is still on its way to the orchestration.
        var more = terminal && await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM Tockoo_RunEvents WHERE RunId = @runId AND EventId > @seenEventId AND Kind IN {OperatorKinds}", new { runId, seenEventId }, tx) > 0;

        foreach (var j in plan.Changes)
            await c.ExecuteAsync("""
                UPDATE Tockoo_JobRuns SET
                  Status = CASE WHEN @state = 'Dispatched' AND Status = 'Running' AND LatestAttempt = @Attempt THEN Status ELSE @state END,
                  EndedUtc = CASE WHEN @state IN ('Succeeded','Failed','Skipped','Cancelled') THEN SYSUTCDATETIME() END,
                  LatestAttempt = @Attempt, AutoAttemptsUsed = @AutoAttemptsUsed, OutcomeUnknown = @OutcomeUnknown
                WHERE RunId = @runId AND JobId = @JobId
                """, new { runId, j.JobId, state = j.State.ToString(), j.Attempt, j.AutoAttemptsUsed, j.OutcomeUnknown }, tx);

        if (plan.Dispatch.Count > 0)
        {
            var jobs = Parse<DagDefinition>(run.SnapshotJson).Jobs.ToDictionary(j => j.Id);
            foreach (var id in plan.Dispatch)
            {
                var job = jobs[id];
                var attempt = plan.Changes.Single(x => x.JobId == id).Attempt;
                var correlationId = Guid.NewGuid().ToString("N");
                using var span = SchedulerTelemetry.Start("job.dispatch", run.TraceParent, ActivityKind.Producer, runId, id, attempt, correlationId);
                var payload = Json(job);
                // A retry after an unknown outcome gives up on the old command; its agent will stop it if it is still there.
                await c.ExecuteAsync("""
                    UPDATE Tockoo_DispatchCommands SET Status = 'Abandoned', CancelRequested = 1 WHERE RunId = @runId AND JobId = @id AND Status IN ('Queued','Claimed','Running');
                    UPDATE Tockoo_JobAttempts SET Status = 'Unknown', EndedUtc = SYSUTCDATETIME() WHERE RunId = @runId AND JobId = @id AND Attempt < @attempt AND EndedUtc IS NULL;
                    INSERT Tockoo_JobAttempts(RunId, JobId, Attempt, CorrelationId, TraceId, Status, QueuedUtc) VALUES(@runId, @id, @attempt, @correlationId, @traceId, 'Queued', SYSUTCDATETIME());
                    INSERT Tockoo_DispatchCommands(CommandId, RunId, JobId, Attempt, TargetNode, Status, PayloadJson, PayloadHash, TraceParent, CreatedUtc)
                    VALUES(@commandId, @runId, @id, @attempt, @Node, 'Queued', @payload, @hash, @parent, SYSUTCDATETIME());
                    """, new { runId, id, attempt, correlationId, traceId = span?.TraceId.ToString(), commandId = Guid.NewGuid(), job.Node, payload, hash = DagParser.Hash(payload), parent = span?.Id ?? run.TraceParent }, tx);
                SchedulerTelemetry.JobsDispatched.Add(1, new KeyValuePair<string, object?>("node.id", job.Node));
                if (attempt > 1) SchedulerTelemetry.JobRetries.Add(1, new KeyValuePair<string, object?>("node.id", job.Node));
            }
        }
        if (plan.CancelInFlight)
        {
            // Commands nobody has started end here; started ones are stopped by their agent.
            var ended = await c.QueryAsync<(string JobId, int Attempt)>("""
                UPDATE Tockoo_DispatchCommands SET CancelRequested = 1 WHERE RunId = @runId AND Status IN ('Claimed','Running');
                UPDATE Tockoo_DispatchCommands SET Status = 'Cancelled' OUTPUT inserted.JobId, inserted.Attempt WHERE RunId = @runId AND Status = 'Queued';
                """, new { runId }, tx);
            foreach (var (jobId, attempt) in ended.ToList())
            {
                await c.ExecuteAsync("UPDATE Tockoo_JobAttempts SET Status = 'Cancelled', EndedUtc = SYSUTCDATETIME() WHERE RunId = @runId AND JobId = @jobId AND Attempt = @attempt", new { runId, jobId, attempt }, tx);
                await AddEventAsync(c, tx, runId, new RunEvent(RunEventKinds.JobCompleted, jobId, attempt, AttemptOutcome.Cancelled));
            }
        }
        var status = more ? RunState.Running : plan.RunState;
        await c.ExecuteAsync("""
            UPDATE Tockoo_DagRuns SET Status = @status, AppliedSequence = @Sequence, StartedUtc = COALESCE(StartedUtc, SYSUTCDATETIME()),
              EndedUtc = CASE WHEN @ended = 1 THEN SYSUTCDATETIME() END WHERE RunId = @runId
            """, new { runId, status = status.ToString(), plan.Sequence, ended = status.IsTerminal() }, tx);
        if (status.IsTerminal())
        {
            await LinkRepository.RunEndedAsync(c, tx, run.DagId, runId, status);
            using (var span = SchedulerTelemetry.Start("run.completed", run.TraceParent, ActivityKind.Internal, runId))
                span?.SetTag("run.status", status.ToString()).SetStatus(status == RunState.Succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        }
        return more ? PlanResult.MoreEvents : PlanResult.Applied;
    }, ct);

    public async Task<int> RelayEventsAsync(Func<PendingEvent, Task> deliver, Action<PendingEvent, Exception> onError, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        // One relay at a time across all hosts keeps each run's events in order. The lock ends with the connection's session.
        if (await c.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock 'scheduler-relay', 'Exclusive', 'Session', 0; SELECT @r") < 0) return 0;
        try
        {
            var events = (await c.QueryAsync<PendingEvent>("""
                SELECT TOP 200 e.EventId, e.RunId, e.Kind, e.PayloadJson, r.DtfxInstanceId InstanceId, r.Generation
                FROM Tockoo_RunEvents e JOIN Tockoo_DagRuns r ON r.RunId = e.RunId WHERE e.DeliveredUtc IS NULL ORDER BY e.EventId
                """)).ToList();
            var failed = new HashSet<string>();
            var delivered = 0;
            foreach (var e in events.Where(e => !failed.Contains(e.RunId)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await deliver(e);
                    await c.ExecuteAsync("UPDATE Tockoo_RunEvents SET DeliveredUtc = SYSUTCDATETIME() WHERE EventId = @EventId", new { e.EventId });
                    delivered++;
                }
                catch (Exception x) when (x is not OperationCanceledException) { failed.Add(e.RunId); onError(e, x); }
            }
            return delivered;
        }
        finally
        {
            if (c.State == ConnectionState.Open) await c.ExecuteAsync("EXEC sp_releaseapplock 'scheduler-relay', 'Session'");
        }
    }

    public Task RestartFromSnapshotAsync(string runId, int expectedGeneration, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        var run = await LockRunAsync(c, tx, runId);
        if (run.Generation == expectedGeneration && !Enum.Parse<RunState>(run.Status).IsTerminal())
            await RestartAsync(c, tx, runId, run, run.CancelRequested ? new RunEvent(RunEventKinds.CancelRun) : null);
        return 0;
    }, ct);

    private static async Task RestartAsync(SqlConnection c, SqlTransaction tx, string runId, RunRow run, RunEvent? extra)
    {
        var rows = (await c.QueryAsync<(string JobId, string Status, int Attempt, int Auto, bool Unknown, string? AttemptStatus)>("""
            SELECT j.JobId, j.Status, j.LatestAttempt, j.AutoAttemptsUsed, j.OutcomeUnknown, a.Status
            FROM Tockoo_JobRuns j LEFT JOIN Tockoo_JobAttempts a ON a.RunId = j.RunId AND a.JobId = j.JobId AND a.Attempt = j.LatestAttempt WHERE j.RunId = @runId
            """, new { runId }, tx)).ToList();
        var seeds = rows.Select(r => new JobSeed(r.JobId, Enum.Parse<JobState>(r.Status), r.Attempt, r.Auto, r.Unknown)).ToList();
        // Results that reached the old instance but were never acted on.
        var events = rows.Where(r => Enum.Parse<JobState>(r.Status).IsInFlight() && Enum.TryParse<AttemptOutcome>(r.AttemptStatus, out _))
            .Select(r => new RunEvent(RunEventKinds.JobCompleted, r.JobId, r.Attempt, Enum.Parse<AttemptOutcome>(r.AttemptStatus!))).ToList();
        // Events still in the outbox would be sent to an instance that does not exist yet, so hand them over directly.
        events.AddRange((await c.QueryAsync<string>("UPDATE Tockoo_RunEvents SET DeliveredUtc = SYSUTCDATETIME() OUTPUT inserted.PayloadJson WHERE RunId = @runId AND DeliveredUtc IS NULL AND Kind <> 'Start'", new { runId }, tx)).Select(Parse<RunEvent>));
        if (extra is not null) events.Add(extra);
        var generation = run.Generation + 1;
        var input = new RunInput(runId, generation, Parse<DagDefinition>(run.SnapshotJson), seeds, events);
        await c.ExecuteAsync("""
            UPDATE Tockoo_DagRuns SET Generation = @generation, DtfxInstanceId = @instance, AppliedSequence = 0, Status = 'Running', EndedUtc = NULL WHERE RunId = @runId;
            INSERT Tockoo_RunEvents(RunId, Kind, PayloadJson, CreatedUtc) VALUES(@runId, 'Start', @input, SYSUTCDATETIME());
            """, new { runId, generation, instance = InstanceId(runId, generation), input = Json(input) }, tx);
    }

    public Task<IReadOnlyList<RunRef>> ActiveRunsAsync(CancellationToken ct) => ListAsync<RunRef>($"""
        SELECT r.RunId, r.DtfxInstanceId InstanceId FROM Tockoo_DagRuns r WHERE r.Status NOT IN {TerminalStates} AND r.Status <> 'Pending'
          AND NOT EXISTS(SELECT 1 FROM Tockoo_RunEvents e WHERE e.RunId = r.RunId AND e.Kind = 'Start' AND e.DeliveredUtc IS NULL)
        """, null, ct);

    public Task FlagOrphanedRunAsync(string runId, string reason, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        var changed = await c.ExecuteAsync($"UPDATE Tockoo_DagRuns SET Status = 'WaitingForIntervention' WHERE RunId = @runId AND Status = 'Running'", new { runId }, tx);
        if (changed > 0) await InsertAuditAsync(c, tx, "system", "OrchestrationLost", runId, new { reason });
        return 0;
    }, ct);

    // ---- queries -------------------------------------------------------------------------------------------------

    private Task<IReadOnlyList<T>> ListAsync<T>(string sql, object? args, CancellationToken ct) =>
        db.ReadAsync<IReadOnlyList<T>>(async (c, tx) => [.. await c.QueryAsync<T>(new CommandDefinition(sql, args, tx, cancellationToken: ct))], ct);

    private const string SummaryColumns = """
        r.RunId, r.DagId, r.Revision, r.Status, r.CancelRequested, r.CreatedUtc, r.StartedUtc, r.EndedUtc, r.CreatedBy, r.TraceParent, r.ScheduledForUtc,
        (SELECT COUNT(*) FROM Tockoo_JobRuns j WHERE j.RunId = r.RunId AND j.Status = 'Failed') FailedJobs,
        (SELECT COUNT(*) FROM Tockoo_JobRuns j WHERE j.RunId = r.RunId AND j.Status = 'Succeeded') SucceededJobs,
        (SELECT COUNT(*) FROM Tockoo_JobRuns j WHERE j.RunId = r.RunId) TotalJobs
        """;

    public async Task<(IReadOnlyList<RunSummary> Items, string? Next)> ListRunsAsync(string? dagId, string? status, string? search, string? cursor, int pageSize, CancellationToken ct)
    {
        DateTime? before = null; string? beforeId = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            var p = cursor.Split('_');
            if (p.Length != 2 || !long.TryParse(p[0], out var ticks) || ticks < 0 || ticks > DateTime.MaxValue.Ticks) throw new ArgumentException("Invalid cursor.");
            (before, beforeId) = (new DateTime(ticks, DateTimeKind.Utc), p[1]);
        }
        var items = await ListAsync<RunSummary>($"""
            SELECT TOP (@take) {SummaryColumns} FROM Tockoo_DagRuns r
            WHERE (@dagId IS NULL OR r.DagId = @dagId) AND (@status IS NULL OR r.Status = @status)
              AND (@search IS NULL OR r.RunId = @search OR EXISTS(SELECT 1 FROM Tockoo_JobAttempts a WHERE a.CorrelationId = @search AND a.RunId = r.RunId))
              AND (@before IS NULL OR r.CreatedUtc < @before OR (r.CreatedUtc = @before AND r.RunId < @beforeId))
            ORDER BY r.CreatedUtc DESC, r.RunId DESC OPTION (RECOMPILE)
            """, new { take = pageSize + 1, dagId = Blank(dagId), status = Blank(status), search = Blank(search), before, beforeId }, ct);
        var page = items.Take(pageSize).ToList();
        return (page, items.Count > pageSize ? $"{page[^1].CreatedUtc.Ticks}_{page[^1].RunId}" : null);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public Task<IReadOnlyList<RunSummary>> LastRunsAsync(CancellationToken ct) => ListAsync<RunSummary>(
        $"SELECT {SummaryColumns} FROM (SELECT *, ROW_NUMBER() OVER(PARTITION BY DagId ORDER BY CreatedUtc DESC) n FROM Tockoo_DagRuns) r WHERE r.n = 1", null, ct);

    public Task<RunSummary?> GetRunAsync(string runId, CancellationToken ct) =>
        db.ReadAsync((c, tx) => c.QuerySingleOrDefaultAsync<RunSummary>($"SELECT {SummaryColumns} FROM Tockoo_DagRuns r WHERE r.RunId = @runId", new { runId }, tx), ct);

    public async Task<DagDefinition?> GetSnapshotAsync(string runId, CancellationToken ct) =>
        await db.ReadAsync((c, tx) => c.QuerySingleOrDefaultAsync<string>("SELECT SnapshotJson FROM Tockoo_DagRuns WHERE RunId = @runId", new { runId }, tx), ct) is { } json ? Parse<DagDefinition>(json) : null;

    public Task<IReadOnlyList<JobRow>> GetJobsAsync(string runId, CancellationToken ct) => ListAsync<JobRow>("""
        SELECT j.JobId, j.AssignedNode, j.Status, j.StartedUtc, j.EndedUtc, j.LatestAttempt, j.AutoAttemptsUsed, j.OutcomeUnknown, j.LastExitCode,
          a.CorrelationId, a.TraceId, a.Status AttemptStatus,
          CASE WHEN d.OutcomeUnknown = 1 AND d.Status IN ('Claimed','Running') THEN 'ExecutionUnknown'
               WHEN d.Status = 'Queued' AND NOT EXISTS(SELECT 1 FROM Tockoo_NodeHeartbeats n WHERE n.NodeId = d.TargetNode AND n.Status = 'Online' AND n.LastSeenUtc > DATEADD(second, -60, SYSUTCDATETIME())) THEN 'NodeUnavailable'
               WHEN d.Status = 'Queued' THEN 'QueuedForNode' ELSE d.Status END DispatchStatus
        FROM Tockoo_JobRuns j LEFT JOIN Tockoo_JobAttempts a ON a.RunId = j.RunId AND a.JobId = j.JobId AND a.Attempt = j.LatestAttempt
          LEFT JOIN Tockoo_DispatchCommands d ON d.RunId = j.RunId AND d.JobId = j.JobId AND d.Attempt = j.LatestAttempt
        WHERE j.RunId = @runId
        """, new { runId }, ct);

    public Task<IReadOnlyList<AttemptRow>> GetAttemptsAsync(string runId, string jobId, CancellationToken ct) => ListAsync<AttemptRow>("""
        SELECT Attempt, CorrelationId, TraceId, SpanId, ActualNode, Status, ExitCode, QueuedUtc, StartedUtc, EndedUtc, ErrorSummary, LogsTruncated
        FROM Tockoo_JobAttempts WHERE RunId = @runId AND JobId = @jobId ORDER BY Attempt DESC
        """, new { runId, jobId }, ct);

    public Task<IReadOnlyList<LogRow>> GetLogsAsync(string runId, string jobId, int attempt, string stream, int after, int take, CancellationToken ct) => ListAsync<LogRow>("""
        SELECT TOP (@take) Sequence, Content, TimestampUtc FROM Tockoo_JobLogChunks
        WHERE RunId = @runId AND JobId = @jobId AND Attempt = @attempt AND Stream = @stream AND Sequence > @after ORDER BY Sequence
        """, new { runId, jobId, attempt, stream, after, take }, ct);

    public Task<IReadOnlyList<AuditRow>> GetAuditAsync(string? target, int take, CancellationToken ct) => ListAsync<AuditRow>(
        "SELECT TOP (@take) Id, Actor, Action, Target, TimestampUtc, Metadata FROM Tockoo_AuditEvents WHERE @target IS NULL OR Target = @target OR Target LIKE @target + '/%' ORDER BY Id DESC",
        new { target = Blank(target), take }, ct);

    public async Task<IReadOnlyList<string>> PurgeAsync(TimeSpan runs, TimeSpan logs, TimeSpan audit, CancellationToken ct)
    {
        var a = new { runs = (int)runs.TotalHours, logs = (int)logs.TotalHours, audit = (int)audit.TotalHours };
        // Small batches, so a purge never holds long locks.
        await db.QueryAsync(c => c.ExecuteAsync(new CommandDefinition($"""
            DELETE TOP (5000) l FROM Tockoo_JobLogChunks l JOIN Tockoo_DagRuns r ON r.RunId = l.RunId WHERE r.Status IN {TerminalStates} AND r.EndedUtc < DATEADD(hour, -@logs, SYSUTCDATETIME());
            DELETE TOP (5000) FROM Tockoo_AuditEvents WHERE TimestampUtc < DATEADD(hour, -@audit, SYSUTCDATETIME());
            DELETE TOP (5000) FROM Tockoo_IdempotencyRecords WHERE CreatedUtc < DATEADD(day, -7, SYSUTCDATETIME());
            """, a, cancellationToken: ct)), ct);
        var gone = await db.QueryAsync(c => c.QueryAsync<(string RunId, int Generation)>(new CommandDefinition($"""
            DELETE TOP (50) FROM Tockoo_DagRuns OUTPUT deleted.RunId, deleted.Generation WHERE Status IN {TerminalStates} AND EndedUtc < DATEADD(hour, -@runs, SYSUTCDATETIME())
            """, a, cancellationToken: ct)), ct);
        return [.. gone.SelectMany(g => Enumerable.Range(0, g.Generation + 1).Select(n => InstanceId(g.RunId, n)))];
    }

    private static string InstanceId(string runId, int generation) => generation == 0 ? runId : $"{runId}-g{generation}";
}
