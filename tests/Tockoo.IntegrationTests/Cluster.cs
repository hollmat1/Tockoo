using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Tockoo.IntegrationTests;

/// <summary>Needs TOCKOO_TEST_SQL (a server where databases may be created) and Azurite. Reported as skipped otherwise.</summary>
public sealed class ClusterFactAttribute : FactAttribute { public ClusterFactAttribute() { if (Cluster.Server is null) Skip = "TOCKOO_TEST_SQL is not set."; } }
public sealed class ClusterTheoryAttribute : TheoryAttribute { public ClusterTheoryAttribute() { if (Cluster.Server is null) Skip = "TOCKOO_TEST_SQL is not set."; } }

/// <summary>Real host processes sharing a throwaway database. Scripts record every execution, so tests can see what truly ran.</summary>
public sealed class Cluster : IAsyncDisposable
{
    public static readonly string? Server = Environment.GetEnvironmentVariable("TOCKOO_TEST_SQL");
    private static readonly string Storage = Environment.GetEnvironmentVariable("TOCKOO_TEST_STORAGE") ?? "UseDevelopmentStorage=true";
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private static readonly string[] Users = ["viewer", "operator", "admin"];

    private readonly string _id = "t" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, Process> _hosts = [];
    private readonly int _port = FreePort();
    public string Dir { get; }
    public HttpClient Http { get; }
    public int Port => _port;
    /// <summary>Settings that override the defaults of hosts started from now on.</summary>
    public Dictionary<string, string> Extra { get; } = [];
    public bool WaitOnFailure;
    public string Backend = "SqlServer", Source = "Json";

    public Cluster()
    {
        Dir = Path.Combine(Path.GetTempPath(), "tockoo-tests", _id);
        Directory.CreateDirectory(Path.Combine(Dir, "scripts"));
        Http = Client("admin");
        using var c = new SqlConnection(Server);
        c.Open();
        new SqlCommand($"CREATE DATABASE [{_id}]", c).ExecuteNonQuery();
    }

    public string Sql => new SqlConnectionStringBuilder(Server) { InitialCatalog = _id }.ConnectionString;

    public HttpClient Client(string? key)
    {
        var h = new HttpClient { BaseAddress = new($"http://127.0.0.1:{_port}"), Timeout = TimeSpan.FromSeconds(20) };
        if (key is not null) h.DefaultRequestHeaders.Add("X-Api-Key", key);
        return h;
    }

    public static int FreePort() { using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port; }

