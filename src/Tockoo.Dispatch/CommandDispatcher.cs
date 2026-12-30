using Dapper;
using Tockoo.Contracts;
using Tockoo.Persistence;
using Tockoo.Telemetry;

namespace Tockoo.Dispatch;

public sealed record DispatchedCommand(Guid CommandId, string RunId, string JobId, int Attempt, string TargetNode, string Status, bool CancelRequested,
    string PayloadJson, string PayloadHash, string? TraceParent, DateTime CreatedUtc, string CorrelationId);
public sealed record LeaseState(Guid CommandId, string Status, bool CancelRequested);
public sealed record AttemptResult(AttemptOutcome Outcome, int? ExitCode, string? Error, bool LogsTruncated);
public sealed record LogChunk(string Stream, int Sequence, string Content, DateTime TimestampUtc);
public sealed record NodeCapabilities(IReadOnlyList<string> AllowedRoots, IReadOnlyList<string> AllowedExtensions, string Os);
public sealed record NodeRow(string NodeId, string InstanceId, string HostName, DateTime LastSeenUtc, string Version, string CapabilitiesJson, int MaxConcurrent, string Status, int RunningJobs, int QueuedJobs, int SecondsSinceSeen);

/// <summary>Durable delivery of commands to one named machine. Everything an agent does is conditional on its node and owner ID.</summary>
public interface ICommandDispatcher
{
    Task<IReadOnlyList<DispatchedCommand>> ClaimAsync(string node, string owner, int max, int leaseSeconds, CancellationToken ct);
    /// <summary>Must succeed before the process starts; false means the command was cancelled or is no longer ours.</summary>
    Task<bool> MarkRunningAsync(Guid commandId, string node, string owner, string host, string? traceId, string? spanId, CancellationToken ct);
    Task<IReadOnlyList<LeaseState>> RenewAsync(string node, string owner, IReadOnlyCollection<Guid> commands, int leaseSeconds, CancellationToken ct);
    /// <summary>Records a result exactly once; repeats and results for abandoned commands do not affect the run.</summary>
    Task<bool> CompleteAsync(Guid commandId, string node, AttemptResult result, CancellationToken ct);
    Task AppendLogsAsync(DispatchedCommand command, IReadOnlyList<LogChunk> chunks, CancellationToken ct);
    /// <summary>Takes over commands a previous process of this node left behind. Ones that never started are requeued.</summary>
    Task<IReadOnlyList<DispatchedCommand>> AdoptAsync(string node, string owner, int leaseSeconds, CancellationToken ct);
    Task<int> SweepExpiredLeasesAsync(CancellationToken ct);
}

public interface INodeRegistry
{
    /// <summary>Registers or refreshes a node. False when another live process already uses the node ID.</summary>
    /// <param name="replace">An earlier instance known to be dead, which may be replaced at once.</param>
    Task<bool> HeartbeatAsync(string node, string instance, string host, int maxConcurrent, string capabilitiesJson, int staleSeconds, bool stopping, string? replace, CancellationToken ct);
    Task<IReadOnlyList<NodeRow>> ListAsync(CancellationToken ct);
}

public sealed class SqlCommandDispatcher(Database db) : ICommandDispatcher
{
    private const string Columns = "d.CommandId, d.RunId, d.JobId, d.Attempt, d.TargetNode, d.Status, d.CancelRequested, d.PayloadJson, d.PayloadHash, d.TraceParent, d.CreatedUtc, a.CorrelationId";
    private const string JoinAttempt = "JOIN Tockoo_JobAttempts a ON a.RunId = d.RunId AND a.JobId = d.JobId AND a.Attempt = d.Attempt";

