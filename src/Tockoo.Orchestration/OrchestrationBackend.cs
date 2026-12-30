using Azure.Identity;
using DurableTask.AzureStorage;
using DurableTask.Core;
using DurableTask.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tockoo.Persistence;

namespace Tockoo.Orchestration;

public sealed class TaskHubOptions
{
    public string Name { get; set; } = "TockooHub";
    /// <summary>SqlServer or AzureStorage. Changing it selects a different state store; it does not move running instances.</summary>
    public string Provider { get; set; } = "SqlServer";
    public string SqlConnectionStringName { get; set; } = "SchedulerSql";
    public string AzureStorageConnectionStringName { get; set; } = "SchedulerStorage";
    public int MaxConcurrentWorkItems { get; set; } = 20;
    public int RelayIntervalMs { get; set; } = 300;
}

public sealed record OrchestrationBackend(string Provider, IOrchestrationService Service, IOrchestrationServiceClient Client, IOrchestrationServicePurgeClient Purge);

public interface IOrchestrationBackendFactory { OrchestrationBackend Create(); }

public sealed class OrchestrationBackendFactory(TaskHubOptions options, IConfiguration config, ILoggerFactory loggers) : IOrchestrationBackendFactory
{
    private string Connection(string name) => config.GetConnectionString(name) ?? throw new InvalidOperationException($"Connection string '{name}' is not configured.");

    public OrchestrationBackend Create()
    {
        switch (options.Provider.ToLowerInvariant())
        {
            case "sqlserver":
                var sql = new SqlOrchestrationService(new SqlOrchestrationServiceSettings(Database.RecoverQuickly(Connection(options.SqlConnectionStringName)), options.Name, null)
                {
                    MaxActiveOrchestrations = options.MaxConcurrentWorkItems, MaxConcurrentActivities = options.MaxConcurrentWorkItems,
                    // The provider backs off while idle; keep the ceiling low so an idle scheduler still reacts promptly.
                    MaxOrchestrationPollingInterval = TimeSpan.FromSeconds(1), MaxActivityPollingInterval = TimeSpan.FromSeconds(1), LoggerFactory = loggers,
                });
                return new("SqlServer", sql, sql, sql);
            case "azurestorage":
                var connection = Connection(options.AzureStorageConnectionStringName);
                // A bare account name means managed identity; anything with '=' is a connection string.
                var account = connection.Contains('=') ? new StorageAccountClientProvider(connection) : new StorageAccountClientProvider(connection, new DefaultAzureCredential());
                var storage = new AzureStorageOrchestrationService(new AzureStorageOrchestrationServiceSettings
                {
                    TaskHubName = options.Name, StorageAccountClientProvider = account, LoggerFactory = loggers, WorkerId = $"{Environment.MachineName}-{Environment.ProcessId}",
                    MaxConcurrentTaskOrchestrationWorkItems = options.MaxConcurrentWorkItems, MaxConcurrentTaskActivityWorkItems = options.MaxConcurrentWorkItems,
                    MaxQueuePollingInterval = TimeSpan.FromSeconds(1),
                });
                return new("AzureStorage", storage, storage, storage);
            default:
                throw new InvalidOperationException($"Unknown TaskHub:Provider '{options.Provider}'. Use SqlServer or AzureStorage.");
        }
    }
}
