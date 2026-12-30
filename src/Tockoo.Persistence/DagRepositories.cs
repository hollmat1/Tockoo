using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Dapper;
using Microsoft.Data.SqlClient;
using Tockoo.Contracts;
using Tockoo.Dag;

namespace Tockoo.Persistence;

/// <summary>
/// Reads definitions from a folder (writable: {dagId}/{revision}.json plus a .meta file) or from one hand-edited file (read-only).
/// A file without a .meta file counts as published.
/// </summary>
public sealed class JsonDagRepository(string path) : IDagDefinitionRepository
{
    private sealed record Meta(DefinitionStatus Status, DateTime CreatedUtc, DateTime? PublishedUtc);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string _path = Path.GetFullPath(path);

    public async Task<IReadOnlyList<DagRecord>> ListAsync(string? dagId, CancellationToken ct)
    {
        var files = File.Exists(_path) ? [_path] : Directory.Exists(_path) ? Directory.GetFiles(_path, "*.json", SearchOption.AllDirectories) : [];
        var result = new List<DagRecord>();
        foreach (var f in files.Order(StringComparer.Ordinal))
            if (await ReadAsync(f, ct) is { } r && (dagId is null || r.DagId == dagId)) result.Add(r);
        if (result.GroupBy(r => (r.DagId, r.Revision)).FirstOrDefault(g => g.Count() > 1) is { } dup)
            throw new DagFormatException($"More than one file defines {dup.Key.DagId} revision {dup.Key.Revision}.");
        return result;
    }

    public async Task<DagRecord?> GetAsync(string dagId, string revision, CancellationToken ct) =>
        (await ListAsync(dagId, ct)).FirstOrDefault(r => r.Revision == revision);

    public async Task SaveAsync(DagRecord record, CancellationToken ct)
    {
        if (File.Exists(_path)) throw new DagStoreConflictException("This DAG source is a single read-only file. Point DagSource:JsonPath at a folder to publish through the API.");
        await Gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_path);
            // The lock file also covers other processes sharing the folder.
            using var fileLock = new FileStream(Path.Combine(_path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var existing = await GetAsync(record.DagId, record.Revision, ct);
            if (existing?.ETag != record.ETag) throw new DagStoreConflictException("The definition was changed by someone else.");
            var file = Path.Combine(_path, record.DagId, record.Revision + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await WriteAsync(file + ".meta", JsonSerializer.Serialize(new Meta(record.Status, record.CreatedUtc, record.PublishedUtc), SchedulerJson.Options), ct);
            if (existing?.ContentHash != record.ContentHash) await WriteAsync(file, record.Json, ct);
        }
        catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException)) { throw new DagStoreConflictException("The definition folder is in use: " + e.Message); }
        finally { Gate.Release(); }
    }

    private static async Task WriteAsync(string file, string text, CancellationToken ct)
    {
        await File.WriteAllTextAsync(file + ".tmp", text, ct);
        File.Move(file + ".tmp", file, true);
    }

    private static async Task<DagRecord> ReadAsync(string file, CancellationToken ct)
    {
        DagDefinition dag;
        try { dag = DagParser.Parse(await File.ReadAllTextAsync(file, ct)); }
        catch (DagFormatException e) { throw new DagFormatException($"{Path.GetFileName(file)}: {e.Message}", e); }
        var json = DagParser.Canonicalize(dag);
        var hash = DagParser.Hash(json);
        var meta = File.Exists(file + ".meta")
            ? JsonSerializer.Deserialize<Meta>(await File.ReadAllTextAsync(file + ".meta", ct), SchedulerJson.Options)!
            : new Meta(DefinitionStatus.Published, File.GetLastWriteTimeUtc(file), File.GetLastWriteTimeUtc(file));
        return new(dag.DagId, dag.Revision, json, hash, meta.Status, meta.CreatedUtc, meta.PublishedUtc, $"{hash}:{meta.Status}");
    }
}

public sealed class SqlDagRepository(Database db) : IDagDefinitionRepository
{
    private sealed record Row(string DagId, string Revision, string Json, string ContentHash, string Status, DateTime CreatedUtc, DateTime? PublishedUtc, byte[] RowVer)
    {
        public DagRecord ToRecord() => new(DagId, Revision, Json, ContentHash, Enum.Parse<DefinitionStatus>(Status), CreatedUtc, PublishedUtc, Convert.ToHexString(RowVer));
    }

    public async Task<IReadOnlyList<DagRecord>> ListAsync(string? dagId, CancellationToken ct) => [.. (await db.QueryAsync(c => c.QueryAsync<Row>(
        "SELECT DagId, Revision, Json, ContentHash, Status, CreatedUtc, PublishedUtc, RowVer FROM Tockoo_DagDefinitions WHERE @dagId IS NULL OR DagId = @dagId", new { dagId }), ct)).Select(r => r.ToRecord())];