    public async Task<IReadOnlyList<DispatchedCommand>> ClaimAsync(string node, string owner, int max, int leaseSeconds, CancellationToken ct) => [.. await db.TransactAsync((c, tx) => c.QueryAsync<DispatchedCommand>($"""
        DECLARE @claimed TABLE(CommandId uniqueidentifier);
        WITH next AS (
          SELECT TOP (@max) * FROM Tockoo_DispatchCommands WITH (UPDLOCK, READPAST, ROWLOCK)
          WHERE TargetNode = @node AND Status = 'Queued' AND EXISTS(SELECT 1 FROM Tockoo_NodeHeartbeats WHERE NodeId = @node AND InstanceId = @owner)
          ORDER BY CreatedUtc)
        UPDATE next SET Status = 'Claimed', LeaseOwner = @owner, LeaseUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()) OUTPUT inserted.CommandId INTO @claimed;
        SELECT {Columns} FROM Tockoo_DispatchCommands d {JoinAttempt} JOIN @claimed x ON x.CommandId = d.CommandId;
        """, new { node, owner, max, leaseSeconds }, tx), ct)];

    public Task<bool> MarkRunningAsync(Guid commandId, string node, string owner, string host, string? traceId, string? spanId, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
        await c.ExecuteScalarAsync<int>("""
            DECLARE @r nvarchar(64), @j nvarchar(100), @a int;
            UPDATE Tockoo_DispatchCommands SET Status = 'Running', @r = RunId, @j = JobId, @a = Attempt
            WHERE CommandId = @commandId AND TargetNode = @node AND LeaseOwner = @owner AND Status IN ('Claimed','Running') AND CancelRequested = 0 AND LeaseUntilUtc > SYSUTCDATETIME();
            IF @@ROWCOUNT = 1
            BEGIN
              UPDATE Tockoo_JobAttempts SET Status = 'Running', StartedUtc = COALESCE(StartedUtc, SYSUTCDATETIME()), ActualNode = @host, TraceId = COALESCE(@traceId, TraceId), SpanId = @spanId WHERE RunId = @r AND JobId = @j AND Attempt = @a;
              UPDATE Tockoo_JobRuns SET Status = 'Running', StartedUtc = COALESCE(StartedUtc, SYSUTCDATETIME()) WHERE RunId = @r AND JobId = @j AND LatestAttempt = @a AND Status = 'Dispatched';
              SELECT 1;
            END ELSE SELECT 0;
            """, new { commandId, node, owner, host, traceId, spanId }, tx) == 1, ct);

    public Task<IReadOnlyList<LeaseState>> RenewAsync(string node, string owner, IReadOnlyCollection<Guid> commands, int leaseSeconds, CancellationToken ct) => db.TransactAsync<IReadOnlyList<LeaseState>>(async (c, tx) =>
    {
        if (commands.Count == 0) return [];
        var rows = (await c.QueryAsync<(Guid Id, string Status, bool Cancel, bool WasUnknown, string RunId, string JobId, int Attempt)>("""
            UPDATE Tockoo_DispatchCommands SET LeaseUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()), OutcomeUnknown = 0
            OUTPUT inserted.CommandId, inserted.Status, inserted.CancelRequested, deleted.OutcomeUnknown, inserted.RunId, inserted.JobId, inserted.Attempt
            WHERE TargetNode = @node AND LeaseOwner = @owner AND CommandId IN @commands
            """, new { node, owner, commands, leaseSeconds }, tx)).ToList();
        foreach (var r in rows.Where(r => r.WasUnknown && (r.Status is "Claimed" or "Running")))
            await RunRepository.AddEventAsync(c, tx, r.RunId, new RunEvent(RunEventKinds.LeaseChanged, r.JobId, r.Attempt, LeaseLost: false));
        return [.. rows.Select(r => new LeaseState(r.Id, r.Status, r.Cancel))];
    }, ct);

