using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Tockoo.Contracts;
using Tockoo.Telemetry;

namespace Tockoo.Persistence;

public sealed record LinkRow(string DagId, string UpstreamDagId, string Condition, string? PendingRunId, DateTime? PendingUtc, bool Paused, bool HasOpenRun);
public sealed record LinkedRun(string RunId, string DagId, string Status);

public interface ILinkRepository
{
    Task<IReadOnlyList<LinkRow>> ListAsync(CancellationToken ct);
    /// <summary>Records what a DAG starts after now. Runs that ended before a link was recorded do not count for it.</summary>
    Task SyncAsync(string dagId, IReadOnlyList<StartAfterDefinition> upstreams, CancellationToken ct);
    /// <summary>
    /// Starts the run and uses up the upstream runs in one transaction. With a refusal nothing starts and the reason is recorded.
    /// Returns what happened, or null when it is not, or no longer, time to start.
    /// </summary>
    Task<string?> FireAsync(DagDefinition dag, string? refusal, CancellationToken ct);
    /// <summary>The runs this one was started after, and the runs that were started after it.</summary>
    Task<(IReadOnlyList<LinkedRun> Before, IReadOnlyList<LinkedRun> After)> ForRunAsync(string runId, CancellationToken ct);
}

public sealed class LinkRepository(Database db) : ILinkRepository
{
    public const string Actor = "dependency";

    public async Task<IReadOnlyList<LinkRow>> ListAsync(CancellationToken ct) => [.. await db.ReadAsync((c, tx) => c.QueryAsync<LinkRow>($"""
        SELECT l.DagId, l.UpstreamDagId, l.Condition, l.PendingRunId, l.PendingUtc, ISNULL(s.Paused, CAST(0 AS bit)) Paused,
          CAST(CASE WHEN EXISTS(SELECT 1 FROM Tockoo_DagRuns r WHERE r.DagId = l.DagId AND r.Status NOT IN {RunRepository.TerminalStates}) THEN 1 ELSE 0 END AS bit) HasOpenRun
        FROM Tockoo_DagLinks l LEFT JOIN Tockoo_Schedules s ON s.DagId = l.DagId
        """, transaction: tx), ct)];

