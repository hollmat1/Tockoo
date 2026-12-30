using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Persistence;

namespace Tockoo.Api;

public sealed class ScheduleOptions
{
    /// <summary>Turn off on hosts that must never start runs by themselves, such as a copy of production.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How soon a newly published or edited schedule is noticed.</summary>
    public int RefreshSeconds { get; set; } = 30;
}

/// <summary>Starts runs by cron. Lives with the web role because that role reads the DAG source. Several hosts can run it at once.</summary>
public sealed class ScheduleService(DagCatalog catalog, IScheduleRepository schedules, ScheduleOptions options, ILogger<ScheduleService> log) : BackgroundService
{
    /// <summary>A start later than this counts as missed, for schedules that do not want late runs.</summary>
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Enabled) { log.LogInformation("Schedules are turned off on this host"); return; }
        var refresh = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var ok = true;
            if (DateTime.UtcNow >= refresh)
            {
                refresh = DateTime.UtcNow.AddSeconds(options.RefreshSeconds);
                ok = await TryAsync("Could not read schedules from the DAG source; trying again", () => RefreshAsync(ct), ct);
            }
            ok &= await TryAsync("Could not check for due schedules; trying again", () => FireDueAsync(ct), ct);
            try { await Task.Delay(TimeSpan.FromSeconds(ok ? 2 : 15), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> TryAsync(string problem, Func<Task> work, CancellationToken ct)
    {
        try { await work(); return true; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; }
        catch (Exception e) { log.LogError(e, "{Problem}", problem); return false; }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        // Definitions first: a schedule published in between is then picked up on the next pass instead of being cleared.
        var wanted = (await catalog.ListAsync(null, ct)).GroupBy(r => r.DagId, StringComparer.OrdinalIgnoreCase)
            .Select(DagCatalog.Latest).OfType<DagRecord>().Select(r => DagParser.Parse(r.Json)).Where(d => d.Schedule is not null)
            .ToDictionary(d => d.DagId, d => d.Schedule!, StringComparer.OrdinalIgnoreCase);
        var known = (await schedules.ListAsync(ct)).ToDictionary(r => r.DagId, StringComparer.OrdinalIgnoreCase);
        foreach (var (dagId, s) in wanted) await SyncAsync(dagId, s, known.GetValueOrDefault(dagId), ct);
        foreach (var r in known.Values.Where(r => r.Cron is not null && !wanted.ContainsKey(r.DagId))) await SyncAsync(r.DagId, null, r, ct);
    }

    /// <summary>Returns true when the stored schedule already matched the definition.</summary>
    private async Task<bool> SyncAsync(string dagId, ScheduleDefinition? s, ScheduleRow? row, CancellationToken ct)
    {
        if (s is not null && ScheduleClock.Check(s) is { } problem)
        {
            // Only possible for files and blobs edited by hand. One bad schedule must not stop the others.
            log.LogError("The schedule of '{DagId}' is ignored: {Problem}", dagId, problem);
            s = null;
        }
        if (row?.Cron == s?.Cron && row?.TimeZone == s?.TimeZone) return true;
        var next = s is null ? null : ScheduleClock.Next(s.Cron, s.TimeZone, row?.NowUtc ?? DateTime.UtcNow);
        await schedules.SyncAsync(dagId, s?.Cron, s?.TimeZone, next, ct);
        log.LogInformation("Schedule of '{DagId}' is now {Cron} ({TimeZone}); next start {Next:u}", dagId, s?.Cron ?? "none", s?.TimeZone ?? "-", next);
        return false;
    }

    private async Task FireDueAsync(CancellationToken ct)
    {
        var failed = 0;
        foreach (var row in (await schedules.ListAsync(ct)).Where(r => r is { Paused: false, Cron: not null } && r.NextUtc <= r.NowUtc))
            if (!await TryAsync($"Could not handle the due schedule of '{row.DagId}'; trying again", () => FireAsync(row, ct), ct)) failed++;
        if (failed > 0) throw new InvalidOperationException($"{failed} due schedules are waiting.");
    }

    private async Task FireAsync(ScheduleRow row, CancellationToken ct)
    {
        // The definition may have changed since the last refresh, so decide on what is published now.
        var record = DagCatalog.Latest(await catalog.ListAsync(row.DagId, ct));
        var dag = record is null ? null : DagParser.Parse(record.Json);
        if (!await SyncAsync(row.DagId, dag?.Schedule, row, ct)) return;

        var schedule = dag!.Schedule!;
        var (latest, earlier) = ScheduleClock.Due(row.Cron!, row.TimeZone!, row.NextUtc!.Value, row.NowUtc);
        if (earlier > 0) log.LogWarning("'{DagId}' missed {Count} earlier start times", row.DagId, earlier);
        string? refusal = null;
        if (schedule.IfMissed == MissedPolicy.Skip && row.NowUtc - latest > Late) refusal = "Skipped: the scheduler was not running at that time.";
        else
            try { await catalog.EnsureRunnableAsync(dag, ct); }
            catch (ValidationException e) { refusal = "Could not start: " + string.Join(" ", e.Errors); }

        var due = new DueStart(row.DagId, row.NextUtc.Value, latest, ScheduleClock.Next(row.Cron!, row.TimeZone!, row.NowUtc), dag, schedule.IfRunning == OverlapPolicy.Skip, refusal);
        string? result;
        try { result = await schedules.FireAsync(due, ct); }
        catch (ConflictException e) { result = await schedules.FireAsync(due with { Refusal = "Could not start: " + e.Message }, ct); }
        if (result == ScheduleRepository.Started) log.LogInformation("Started '{DagId}' for {Due:u}", row.DagId, latest);
        else if (result is not null) log.LogWarning("'{DagId}' did not start for {Due:u}. {Result}", row.DagId, latest, result);
    }
}