    public Task<bool> CompleteAsync(Guid commandId, string node, AttemptResult result, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        var error = result.Error is { Length: > 2000 } e ? e[..2000] : result.Error;
        var done = await c.QuerySingleOrDefaultAsync<(string RunId, string JobId, int Attempt)?>("""
            UPDATE Tockoo_DispatchCommands SET Status = 'Completed', OutcomeUnknown = 0 OUTPUT inserted.RunId, inserted.JobId, inserted.Attempt
            WHERE CommandId = @commandId AND TargetNode = @node AND Status IN ('Claimed','Running')
            """, new { commandId, node }, tx);
        if (done is not { } d)
        {
            // The run has moved on without this attempt; keep what really happened for the record.
            await c.ExecuteAsync("""
                UPDATE a SET ExitCode = @ExitCode, ErrorSummary = LEFT(CONCAT('Abandoned; the command later ended as ', @outcome, '. ', @error), 2000)
                FROM Tockoo_JobAttempts a JOIN Tockoo_DispatchCommands d ON a.RunId = d.RunId AND a.JobId = d.JobId AND a.Attempt = d.Attempt
                WHERE d.CommandId = @commandId AND d.TargetNode = @node AND d.Status = 'Abandoned' AND a.ExitCode IS NULL
                """, new { commandId, node, result.ExitCode, outcome = result.Outcome.ToString(), error }, tx);
            return false;
        }
        await c.ExecuteAsync("""
            UPDATE Tockoo_JobAttempts SET Status = @outcome, ExitCode = @ExitCode, ErrorSummary = @error, LogsTruncated = @LogsTruncated, EndedUtc = SYSUTCDATETIME() WHERE RunId = @RunId AND JobId = @JobId AND Attempt = @Attempt;
            UPDATE Tockoo_JobRuns SET LastExitCode = @ExitCode WHERE RunId = @RunId AND JobId = @JobId AND LatestAttempt = @Attempt;
            """, new { d.RunId, d.JobId, d.Attempt, outcome = result.Outcome.ToString(), result.ExitCode, error, result.LogsTruncated }, tx);
        await RunRepository.AddEventAsync(c, tx, d.RunId, new RunEvent(RunEventKinds.JobCompleted, d.JobId, d.Attempt, result.Outcome));
        return true;
    }, ct);

    public Task AppendLogsAsync(DispatchedCommand cmd, IReadOnlyList<LogChunk> chunks, CancellationToken ct) => db.TransactAsync((c, tx) => c.ExecuteAsync("""
        INSERT Tockoo_JobLogChunks SELECT @RunId, @JobId, @Attempt, @Stream, @Sequence, @Content, @TimestampUtc
        WHERE NOT EXISTS(SELECT 1 FROM Tockoo_JobLogChunks WHERE RunId = @RunId AND JobId = @JobId AND Attempt = @Attempt AND Stream = @Stream AND Sequence = @Sequence)
        """, chunks.Select(x => new { cmd.RunId, cmd.JobId, cmd.Attempt, x.Stream, x.Sequence, x.Content, x.TimestampUtc }), tx), ct);

    public async Task<IReadOnlyList<DispatchedCommand>> AdoptAsync(string node, string owner, int leaseSeconds, CancellationToken ct) => [.. await db.TransactAsync((c, tx) => c.QueryAsync<DispatchedCommand>($"""
        UPDATE Tockoo_DispatchCommands SET Status = 'Queued', LeaseOwner = NULL, LeaseUntilUtc = NULL WHERE TargetNode = @node AND Status = 'Claimed' AND LeaseOwner <> @owner AND CancelRequested = 0;
        UPDATE Tockoo_DispatchCommands SET LeaseOwner = @owner, LeaseUntilUtc = DATEADD(second, @leaseSeconds, SYSUTCDATETIME()) WHERE TargetNode = @node AND Status IN ('Claimed','Running') AND LeaseOwner <> @owner;
        SELECT {Columns} FROM Tockoo_DispatchCommands d {JoinAttempt} WHERE d.TargetNode = @node AND d.Status IN ('Claimed','Running') AND d.LeaseOwner = @owner;
        """, new { node, owner, leaseSeconds }, tx), ct)];

    public Task<int> SweepExpiredLeasesAsync(CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        // Claimed but not started is provably safe to requeue. A started command is only flagged: losing the lease does not prove it stopped.
        var lost = (await c.QueryAsync<(string RunId, string JobId, int Attempt)>("""
            UPDATE Tockoo_DispatchCommands SET Status = 'Queued', LeaseOwner = NULL, LeaseUntilUtc = NULL WHERE Status = 'Claimed' AND CancelRequested = 0 AND LeaseUntilUtc < SYSUTCDATETIME();
            UPDATE Tockoo_DispatchCommands SET OutcomeUnknown = 1 OUTPUT inserted.RunId, inserted.JobId, inserted.Attempt
            WHERE Status IN ('Claimed','Running') AND OutcomeUnknown = 0 AND LeaseUntilUtc < SYSUTCDATETIME();
            """, null, tx)).ToList();
        foreach (var l in lost) await RunRepository.AddEventAsync(c, tx, l.RunId, new RunEvent(RunEventKinds.LeaseChanged, l.JobId, l.Attempt, LeaseLost: true));
        if (lost.Count > 0) SchedulerTelemetry.LeasesLost.Add(lost.Count);
        return lost.Count;
    }, ct);
}

