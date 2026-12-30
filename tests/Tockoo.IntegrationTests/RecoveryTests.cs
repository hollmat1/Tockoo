using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Tockoo.Persistence;
using Xunit;

namespace Tockoo.IntegrationTests;

public class OrchestratorRecoveryTests
{
    private static object[] After(params string[] ids) => [.. ids.Select(i => new { jobId = i })];

    [ClusterFact]
    public async Task Failed_job_blocks_and_can_be_retried_alone_after_the_run_ended()
    {
        await using var c = new Cluster();
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        var run = await c.PublishAndRunAsync("retry",
            new { id = "ok", node = "A", executable = c.Script("ok", print: "password=hunter2") },
            new { id = "bad", node = "A", executable = c.Script("bad", failUnless: "fixed"), dependsOn = After("ok"), retry = new { maxAttempts = 2, initialDelaySeconds = 1 } },
            new { id = "next", node = "A", executable = c.Script("next"), dependsOn = After("bad") });
        await c.WaitRunAsync(run, "Failed");
        Assert.Equal("Blocked", (string)(await c.JobAsync(run, "next"))["status"]!);
        var bad = await c.JobAsync(run, "bad");
        Assert.Equal((2, 7), ((int)bad["latestAttempt"]!, (int)bad["lastExitCode"]!)); // one automatic retry happened

        // Stale and repeated operator requests are safe.
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsync($"/api/runs/{run}/jobs/bad/retry", new { expectedAttempt = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsync($"/api/runs/{run}/jobs/ok/retry")).StatusCode);
        c.SetFlag("fixed");
        var key = Guid.NewGuid().ToString();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => c.OkAsync(c.PostAsync($"/api/runs/{run}/jobs/bad/retry", null, key))));
        await c.WaitRunAsync(run, "Succeeded");
        Assert.Equal(["ok A 1", "bad A 1", "bad A 2", "bad A 3", "next A 1"], c.Starts());

        // The correlation ID links the database, the process output and the search.
        var ok = await c.JobAsync(run, "ok");
        var logs = (await c.GetAsync($"/api/runs/{run}/jobs/ok/logs?attempt=1&stream=stdout")).ToJsonString();
        Assert.Contains((string)ok["correlationId"]!, logs);
        Assert.DoesNotContain("hunter2", logs);
        Assert.Equal(run, (string)(await c.GetAsync($"/api/runs?search={ok["correlationId"]}"))["items"]![0]!["runId"]!);

        // History keeps the original graph after the definition changes.
        await c.PublishAsync("retry", "2", new { id = "other", node = "A", executable = c.Script("other") });
        Assert.Equal(3, (await c.GetAsync($"/api/runs/{run}/graph"))["definition"]!["jobs"]!.AsArray().Count);
        var startKey = Guid.NewGuid().ToString();
        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => (string)(await c.OkAsync(c.PostAsync("/api/dags/retry/runs", null, startKey)))["runId"]!));
        Assert.Single(ids.Distinct());
        await c.WaitRunAsync(ids[0], "Succeeded");
        Assert.Equal(run, (string)(await c.GetAsync($"/api/runs?pageSize=1&cursor={(await c.GetAsync("/api/runs?pageSize=1"))["nextCursor"]}"))["items"]![0]!["runId"]!);
    }

    [ClusterFact]
    public async Task Orchestrator_crash_does_not_repeat_or_lose_work()
    {
        await using var c = new Cluster();
        await c.StartAsync("ctl", "Web,Orchestrator");
        await c.StartAsync("A", "Agent");
        var run = await c.PublishAndRunAsync("crash",
            new { id = "first", node = "A", executable = c.Script("first") },
            new { id = "slow", node = "A", executable = c.Script("slow", 4), dependsOn = After("first") },
            new { id = "last", node = "A", executable = c.Script("last"), dependsOn = After("slow") });
        await c.WaitJobAsync(run, "slow", "Running");
        c.Crash("ctl");
        await c.Until("slow has finished without its orchestrator", () => Task.FromResult(c.Trace().Contains("slow done")));
        await c.StartAsync("ctl", "Web,Orchestrator");
        await c.WaitRunAsync(run, "Succeeded");
        Assert.Equal(["first A 1", "slow A 1", "last A 1"], c.Starts());
    }

    [ClusterFact]
    public async Task Provider_cutover_needs_an_explicit_resume_and_keeps_results()
    {
        await using var c = new Cluster { WaitOnFailure = true };
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        var run = await c.PublishAndRunAsync("cutover",
            new { id = "done", node = "A", executable = c.Script("done1") },
            new { id = "bad", node = "A", executable = c.Script("bad", failUnless: "fixed"), dependsOn = After("done") },
            new { id = "next", node = "A", executable = c.Script("next"), dependsOn = After("bad") });
        await c.WaitRunAsync(run, "WaitingForIntervention");
        c.Crash("A");
        c.Backend = "AzureStorage";
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        c.SetFlag("fixed");
        await c.OkAsync(c.PostAsync($"/api/runs/{run}/resume"));
        await c.Until("restarted from snapshot", async () => await c.QueryAsync<int>($"SELECT Generation FROM Tockoo_DagRuns WHERE RunId = '{run}'") == 1);
        await c.OkAsync(c.PostAsync($"/api/runs/{run}/jobs/bad/retry"));
        await c.WaitRunAsync(run, "Succeeded");
        Assert.Equal(["done A 1", "bad A 1", "bad A 2", "next A 1"], c.Starts());
    }
}

