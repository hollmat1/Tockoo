using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tockoo.Contracts;
using Tockoo.Dag;
using Tockoo.Dispatch;
using Tockoo.Persistence;
using Tockoo.Web;

namespace Tockoo.Api;

/// <summary>SQL Server returns times without a zone; everything stored is UTC, so say so in JSON.</summary>
internal sealed class UtcDateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.GetDateTime().ToUniversalTime();
    public override void Write(Utf8JsonWriter w, DateTime v, JsonSerializerOptions o) => w.WriteStringValue(DateTime.SpecifyKind(v, DateTimeKind.Utc));
}

public sealed record StartRunRequest(string? Revision);
public sealed record RetryRequest(int? ExpectedAttempt, bool AcceptDuplicateRisk = false);
public sealed record SignInRequest(string ApiKey);

public static class Endpoints
{
    public static IServiceCollection AddTockooApi(this IServiceCollection services, IConfiguration config, IHostEnvironment env, string stateDirectory)
    {
        services.AddTockooAuth(config, env, stateDirectory);
        var policy = config.GetSection("DagPolicy").Get<DagPolicyOptions>() ?? new();
        services.AddSingleton(policy).AddSingleton<IDagValidator>(new DagValidator(policy.MaxJobs)).AddSingleton<DagCatalog>();
        services.AddSingleton(config.GetSection("Schedules").Get<ScheduleOptions>() ?? new()).AddHostedService<ScheduleService>();
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new UtcDateTimeConverter());
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        services.AddProblemDetails();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddPolicy("mutation", c => RateLimitPartition.GetTokenBucketLimiter(c.User.Identity?.Name ?? "", _ => new()
                { TokenLimit = 60, TokensPerPeriod = 60, ReplenishmentPeriod = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("sign-in", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "", _ => new()
                { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }

    public static void MapTockoo(this WebApplication app, bool serveDashboard)
    {
        app.UseExceptionHandler(b => b.Run(HandleErrorAsync));
        app.UseTlsRequirement();
        app.Use((c, next) =>
        {
            var h = c.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            if (c.Request.Path.StartsWithSegments("/api")) h.CacheControl = "no-store";
            return next();
        });
        if (serveDashboard) app.UseDashboard();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        var api = app.MapGroup("/api").RequireAuthorization(Roles.Viewer);
        MapSession(app, api);
        MapDags(api);
        MapRuns(api);
        api.MapGet("/nodes", async (INodeRegistry nodes, CancellationToken ct) => (await nodes.ListAsync(ct)).Select(n => new
        {
            n.NodeId, n.HostName, n.LastSeenUtc, n.Version, n.MaxConcurrent, n.RunningJobs, n.QueuedJobs, n.SecondsSinceSeen,
            Status = n.Status == "Online" && n.SecondsSinceSeen > 60 ? "Unavailable" : n.Status,
            Capabilities = JsonSerializer.Deserialize<NodeCapabilities>(n.CapabilitiesJson, SchedulerJson.Options),
        }));
        api.MapGet("/audit", (IRunRepository runs, string? target, CancellationToken ct) => runs.GetAuditAsync(target, 200, ct)).RequireAuthorization(Roles.Operator);
    }

    private static void MapSession(WebApplication app, RouteGroupBuilder api)
    {
        var auth = app.Services.GetRequiredService<AuthOptions>();
        api.MapGet("/session", (ClaimsPrincipal u, IConfiguration config) => new
        {
            u.Identity!.Name, Operator = u.IsInRole(Roles.Operator), Admin = u.IsInRole(Roles.Admin),
            TraceUrlTemplate = config["Ui:TraceUrlTemplate"], CanSignOut = auth.Mode.Equals("ApiKey", StringComparison.OrdinalIgnoreCase),
        });
        if (!auth.Mode.Equals("ApiKey", StringComparison.OrdinalIgnoreCase)) return;
        app.MapPost("/api/session", async (HttpContext c, SignInRequest r) =>
        {
            if (auth.Find(r.ApiKey) is not { } key) return Results.Problem("That key is not valid.", statusCode: 401);
            var user = AuthSetup.Principal(key.Name, key.Role, CookieAuthenticationDefaults.AuthenticationScheme);
            ((ClaimsIdentity)user.Identity!).AddClaims([new("key", key.KeySha256), new("role", key.Role)]);
            await c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, user);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("sign-in");
        app.MapDelete("/api/session", (HttpContext c) => c.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)).AllowAnonymous();
    }

    private static object Describe(ScheduleDefinition s, ScheduleRow? r) => new
        { s.Cron, s.TimeZone, s.IfRunning, s.IfMissed, Paused = r?.Paused ?? false, r?.NextUtc, r?.LastDueUtc, r?.LastRunId, r?.LastResult };
    private static object Describe(ResolvedLinks links, IReadOnlyList<LinkRow> rows, IReadOnlySet<string> known, ScheduleRow? r) => new
    {
        links.Problem, Paused = r?.Paused ?? false, r?.LastDueUtc, r?.LastRunId, r?.LastResult, HeldByOpenRun = rows.Count > 0 && rows.All(l => l is { PendingRunId: not null, HasOpenRun: true }),
        Upstreams = links.Upstreams.Select(u => (u, row: rows.FirstOrDefault(l => l.UpstreamDagId.Equals(u.DagId, StringComparison.OrdinalIgnoreCase))))
            .Select(x => new { x.u.DagId, x.u.When, Exists = known.Contains(x.u.DagId), x.row?.PendingRunId, x.row?.PendingUtc }),
    };
    private static object Describe(DagRecord r) => new { r.DagId, r.Revision, r.Status, r.ContentHash, r.CreatedUtc, r.PublishedUtc };

    private static void MapDags(RouteGroupBuilder api)
    {
        api.MapGet("/dags", async (DagCatalog catalog, IRunRepository runs, IScheduleRepository schedules, ILinkRepository links, CancellationToken ct) =>
        {
            var waiting = (await links.ListAsync(ct)).ToLookup(l => l.DagId, StringComparer.OrdinalIgnoreCase);
            var state = (await schedules.ListAsync(ct)).ToDictionary(r => r.DagId, StringComparer.OrdinalIgnoreCase);
            var last = (await runs.LastRunsAsync(ct)).ToDictionary(r => r.DagId, StringComparer.OrdinalIgnoreCase);
            var groups = (await catalog.ListAsync(null, ct)).GroupBy(r => r.DagId).OrderBy(g => g.Key)
                .Select(g => (g, latest: DagCatalog.Latest(g))).Select(x => (x.g, x.latest, dag: x.latest is null ? null : DagParser.Parse(x.latest.Json))).ToList();
            var known = groups.Where(x => x.dag is not null).Select(x => x.g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var resolved = DagLinks.Resolve(groups.Select(x => x.dag).OfType<DagDefinition>());
            return groups.Select(x =>
            {
                var (g, latest, dag) = x;
                return new { DagId = g.Key, LatestRevision = latest?.Revision, dag?.Description, Jobs = dag?.Jobs.Count, Revisions = g.Count(), LastRun = last.GetValueOrDefault(g.Key),
                    Schedule = dag?.Schedule is { } s ? Describe(s, state.GetValueOrDefault(g.Key)) : null,
                    StartAfter = resolved.TryGetValue(g.Key, out var links) ? Describe(links, waiting[g.Key].ToList(), known, state.GetValueOrDefault(g.Key)) : null };
            });
        });
        api.MapGet("/dags/{dagId}/revisions", async (string dagId, DagCatalog catalog, CancellationToken ct) =>
            (await catalog.ListAsync(dagId, ct)).OrderByDescending(r => r.PublishedUtc ?? r.CreatedUtc).Select(Describe));
        api.MapGet("/dags/{dagId}/revisions/{revision}", async (string dagId, string revision, DagCatalog catalog, CancellationToken ct) =>
        {
            var r = await catalog.GetAsync(dagId, revision, ct);
            return new { Record = Describe(r), Definition = DagParser.Parse(r.Json) };
        });

        // Definition changes are naturally repeatable: saving the same content or moving to the current state changes nothing.
        api.MapPost("/dags/validate", async (HttpRequest request, DagCatalog catalog, CancellationToken ct) =>
        {
            var errors = await catalog.CheckAllAsync(DagParser.Parse(await BodyAsync(request, ct)), ct);
            return new { Valid = errors.Count == 0, Errors = errors };
        });
        Mutation(api.MapPost("/dags", async (HttpRequest request, ClaimsPrincipal user, DagCatalog catalog, CancellationToken ct) =>
            Describe(await catalog.SaveDraftAsync(await BodyAsync(request, ct), Actor(user), ct))), Roles.Admin);
        foreach (var (verb, status) in new[] { ("validate", DefinitionStatus.Validated), ("publish", DefinitionStatus.Published), ("retire", DefinitionStatus.Retired) })
            Mutation(api.MapPost($"/dags/{{dagId}}/revisions/{{revision}}/{verb}", async (string dagId, string revision, ClaimsPrincipal user, DagCatalog catalog, CancellationToken ct) =>
                Describe(await catalog.MoveAsync(dagId, revision, status, Actor(user), ct))), Roles.Admin);

        foreach (var paused in new[] { true, false })
            Mutation(api.MapPost($"/dags/{{dagId}}/schedule/{(paused ? "pause" : "resume")}", async (string dagId, ClaimsPrincipal user, IScheduleRepository schedules, ILinkRepository links, CancellationToken ct) =>
            {
                var linked = (await links.ListAsync(ct)).Any(l => l.DagId.Equals(dagId, StringComparison.OrdinalIgnoreCase));
                var row = (await schedules.ListAsync(ct)).FirstOrDefault(r => r.DagId.Equals(dagId, StringComparison.OrdinalIgnoreCase) && (r.Cron is not null || linked))
                    ?? throw new NotFoundException($"'{dagId}' does not start by itself. A new schedule or startAfter can take a moment to appear.");
                // Start times that passed during a pause are not made up.
                await schedules.SetPausedAsync(Actor(user), row.DagId, paused, row.Cron is null ? null : ScheduleClock.Next(row.Cron, row.TimeZone!, row.NowUtc), ct);
                return Results.NoContent();
            }), Roles.Operator);

        Mutation(api.MapPost("/dags/{dagId}/runs", async (string dagId, StartRunRequest? body, HttpContext c, DagCatalog catalog, CancellationToken ct) =>
        {
            var runId = await catalog.StartRunAsync(dagId, body?.Revision, Actor(c.User), Key(c), ct);
            return Results.Accepted($"/api/runs/{runId}", new { runId });
        }), Roles.Operator);
    }

    private static void MapRuns(RouteGroupBuilder api)
    {
        api.MapGet("/runs", async (IRunRepository runs, string? dagId, string? status, string? search, string? cursor, int? pageSize, CancellationToken ct) =>
        {
            var (items, next) = await runs.ListRunsAsync(dagId, status, search, cursor, Math.Clamp(pageSize ?? 25, 1, 200), ct);
            return new { items, nextCursor = next };
        });
        api.MapGet("/runs/{runId}", async (string runId, IRunRepository runs, CancellationToken ct) => new { Run = await RunAsync(runs, runId, ct), Jobs = await runs.GetJobsAsync(runId, ct) });
        api.MapGet("/runs/{runId}/graph", async (string runId, IRunRepository runs, ILinkRepository links, CancellationToken ct) =>
        {
            // Always the stored snapshot, never the current definition.
            var dag = await runs.GetSnapshotAsync(runId, ct) ?? throw new NotFoundException($"Run '{runId}' does not exist.");
            var (before, after) = await links.ForRunAsync(runId, ct);
            return new { Run = await RunAsync(runs, runId, ct), Definition = dag, Jobs = await runs.GetJobsAsync(runId, ct), StartedAfter = before, Started = after };
        });
        api.MapGet("/runs/{runId}/jobs/{jobId}", async (string runId, string jobId, IRunRepository runs, CancellationToken ct) =>
        {
            var dag = await runs.GetSnapshotAsync(runId, ct) ?? throw new NotFoundException($"Run '{runId}' does not exist.");
            var definition = dag.Jobs.FirstOrDefault(j => j.Id == jobId) ?? throw new NotFoundException($"Job '{jobId}' does not exist in this run.");
            return new { Job = (await runs.GetJobsAsync(runId, ct)).First(j => j.JobId == jobId), Definition = definition, Attempts = await runs.GetAttemptsAsync(runId, jobId, ct), Breadcrumbs = DagGraph.Breadcrumbs(dag, jobId) };
        });
        api.MapGet("/runs/{runId}/jobs/{jobId}/attempts", (string runId, string jobId, IRunRepository runs, CancellationToken ct) => runs.GetAttemptsAsync(runId, jobId, ct));
        api.MapGet("/runs/{runId}/jobs/{jobId}/logs", (string runId, string jobId, int attempt, string stream, int? after, IRunRepository runs, CancellationToken ct) =>
            runs.GetLogsAsync(runId, jobId, attempt, stream, after ?? -1, 50, ct));

        Mutation(api.MapPost("/runs/{runId}/jobs/{jobId}/retry", (string runId, string jobId, RetryRequest? body, HttpContext c, IRunRepository runs, CancellationToken ct) =>
            Accept(runs.RetryJobAsync(Op(c, "RetryJob", $"{runId}/{jobId}"), runId, jobId, body?.ExpectedAttempt, body?.AcceptDuplicateRisk ?? false, ct))), Roles.Operator);
        Mutation(api.MapPost("/runs/{runId}/jobs/{jobId}/skip", (string runId, string jobId, HttpContext c, IRunRepository runs, CancellationToken ct) =>
            Accept(runs.SkipJobAsync(Op(c, "SkipJob", $"{runId}/{jobId}"), runId, jobId, ct))), Roles.Operator);
        Mutation(api.MapPost("/runs/{runId}/resume", (string runId, HttpContext c, IRunRepository runs, CancellationToken ct) =>
            Accept(runs.ResumeRunAsync(Op(c, "ResumeRun", runId), runId, ct))), Roles.Operator);
        Mutation(api.MapPost("/runs/{runId}/cancel", (string runId, HttpContext c, IRunRepository runs, CancellationToken ct) =>
            Accept(runs.CancelRunAsync(Op(c, "CancelRun", runId), runId, ct))), Roles.Operator);
    }

    /// <summary>
    /// Every change needs a role, a rate limit and an Idempotency-Key. The custom header also blocks cross-site form posts, which
    /// matters because Windows sign-in is sent by browsers automatically.
    /// </summary>
    private static void Mutation(RouteHandlerBuilder route, string role) => route.RequireAuthorization(role).RequireRateLimiting("mutation").AddEndpointFilter(async (c, next) =>
        c.HttpContext.Request.Headers["Idempotency-Key"].ToString() is { Length: >= 8 and <= 200 }
            ? await next(c) : Results.Problem("Send an Idempotency-Key header of 8 to 200 characters.", statusCode: 400));

    private static async Task<IResult> Accept(Task work) { await work; return Results.Accepted(); }
    private static async Task<RunSummary> RunAsync(IRunRepository runs, string runId, CancellationToken ct) =>
        await runs.GetRunAsync(runId, ct) ?? throw new NotFoundException($"Run '{runId}' does not exist.");
    private static string Actor(ClaimsPrincipal u) => u.Identity?.Name ?? throw new InvalidOperationException("The signed-in user has no name.");
    private static string Key(HttpContext c) => c.Request.Headers["Idempotency-Key"].ToString();
    private static Operation Op(HttpContext c, string action, string target) => new(Actor(c.User), Key(c), action, target);

    private static async Task<string> BodyAsync(HttpRequest r, CancellationToken ct)
    {
        // Requiring JSON keeps browsers from sending this cross-site without a preflight.
        if (!r.HasJsonContentType()) throw new BadHttpRequestException("Send the definition as application/json.", 415);
        using var reader = new StreamReader(r.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private static Task HandleErrorAsync(HttpContext c)
    {
        var error = c.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (status, detail) = error switch
        {
            NotFoundException e => (404, e.Message),
            ConflictException e => (409, e.Message),
            DagStoreConflictException e => (409, e.Message),
            ValidationException e => (422, e.Message),
            DagFormatException e => (422, e.Message),
            ArgumentException e => (400, e.Message),
            BadHttpRequestException e => (e.StatusCode, e.Message),
            Microsoft.Data.SqlClient.SqlException e when Database.IsUnavailable(e) => (503, "The database is not available right now. Running jobs continue. Try again in a moment."),
            _ => (500, "Something went wrong. The server log has the details."),
        };
        if (status >= 500) c.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tockoo.Api").LogError(error, "Request failed");
        return Results.Problem(detail, statusCode: status, extensions: error is ValidationException v ? new Dictionary<string, object?> { ["errors"] = v.Errors } : null).ExecuteAsync(c);
    }
}