public sealed class SqlNodeRegistry(Database db) : INodeRegistry
{
    public Task<bool> HeartbeatAsync(string node, string instance, string host, int maxConcurrent, string capabilitiesJson, int staleSeconds, bool stopping, string? replace, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
        await c.ExecuteScalarAsync<int>("""
            UPDATE Tockoo_NodeHeartbeats WITH (UPDLOCK, HOLDLOCK) SET InstanceId = @instance, HostName = @host, LastSeenUtc = SYSUTCDATETIME(), Version = @version,
              CapabilitiesJson = @capabilitiesJson, MaxConcurrent = @maxConcurrent, Status = @status
            WHERE NodeId = @node AND (InstanceId = @instance OR Status = 'Offline' OR InstanceId = @replace OR LastSeenUtc < DATEADD(second, -@staleSeconds, SYSUTCDATETIME()));
            IF @@ROWCOUNT = 1 SELECT 1;
            ELSE IF EXISTS(SELECT 1 FROM Tockoo_NodeHeartbeats WHERE NodeId = @node) SELECT 0;
            ELSE BEGIN
              INSERT Tockoo_NodeHeartbeats VALUES(@node, @instance, @host, SYSUTCDATETIME(), @version, @capabilitiesJson, @maxConcurrent, @status);
              SELECT 1;
            END
            """, new { node, instance, host, version = SchedulerTelemetry.Version, capabilitiesJson, maxConcurrent, staleSeconds, replace, status = stopping ? "Offline" : "Online" }, tx) == 1, ct);

    public async Task<IReadOnlyList<NodeRow>> ListAsync(CancellationToken ct) => [.. await db.ReadAsync((c, tx) => c.QueryAsync<NodeRow>("""
        SELECT n.NodeId, n.InstanceId, n.HostName, n.LastSeenUtc, n.Version, n.CapabilitiesJson, n.MaxConcurrent, n.Status,
          (SELECT COUNT(*) FROM Tockoo_DispatchCommands d WHERE d.TargetNode = n.NodeId AND d.Status IN ('Claimed','Running')) RunningJobs,
          (SELECT COUNT(*) FROM Tockoo_DispatchCommands d WHERE d.TargetNode = n.NodeId AND d.Status = 'Queued') QueuedJobs,
          CAST(DATEDIFF(second, n.LastSeenUtc, SYSUTCDATETIME()) AS int) SecondsSinceSeen
        FROM Tockoo_NodeHeartbeats n ORDER BY n.NodeId
        """, transaction: tx), ct)];
}
