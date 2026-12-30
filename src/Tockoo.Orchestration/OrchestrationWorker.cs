using System.Text.Json;
using DurableTask.Core;
using DurableTask.Core.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tockoo.Contracts;
using Tockoo.Dispatch;
using Tockoo.Persistence;

namespace Tockoo.Orchestration;

public sealed class RetentionOptions
{
    public int RunDays { get; set; } = 90;
    public int LogDays { get; set; } = 30;
    public int AuditDays { get; set; } = 365;
}

/// <summary>Runs the DTFx worker, relays outbox events to it and performs periodic housekeeping.</summary>
public sealed class OrchestrationWorker(
    IOrchestrationBackendFactory factory, IRunRepository runs, ICommandDispatcher dispatcher,
    TaskHubOptions options, RetentionOptions retention, ILoggerFactory loggers, ILogger<OrchestrationWorker> log) : BackgroundService
{
    private long _lastRelayTicks;

    /// <summary>False until the task hub is reachable and whenever the relay has stalled.</summary>
    public bool IsHealthy => DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastRelayTicks) < TimeSpan.FromSeconds(30).Ticks;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                log.LogError(e, "Task hub '{Hub}' on {Provider} is unavailable; retrying in 10 seconds", options.Name, options.Provider);
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backend = factory.Create();
        await backend.Service.CreateIfNotExistsAsync();
        using var worker = new TaskHubWorker(backend.Service, loggers);
        worker.AddTaskOrchestrations(new NameValueObjectCreator<TaskOrchestration>(DagRunOrchestration.Name, "", typeof(DagRunOrchestration)));
        worker.AddTaskActivities(new NameValueObjectCreator<TaskActivity>(ApplyPlanActivity.Name, "", new ApplyPlanActivity(runs)));
        await worker.StartAsync();
        log.LogInformation("Orchestration worker started on {Provider} task hub '{Hub}'", backend.Provider, options.Name);
        try
        {
            var client = new TaskHubClient(backend.Client, null, loggers);
            await Task.WhenAll(
                LoopAsync("event relay", TimeSpan.FromMilliseconds(options.RelayIntervalMs), () => RelayAsync(client, ct), ct),
                LoopAsync("lease sweep", TimeSpan.FromSeconds(5), () => dispatcher.SweepExpiredLeasesAsync(ct), ct),
                LoopAsync("orphan check", TimeSpan.FromMinutes(1), () => FindOrphansAsync(client, ct), ct),
                LoopAsync("retention", TimeSpan.FromMinutes(15), () => PurgeAsync(backend, ct), ct));
        }
        finally { await worker.StopAsync(true); }
    }

    private async Task LoopAsync(string name, TimeSpan interval, Func<Task> work, CancellationToken ct)
    {
        while (true)
        {
            try { await work(); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogError(e, "The {Loop} failed and will be repeated", name); }
            await Task.Delay(interval, ct);
        }
    }

    private async Task RelayAsync(TaskHubClient client, CancellationToken ct)
    {
        while (await runs.RelayEventsAsync(e => DeliverAsync(client, e, ct), (e, x) => log.LogError(x, "Could not deliver event {EventId} ({Kind}) for run {RunId}; it stays queued", e.EventId, e.Kind, e.RunId), ct) > 0)
            Interlocked.Exchange(ref _lastRelayTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref _lastRelayTicks, DateTime.UtcNow.Ticks);
    }

    private async Task DeliverAsync(TaskHubClient client, PendingEvent e, CancellationToken ct)
    {
        switch (e.Kind)
        {
            case RunEventKinds.Start:
                // The instance ID is derived from the run, so a repeated delivery finds the first instance.
                if (await client.GetOrchestrationStateAsync(e.InstanceId) is not null) return;
                var input = JsonSerializer.Deserialize<RunInput>(e.PayloadJson, SchedulerJson.Options)! with { StartEventId = e.EventId };
                try { await client.CreateOrchestrationInstanceAsync(DagRunOrchestration.Name, "", e.InstanceId, JsonSerializer.Serialize(input, SchedulerJson.Options)); }
                catch (OrchestrationAlreadyExistsException) { }
                return;
            case RunEventKinds.Resume:
                if (IsGone(await client.GetOrchestrationStateAsync(e.InstanceId)))
                {
                    log.LogWarning("Run {RunId} has no live orchestration on this task hub; restarting it from its stored snapshot", e.RunId);
                    await runs.RestartFromSnapshotAsync(e.RunId, e.Generation, ct);
                    return;
                }
                break;
        }
        var payload = new EventEnvelope(e.EventId, JsonSerializer.Deserialize<RunEvent>(e.PayloadJson, SchedulerJson.Options)!);
        await client.RaiseEventAsync(new OrchestrationInstance { InstanceId = e.InstanceId }, DagRunOrchestration.EventName, JsonSerializer.Serialize(payload, SchedulerJson.Options));
    }

    private static bool IsGone(OrchestrationState? s) =>
        s is null || s.OrchestrationStatus is OrchestrationStatus.Completed or OrchestrationStatus.Failed or OrchestrationStatus.Terminated or OrchestrationStatus.Canceled;

    /// <summary>Surfaces runs whose orchestration died or lives on another task hub. Restarting them is left to an operator.</summary>
    private async Task FindOrphansAsync(TaskHubClient client, CancellationToken ct)
    {
        foreach (var r in await runs.ActiveRunsAsync(ct))
        {
            var state = await client.GetOrchestrationStateAsync(r.InstanceId);
            if (!IsGone(state)) continue;
            // The run may have finished between the two reads.
            if (await runs.GetRunAsync(r.RunId, ct) is not { Status: nameof(RunState.Running) }) continue;
            log.LogError("Run {RunId} has no live orchestration ({State}). Use Resume to restart it from its snapshot", r.RunId, state?.OrchestrationStatus.ToString() ?? "not found on this task hub");
            await runs.FlagOrphanedRunAsync(r.RunId, state?.OrchestrationStatus.ToString() ?? "NotFound", ct);
        }
    }

    private async Task PurgeAsync(OrchestrationBackend backend, CancellationToken ct)
    {
        while (await runs.PurgeAsync(TimeSpan.FromDays(retention.RunDays), TimeSpan.FromDays(retention.LogDays), TimeSpan.FromDays(retention.AuditDays), ct) is { Count: > 0 } gone)
            foreach (var id in gone) await backend.Purge.PurgeInstanceStateAsync(id);
    }
}

public static class OrchestrationServices
{
    public static IServiceCollection AddOrchestration(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(config.GetSection("TaskHub").Get<TaskHubOptions>() ?? new());
        services.AddSingleton(config.GetSection("Retention").Get<RetentionOptions>() ?? new());
        services.AddSingleton<IOrchestrationBackendFactory, OrchestrationBackendFactory>();
        services.AddSingleton<OrchestrationWorker>();
        return services.AddHostedService(p => p.GetRequiredService<OrchestrationWorker>());
    }
}
