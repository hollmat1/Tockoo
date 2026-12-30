using Tockoo.Contracts;
using Tockoo.Dag;
using Xunit;
using static Tockoo.Contracts.JobState;

namespace Tockoo.Dag.UnitTests;

public class EngineTests
{
    /// <summary>Builds jobs from "id: upstream, ~softUpstream, ~upstream+" ('+' accepts skipped).</summary>
    internal static DagDefinition Dag(params string[] specs) => new()
    {
        DagId = "d", Revision = "1", MaxParallelJobs = 10,
        Jobs = [.. specs.Select(s => s.Split(':')).Select(p => new JobDefinition
        {
            Id = p[0].Trim(), Node = "A", Executable = @"C:\s\x.bat",
            DependsOn = p.Length < 2 ? [] : [.. p[1].Split(',', StringSplitOptions.TrimEntries).Select(d => new DependencyDefinition
            {
                JobId = d.Trim('~', '+'), Type = d.StartsWith('~') ? DependencyType.Soft : DependencyType.Hard, AcceptSkipped = d.EndsWith('+'),
            })],
        })],
    };

    private static SchedulingEngine Start(DagDefinition dag, out SchedulingPlan plan)
    {
        var e = new SchedulingEngine(new RunInput("r", 0, dag));
        plan = e.Plan()!;
        return e;
    }

    private static SchedulingPlan? Finish(SchedulingEngine e, string job, AttemptOutcome o = AttemptOutcome.Succeeded)
    {
        e.Apply(new RunEvent(RunEventKinds.JobCompleted, job, e.AttemptOf(job), o));
        return e.Plan();
    }

    private static SchedulingPlan? Op(SchedulingEngine e, string kind, string? job = null)
    {
        e.Apply(new RunEvent(kind, job, job is null ? 0 : e.AttemptOf(job)));
        return e.Plan();
    }

    [Fact]
    public void Spec_example_runs_in_dependency_order()
    {
        var e = Start(Dag("job1", "job2:job1", "job3:~job2", "job4:job2,job3"), out var p);
        Assert.Equal(["job1"], p.Dispatch);
        Assert.Equal(["job2"], Finish(e, "job1")!.Dispatch);
        Assert.Equal(["job3"], Finish(e, "job2")!.Dispatch);
        Assert.Equal(["job4"], Finish(e, "job3")!.Dispatch);
        Assert.Equal(RunState.Succeeded, Finish(e, "job4")!.RunState);
    }

    [Fact]
    public void Failure_blocks_hard_dependants_and_releases_soft_ones()
    {
        var e = Start(Dag("a", "hard:a", "soft:~a", "after:hard", "softAfterBlocked:~hard") with { FailurePolicy = FailurePolicy.WaitForIntervention }, out _);
        var p = Finish(e, "a", AttemptOutcome.Failed)!;
        Assert.Equal(["soft"], p.Dispatch);
        Assert.Equal(RunState.WaitingForIntervention, p.RunState);
        Assert.All(["hard", "after", "softAfterBlocked"], j => Assert.Equal(Blocked, e.StateOf(j)));
    }

    [Fact]
    public void Fan_in_waits_for_every_branch_but_branches_do_not_wait_for_each_other()
    {
        var e = Start(Dag("root", "b1:root", "b2:root", "b1next:b1", "join:b1next,b2"), out _);
        Assert.Equal(["b1", "b2"], Finish(e, "root")!.Dispatch);
        Assert.Equal(["b1next"], Finish(e, "b1")!.Dispatch);
        Assert.Empty(Finish(e, "b1next")!.Dispatch);
        Assert.Equal(["join"], Finish(e, "b2")!.Dispatch);
    }