    public async Task<DagRecord?> GetAsync(string dagId, string revision, CancellationToken ct) => (await db.QueryAsync(c => c.QuerySingleOrDefaultAsync<Row>(
        "SELECT DagId, Revision, Json, ContentHash, Status, CreatedUtc, PublishedUtc, RowVer FROM Tockoo_DagDefinitions WHERE DagId = @dagId AND Revision = @revision", new { dagId, revision }), ct))?.ToRecord();

    public async Task SaveAsync(DagRecord r, CancellationToken ct)
    {
        var args = new { r.DagId, r.Revision, r.Json, r.ContentHash, Status = r.Status.ToString(), r.CreatedUtc, r.PublishedUtc, SchemaVersion = 1, RowVer = r.ETag is null ? null : Convert.FromHexString(r.ETag) };
        try
        {
            var n = await db.QueryAsync(c => c.ExecuteAsync(r.ETag is null
                ? "INSERT Tockoo_DagDefinitions(DagId, Revision, SchemaVersion, ContentHash, Json, Status, CreatedUtc, PublishedUtc) VALUES(@DagId, @Revision, @SchemaVersion, @ContentHash, @Json, @Status, @CreatedUtc, @PublishedUtc)"
                : "UPDATE Tockoo_DagDefinitions SET ContentHash = @ContentHash, Json = @Json, Status = @Status, PublishedUtc = @PublishedUtc WHERE DagId = @DagId AND Revision = @Revision AND RowVer = @RowVer", args), ct);
            if (n == 0) throw new DagStoreConflictException("The definition was changed by someone else.");
        }
        catch (SqlException e) when (e.Number is 2627 or 2601) { throw new DagStoreConflictException("The definition already exists."); }
    }
}

/// <summary>Stores {dagId}/{revision}.json blobs. Lifecycle state is blob metadata, so content and state change atomically.</summary>
public sealed class BlobDagRepository(BlobContainerClient container) : IDagDefinitionRepository
{
    public async Task<IReadOnlyList<DagRecord>> ListAsync(string? dagId, CancellationToken ct)
    {
        var result = new List<DagRecord>();
        try
        {
            await foreach (var b in container.GetBlobsAsync(new GetBlobsOptions { Prefix = dagId is null ? null : dagId + "/" }, ct))
                if (b.Name.EndsWith(".json", StringComparison.Ordinal) && await ReadAsync(b.Name, ct) is { } r) result.Add(r);
        }
        catch (RequestFailedException e) when (e.ErrorCode == BlobErrorCode.ContainerNotFound) { }
        return result;
    }

    public Task<DagRecord?> GetAsync(string dagId, string revision, CancellationToken ct) => ReadAsync($"{dagId}/{revision}.json", ct);

    private async Task<DagRecord?> ReadAsync(string name, CancellationToken ct)
    {
        try
        {
            var blob = (await container.GetBlobClient(name).DownloadContentAsync(ct)).Value;
            var dag = DagParser.Parse(blob.Content.ToString());
            var json = DagParser.Canonicalize(dag);
            var m = blob.Details.Metadata;
            DateTime? Date(string key) => m.TryGetValue(key, out var v) ? DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
            // Blobs uploaded by other tools have no metadata and count as published.
            var status = m.TryGetValue("status", out var s) ? Enum.Parse<DefinitionStatus>(s) : DefinitionStatus.Published;
            var modified = blob.Details.LastModified.UtcDateTime;
            return new(dag.DagId, dag.Revision, json, DagParser.Hash(json), status, Date("created") ?? modified, m.ContainsKey("status") ? Date("published") : modified, blob.Details.ETag.ToString());
        }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
        catch (DagFormatException e) { throw new DagFormatException($"{name}: {e.Message}", e); }
    }

    public async Task SaveAsync(DagRecord r, CancellationToken ct)
    {
        await container.CreateIfNotExistsAsync(cancellationToken: ct);
        var metadata = new Dictionary<string, string> { ["status"] = r.Status.ToString(), ["created"] = r.CreatedUtc.ToString("O") };
        if (r.PublishedUtc is { } p) metadata["published"] = p.ToString("O");
        try
        {
            await container.GetBlobClient($"{r.DagId}/{r.Revision}.json").UploadAsync(new BinaryData(Encoding.UTF8.GetBytes(r.Json)), new BlobUploadOptions
            {
                Metadata = metadata, HttpHeaders = new() { ContentType = "application/json" },
                Conditions = r.ETag is null ? new() { IfNoneMatch = ETag.All } : new() { IfMatch = new ETag(r.ETag) },
            }, ct);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { throw new DagStoreConflictException("The definition was changed by someone else."); }
    }
}
