using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Scheduler.Contracts;

namespace Scheduler.Dag;

public sealed class DagFormatException(string message, Exception? inner = null) : Exception(message, inner);

public static class DagParser
{
    public static DagDefinition Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DagDefinition>(json, SchedulerJson.Options)
                ?? throw new DagFormatException("The DAG document is empty.");
        }
        catch (JsonException e) { throw new DagFormatException($"Invalid DAG JSON: {e.Message}", e); }
    }

    public static string Canonicalize(DagDefinition dag) => JsonSerializer.Serialize(dag with
    {
        Jobs = [.. dag.Jobs.Select(j => j.Environment is null ? j : j with
            { Environment = new SortedDictionary<string, string>(j.Environment.ToDictionary(), StringComparer.Ordinal) })],
    }, SchedulerJson.Options);

    public static string Hash(string canonicalJson) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
}
