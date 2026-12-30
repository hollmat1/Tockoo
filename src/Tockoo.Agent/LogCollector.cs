using System.Text;
using System.Text.RegularExpressions;
using Tockoo.Dispatch;

namespace Tockoo.Agent;

/// <summary>Buffers process output, redacts it line by line and saves it in chunks. Slow or failing storage never blocks the process.</summary>
public sealed class LogCollector(Func<IReadOnlyList<LogChunk>, CancellationToken, Task> save, IReadOnlyList<Regex> redact, int maxCharsPerStream)
{
    private const int ChunkSize = 16_000;

    private sealed class Stream(string name)
    {
        public readonly string Name = name;
        public readonly StringBuilder Pending = new();
        public int Sequence, Total;
        public bool Truncated;
    }

    private readonly Stream _out = new("stdout"), _err = new("stderr");
    private readonly List<LogChunk> _unsaved = [];
    private readonly Lock _lock = new();

    public bool Truncated => _out.Truncated || _err.Truncated;

    public async Task PumpAsync(TextReader reader, bool error)
    {
        var s = error ? _err : _out;
        var buffer = new char[4096];
        int n;
        // Keep reading past the limit, otherwise the process would block on a full pipe.
        while ((n = await reader.ReadAsync(buffer)) > 0)
            lock (_lock)
            {
                var keep = Math.Min(n, maxCharsPerStream - s.Total);
                s.Pending.Append(buffer, 0, keep);
                s.Total += keep;
                if (keep < n && !s.Truncated) { s.Truncated = true; s.Pending.Append("\n[output truncated: limit reached]\n"); }
            }
    }

    public async Task FlushAsync(bool final, CancellationToken ct)
    {
        LogChunk[] batch;
        lock (_lock)
        {
            Cut(_out, final);
            Cut(_err, final);
            batch = [.. _unsaved.Take(50)];
        }
        while (batch.Length > 0)
        {
            await save(batch, ct); // on failure the chunks stay queued for the next flush
            lock (_lock) { _unsaved.RemoveRange(0, batch.Length); batch = [.. _unsaved.Take(50)]; }
        }
    }

    private void Cut(Stream s, bool final)
    {
        while (s.Pending.Length > 0)
        {
            var text = s.Pending.ToString(0, Math.Min(s.Pending.Length, ChunkSize));
            var end = text.LastIndexOf('\n') + 1;
            // Hold back an unfinished line so a secret is not split across chunks, unless it is too long or nothing more will come.
            if (end == 0) { if (!final && text.Length < ChunkSize) return; end = text.Length; }
            s.Pending.Remove(0, end);
            var content = text[..end].Replace("\0", "\uFFFD");
            foreach (var r in redact) content = r.Replace(content, "[redacted]");
            _unsaved.Add(new(s.Name, s.Sequence++, content, DateTime.UtcNow));
        }
    }
}
