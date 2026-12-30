using System.Net;
using Xunit;

namespace Tockoo.IntegrationTests;

public abstract class MatrixTests(string backend)
{
    /// <summary>Every backend/source pair runs the spec's example across two machines, with the dashboard in the same production process.</summary>
    [ClusterTheory]
    [InlineData("Json")]
    [InlineData("SqlServer")]
    [InlineData("AzureBlob")]
    public async Task Mixed_dag_runs_on_the_assigned_machines(string source)
    {
        await using var c = new Cluster { Backend = backend, Source = source };
        await Task.WhenAll(c.StartAsync("NodeA", "Web,Orchestrator,Agent"), StartB());
        async Task StartB() { await c.Until("schema exists", async () => await c.QueryAsync<int>("SELECT COUNT(*) FROM Tockoo_NodeHeartbeats") > 0, 60); await c.StartAsync("NodeB", "Agent"); }

        Assert.Contains("<title>Tockoo", await c.Http.GetStringAsync("/"));
        var run = await c.PublishAndRunAsync("mixed",
            new { id = "job1", node = "NodeA", executable = c.Script("job1") },
            new { id = "job2", node = "NodeB", executable = c.Script("job2", failUnless: "never"), dependsOn = new[] { new { jobId = "job1" } } },
            new { id = "job3", node = "NodeA", executable = c.Script("job3"), dependsOn = new[] { new { jobId = "job2", type = "soft" } } },
            new { id = "fan1", node = "NodeB", executable = c.Script("fan1", 1), dependsOn = new[] { new { jobId = "job1" } } },
            new { id = "join", node = "NodeB", executable = c.Script("join"), dependsOn = new[] { new { jobId = "job3" }, new { jobId = "fan1" } } });
        await c.WaitRunAsync(run, "CompletedWithFailures");

        Assert.Equal(["fan1 NodeB 1", "job1 NodeA 1", "job2 NodeB 1", "job3 NodeA 1", "join NodeB 1"], c.Starts().Order(StringComparer.Ordinal));
        var t = c.Trace().ToList();
        Assert.True(t.IndexOf("job1 done") < t.IndexOf("job2 NodeB 1"));
        Assert.True(t.IndexOf("job2 NodeB 1") < t.IndexOf("job3 NodeA 1"));
        Assert.True(Math.Max(t.IndexOf("job3 done"), t.IndexOf("fan1 done")) < t.IndexOf("join NodeB 1"));

        // Published revisions are immutable, whichever store holds them.
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsync("/api/dags", new { dagId = "mixed", revision = "1", jobs = Array.Empty<object>() })).StatusCode);

        // The run has ended; retrying the failed job reopens it without touching the others.
        c.SetFlag("never");
        await c.OkAsync(c.PostAsync($"/api/runs/{run}/jobs/job2/retry", new { expectedAttempt = 1 }));
        await c.WaitRunAsync(run, "Succeeded");
        Assert.Equal(6, c.Starts().Length);
        Assert.Contains("job2 NodeB 2", c.Starts());
    }
}

public sealed class SqlTaskHubMatrixTests() : MatrixTests("SqlServer");
public sealed class AzureStorageTaskHubMatrixTests() : MatrixTests("AzureStorage");
