using System.Security.Cryptography;
using System.Text;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Tockoo.Agent;
using Tockoo.Api;
using Tockoo.Dag;
using Tockoo.Dispatch;
using Tockoo.Orchestration;
using Tockoo.Persistence;
using Tockoo.Telemetry;
using Tockoo.Web;

if (args is ["new-api-key", ..])
{
    var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    Console.WriteLine($"Key (give to the user, not stored):  {key}\nKeySha256 (put in Auth:ApiKeys):     {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}");
    return;
}

// A Windows service starts in system32; configuration lives next to the program.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
var config = builder.Configuration;
builder.Services.AddWindowsService(o => o.ServiceName = "Tockoo");
var node = config["Node:Id"] ?? Environment.MachineName;
var state = Path.GetFullPath(config["Node:StateDirectory"] ?? "state", AppContext.BaseDirectory);

// Any combination of roles can share one process, in development and in production alike.
var roles = (config["Host:Roles"] ?? "Web,Orchestrator,Agent").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
if (roles.Except(["Web", "Orchestrator", "Agent"], StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } bad) throw new InvalidOperationException($"Unknown role '{bad}' in Host:Roles. Use Web, Orchestrator and Agent.");
bool Has(string role) => roles.Contains(role, StringComparer.OrdinalIgnoreCase);
string Connection(string name) => config.GetConnectionString(name) ?? throw new InvalidOperationException($"Connection string '{name}' is not configured.");

if ((config["Dispatch:Provider"] ?? "SqlServer") != "SqlServer") throw new InvalidOperationException("Dispatch:Provider supports only SqlServer in this version.");
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(config.GetValue("Node:DrainSeconds", 25) + 30));
builder.Services.AddSchedulerTelemetry(config, node, Appearance.Read(config).Environment ?? builder.Environment.EnvironmentName);
builder.Services.AddSingleton(p => new Database(Connection(config["Database:ConnectionStringName"] ?? "SchedulerSql"), p.GetRequiredService<ILogger<Database>>()));
builder.Services.AddSingleton<IRunRepository, RunRepository>().AddSingleton<IScheduleRepository, ScheduleRepository>().AddSingleton<ILinkRepository, LinkRepository>().AddSingleton<ICommandDispatcher, SqlCommandDispatcher>().AddSingleton<INodeRegistry, SqlNodeRegistry>();
var health = builder.Services.AddHealthChecks().AddCheck<DatabaseHealth>("database");

Database? dagDatabase = null;
if (Has("Web"))
{
    var source = config["DagSource:Provider"] ?? "Json";
    switch (source.ToLowerInvariant())
    {
        case "json":
            builder.Services.AddSingleton<IDagDefinitionRepository>(new JsonDagRepository(Path.GetFullPath(config["DagSource:JsonPath"] ?? "dags", AppContext.BaseDirectory)));
            break;
        case "sqlserver":
            using (var logs = LoggerFactory.Create(b => b.AddConsole()))
                dagDatabase = new Database(Connection(config["DagSource:SqlConnectionStringName"] ?? "DagSql"), logs.CreateLogger<Database>());
            builder.Services.AddSingleton<IDagDefinitionRepository>(new SqlDagRepository(dagDatabase));
            break;
        case "azureblob":
            var blob = Connection(config["DagSource:BlobConnectionStringName"] ?? "DagBlob");
            var container = config["DagSource:Container"] ?? "dag-definitions";
            // A URL means managed identity; anything else is a connection string.
            builder.Services.AddSingleton<IDagDefinitionRepository>(new BlobDagRepository(blob.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? new BlobServiceClient(new Uri(blob), new DefaultAzureCredential()).GetBlobContainerClient(container) : new BlobContainerClient(blob, container)));
            break;
        default: throw new InvalidOperationException($"Unknown DagSource:Provider '{source}'. Use Json, SqlServer or AzureBlob.");
    }
    builder.Services.AddTockooApi(config, builder.Environment, state);
}
if (Has("Orchestrator"))
{
    builder.Services.AddOrchestration(config);
    health.AddCheck<OrchestratorHealth>("task-hub");
}
if (Has("Agent")) builder.Services.AddAgent(config);

var app = builder.Build();
var migrate = config.GetValue("Database:AutoMigrate", true);
await app.Services.GetRequiredService<Database>().MigrateAsync("app", migrate);
if (dagDatabase is not null) await dagDatabase.MigrateAsync("dag", migrate);

if (Has("Web")) app.MapTockoo(serveDashboard: config.GetValue("Ui:Enabled", true));
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
await app.RunAsync();

internal sealed class OrchestratorHealth(OrchestrationWorker worker) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(worker.IsHealthy ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("The task hub is unreachable or event relay has stalled."));
}

internal sealed class DatabaseHealth(Database db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try { await using var c = await db.OpenAsync(ct); return HealthCheckResult.Healthy(); }
        catch (Exception e) when (e is Microsoft.Data.SqlClient.SqlException or InvalidOperationException) { return HealthCheckResult.Unhealthy("The status database is unreachable."); }
    }
}
