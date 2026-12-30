using Tockoo.Dag;

namespace Tockoo.Agent;

public sealed class AgentOptions
{
    public string Id { get; set; } = Environment.MachineName;
    public int MaxConcurrentCommands { get; set; } = 2;
    /// <summary>This machine's own rules. They are enforced here even if a control plane was misconfigured or compromised.</summary>
    public CommandPolicy Policy { get; set; } = new();
    public string StateDirectory { get; set; } = "state";
    public string PowerShellPath { get; set; } = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe") : "/usr/bin/pwsh";
    /// <summary>Machine environment variables passed on to commands, besides a small built-in set.</summary>
    public List<string> InheritEnvironment { get; set; } = [];
    /// <summary>Regular expressions whose matches are replaced in captured output.</summary>
    public List<string> RedactPatterns { get; set; } = [@"(?i)(?<=\b(password|pwd|secret|token|apikey|api_key|accountkey|sharedaccesskey)\s*[=:]\s*)[^\s;,""']+", @"(?i)(?<=\bbearer\s+)[A-Za-z0-9._~+/=-]+"];
    public int MaxLogCharsPerStream { get; set; } = 5_000_000;
    public int PollMs { get; set; } = 500;
    public int HeartbeatSeconds { get; set; } = 5;
    public int LeaseSeconds { get; set; } = 60;
    /// <summary>How long a stopping service waits for running commands before it ends them and reports their outcome as unknown.</summary>
    public int DrainSeconds { get; set; } = 25;
}
