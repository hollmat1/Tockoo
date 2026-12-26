using Scheduler.Contracts;

namespace Scheduler.Dag;

/// <summary>Which commands a node may run. Checked at publish time centrally and again by the agent just before launch.</summary>
public sealed class CommandPolicy
{
    public List<string> AllowedRoots { get; set; } = [];
    public List<string> AllowedExtensions { get; set; } = [".exe", ".bat", ".cmd", ".ps1"];

    public IEnumerable<string> Check(JobDefinition job)
    {
        var path = Normalize(job.Executable);
        if (path is null) { yield return $"executable '{job.Executable}' must be an absolute path without '..' segments"; yield break; }
        var ext = Extension(path);
        if (!AllowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) yield return $"file type '{ext}' is not allowed";
        if (!IsUnderRoot(path)) yield return $"executable '{job.Executable}' is outside the allowed folders";
        if (job.WorkingDirectory is { } wd && (Normalize(wd) is not { } w || !IsUnderRoot(w)))
            yield return $"working directory '{wd}' is outside the allowed folders";
        foreach (var error in CheckArguments(ext, job)) yield return error;
    }

    public bool IsUnderRoot(string path) => AllowedRoots.Select(Normalize).OfType<string>().Any(root =>
    {
        // Windows paths compare case-insensitively whichever OS validates them.
        var cmp = root.StartsWith('/') ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var r = root.TrimEnd('/', '\\');
        return path.Equals(r, cmp) || (path.StartsWith(r, cmp) && path[r.Length] is '/' or '\\');
    });

    private static IEnumerable<string> CheckArguments(string ext, JobDefinition job)
    {
        if (job.Arguments.Any(a => a.Contains('\0'))) yield return "arguments must not contain NUL";
        if (ext is not (".bat" or ".cmd")) yield break;
        // cmd.exe has no reliable way to quote these, so they are refused rather than escaped.
        if (job.Arguments.Append(job.Executable).Any(a => a.AsSpan().IndexOfAny("\"%!\r\n") >= 0))
            yield return "batch file paths and arguments must not contain quotes, %, ! or line breaks";
    }

    public static string Extension(string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = name.LastIndexOf('.');
        return dot < 0 ? "" : name[dot..].ToLowerInvariant();
    }

    /// <summary>Validates Windows and Unix absolute paths textually, so a control plane can check paths of another machine.</summary>
    public static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) return null;
        var unix = path.StartsWith('/');
        if (!unix)
        {
            path = path.Replace('/', '\\');
            var drive = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
            var unc = path.StartsWith(@"\\") && path.Length > 2 && path[2] is not ('?' or '.' or '\\');
            if (!drive && !unc) return null;
            // A second ':' would address an NTFS alternate data stream.
            if (path.IndexOf(':', drive ? 2 : 0) >= 0) return null;
        }
        // Windows silently drops trailing dots and spaces from segments, which would defeat the comparison.
        var segments = path.Split(unix ? '/' : '\\');
        if (segments.Any(s => s is "." or ".." || (!unix && s.Length > 0 && s[^1] is '.' or ' '))) return null;
        return path;
    }
}
