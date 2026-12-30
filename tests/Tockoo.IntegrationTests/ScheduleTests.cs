using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Tockoo.IntegrationTests;

public class ScheduleTests
{
    private const string Yearly = "0 0 1 1 *"; // never due by itself during a test
    private static readonly DateTime Occurrence = new(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task PublishAsync(Cluster c, string dag, string revision, object? schedule, int sleep = 0)
    {
        await c.OkAsync(c.PostAsync("/api/dags", new { dagId = dag, revision, schedule, jobs = new[] { new { id = dag, node = "A", executable = c.Script(dag, sleep) } } }));
        await c.OkAsync(c.PostAsync($"/api/dags/{dag}/revisions/{revision}/publish"));
    }

    private static async Task<JsonNode?> ScheduleAsync(Cluster c, string dag) => (await c.GetAsync("/api/dags")).AsArray().Single(d => (string)d!["dagId"]! == dag)!["schedule"];
    private static async Task<JsonArray> RunsAsync(Cluster c, string dag) => (await c.GetAsync($"/api/runs?dagId={dag}"))["items"]!.AsArray();
    private static Task KnownAsync(Cluster c, string dag) => c.Until($"{dag} is scheduled", async () => (await ScheduleAsync(c, dag))?["nextUtc"] is not null);

    /// <summary>Pretends that the start two years ago is the oldest one nobody has handled.</summary>
    private static Task MakeDueAsync(Cluster c, string dag) =>
        c.QueryAsync<int>($"UPDATE Tockoo_Schedules SET NextUtc = '{Occurrence.AddYears(-2):s}' WHERE DagId = '{dag}'; SELECT @@ROWCOUNT");
    private static Task HandledAsync(Cluster c, string dag) => c.Until($"{dag} moved on", async () => (DateTime)(await ScheduleAsync(c, dag))!["nextUtc"]! > DateTime.UtcNow);

    [ClusterFact]
    public async Task Due_schedules_start_once_and_follow_their_rules()
    {
        await using var c = new Cluster();
        c.Extra["Schedules__RefreshSeconds"] = "1";
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        c.Extra["ASPNETCORE_URLS"] = $"http://127.0.0.1:{Cluster.FreePort()}";
        await c.StartAsync("B", "Web"); // competes for every start

        var minutely = DateTime.UtcNow;
        await PublishAsync(c, "minutely", "1", new { cron = "* * * * *" });
        await PublishAsync(c, "late", "1", new { cron = Yearly, timeZone = "UTC" }, sleep: 8);
        await PublishAsync(c, "strict", "1", new { cron = Yearly, ifMissed = "skip" });
        await PublishAsync(c, "paused", "1", new { cron = Yearly });
        await PublishAsync(c, "manual", "1", null);
        foreach (var d in new[] { "late", "strict", "paused" }) await KnownAsync(c, d);
        Assert.Null(await ScheduleAsync(c, "manual"));

        // Two missed starts and one more: only the newest runs, and only once.
        await MakeDueAsync(c, "late");
        await HandledAsync(c, "late");
        var run = Assert.Single(await RunsAsync(c, "late"))!;
        Assert.Equal("schedule", (string)run["createdBy"]!);
        Assert.Equal(Occurrence, ((DateTime)run["scheduledForUtc"]!).ToUniversalTime());

        // The run is still going, so the next start is skipped and says why.
        await MakeDueAsync(c, "late");
        await HandledAsync(c, "late");
        Assert.Contains("Skipped", (string)(await ScheduleAsync(c, "late"))!["lastResult"]!);
        Assert.Single(await RunsAsync(c, "late"));
        await c.WaitRunAsync((string)run["runId"]!, "Succeeded");

        await MakeDueAsync(c, "strict");
        await HandledAsync(c, "strict");
        Assert.Contains("not running", (string)(await ScheduleAsync(c, "strict"))!["lastResult"]!);
        Assert.Empty(await RunsAsync(c, "strict"));

        using var viewer = c.Client("viewer");
        using var user = c.Client("operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync("/api/dags/paused/schedule/pause", client: viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync("/api/dags/manual/schedule/pause", client: user)).StatusCode);
        await c.OkAsync(c.PostAsync("/api/dags/paused/schedule/pause", client: user));
        await MakeDueAsync(c, "paused");
        await Task.Delay(5000);
        Assert.Empty(await RunsAsync(c, "paused"));
        await c.OkAsync(c.PostAsync("/api/dags/paused/schedule/resume", client: user));
        await HandledAsync(c, "paused");
        Assert.Empty(await RunsAsync(c, "paused"));

        // A revision without a schedule ends it, even if a start was already due.
        await PublishAsync(c, "paused", "2", null);
        await c.Until("the schedule is gone", async () => await c.QueryAsync<int>("SELECT COUNT(*) FROM Tockoo_Schedules WHERE DagId = 'paused' AND Cron IS NULL AND NextUtc IS NULL") == 1);

        // The real clock, untouched.
        await c.Until("the minute came round", async () => (await RunsAsync(c, "minutely")).Count > 0, 75);
        var first = (await RunsAsync(c, "minutely"))[^1]!;
        var (due, created) = (((DateTime)first["scheduledForUtc"]!).ToUniversalTime(), ((DateTime)first["createdUtc"]!).ToUniversalTime());
        Assert.True(due.Second == 0 && due > minutely, $"{due:O}");
        Assert.InRange((created - due).TotalSeconds, 0, 15);
        await c.WaitRunAsync((string)first["runId"]!, "Succeeded");
        Assert.Equal(1, await c.QueryAsync<int>("SELECT MAX(n) FROM (SELECT COUNT(*) n FROM Tockoo_DagRuns WHERE DagId = 'minutely' GROUP BY ScheduledForUtc) x"));
    }

    [ClusterFact]
    public async Task A_start_that_cannot_work_is_reported_and_downtime_is_caught_up()
    {
        await using var c = new Cluster();
        c.Extra["Schedules__RefreshSeconds"] = "1";
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        await PublishAsync(c, "nightly", "1", new { cron = Yearly });
        await KnownAsync(c, "nightly");

        // Somebody edits the published file by hand to run something outside the allowed folders.
        var file = Path.Combine(c.Dir, "dags", "nightly", "1.json");
        var good = await File.ReadAllTextAsync(file);
        var bad = JsonNode.Parse(good)!;
        bad["jobs"]![0]!["executable"] = "/bin/evil.sh";
        await File.WriteAllTextAsync(file, bad.ToJsonString());
        await MakeDueAsync(c, "nightly");
        await HandledAsync(c, "nightly");
        Assert.Contains("Could not start", (string)(await ScheduleAsync(c, "nightly"))!["lastResult"]!);
        Assert.Empty(await RunsAsync(c, "nightly"));
        await File.WriteAllTextAsync(file, good);

        c.Crash("A");
        await MakeDueAsync(c, "nightly");
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        await HandledAsync(c, "nightly");
        await c.WaitRunAsync((string)Assert.Single(await RunsAsync(c, "nightly"))!["runId"]!, "Succeeded");
        Assert.Equal(["nightly A 1"], c.Starts());

        // A failed run with blocked jobs ends by itself, so the next start is not held up. This one uses all the defaults.
        await c.OkAsync(c.PostAsync("/api/dags", new { dagId = "flaky", revision = "1", schedule = new { cron = Yearly }, jobs = new object[] {
            new { id = "bad", node = "A", executable = c.Script("bad", failUnless: "fixed") }, new { id = "next", node = "A", executable = c.Script("next"), dependsOn = new[] { new { jobId = "bad" } } } } }));
        await c.OkAsync(c.PostAsync("/api/dags/flaky/revisions/1/publish"));
        await KnownAsync(c, "flaky");
        await MakeDueAsync(c, "flaky");
        await HandledAsync(c, "flaky");
        await c.WaitRunAsync((string)Assert.Single(await RunsAsync(c, "flaky"))!["runId"]!, "Failed");
        await c.QueryAsync<int>("UPDATE Tockoo_DagRuns SET ScheduledForUtc = DATEADD(year, -1, ScheduledForUtc) WHERE DagId = 'flaky'; SELECT @@ROWCOUNT");
        c.SetFlag("fixed");
        await MakeDueAsync(c, "flaky");
        await HandledAsync(c, "flaky");
        await c.WaitRunAsync((string)(await RunsAsync(c, "flaky"))[0]!["runId"]!, "Succeeded");
        Assert.Equal(2, (await RunsAsync(c, "flaky")).Count);
    }
}