    public Task SyncAsync(string dagId, IReadOnlyList<StartAfterDefinition> upstreams, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        await LockAsync(c, tx, dagId);
        await c.ExecuteAsync("DELETE Tockoo_DagLinks WHERE DagId = @dagId AND UpstreamDagId NOT IN @names", new { dagId, names = upstreams.Select(u => u.DagId).DefaultIfEmpty("").ToList() }, tx);
        foreach (var u in upstreams)
            await c.ExecuteAsync("""
                IF NOT EXISTS(SELECT 1 FROM Tockoo_DagLinks WHERE DagId = @dagId AND UpstreamDagId = @upstream)
                  INSERT Tockoo_DagLinks(DagId, UpstreamDagId, Condition) VALUES(@dagId, @upstream, @condition);
                ELSE
                  UPDATE Tockoo_DagLinks SET Condition = @condition, PendingRunId = NULL, PendingUtc = NULL WHERE DagId = @dagId AND UpstreamDagId = @upstream AND Condition <> @condition;
                """, new { dagId, upstream = u.DagId, condition = u.When.ToString() }, tx);
        // The schedule row keeps the pause and the last result, for both ways of starting.
        await c.ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM Tockoo_Schedules WHERE DagId = @dagId) INSERT Tockoo_Schedules(DagId) VALUES(@dagId);
            ELSE UPDATE Tockoo_Schedules SET LastResult = NULL WHERE DagId = @dagId;
            """, new { dagId }, tx);
        return 0;
    }, ct);

    /// <summary>Called in the transaction that ends a run, so an ended run and what it sets off cannot get out of step.</summary>
    internal static Task RunEndedAsync(SqlConnection c, SqlTransaction tx, string dagId, string runId, RunState status) => status == RunState.Cancelled ? Task.CompletedTask : c.ExecuteAsync("""
        UPDATE l SET PendingRunId = @runId, PendingUtc = SYSUTCDATETIME() FROM Tockoo_DagLinks l
        WHERE l.UpstreamDagId = @dagId AND (@succeeded = 1 OR l.Condition = 'Finished')
          AND NOT EXISTS(SELECT 1 FROM Tockoo_RunUpstreams u WHERE u.UpstreamRunId = @runId AND u.DagId = l.DagId)
          AND NOT EXISTS(SELECT 1 FROM Tockoo_Schedules s WHERE s.DagId = l.DagId AND s.Paused = 1)
        """, new { dagId, runId, succeeded = status == RunState.Succeeded }, tx);

    public async Task<string?> FireAsync(DagDefinition dag, string? refusal, CancellationToken ct)
    {
        using var span = refusal is null ? SchedulerTelemetry.Source.StartActivity("run.start", ActivityKind.Producer) : null;
        var result = await db.TransactAsync(async (c, tx) =>
        {
            await LockAsync(c, tx, dag.DagId);
            if (await c.ExecuteScalarAsync<int>($"""
                SELECT CASE WHEN EXISTS(SELECT 1 FROM Tockoo_Schedules WHERE DagId = @DagId AND Paused = 1)
                  OR EXISTS(SELECT 1 FROM Tockoo_DagRuns WHERE DagId = @DagId AND Status NOT IN {RunRepository.TerminalStates}) THEN 1 ELSE 0 END
                """, new { dag.DagId }, tx) == 1) return null;
            // A run that is retried at this very moment can be marked again although it has been used.
            await c.ExecuteAsync("UPDATE l SET PendingRunId = NULL, PendingUtc = NULL FROM Tockoo_DagLinks l WHERE l.DagId = @DagId AND EXISTS(SELECT 1 FROM Tockoo_RunUpstreams u WHERE u.UpstreamRunId = l.PendingRunId AND u.DagId = l.DagId)", new { dag.DagId }, tx);
            var links = (await c.QueryAsync<(string Upstream, string? RunId)>("SELECT UpstreamDagId, PendingRunId FROM Tockoo_DagLinks WITH (UPDLOCK) WHERE DagId = @DagId", new { dag.DagId }, tx)).ToList();
            if (links.Count == 0 || links.Any(l => l.RunId is null)) return null;

            string? runId = null;
            if (refusal is null)
            {
                runId = await RunRepository.InsertRunAsync(c, tx, dag, Actor, null, span);
                await c.ExecuteAsync("INSERT Tockoo_RunUpstreams(RunId, UpstreamRunId, DagId) VALUES(@runId, @upstream, @DagId)", links.Select(l => new { runId, upstream = l.RunId, dag.DagId }), tx);
            }
            var text = refusal is { Length: > 1000 } ? refusal[..1000] : refusal ?? ScheduleRepository.Started;
            await c.ExecuteAsync("""
                UPDATE Tockoo_DagLinks SET PendingRunId = NULL, PendingUtc = NULL WHERE DagId = @DagId;
                UPDATE Tockoo_Schedules SET LastDueUtc = SYSUTCDATETIME(), LastRunId = ISNULL(@runId, LastRunId), LastResult = @text WHERE DagId = @DagId;
                """, new { dag.DagId, runId, text }, tx);
            await RunRepository.InsertAuditAsync(c, tx, Actor, runId is null ? "StartRefused" : "StartRun", dag.DagId, new { after = links.Select(l => new { dagId = l.Upstream, runId = l.RunId }), runId, reason = refusal });
            return text;
        }, ct);
        if (result == ScheduleRepository.Started) SchedulerTelemetry.RunsStarted.Add(1, new KeyValuePair<string, object?>("dag.id", dag.DagId));
        return result;
    }

    public async Task<(IReadOnlyList<LinkedRun> Before, IReadOnlyList<LinkedRun> After)> ForRunAsync(string runId, CancellationToken ct) => await db.ReadAsync(async (c, tx) =>
    {
        const string columns = "SELECT r.RunId, r.DagId, r.Status FROM Tockoo_RunUpstreams u JOIN Tockoo_DagRuns r ON r.RunId = ";
        var before = await c.QueryAsync<LinkedRun>($"{columns} u.UpstreamRunId WHERE u.RunId = @runId ORDER BY r.DagId", new { runId }, tx);
        var after = await c.QueryAsync<LinkedRun>($"{columns} u.RunId WHERE u.UpstreamRunId = @runId ORDER BY r.DagId", new { runId }, tx);
        return ((IReadOnlyList<LinkedRun>)before.ToList(), (IReadOnlyList<LinkedRun>)after.ToList());
    }, ct);

    private static Task LockAsync(SqlConnection c, SqlTransaction tx, string dagId) => RunRepository.LockAsync(c, tx, "schedule-" + dagId.ToLowerInvariant());
}