public class AgentRecoveryTests
{
    [ClusterFact]
    public async Task Crashed_agent_leads_to_an_operator_decision_not_a_silent_rerun()
    {
        await using var c = new Cluster();
        await c.StartAsync("ctl", "Web,Orchestrator");
        await c.StartAsync("A", "Agent");
        await c.StartAsync("B", "Agent");
        var run = await c.PublishAndRunAsync("lost",
            new { id = "slow", node = "A", executable = c.Script("slow", 12) },
            new { id = "acked", node = "A", executable = c.Script("acked", 12) },
            new { id = "elsewhere", node = "B", executable = c.Script("elsewhere") });
        await c.WaitJobAsync(run, "slow", "Running");
        await c.WaitJobAsync(run, "acked", "Running");
        c.Crash("A");
        await c.WaitRunAsync(run, "WaitingForIntervention");
        Assert.Equal("ExecutionUnknown", (string)(await c.JobAsync(run, "slow"))["dispatchStatus"]!);
        await c.WaitJobAsync(run, "elsewhere", "Succeeded");

        // Simulates a crash after the process ended but before the result was acknowledged: the local journal has the answer.
        var id = await c.QueryAsync<Guid>("SELECT CommandId FROM Tockoo_DispatchCommands WHERE JobId = 'acked'");
        File.WriteAllText(Path.Combine(c.Dir, "state-A", $"{id:N}.json"), """{"result":{"outcome":"succeeded","exitCode":0,"logsTruncated":false}}""");
        await c.StartAsync("A", "Agent");
        await c.WaitJobAsync(run, "acked", "Succeeded");
        await c.WaitJobAsync(run, "slow", "Failed");
        Assert.Equal(["acked A 1", "elsewhere B 1", "slow A 1"], c.Starts().Order(StringComparer.Ordinal));

        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsync($"/api/runs/{run}/jobs/slow/retry")).StatusCode);
        c.Script("slow");
        await c.OkAsync(c.PostAsync($"/api/runs/{run}/jobs/slow/retry", new { acceptDuplicateRisk = true }));
        await c.WaitRunAsync(run, "Succeeded");
        Assert.Equal(1, c.Starts().Count(s => s.StartsWith("acked")));
    }

    [ClusterFact]
    public async Task Work_waits_for_its_own_node_and_cancel_stops_processes()
    {
        await using var c = new Cluster();
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        await c.StartAsync("B", "Agent");
        c.Crash("B");
        await c.PublishAsync("wait", "1", new { id = "onB", node = "B", executable = c.Script("onB") });
        var waiting = await c.RunAsync("wait");
        await c.WaitJobAsync(waiting, "onB", "Dispatched");
        var run = await c.PublishAndRunAsync("cancel",
            new { id = "long", node = "A", executable = c.Script("long", 60) },
            new { id = "queued", node = "B", executable = c.Script("queued") },
            new { id = "after", node = "A", executable = c.Script("after"), dependsOn = new[] { new { jobId = "long" } } },
            new { id = "timeout", node = "A", executable = c.Script("timeout", 60), timeoutSeconds = 1 });
        await c.WaitJobAsync(run, "timeout", "Failed");
        await c.WaitJobAsync(run, "long", "Running");
        await c.OkAsync(c.PostAsync($"/api/runs/{run}/cancel"));
        await c.WaitRunAsync(run, "Cancelled", 20);
        Assert.Equal("Cancelled", (string)(await c.JobAsync(run, "after"))["status"]!);

        Assert.DoesNotContain(c.Starts(), s => s.StartsWith("onB")); // no other node picked it up
        await c.StartAsync("B", "Agent");
        await c.WaitRunAsync(waiting, "Succeeded");
        Assert.Equal(["long A 1", "onB B 1", "timeout A 1"], c.Starts().Order(StringComparer.Ordinal));
    }

    [ClusterFact]
    public async Task Access_is_enforced()
    {
        await using var c = new Cluster();
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        var script = c.Script("x");
        await c.PublishAsync("d", "1", new { id = "x", node = "A", executable = script });
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Client(null).GetAsync("/api/dags")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Client("wrong").GetAsync("/api/dags")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Client("viewer").GetAsync("/api/dags")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync("/api/dags/d/runs", client: c.Client("viewer"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync("/api/dags", new { }, client: c.Client("operator"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Http.PostAsync("/api/dags/d/runs", null)).StatusCode); // no Idempotency-Key

        // A definition may not name a program outside the machine's allowed folders, even when written straight into the store.
        var bad = new { dagId = "bad", revision = "1", jobs = new[] { new { id = "x", node = "A", executable = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/usr/bin/x.sh" } } };
        await c.OkAsync(c.PostAsync("/api/dags", bad));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await c.PostAsync("/api/dags/bad/revisions/1/publish")).StatusCode);

        // Editing a published file after it has run is caught.
        await c.WaitRunAsync(await c.RunAsync("d"), "Succeeded");
        var file = Path.Combine(c.Dir, "dags", "d", "1.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"timeoutSeconds\":3600", "\"timeoutSeconds\":60"));
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsync("/api/dags/d/runs")).StatusCode);
        Assert.Contains("StartRun", (await c.GetAsync("/api/audit?target=d")).ToJsonString());

        // A scheduling step in progress must never hold up the dashboard, or the two could deadlock.
        await using (var busy = new SqlConnection(c.Sql))
        {
            await busy.OpenAsync();
            await using var tx = busy.BeginTransaction();
            await new SqlCommand("UPDATE Tockoo_DagRuns SET Status = Status; UPDATE Tockoo_JobRuns SET Status = Status; UPDATE Tockoo_JobAttempts SET Status = Status; UPDATE Tockoo_DispatchCommands SET Status = Status", busy, tx).ExecuteNonQueryAsync();
            var id = (string)(await c.GetAsync("/api/runs").WaitAsync(TimeSpan.FromSeconds(3)))["items"]![0]!["runId"]!;
            foreach (var url in new[] { $"/api/runs/{id}/graph", $"/api/runs/{id}/jobs/x", "/api/dags", "/api/nodes" })
                await c.GetAsync(url).WaitAsync(TimeSpan.FromSeconds(3));
        }

        // Retention removes ended runs with everything below them and names the orchestration instances to purge.
        var runs = new RunRepository(new Database(c.Sql, NullLogger<Database>.Instance));
        Assert.Empty(await runs.PurgeAsync(TimeSpan.FromDays(1), TimeSpan.FromDays(1), TimeSpan.FromDays(1), default));
        Assert.Equal(1, await c.QueryAsync<int>("SELECT COUNT(DISTINCT RunId) FROM Tockoo_JobLogChunks"));
        Assert.Single(await runs.PurgeAsync(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, default));
        Assert.Equal(0, await c.QueryAsync<int>("SELECT (SELECT COUNT(*) FROM Tockoo_DagRuns) + (SELECT COUNT(*) FROM Tockoo_JobAttempts) + (SELECT COUNT(*) FROM Tockoo_JobLogChunks) + (SELECT COUNT(*) FROM Tockoo_RunEvents)"));
    }
}