    [Fact]
    public void Manual_retry_reruns_only_the_failed_job_then_unblocks()
    {
        var e = Start(Dag("ok", "bad:ok", "next:bad", "soft:~bad"), out _);
        Finish(e, "ok");
        Finish(e, "bad", AttemptOutcome.Failed);
        Finish(e, "soft");
        var p = Op(e, RunEventKinds.RetryJob, "bad")!;
        Assert.Equal(["bad"], p.Dispatch);
        Assert.Equal(2, e.AttemptOf("bad"));
        Assert.Equal(["next"], Finish(e, "bad")!.Dispatch);
        Assert.Equal(RunState.Succeeded, Finish(e, "next")!.RunState);
        Assert.All(["ok", "soft"], j => Assert.Equal(1, e.AttemptOf(j)));
    }

    [Fact]
    public void Automatic_retries_back_off_and_are_bounded()
    {
        var dag = Dag("a");
        dag = dag with { Jobs = [dag.Jobs[0] with { Retry = new() { MaxAttempts = 3, InitialDelaySeconds = 10, BackoffMultiplier = 3 } }] };
        var e = Start(dag, out _);
        foreach (var expected in new[] { 10, 30 })
        {
            Assert.Equal(RetryScheduled, Finish(e, "a", AttemptOutcome.Failed)!.Changes.Single().State);
            var t = Assert.Single(e.TakeTimers());
            Assert.Equal(expected, t.Delay.TotalSeconds);
            e.RetryDue("a", t.Attempt);
            Assert.Equal(["a"], e.Plan()!.Dispatch);
        }
        Assert.Equal(RunState.Failed, Finish(e, "a", AttemptOutcome.Failed)!.RunState);
        Assert.Empty(e.TakeTimers());
    }

    [Fact]
    public void Duplicate_and_stale_events_change_nothing()
    {
        var e = Start(Dag("a", "b:a"), out _);
        Finish(e, "a");
        Assert.Null(Finish(e, "a", AttemptOutcome.Failed));
        e.Apply(new RunEvent(RunEventKinds.JobCompleted, "b", 7, AttemptOutcome.Succeeded));
        e.Apply(new RunEvent(RunEventKinds.JobCompleted, "ghost", 1, AttemptOutcome.Succeeded));
        Assert.Null(Op(e, RunEventKinds.RetryJob, "a"));
        Assert.Equal(Dispatched, e.StateOf("b"));
    }

    [Fact]
    public void Unknown_outcome_is_only_retried_automatically_when_idempotent()
    {
        var dag = Dag("safe", "unsafe");
        dag = dag with { FailurePolicy = FailurePolicy.WaitForIntervention, Jobs = [.. dag.Jobs.Select(j => j with { Idempotent = j.Id == "safe", Retry = new() { MaxAttempts = 5 } })] };
        var e = Start(dag, out _);
        Finish(e, "safe", AttemptOutcome.Unknown);
        Assert.Equal(RetryScheduled, e.StateOf("safe"));
        Assert.Equal(RunState.WaitingForIntervention, Finish(e, "unsafe", AttemptOutcome.Unknown)!.RunState);
        Assert.Equal(Failed, e.StateOf("unsafe"));
    }

    [Fact]
    public void Lost_lease_never_redispatches_by_itself_and_a_late_result_still_counts()
    {
        var e = Start(Dag("a", "b:a"), out _);
        e.Apply(new RunEvent(RunEventKinds.LeaseChanged, "a", 1, LeaseLost: true));
        var p = e.Plan()!;
        Assert.Empty(p.Dispatch);
        Assert.Equal(RunState.WaitingForIntervention, p.RunState);
        Assert.Equal(["b"], Finish(e, "a")!.Dispatch);
        Assert.Equal(RunState.Running, e.RunState);
    }

    [Fact]
    public void Skipping_is_not_success_unless_the_soft_edge_accepts_it()
    {
        var e = Start(Dag("a", "hard:a", "soft:~a", "accepts:~a+"), out _);
        Finish(e, "a", AttemptOutcome.Failed);
        Finish(e, "soft"); Finish(e, "accepts");

        e = Start(Dag("up", "a:up", "hard:a", "soft:~a", "accepts:~a+"), out _);
        Assert.Equal(["accepts"], Op(e, RunEventKinds.SkipJob, "a")!.Dispatch);
        Assert.Equal(Blocked, e.StateOf("hard"));
        Assert.Equal(Blocked, e.StateOf("soft"));
        Finish(e, "up");
        Assert.Equal(RunState.Failed, Finish(e, "accepts")!.RunState); // a skipped cause cannot be retried
    }

