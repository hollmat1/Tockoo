using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Tockoo.Contracts;
using Tockoo.Telemetry;

namespace Tockoo.Persistence;

/// <summary>NowUtc is the database clock, so hosts with different clocks agree on what is due.</summary>
public sealed record ScheduleRow(string DagId, string? Cron, string? TimeZone, bool Paused, DateTime? NextUtc, DateTime? LastDueUtc, string? LastRunId, string? LastResult, DateTime NowUtc);

/// <summary>One due start. With a refusal nothing starts and the reason is recorded instead.</summary>
public sealed record DueStart(string DagId, DateTime ExpectedUtc, DateTime ScheduledForUtc, DateTime? NextUtc, DagDefinition? Dag, bool SkipIfOpen, string? Refusal);

public interface IScheduleRepository
{
    Task<IReadOnlyList<ScheduleRow>> ListAsync(CancellationToken ct);
    /// <summary>Records the schedule a DAG has now. Does nothing when it is unchanged. A null cron means it has none.</summary>
    Task SyncAsync(string dagId, string? cron, string? timeZone, DateTime? nextUtc, CancellationToken ct);
    Task SetPausedAsync(string actor, string dagId, bool paused, DateTime? nextUtc, CancellationToken ct);
    /// <summary>
    /// Starts the run and moves the schedule on in one transaction, so a crash or a second host can neither lose nor repeat it.
    /// Returns what happened, or null when somebody else had already dealt with it.
    /// </summary>
    Task<string?> FireAsync(DueStart due, CancellationToken ct);
}

public sealed class ScheduleRepository(Database db) : IScheduleRepository
{
    public const string Actor = "schedule";
    public const string Started = "Started";

    public async Task<IReadOnlyList<ScheduleRow>> ListAsync(CancellationToken ct) => [.. await db.ReadAsync((c, tx) => c.QueryAsync<ScheduleRow>(
        "SELECT DagId, Cron, TimeZone, Paused, NextUtc, LastDueUtc, LastRunId, LastResult, SYSUTCDATETIME() NowUtc FROM Tockoo_Schedules", transaction: tx), ct)];

    public Task SyncAsync(string dagId, string? cron, string? timeZone, DateTime? nextUtc, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        await RunRepository.LockAsync(c, tx, "schedule-" + dagId.ToLowerInvariant());
        return await c.ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM Tockoo_Schedules WHERE DagId = @dagId)
              INSERT Tockoo_Schedules(DagId, Cron, TimeZone, NextUtc) VALUES(@dagId, @cron, @timeZone, @nextUtc);
            ELSE
              UPDATE Tockoo_Schedules SET Cron = @cron, TimeZone = @timeZone, NextUtc = CASE WHEN Paused = 0 THEN @nextUtc END
              WHERE DagId = @dagId AND (ISNULL(Cron, '') <> ISNULL(@cron, '') OR ISNULL(TimeZone, '') <> ISNULL(@timeZone, ''));
            """, new { dagId, cron, timeZone, nextUtc }, tx);
    }, ct);

    public Task SetPausedAsync(string actor, string dagId, bool paused, DateTime? nextUtc, CancellationToken ct) => db.TransactAsync(async (c, tx) =>
    {
        var changed = await c.ExecuteAsync("UPDATE Tockoo_Schedules SET Paused = @paused, NextUtc = @nextUtc WHERE DagId = @dagId AND Paused <> @paused", new { dagId, paused, nextUtc = paused ? null : nextUtc }, tx);
        // Upstream runs that ended before or during a pause are not made up either.
        if (changed > 0) await c.ExecuteAsync("UPDATE Tockoo_DagLinks SET PendingRunId = NULL, PendingUtc = NULL WHERE DagId = @dagId", new { dagId }, tx);
        if (changed > 0) await RunRepository.InsertAuditAsync(c, tx, actor, paused ? "PauseSchedule" : "ResumeSchedule", dagId, null);
        return changed;
    }, ct);

    public async Task<string?> FireAsync(DueStart due, CancellationToken ct)
    {
        using var span = due.Refusal is null ? SchedulerTelemetry.Source.StartActivity("run.start", ActivityKind.Producer) : null;
        var result = await db.TransactAsync(async (c, tx) =>
        {
            var next = await c.QuerySingleOrDefaultAsync<DateTime?>("SELECT NextUtc FROM Tockoo_Schedules WITH (UPDLOCK) WHERE DagId = @DagId AND Paused = 0", new { due.DagId }, tx);
            if (next != due.ExpectedUtc) return null;
            var (refusal, runId) = (due.Refusal, (string?)null);
            if (refusal is null && await c.ExecuteScalarAsync<string?>("SELECT RunId FROM Tockoo_DagRuns WHERE DagId = @DagId AND ScheduledForUtc = @ScheduledForUtc", new { due.DagId, due.ScheduledForUtc }, tx) is { } same)
                refusal = $"Skipped: run {same} already covers this time.";
            if (refusal is null && due.SkipIfOpen && await c.ExecuteScalarAsync<string?>(
                    $"SELECT TOP (1) RunId FROM Tockoo_DagRuns WHERE DagId = @DagId AND Status NOT IN {RunRepository.TerminalStates} ORDER BY CreatedUtc DESC", new { due.DagId }, tx) is { } open)
                refusal = $"Skipped: run {open} had not finished.";
            if (refusal is null) runId = await RunRepository.InsertRunAsync(c, tx, due.Dag!, Actor, due.ScheduledForUtc, span);
            var text = refusal is { Length: > 1000 } ? refusal[..1000] : refusal ?? Started;
            await c.ExecuteAsync("UPDATE Tockoo_Schedules SET NextUtc = @NextUtc, LastDueUtc = @ScheduledForUtc, LastRunId = ISNULL(@runId, LastRunId), LastResult = @text WHERE DagId = @DagId",
                new { due.DagId, due.NextUtc, due.ScheduledForUtc, runId, text }, tx);
            await RunRepository.InsertAuditAsync(c, tx, Actor, runId is null ? "ScheduleSkipped" : "StartRun", due.DagId, new { scheduledFor = due.ScheduledForUtc, runId, reason = refusal });
            return text;
        }, ct);
        if (result == Started) SchedulerTelemetry.RunsStarted.Add(1, new KeyValuePair<string, object?>("dag.id", due.DagId));
        return result;
    }
}
