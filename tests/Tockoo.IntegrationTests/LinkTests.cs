using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Tockoo.IntegrationTests;

public class LinkTests
{
    private static async Task<HttpResponseMessage> TryPublishAsync(Cluster c, string dag, string revision, (string Dag, string When)[] after, string? failUnless = null, int sleep = 0)
    {
        var startAfter = after.Length == 0 ? null : after.Select(a => new { dagId = a.Dag, when = a.When }).ToArray();
        await c.OkAsync(c.PostAsync("/api/dags", new { dagId = dag, revision, startAfter, jobs = new[] { new { id = dag, node = "A", executable = c.Script(dag, sleep, failUnless) } } }));
        return await c.PostAsync($"/api/dags/{dag}/revisions/{revision}/publish");
    }
    private static async Task PublishAsync(Cluster c, string dag, (string, string)[] after, string? failUnless = null, int sleep = 0)
    {
        await c.OkAsync(TryPublishAsync(c, dag, "1", after, failUnless, sleep));
        await c.Until($"{dag} is linked", async () => await c.QueryAsync<int>($"SELECT COUNT(*) FROM Tockoo_DagLinks WHERE DagId = '{dag}'") == after.Length);
    }
    private static async Task<JsonArray> RunsAsync(Cluster c, string dag) => (await c.GetAsync($"/api/runs?dagId={dag}"))["items"]!.AsArray();
    private static async Task<string> NewestAsync(Cluster c, string dag, int count)
    {
        await c.Until($"{dag} has {count} runs", async () => (await RunsAsync(c, dag)).Count >= count);
        var runs = await RunsAsync(c, dag);
        Assert.Equal(count, runs.Count);
        return (string)runs[0]!["runId"]!;
    }
    private static async Task<JsonNode> StartAfterAsync(Cluster c, string dag) => (await c.GetAsync("/api/dags")).AsArray().Single(d => (string)d!["dagId"]! == dag)!["startAfter"]!;
    private static async Task<string[]> LinksAsync(Cluster c, string run, string side) => [.. (await c.GetAsync($"/api/runs/{run}/graph"))[side]!.AsArray().Select(r => (string)r!["runId"]!).Order()];

    [ClusterFact]
    public async Task Dags_start_after_others_exactly_once()
    {
        await using var c = new Cluster();
        c.Extra["Schedules__RefreshSeconds"] = "1";
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        c.Extra["ASPNETCORE_URLS"] = $"http://127.0.0.1:{Cluster.FreePort()}";
        await c.StartAsync("B", "Web"); // competes for every start

        await PublishAsync(c, "load", [], failUnless: "fixed");
        await PublishAsync(c, "other", []);
        await PublishAsync(c, "good", [("load", "succeeded")]);
        await PublishAsync(c, "always", [("load", "finished")]);
        await PublishAsync(c, "both", [("load", "succeeded"), ("other", "succeeded")]);
        await PublishAsync(c, "chain", [("both", "succeeded")]);

        // A failure starts only the DAG that accepts failures.
        var load = await c.RunAsync("load");
        await c.WaitRunAsync(load, "Failed");
        var always = await NewestAsync(c, "always", 1);
        await c.WaitRunAsync(always, "Succeeded");
        Assert.Equal([load], await LinksAsync(c, always, "startedAfter"));
        await Task.Delay(3000);
        Assert.Empty(await RunsAsync(c, "good"));

        // Repairing that run starts the DAG that needs success, and the other one not again.
        c.SetFlag("fixed");
        await c.OkAsync(c.PostAsync($"/api/runs/{load}/jobs/load/retry"));
        var good = await NewestAsync(c, "good", 1);
        await c.WaitRunAsync(good, "Succeeded");
        Assert.Equal("dependency", (string)(await RunsAsync(c, "good"))[0]!["createdBy"]!);
        Assert.Equal(new[] { always, good }.Order(), await LinksAsync(c, load, "started"));

        // Two upstream DAGs: half is not enough, and the overview shows which half is there.
        await Task.Delay(3000);
        Assert.Empty(await RunsAsync(c, "both"));
        Assert.Equal([load, null], (await StartAfterAsync(c, "both"))["upstreams"]!.AsArray().Select(u => (string?)u!["pendingRunId"]));
        var other = await c.RunAsync("other");
        var both = await NewestAsync(c, "both", 1);
        Assert.Equal(new[] { load, other }.Order(), await LinksAsync(c, both, "startedAfter"));
        var chain = await NewestAsync(c, "chain", 1);
        await c.WaitRunAsync(chain, "Succeeded");
        Assert.Equal([both], await LinksAsync(c, chain, "startedAfter"));

        // Everything was used up.
        await Task.Delay(3000);
        foreach (var d in new[] { "good", "always", "both", "chain" }) Assert.Single(await RunsAsync(c, d));
    }

