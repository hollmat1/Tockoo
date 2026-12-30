using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Tockoo.Contracts;
using Tockoo.Dispatch;

namespace Tockoo.Agent;

public interface ICommandExecutor
{
    /// <param name="onStarted">Called with the process as soon as it exists.</param>
    /// <param name="stop">Cancelled to end the command; <paramref name="stopOutcome"/> says why.</param>
    Task<AttemptResult> ExecuteAsync(JobDefinition job, IReadOnlyDictionary<string, string> identity, Action<Process> onStarted,
        Func<IReadOnlyList<LogChunk>, CancellationToken, Task> saveLogs, Func<AttemptOutcome> stopOutcome, CancellationToken stop);
}

public sealed class CommandExecutor(AgentOptions options) : ICommandExecutor
{
    private readonly Regex[] _redact = [.. options.RedactPatterns.Select(p => new Regex(p, RegexOptions.Compiled, TimeSpan.FromSeconds(1)))];

    public async Task<AttemptResult> ExecuteAsync(JobDefinition job, IReadOnlyDictionary<string, string> identity, Action<Process> onStarted,
        Func<IReadOnlyList<LogChunk>, CancellationToken, Task> saveLogs, Func<AttemptOutcome> stopOutcome, CancellationToken stop)
    {
        ProcessStartInfo start;
        try { start = CommandLine.Build(job, options); }
        catch (CommandRejectedException e) { return new(AttemptOutcome.Rejected, null, e.Message, false); }
        foreach (var (k, v) in identity) start.Environment[k] = v;
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Exception e) when (e is Win32Exception or IOException) { return new(AttemptOutcome.Failed, null, $"Could not start: {e.Message}", false); }
        ProcessTree tree;
        try { tree = new ProcessTree(process); }
        catch { process.Kill(true); throw; }
        using (tree)
        {
            onStarted(process);
            process.StandardInput.Close();
            var logs = new LogCollector(saveLogs, _redact, options.MaxLogCharsPerStream);
            var pumps = Task.WhenAll(logs.PumpAsync(process.StandardOutput, false), logs.PumpAsync(process.StandardError, true));
            using var flushing = new CancellationTokenSource();
            var flusher = FlushLoopAsync(logs, flushing.Token);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(job.TimeoutSeconds));
            using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stop);
            AttemptOutcome? forced = null;
            try { await process.WaitForExitAsync(either.Token); }
            catch (OperationCanceledException)
            {
                forced = stop.IsCancellationRequested ? stopOutcome() : AttemptOutcome.TimedOut;
                tree.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
            // A background child may hold the pipes open after the command itself has finished.
            var drained = await Task.WhenAny(pumps, Task.Delay(TimeSpan.FromSeconds(5))) == pumps;
            await flushing.CancelAsync();
            await flusher;
            var saved = await FinalFlushAsync(logs);

            var truncated = logs.Truncated || !saved || !drained;
            return forced switch
            {
                AttemptOutcome.TimedOut => new(AttemptOutcome.TimedOut, null, $"Stopped after the {job.TimeoutSeconds}-second timeout.", truncated),
                AttemptOutcome.Cancelled => new(AttemptOutcome.Cancelled, null, "Stopped because the run was cancelled.", truncated),
                { } o => new(o, null, "Stopped because the agent service was shutting down.", truncated),
                null when job.AllowedExitCodes.Contains(process.ExitCode) => new(AttemptOutcome.Succeeded, process.ExitCode, null, truncated),
                null => new(AttemptOutcome.Failed, process.ExitCode, $"Exit code {process.ExitCode}.", truncated),
            };
        }
    }

    private static async Task FlushLoopAsync(LogCollector logs, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); await logs.FlushAsync(false, CancellationToken.None); }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* storage is unavailable; the chunks stay buffered */ }
        }
    }

    private static async Task<bool> FinalFlushAsync(LogCollector logs)
    {
        for (var i = 0; i < 5; i++)
        {
            try { await logs.FlushAsync(true, CancellationToken.None); return true; }
            catch (Exception) { await Task.Delay(2000); }
        }
        return false;
    }
}
