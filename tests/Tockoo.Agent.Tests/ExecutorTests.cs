using System.Diagnostics;
using System.Text.RegularExpressions;
using Tockoo.Agent;
using Tockoo.Contracts;
using Tockoo.Dispatch;
using Xunit;

namespace Tockoo.Agent.Tests;

public sealed class WindowsFactAttribute : FactAttribute { public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Needs Windows."; } }
public sealed class UnixFactAttribute : FactAttribute { public UnixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "Needs Linux or macOS."; } }

public sealed class ExecutorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tockoo").FullName;
    private readonly AgentOptions _options;
    private readonly List<LogChunk> _logs = [];

    public ExecutorTests() => _options = new() { MaxLogCharsPerStream = 200_000, Policy = new() { AllowedRoots = [_dir], AllowedExtensions = [".exe", ".bat", ".cmd", ".ps1", ".sh"] } };
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string Output(string stream = "stdout") => string.Concat(_logs.Where(l => l.Stream == stream).OrderBy(l => l.Sequence).Select(l => l.Content));

    private Task<AttemptResult> Run(string name, string script, string[]? args = null, int timeout = 30, CancellationToken stop = default, Action<Process>? started = null)
    {
        File.WriteAllText(Path.Combine(_dir, name), script);
        return Run(new JobDefinition { Id = "j", Node = "n", Executable = Path.Combine(_dir, name), Arguments = args ?? [], TimeoutSeconds = timeout }, stop, started);
    }

    private Task<AttemptResult> Run(JobDefinition job, CancellationToken stop = default, Action<Process>? started = null) => new CommandExecutor(_options).ExecuteAsync(job,
        new Dictionary<string, string> { ["SCHEDULER_CORRELATION_ID"] = "corr-1" }, started ?? (_ => { }), (c, _) => { _logs.AddRange(c); return Task.CompletedTask; }, () => AttemptOutcome.Cancelled, stop);

    [UnixFact]
    public async Task Arguments_environment_and_exit_code_pass_through()
    {
        Environment.SetEnvironmentVariable("TOCKOO_PARENT_SECRET", "leak");
        var r = await Run("a.sh", "printf '%s|' \"$@\"; echo $SCHEDULER_CORRELATION_ID; echo \"[$TOCKOO_PARENT_SECRET]\"; echo oops >&2; exit 3", ["a b", "$(id)", "; rm x", ""]);
        Assert.Equal((AttemptOutcome.Failed, 3), (r.Outcome, r.ExitCode));
        Assert.Equal("a b|$(id)|; rm x||corr-1\n[]\n", Output());
        Assert.Equal("oops\n", Output("stderr"));
    }

    [UnixFact]
    public async Task Timeout_and_cancel_end_the_whole_tree()
    {
        var pidFile = Path.Combine(_dir, "pid");
        var r = await Run("t.sh", $"sleep 60 & echo $! > '{pidFile}'; wait", timeout: 1);
        Assert.Equal(AttemptOutcome.TimedOut, r.Outcome);
        AssertGone(int.Parse(File.ReadAllText(pidFile)));
        using var stop = new CancellationTokenSource(500);
        Assert.Equal(AttemptOutcome.Cancelled, (await Run("c.sh", "sleep 60", stop: stop.Token)).Outcome);
    }

    private static void AssertGone(int pid)
    {
        for (var i = 0; i < 50; i++, Thread.Sleep(100))
        {
            try { using var p = Process.GetProcessById(pid); if (p.HasExited) return; } catch (ArgumentException) { return; }
        }
        Assert.Fail($"Process {pid} is still running.");
    }

    [UnixFact]
    public async Task Large_output_neither_blocks_nor_grows_without_limit()
    {
        var r = await Run("big.sh", "head -c 3000000 /dev/zero | tr '\\0' 'x'; echo done >&2");
        Assert.Equal(AttemptOutcome.Succeeded, r.Outcome);
        Assert.True(r.LogsTruncated);
        Assert.InRange(Output().Length, 200_000, 200_100);
        Assert.Equal("done\n", Output("stderr"));
    }

    [UnixFact]
    public async Task Policy_is_enforced_on_the_machine_including_links()
    {
        Assert.Equal(AttemptOutcome.Rejected, (await Run(new() { Id = "j", Node = "n", Executable = "/bin/x.sh" })).Outcome);
        Assert.Equal(AttemptOutcome.Rejected, (await Run(new() { Id = "j", Node = "n", Executable = _dir + "/missing.sh" })).Outcome);
        var outside = Path.GetTempFileName();
        File.CreateSymbolicLink(_dir + "/link.sh", outside);
        var r = await Run(new() { Id = "j", Node = "n", Executable = _dir + "/link.sh" });
        Assert.Contains("outside", r.Error);
        File.Delete(outside);
    }

    [WindowsFact]
    public async Task Batch_arguments_stay_separate_and_literal()
    {
        var r = await Run("a b & c.bat", "@echo off\r\necho 1[%~1]\r\necho 2[%~2]\r\necho \"3[%~3]\"\r\necho %SCHEDULER_CORRELATION_ID%\r\nexit /b 5\r\n", ["x y", "", "a&whoami|b^c"]);
        Assert.Equal((AttemptOutcome.Failed, 5), (r.Outcome, r.ExitCode));
        Assert.Equal("1[x y]\r\n2[]\r\n\"3[a&whoami|b^c]\"\r\ncorr-1\r\n", Output());
        Assert.Equal(AttemptOutcome.Rejected, (await Run("q.bat", "", ["\" & whoami"])).Outcome);
    }

    [WindowsFact]
    public async Task PowerShell_scripts_run_with_arguments_and_exit_code()
    {
        var r = await Run("p.ps1", "param($a, $b) \"$a|$b\"; exit 4", ["x y", "$(whoami)"]);
        Assert.Equal((AttemptOutcome.Failed, 4), (r.Outcome, r.ExitCode));
        Assert.Equal("x y|$(whoami)", Output().Trim());
    }

    [WindowsFact]
    public async Task Windows_timeout_ends_children_even_when_detached()
    {
        var child = Path.Combine(_dir, "child.txt");
        var r = await Run("t.ps1", $"$p = Start-Process ping -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden; Set-Content '{child}' $p.Id; Start-Sleep 60", timeout: 6);
        Assert.Equal(AttemptOutcome.TimedOut, r.Outcome);
        AssertGone(int.Parse(File.ReadAllText(child)));
    }

    [Fact]
    public async Task Secrets_split_across_reads_are_redacted_and_failed_saves_are_repeated()
    {
        var saved = new List<LogChunk>();
        var fail = true;
        var logs = new LogCollector((c, _) => { if (fail) { fail = false; throw new IOException(); } saved.AddRange(c); return Task.CompletedTask; }, [new Regex("(?<=token=)\\S+")], 1000);
        await logs.PumpAsync(new StringReader("start\nto"), false);
        await Assert.ThrowsAsync<IOException>(() => logs.FlushAsync(false, default));
        await logs.PumpAsync(new StringReader("ken=abc\n"), false);
        await logs.FlushAsync(true, default);
        Assert.Equal("start\ntoken=[redacted]\n", string.Concat(saved.Select(s => s.Content)));
        Assert.Equal([0, 1], saved.Select(s => s.Sequence));
    }
}