    [ClusterFact]
    public async Task Starts_wait_for_an_open_run_survive_downtime_and_can_be_paused()
    {
        await using var c = new Cluster();
        c.Extra["Schedules__RefreshSeconds"] = "1";
        await c.StartAsync("A", "Orchestrator,Agent");
        await c.StartAsync("W", "Web");
        await PublishAsync(c, "first", []);
        await PublishAsync(c, "slow", [("first", "succeeded")], sleep: 8);
        await PublishAsync(c, "sleeper", [("first", "succeeded")]);
        using var user = c.Client("operator");
        await c.OkAsync(c.PostAsync("/api/dags/sleeper/schedule/pause", client: user));

        // Two more upstream runs end while the first follower is still busy: one more start, for the newest, and never side by side.
        await c.RunAsync("first");
        var slow = await NewestAsync(c, "slow", 1);
        await c.WaitRunAsync(await c.RunAsync("first"), "Succeeded");
        var last = await c.RunAsync("first");
        await c.WaitRunAsync(last, "Succeeded");
        Assert.True((bool)(await StartAfterAsync(c, "slow"))["heldByOpenRun"]!);
        Assert.Single(await RunsAsync(c, "slow"));

        // The part that starts followers dies. What ended is remembered.
        c.Crash("W");
        await Task.Delay(9000);
        await c.StartAsync("W", "Web");
        var second = await NewestAsync(c, "slow", 2);
        Assert.Equal([last], await LinksAsync(c, second, "startedAfter"));
        await c.WaitRunAsync(second, "Succeeded");
        Assert.Equal("Succeeded", await c.StatusAsync(slow));

        // Nothing is made up after a pause, and cancelled runs do not count.
        await c.OkAsync(c.PostAsync("/api/dags/sleeper/schedule/resume", client: user));
        await Task.Delay(4000);
        Assert.Empty(await RunsAsync(c, "sleeper"));
        await PublishAsync(c, "long", [], sleep: 20);
        await PublishAsync(c, "after-long", [("long", "finished")]);
        var cancelled = await c.RunAsync("long");
        await c.WaitJobAsync(cancelled, "long", "Running");
        await c.OkAsync(c.PostAsync($"/api/runs/{cancelled}/cancel"));
        await c.WaitRunAsync(cancelled, "Cancelled");
        await Task.Delay(4000);
        Assert.Empty(await RunsAsync(c, "after-long"));

        // Circles and unknown names cannot be published.
        foreach (var bad in new[] { "slow", "nowhere" })
        {
            var r = await TryPublishAsync(c, "first", "2-" + bad, [(bad, "succeeded")]);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.Contains("startAfter", await r.Content.ReadAsStringAsync());
        }

        // The same circle made by editing a file is reported and starts nothing.
        var dir = Path.Combine(c.Dir, "dags", "first");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "1.json")))!;
        json["startAfter"] = JsonNode.Parse("""[{ "dagId": "slow" }]""");
        await File.WriteAllTextAsync(Path.Combine(dir, "1.json"), json.ToJsonString());
        await c.Until("the circle is shown", async () => ((string?)(await StartAfterAsync(c, "slow"))["problem"])?.Contains("wait for each other") == true);
        await c.Until("the links are gone", async () => await c.QueryAsync<int>("SELECT COUNT(*) FROM Tockoo_DagLinks WHERE DagId IN ('first', 'slow')") == 0);
    }
}