    [Fact]
    public void Cancel_waits_for_running_commands_to_confirm()
    {
        var e = Start(Dag("a", "b:a", "c"), out _);
        Finish(e, "c");
        var p = Op(e, RunEventKinds.CancelRun)!;
        Assert.True(p.CancelInFlight);
        Assert.Equal(RunState.Running, p.RunState);
        Assert.Equal(Cancelled, e.StateOf("b"));
        Assert.Equal(RunState.Cancelled, Finish(e, "a", AttemptOutcome.Cancelled)!.RunState);
        Assert.Equal(Succeeded, e.StateOf("c"));
    }

    [Fact]
    public void By_default_a_failed_run_ends_instead_of_waiting()
    {
        var e = Start(Dag("a", "b:a", "c"), out _);
        Finish(e, "c");
        Assert.Equal(RunState.Failed, Finish(e, "a", AttemptOutcome.Failed)!.RunState);
        e = Start(Dag("a", "b:~a"), out _);
        Finish(e, "a", AttemptOutcome.Failed);
        Assert.Equal(RunState.CompletedWithFailures, Finish(e, "b")!.RunState);
    }

    [Fact]
    public void Parallelism_is_limited()
    {
        var e = Start(Dag("a", "b", "c") with { MaxParallelJobs = 2 }, out var p);
        Assert.Equal(["a", "b"], p.Dispatch);
        Assert.Equal(["c"], Finish(e, "b")!.Dispatch);
    }

    [Fact]
    public void Restart_from_snapshot_keeps_successes_and_replays_missed_results()
    {
        var e = new SchedulingEngine(new RunInput("r", 1, Dag("a", "b:a", "c:b"),
            [new("a", Succeeded, 1), new("b", Running, 1, 1)],
            [new RunEvent(RunEventKinds.JobCompleted, "b", 1, AttemptOutcome.Succeeded)]));
        Assert.Equal(["c"], e.Plan()!.Dispatch);
    }

    /// <summary>The phase 1 gate: across random graphs, outcomes and orders, nothing starts before its dependencies allow it.</summary>
    [Fact]
    public void Random_graphs_never_start_a_job_early()
    {
        for (var seed = 0; seed < 2000; seed++)
        {
            var rnd = new Random(seed);
            var n = rnd.Next(2, 12);
            var dag = Dag([.. Enumerable.Range(0, n).Select(i =>
            {
                var ups = Enumerable.Range(0, i).Where(_ => rnd.Next(3) == 0).Select(u => (rnd.Next(2) == 0 ? "~" : "") + "j" + u);
                return string.Join(':', new[] { "j" + i, string.Join(',', ups) }.Where(s => s != ""));
            })]) with { MaxParallelJobs = rnd.Next(1, 4) };
            var done = new Dictionary<string, AttemptOutcome>();
            var running = new List<string>();
            var e = Start(dag, out var first);
            for (var plan = first; ;)
            {
                foreach (var id in plan?.Dispatch ?? [])
                {
                    Assert.DoesNotContain(id, done.Keys);
                    Assert.All(dag.Jobs.Single(j => j.Id == id).DependsOn, d =>
                        Assert.True(done.TryGetValue(d.JobId, out var o) && (o == AttemptOutcome.Succeeded || d.Type == DependencyType.Soft)));
                    running.Add(id);
                }
                Assert.True(running.Count <= dag.MaxParallelJobs);
                if (running.Count == 0) break;
                var next = running[rnd.Next(running.Count)];
                running.Remove(next);
                done[next] = rnd.Next(4) == 0 ? AttemptOutcome.Failed : AttemptOutcome.Succeeded;
                plan = Finish(e, next, done[next]);
            }
            Assert.NotEqual(RunState.Running, e.RunState); // never stuck
        }
    }
}