    /// <summary>Starts a host in the Production environment with the given roles; the node ID doubles as its name here.</summary>
    public async Task StartAsync(string node, string roles)
    {
        var web = roles.Contains("Web");
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "Tockoo.Host.dll")]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        var env = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production", ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{(web ? _port : 0)}", ["Host__Roles"] = roles,
            ["ConnectionStrings__SchedulerSql"] = Sql, ["ConnectionStrings__DagSql"] = Sql, ["ConnectionStrings__SchedulerStorage"] = Storage, ["ConnectionStrings__DagBlob"] = Storage,
            ["TaskHub__Provider"] = Backend, ["TaskHub__Name"] = _id, ["DagSource__Provider"] = Source, ["DagSource__JsonPath"] = Path.Combine(Dir, "dags"), ["DagSource__Container"] = _id,
            ["Node__Id"] = node, ["Node__StateDirectory"] = Path.Combine(Dir, "state-" + node), ["Node__MaxConcurrentCommands"] = "4", ["Node__PollMs"] = "200",
            ["Node__HeartbeatSeconds"] = "1", ["Node__LeaseSeconds"] = "4", ["Node__InheritEnvironment__0"] = "NODE_MARK", ["NODE_MARK"] = node,
            ["Node__Policy__AllowedRoots__0"] = Path.Combine(Dir, "scripts"), ["Node__Policy__AllowedExtensions__4"] = ".sh", ["Node__MaxLogCharsPerStream"] = "20000",
            ["Auth__Mode"] = "ApiKey", ["Auth__AllowInsecureHttp"] = "true",
        };
        for (var i = 0; i < Users.Length; i++)
        {
            env[$"Auth__ApiKeys__{i}__Name"] = Users[i];
            env[$"Auth__ApiKeys__{i}__KeySha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Users[i])));
            env[$"Auth__ApiKeys__{i}__Role"] = char.ToUpper(Users[i][0]) + Users[i][1..];
        }
        foreach (var (k, v) in Extra) env[k] = v;
        foreach (var (k, v) in env) start.Environment[k] = v;
        var p = Process.Start(start)!;
        _hosts[node] = p;
        var log = TextWriter.Synchronized(new StreamWriter(new FileStream(Path.Combine(Dir, node + ".log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true });
        p.OutputDataReceived += (_, e) => log.WriteLine(e.Data);
        p.ErrorDataReceived += (_, e) => log.WriteLine(e.Data);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (web) await Until("host is up", async () => p.HasExited ? throw new InvalidOperationException("Host exited: " + Logs()) : (await Http.GetAsync("/health/ready")).IsSuccessStatusCode, 60);
        if (roles.Contains("Agent")) await Until($"{node} is online", async () => await QueryAsync<int>($"SELECT COUNT(*) FROM Tockoo_NodeHeartbeats WHERE NodeId = '{node}' AND InstanceId LIKE '{p.Id}.%'") == 1, 60);
    }

    /// <summary>Ends a host without warning, like a crash or power loss. Its child processes are deliberately left alone.</summary>
    public void Crash(string node) { _hosts[node].Kill(); _hosts[node].WaitForExit(); }

    public string Logs() => string.Join("\n", Directory.GetFiles(Dir, "*.log").Select(f =>
    {
        using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var t = r.ReadToEnd();
        return $"--- {Path.GetFileName(f)}\n{(t.Length > 3000 ? t[^3000..] : t)}";
    }));

    /// <summary>Takes the status database (and the SQL task hub in it) away from every host, or gives it back.</summary>
    public async Task SetDatabaseAsync(bool online)
    {
        await using var c = new SqlConnection(Server);
        await c.OpenAsync();
        await new SqlCommand($"ALTER DATABASE [{_id}] SET {(online ? "ONLINE" : "OFFLINE WITH ROLLBACK IMMEDIATE")}", c).ExecuteNonQueryAsync();
    }

    public async Task<T> QueryAsync<T>(string sql)
    {
        await using var c = new SqlConnection(Sql);
        await c.OpenAsync();
        try { return (T)(await new SqlCommand(sql, c).ExecuteScalarAsync())!; }
        catch (SqlException e) when (e.Number == 208) { return default!; } // tables not created yet
    }

    // ---- scripts -------------------------------------------------------------------------------------------------

    /// <summary>A script that records itself, optionally waits, prints a line and fails unless the named flag file exists.</summary>
    public string Script(string name, int sleep = 0, string? failUnless = null, string? print = null)
    {
        var file = Path.Combine(Dir, "scripts", name + (Windows ? ".bat" : ".sh"));
        var trace = Path.Combine(Dir, "trace.txt");
        // cmd cannot append to a file another script has open, so the batch version repeats the write until it succeeds.
        File.WriteAllText(file, Windows
            ? $"@echo off\r\n:start\r\n2>nul (>>\"{trace}\" echo %SCHEDULER_JOB_ID% %NODE_MARK% %SCHEDULER_ATTEMPT%) || goto start\r\necho {print ?? "hello"} %SCHEDULER_CORRELATION_ID%\r\n"
                + (sleep > 0 ? $"ping -n {sleep + 1} 127.0.0.1 >nul\r\n" : "") + (failUnless is null ? "" : $"if not exist \"{Flag(failUnless)}\" exit /b 7\r\n") + $":end\r\n2>nul (>>\"{trace}\" echo %SCHEDULER_JOB_ID% done) || goto end\r\nexit /b 0\r\n"
            : $"echo \"$SCHEDULER_JOB_ID $NODE_MARK $SCHEDULER_ATTEMPT\" >> '{trace}'\necho \"{print ?? "hello"} $SCHEDULER_CORRELATION_ID\"\n"
                + (sleep > 0 ? $"sleep {sleep}\n" : "") + (failUnless is null ? "" : $"[ -f '{Flag(failUnless)}' ] || exit 7\n") + $"echo \"$SCHEDULER_JOB_ID done\" >> '{trace}'\n");
        return file;
    }

    private string Flag(string name) => Path.Combine(Dir, name + ".flag");
    public void SetFlag(string name) => File.WriteAllText(Flag(name), "");
    /// <summary>Lines of the form "job node attempt" as written by the scripts themselves.</summary>
    public string[] Trace()
    {
        var file = Path.Combine(Dir, "trace.txt");
        if (!File.Exists(file)) return [];
        using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return r.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
    public string[] Starts() => [.. Trace().Where(l => !l.EndsWith("done"))];

    // ---- API -----------------------------------------------------------------------------------------------------

    public async Task<HttpResponseMessage> PostAsync(string url, object? body = null, string? key = null, HttpClient? client = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        m.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await (client ?? Http).SendAsync(m);
    }

    public async Task<JsonNode> OkAsync(Task<HttpResponseMessage> call)
    {
        var r = await call;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}\n{Logs()}");
        return text == "" ? new JsonObject() : JsonNode.Parse(text)!;
    }

    public async Task<string> PublishAndRunAsync(string dagId, params object[] jobs)
    {
        await PublishAsync(dagId, "1", jobs);
        return await RunAsync(dagId);
    }

    public async Task PublishAsync(string dagId, string revision, params object[] jobs)
    {
        await OkAsync(PostAsync("/api/dags", new { dagId, revision, failurePolicy = WaitOnFailure ? "waitForIntervention" : "complete", jobs }));
        await OkAsync(PostAsync($"/api/dags/{dagId}/revisions/{revision}/publish"));
    }

    public async Task<string> RunAsync(string dagId) => (string)(await OkAsync(PostAsync($"/api/dags/{dagId}/runs")))["runId"]!;

    public async Task<JsonNode> GetAsync(string url) => await OkAsync(Http.GetAsync(url));
    public async Task<JsonNode> JobAsync(string run, string job) => (await GetAsync($"/api/runs/{run}/jobs/{job}"))["job"]!;
    public async Task<string> StatusAsync(string run) => (string)(await GetAsync($"/api/runs/{run}"))["run"]!["status"]!;

    public Task WaitRunAsync(string run, string status, int seconds = 45) => Until($"run is {status}", async () => await StatusAsync(run) == status, seconds,
        async () => (await GetAsync($"/api/runs/{run}")).ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
    public Task WaitJobAsync(string run, string job, string status, int seconds = 45) => Until($"{job} is {status}", async () => (string)(await JobAsync(run, job))["status"]! == status, seconds,
        async () => (await GetAsync($"/api/runs/{run}")).ToJsonString());

    public async Task Until(string what, Func<Task<bool>> done, int seconds = 45, Func<Task<string>>? describe = null)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; await Task.Delay(200))
        {
            try { if (await done()) return; }
            catch (HttpRequestException) { }
        }
        Assert.Fail($"Timed out waiting until {what}. {(describe is null ? "" : await describe())}\n{Logs()}");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _hosts.Values) if (!p.HasExited) p.Kill(true);
        foreach (var p in _hosts.Values) await p.WaitForExitAsync();
        await using var c = new SqlConnection(Server);
        await c.OpenAsync();
        await new SqlCommand($"ALTER DATABASE [{_id}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_id}]", c).ExecuteNonQueryAsync();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
