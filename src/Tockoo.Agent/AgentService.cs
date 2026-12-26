using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Dispatch;
using Tockoo.Telemetry;

namespace Tockoo.Agent;

/// <summary>What this machine knows about a command, kept on local disk so a result survives a crash before it is acknowledged.</summary>
public sealed record JournalEntry(int? ProcessId, DateTime? ProcessStartedUtc, AttemptResult? Result);

public sealed class Journal(string directory)
{
    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    public void Write(Guid id, JournalEntry entry)
    {
        var temp = PathFor(id) + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create))
        {
            JsonSerializer.Serialize(f, entry, SchedulerJson.Options);
            f.Flush(flushToDisk: true);
        }
        File.Move(temp, PathFor(id), true);
    }

    public JournalEntry? Read(Guid id)
    {
        try { return JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(PathFor(id)), SchedulerJson.Options); }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    public void Delete(Guid id) => File.Delete(PathFor(id));
}

/// <summary>Runs the commands addressed to this machine, and only those.</summary>
public sealed class AgentService(AgentOptions options, ICommandDispatcher dispatcher, INodeRegistry registry, ICommandExecutor executor, ILogger<AgentService> log) : BackgroundService
{
    private sealed class Running(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop { get; } = stop;
        public AttemptOutcome StopOutcome = AttemptOutcome.Unknown;
        public Task Task = Task.CompletedTask;
    }

