using System.Diagnostics;
using Tockoo.Contracts;
using Tockoo.Dag;

namespace Tockoo.Agent;

public sealed class CommandRejectedException(string message) : Exception(message);

/// <summary>Turns a job into a process start without ever building a shell command from free text.</summary>
public static class CommandLine
{
    private static readonly string[] BaseEnvironment =
    [
        "PATH", "PATHEXT", "TEMP", "TMP", "SystemRoot", "windir", "SystemDrive", "ComSpec", "OS", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "ProgramFiles",
        "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "CommonProgramFiles", "USERPROFILE", "USERNAME", "COMPUTERNAME", "APPDATA", "LOCALAPPDATA", "PSModulePath", "HOME", "LANG", "TMPDIR",
    ];

    public static ProcessStartInfo Build(JobDefinition job, AgentOptions options)
    {
        var problems = options.Policy.Check(job).ToList();
        if (problems.Count > 0) throw new CommandRejectedException("Refused by this machine's command policy: " + string.Join("; ", problems));
        if (!File.Exists(job.Executable)) throw new CommandRejectedException($"'{job.Executable}' does not exist on this machine.");
        var realRoots = new CommandPolicy { AllowedRoots = [.. options.Policy.AllowedRoots.Select(ResolveLinks)] };
        if (!realRoots.IsUnderRoot(ResolveLinks(job.Executable))) throw new CommandRejectedException($"'{job.Executable}' links to a location outside the allowed folders.");

        var start = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            WorkingDirectory = job.WorkingDirectory ?? Path.GetDirectoryName(job.Executable)!,
        };
        if (!Directory.Exists(start.WorkingDirectory)) throw new CommandRejectedException($"Working directory '{start.WorkingDirectory}' does not exist on this machine.");
        switch (CommandPolicy.Extension(job.Executable))
        {
            case ".exe":
                start.FileName = job.Executable;
                AddRange(start, job.Arguments);
                break;
            case ".bat" or ".cmd":
                start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                start.Arguments = BatchArguments(job.Executable, job.Arguments);
                break;
            case ".ps1":
                start.FileName = options.PowerShellPath;
                AddRange(start, ["-NoProfile", "-NonInteractive", "-File", job.Executable, .. job.Arguments]);
                break;
            case ".sh" when !OperatingSystem.IsWindows():
                start.FileName = "/bin/bash";
                AddRange(start, [job.Executable, .. job.Arguments]);
                break;
            default: throw new CommandRejectedException("Unsupported file type.");
        }

        start.Environment.Clear();
        foreach (var name in BaseEnvironment.Concat(options.InheritEnvironment))
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        foreach (var (name, value) in job.Environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        return start;
    }

    /// <summary>
    /// cmd /s /c strips only the outermost quotes. Every value is quoted, and the policy has already refused quotes, percent signs
    /// and line breaks, which are the characters that could escape from the quoting.
    /// </summary>
    public static string BatchArguments(string file, IEnumerable<string> args) =>
        $"/d /e:on /v:off /s /c \"{string.Join(' ', args.Prepend(file).Select(a => $"\"{a}\""))}\"";

    private static void AddRange(ProcessStartInfo s, IEnumerable<string> args) { foreach (var a in args) s.ArgumentList.Add(a); }

    /// <summary>Resolves symbolic links and junctions in every part of a path.</summary>
    private static string ResolveLinks(string path)
    {
        path = Path.GetFullPath(path);
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.ResolveLinkTarget(true) is { } target) current = target.FullName;
        }
        return current;
    }
}
