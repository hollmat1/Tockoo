using System.Text.Json;
using DurableTask.Core;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Persistence;

namespace Tockoo.Orchestration;

public sealed record EventEnvelope(long EventId, RunEvent Event);
public sealed record PlanRequest(SchedulingPlan Plan, long SeenEventId);

/// <summary>
/// Durable host for <see cref="SchedulingEngine"/>. Replay-safe: it only touches its input, delivered events, framework time and
/// one activity. Payloads are strings so that serialisation is ours and identical on every provider.
/// </summary>
public sealed class DagRunOrchestration : TaskOrchestration<string, string, string, string>
{
    public const string Name = "TockooDagRun";
    public const string EventName = "RunEvent";

    // Roughly a day of database outage before the orchestration gives up; the run can then be resumed from its snapshot.
    private static readonly RetryOptions Persist = new(TimeSpan.FromSeconds(1), 1500) { BackoffCoefficient = 2, MaxRetryInterval = TimeSpan.FromMinutes(1) };

    private readonly Queue<Action<SchedulingEngine>> _inbox = new();
    private TaskCompletionSource? _signal;
    private long _seen;

    public override async Task<string> RunTask(OrchestrationContext context, string raw)
    {
        var input = JsonSerializer.Deserialize<RunInput>(raw, SchedulerJson.Options)!;
        _seen = Math.Max(_seen, input.StartEventId);
        var engine = new SchedulingEngine(input);
        using var timers = new CancellationTokenSource();
        while (true)
        {
            var closed = true;
            if (engine.Plan() is { } plan)
            {
                var request = JsonSerializer.Serialize(new PlanRequest(plan, _seen), SchedulerJson.Options);
                var result = Enum.Parse<PlanResult>(await context.ScheduleWithRetry<string>(ApplyPlanActivity.Name, "", Persist, request));
                if (result == PlanResult.Superseded) return "Superseded";
                if (result == PlanResult.MoreEvents) { engine.RepeatRunState(); closed = false; }
            }
            foreach (var t in engine.TakeTimers()) _ = RetryLaterAsync(context, t, timers.Token);
            if (closed && engine.RunState.IsTerminal())
            {
                timers.Cancel();
                return engine.RunState.ToString();
            }
            if (_inbox.Count == 0)
            {
                _signal = new TaskCompletionSource();
                await _signal.Task;
                _signal = null;
            }
            while (_inbox.TryDequeue(out var apply)) apply(engine);
        }
    }

    private async Task RetryLaterAsync(OrchestrationContext context, RetryTimer t, CancellationToken ct)
    {
        try { await context.CreateTimer(context.CurrentUtcDateTime + t.Delay, true, ct); }
        catch (OperationCanceledException) { return; }
        Post(e => e.RetryDue(t.JobId, t.Attempt));
    }

    public override void OnEvent(OrchestrationContext context, string name, string input)
    {
        var e = JsonSerializer.Deserialize<EventEnvelope>(input, SchedulerJson.Options)!;
        Post(engine =>
        {
            _seen = Math.Max(_seen, e.EventId);
            engine.Apply(e.Event);
        });
    }

    private void Post(Action<SchedulingEngine> work)
    {
        _inbox.Enqueue(work);
        _signal?.TrySetResult();
    }
}

public sealed class ApplyPlanActivity(IRunRepository runs) : AsyncTaskActivity<string, string>
{
    public const string Name = "TockooApplyPlan";

    protected override async Task<string> ExecuteAsync(TaskContext context, string input)
    {
        var request = JsonSerializer.Deserialize<PlanRequest>(input, SchedulerJson.Options)!;
        try { return (await runs.ApplyPlanAsync(request.Plan, request.SeenEventId, CancellationToken.None)).ToString(); }
        catch (NotFoundException) { return nameof(PlanResult.Superseded); }
    }
}