    private readonly string _owner = $"{Environment.ProcessId}.{Guid.NewGuid():N}";
    private readonly ConcurrentDictionary<Guid, Running> _running = new();
    private readonly Journal _journal = new(options.StateDirectory);
    private readonly string _capabilities = JsonSerializer.Serialize(new NodeCapabilities(options.Policy.AllowedRoots, options.Policy.AllowedExtensions, Environment.OSVersion.ToString()), SchedulerJson.Options);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Yield so that a slow database cannot delay the start of the Windows service.
        await Task.Yield();
        Directory.CreateDirectory(options.StateDirectory);
        FileStream only;
        try { only = new FileStream(Path.Combine(options.StateDirectory, "agent.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new InvalidOperationException($"Another agent is already using '{options.StateDirectory}'.", e); }
        using (only)
        {
            // The heartbeat keeps running while commands drain, so their leases stay valid until the end.
            using var beat = new CancellationTokenSource();
            var registered = new TaskCompletionSource();
            var heartbeat = HeartbeatLoopAsync(registered, beat.Token);
            try
            {
                await registered.Task.WaitAsync(ct);
                await Repeat("adopt earlier commands", AdoptAsync, ct);
                log.LogInformation("Agent for node {Node} is ready ({Owner})", options.Id, _owner);
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var free = options.MaxConcurrentCommands - _running.Count;
                        if (free > 0) foreach (var c in await dispatcher.ClaimAsync(options.Id, _owner, free, options.LeaseSeconds, ct)) Launch(c, r => RunAsync(c, r));
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Could not claim commands; will try again"); }
                    await Task.Delay(options.PollMs, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                await DrainAsync();
                await beat.CancelAsync();
                await heartbeat;
            }
        }
    }

    private async Task DrainAsync()
    {
        var all = Task.WhenAll(_running.Values.Select(r => r.Task));
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(options.DrainSeconds))) == all) return;
        log.LogWarning("{Count} command(s) still running at shutdown; ending them and reporting an unknown outcome", _running.Count);
        foreach (var r in _running.Values) r.Stop.Cancel();
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15)));
    }

    /// <summary>After a crash on this machine there is no need to wait for the old registration to go stale: its process can be checked.</summary>
    private async Task<string?> DeadPredecessorAsync(bool registered, CancellationToken ct)
    {
        if (registered || (await registry.ListAsync(ct)).FirstOrDefault(n => n.NodeId == options.Id) is not { } n || n.HostName != Environment.MachineName) return null;
        if (!int.TryParse(n.InstanceId.Split('.')[0], out var pid)) return null;
        try { using var p = Process.GetProcessById(pid); return p.HasExited ? n.InstanceId : null; }
        catch (ArgumentException) { return n.InstanceId; }
    }

    private async Task HeartbeatLoopAsync(TaskCompletionSource registered, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await registry.HeartbeatAsync(options.Id, _owner, Environment.MachineName, options.MaxConcurrentCommands, _capabilities, options.LeaseSeconds, false, await DeadPredecessorAsync(registered.Task.IsCompleted, ct), ct))
                    log.LogError("Node ID {Node} is in use by another live agent. This agent will not take work until that one stops", options.Id);
                else
                {
                    registered.TrySetResult();
                    foreach (var s in await dispatcher.RenewAsync(options.Id, _owner, [.. _running.Keys], options.LeaseSeconds, ct))
                        if (s.CancelRequested && _running.TryGetValue(s.CommandId, out var r)) { r.StopOutcome = AttemptOutcome.Cancelled; r.Stop.Cancel(); }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Heartbeat failed; running commands continue"); }
            catch (OperationCanceledException) { break; }
            try { await Task.Delay(TimeSpan.FromSeconds(options.HeartbeatSeconds), ct); } catch (OperationCanceledException) { break; }
        }
        try { await registry.HeartbeatAsync(options.Id, _owner, Environment.MachineName, options.MaxConcurrentCommands, _capabilities, options.LeaseSeconds, true, null, CancellationToken.None); }
        catch (Exception e) { log.LogWarning(e, "Could not record that this node is offline"); }
    }

    private void Launch(DispatchedCommand c, Func<Running, Task> work)
    {
        var r = new Running(new CancellationTokenSource());
        if (!_running.TryAdd(c.CommandId, r)) return;
        r.Task = Task.Run(async () =>
        {
            using var scope = log.BeginScope(new Dictionary<string, object> { ["run.id"] = c.RunId, ["job.id"] = c.JobId, ["job.attempt"] = c.Attempt, ["job.correlation_id"] = c.CorrelationId });
            try { await work(r); }
            // Leaves the command claimed; its lease expires and it becomes visible as an unknown outcome.
            catch (Exception e) { log.LogError(e, "Command {CommandId} could not be handled", c.CommandId); }
            finally { _running.TryRemove(c.CommandId, out _); }
        });
    }

    private async Task RunAsync(DispatchedCommand c, Running r)
    {
        using var span = SchedulerTelemetry.Start("job.execute", c.TraceParent, ActivityKind.Consumer, c.RunId, c.JobId, c.Attempt, c.CorrelationId);
        span?.SetTag("node.id", options.Id);
        AttemptResult result;
        if (c.TargetNode != options.Id || DagParser.Hash(c.PayloadJson) != c.PayloadHash)
            result = new(AttemptOutcome.Rejected, null, "The command is not addressed to this node or was altered in transit.", false);
        else
        {
            var job = JsonSerializer.Deserialize<JobDefinition>(c.PayloadJson, SchedulerJson.Options)!;
            _journal.Write(c.CommandId, new(null, null, null));
            var mine = false;
            LeaseState? lease = null;
            while (!mine)
            {
                await Repeat("mark command as running", async () =>
                {
                    mine = await dispatcher.MarkRunningAsync(c.CommandId, options.Id, _owner, Environment.MachineName, span?.TraceId.ToString(), span?.SpanId.ToString(), CancellationToken.None);
                    if (!mine) lease = (await dispatcher.RenewAsync(options.Id, _owner, [c.CommandId], options.LeaseSeconds, CancellationToken.None)).FirstOrDefault();
                }, CancellationToken.None);
                if (mine) break;
                // Nothing has run yet. Either the run was cancelled, or a slow start let the lease lapse and the command was requeued.
                if (lease is { CancelRequested: true }) { await FinishAsync(c, new(AttemptOutcome.Cancelled, null, "Cancelled before it started.", false)); return; }
                if (lease is null) { _journal.Delete(c.CommandId); return; }
            }
            SchedulerTelemetry.DispatchLatency.Record((DateTime.UtcNow - c.CreatedUtc).TotalSeconds, new KeyValuePair<string, object?>("node.id", options.Id));
            SchedulerTelemetry.JobsRunning.Add(1, new KeyValuePair<string, object?>("node.id", options.Id));
            log.LogInformation("Starting job {JobId} attempt {Attempt} of run {RunId}", c.JobId, c.Attempt, c.RunId);
            var clock = Stopwatch.StartNew();
            var identity = new Dictionary<string, string>
            {
                ["SCHEDULER_CORRELATION_ID"] = c.CorrelationId, ["SCHEDULER_RUN_ID"] = c.RunId, ["SCHEDULER_JOB_ID"] = c.JobId, ["SCHEDULER_ATTEMPT"] = c.Attempt.ToString(),
            };
            if (span?.Id is { } trace) identity["TRACEPARENT"] = trace;
            try
            {
                result = await executor.ExecuteAsync(job, identity, p => _journal.Write(c.CommandId, new(p.Id, StartTime(p), null)),
                    (chunks, ct) => dispatcher.AppendLogsAsync(c, chunks, ct), () => r.StopOutcome, r.Stop.Token);
            }
            finally { SchedulerTelemetry.JobsRunning.Add(-1, new KeyValuePair<string, object?>("node.id", options.Id)); }
            SchedulerTelemetry.AttemptDuration.Record(clock.Elapsed.TotalSeconds, new("node.id", options.Id), new("outcome", result.Outcome.ToString()));
        }
        span?.SetTag("job.outcome", result.Outcome.ToString()).SetTag("process.exit.code", result.ExitCode)
            .SetStatus(result.Outcome == AttemptOutcome.Succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error, result.Error);
        log.LogInformation("Job {JobId} attempt {Attempt} of run {RunId} ended as {Outcome} with exit code {ExitCode}", c.JobId, c.Attempt, c.RunId, result.Outcome, result.ExitCode);
        await FinishAsync(c, result);
    }

    /// <summary>Saves the result locally first, then reports it until the database accepts it.</summary>
    private async Task FinishAsync(DispatchedCommand c, AttemptResult result)
    {
        _journal.Write(c.CommandId, new(null, null, result));
        await Repeat("report result", () => dispatcher.CompleteAsync(c.CommandId, options.Id, result, CancellationToken.None), CancellationToken.None);
        _journal.Delete(c.CommandId);
        SchedulerTelemetry.AttemptsCompleted.Add(1, new("node.id", options.Id), new("outcome", result.Outcome.ToString()));
    }

    private async Task AdoptAsync()
    {
        foreach (var c in await dispatcher.AdoptAsync(options.Id, _owner, options.LeaseSeconds, CancellationToken.None))
        {
            log.LogWarning("Reconciling job {JobId} attempt {Attempt} of run {RunId}, left behind by an earlier agent process", c.JobId, c.Attempt, c.RunId);
            Launch(c, r => ReconcileAsync(c, r));
        }
    }

    private async Task ReconcileAsync(DispatchedCommand c, Running r)
    {
        var entry = _journal.Read(c.CommandId);
        var result = entry?.Result;
        if (result is null && c.Status == "Claimed") result = new(AttemptOutcome.Cancelled, null, "Cancelled before it started.", false);
        if (result is null)
        {
            // Not our child process any more, so its exit code cannot be read; but it must not be run again while it is alive.
            if (entry?.ProcessId is { } pid && FindProcess(pid, entry.ProcessStartedUtc) is { } p)
                using (p)
                {
                    try { await p.WaitForExitAsync(r.Stop.Token); }
                    catch (OperationCanceledException) when (r.StopOutcome == AttemptOutcome.Cancelled) { p.Kill(true); result = new(AttemptOutcome.Cancelled, null, "Stopped because the run was cancelled.", true); }
                    catch (OperationCanceledException) { return; } // shutting down again; the next start continues from here
                }
            result ??= new(AttemptOutcome.Unknown, null, "The agent stopped while this command was running, so its result was not observed.", true);
        }
        await FinishAsync(c, result);
    }

    private static DateTime? StartTime(Process p)
    {
        try { return p.StartTime.ToUniversalTime(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static Process? FindProcess(int pid, DateTime? started)
    {
        try
        {
            var p = Process.GetProcessById(pid);
            // Process IDs are reused, so the start time has to match too.
            if (started is { } s && StartTime(p) is { } t && Math.Abs((t - s).TotalSeconds) < 2) return p;
            p.Dispose();
        }
        catch (ArgumentException) { }
        return null;
    }

    private async Task Repeat(string what, Func<Task> work, CancellationToken ct)
    {
        for (var delay = 1; ; delay = Math.Min(delay * 2, 30))
        {
            try { await work(); return; }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Could not {What}; retrying in {Delay} s", what, delay); }
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
    }
}

public static class AgentServices
{
    public static IServiceCollection AddAgent(this IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection("Node").Get<AgentOptions>() ?? new();
        // Windows services start in system32, so relative paths are anchored at the program folder.
        options.StateDirectory = Path.GetFullPath(options.StateDirectory, AppContext.BaseDirectory);
        services.AddSingleton(options).AddSingleton<ICommandExecutor, CommandExecutor>();
        return services.AddHostedService<AgentService>();
    }
}
