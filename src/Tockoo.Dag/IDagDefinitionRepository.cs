using Tockoo.Contracts;

namespace Tockoo.Dag;

public sealed record DagRecord(string DagId, string Revision, string Json, string ContentHash, DefinitionStatus Status,
    DateTime CreatedUtc, DateTime? PublishedUtc, string? ETag = null);

/// <summary>Somebody else changed the record first, or the source is read-only.</summary>
public sealed class DagStoreConflictException(string message) : Exception(message);

/// <summary>Stores definition revisions. Lifecycle rules live in the catalog; stores only guarantee optimistic concurrency.</summary>
public interface IDagDefinitionRepository
{
    Task<IReadOnlyList<DagRecord>> ListAsync(string? dagId, CancellationToken ct);
    Task<DagRecord?> GetAsync(string dagId, string revision, CancellationToken ct);
    /// <summary>Writes a record. A null ETag means "must not exist yet"; otherwise the stored ETag must match.</summary>
    Task SaveAsync(DagRecord record, CancellationToken ct);
}
