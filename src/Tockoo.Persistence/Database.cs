using System.Reflection;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Tockoo.Persistence;

public sealed class Database(string connectionString, ILogger<Database> log)
{
    // Deadlock victim, timeouts, throttling, failover and broken connections. Every transaction here is safe to repeat.
    private static readonly HashSet<int> Transient = [1205, -2, 53, 64, 121, 233, 258, 596, 921, 4060, 10053, 10054, 10060, 10928, 10929, 40197, 40501, 40613, 49918, 49919, 49920];

    // Dapper's default maps DateTime to the old datetime type, which rounds to 3 ms and breaks exact comparisons such as paging.
    static Database() => SqlMapper.AddTypeMap(typeof(DateTime), System.Data.DbType.DateTime2);

    /// <summary>
    /// Two driver defaults get in the way when a database goes away and returns. It answers with a remembered error for up to a minute,
    /// even when the server is back, and it pauses ten seconds inside each failed attempt while others queue behind it. Everything
    /// that uses this connection repeats failed work itself, so both are turned off.
    /// </summary>
    public static string RecoverQuickly(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock, ConnectRetryCount = 0 }.ConnectionString;

    private readonly string _connectionString = RecoverQuickly(connectionString);

    /// <summary>True when the database could not be reached or was too busy, so the same request may work later.</summary>
    public static bool IsUnavailable(SqlException e) => Transient.Contains(e.Number);

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqlConnection(_connectionString);
        try { await c.OpenAsync(ct); return c; }
        catch { await c.DisposeAsync(); throw; }
    }

    public Task<T> TransactAsync<T>(Func<SqlConnection, SqlTransaction, Task<T>> work, CancellationToken ct = default) => RetryAsync(async () =>
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        var result = await work(c, tx);
        await tx.CommitAsync(ct);
        return result;
    }, ct);

    public Task<T> QueryAsync<T>(Func<SqlConnection, Task<T>> work, CancellationToken ct = default) => RetryAsync(async () =>
    {
        await using var c = await OpenAsync(ct);
        return await work(c);
    }, ct);

    /// <summary>
    /// Reads a consistent snapshot without taking locks. Under plain read committed, a dashboard query and a scheduling step can
    /// deadlock, which stalls both for the five seconds SQL Server needs to notice.
    /// </summary>
    public Task<T> ReadAsync<T>(Func<SqlConnection, SqlTransaction, Task<T>> work, CancellationToken ct = default) => RetryAsync(async () =>
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, ct);
        var result = await work(c, tx);
        await tx.CommitAsync(ct);
        return result;
    }, ct);

    private async Task<T> RetryAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await work(); }
            catch (SqlException e) when (attempt < 4 && Transient.Contains(e.Number) && !ct.IsCancellationRequested)
            {
                log.LogDebug(e, "Transient database error {Number}; retry {Attempt}", e.Number, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * Math.Pow(3, attempt) * (0.5 + Random.Shared.NextDouble())), ct);
            }
        }
    }

    /// <summary>Applies missing schema scripts for a component. Concurrent hosts serialise on an application lock.</summary>
    public async Task MigrateAsync(string component, bool apply, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await EnableSnapshotReadsAsync(c, apply);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync("""
            DECLARE @r int; EXEC @r = sp_getapplock 'scheduler-schema', 'Exclusive', 'Transaction', 60000;
            IF @r < 0 THROW 50000, 'Could not lock the schema for migration.', 1;
            IF OBJECT_ID('Tockoo_SchemaVersions') IS NULL
              CREATE TABLE Tockoo_SchemaVersions(Component nvarchar(20) NOT NULL, Version int NOT NULL, AppliedUtc datetime2(3) NOT NULL, PRIMARY KEY(Component, Version));
            """, transaction: tx);
        var current = await c.ExecuteScalarAsync<int?>("SELECT MAX(Version) FROM Tockoo_SchemaVersions WHERE Component = @component", new { component }, tx) ?? 0;
        var asm = Assembly.GetExecutingAssembly();
        var scripts = asm.GetManifestResourceNames()
            .Select(n => (Name: n, Parts: n.Split('.')))
            .Where(s => s.Parts[^1] == "sql" && s.Parts[^3] == component)
            .Select(s => (s.Name, Version: int.Parse(s.Parts[^2]))).OrderBy(s => s.Version).ToList();
        if (current > scripts[^1].Version)
            throw new InvalidOperationException($"Database schema '{component}' is version {current}, newer than this build supports ({scripts[^1].Version}).");
        foreach (var s in scripts.Where(s => s.Version > current))
        {
            if (!apply) throw new InvalidOperationException($"Database schema '{component}' needs version {s.Version} and Database:AutoMigrate is off.");
            using var reader = new StreamReader(asm.GetManifestResourceStream(s.Name)!);
            await c.ExecuteAsync(await reader.ReadToEndAsync(ct), transaction: tx);
            await c.ExecuteAsync("INSERT Tockoo_SchemaVersions VALUES(@component, @Version, SYSUTCDATETIME())", new { component, s.Version }, tx);
            log.LogInformation("Applied schema {Component} version {Version}", component, s.Version);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task EnableSnapshotReadsAsync(SqlConnection c, bool apply)
    {
        const string isOn = "SELECT CAST(CASE WHEN snapshot_isolation_state = 1 THEN 1 ELSE 0 END AS bit) FROM sys.databases WHERE database_id = DB_ID()";
        if (await c.ExecuteScalarAsync<bool>(isOn)) return;
        if (!apply) throw new InvalidOperationException("The database needs ALLOW_SNAPSHOT_ISOLATION ON and Database:AutoMigrate is off.");
        // ALTER DATABASE cannot run in a transaction, so hosts that start together take turns on a session lock.
        await c.ExecuteAsync("DECLARE @r int; EXEC @r = sp_getapplock 'scheduler-snapshot', 'Exclusive', 'Session', 60000; IF @r < 0 THROW 50000, 'Could not lock the database for configuration.', 1;", commandTimeout: 90);
        try { if (!await c.ExecuteScalarAsync<bool>(isOn)) await c.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON", commandTimeout: 90); }
        finally { await c.ExecuteAsync("EXEC sp_releaseapplock 'scheduler-snapshot', 'Session'"); }
    }
}
