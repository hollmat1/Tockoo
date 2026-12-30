using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tockoo.Agent;

/// <summary>
/// Owns everything a command starts. On Windows this is a job object that ends the whole tree when closed, including when the agent
/// itself crashes, so no orphan outlives it. Elsewhere it falls back to walking the process tree.
/// </summary>
public sealed partial class ProcessTree : IDisposable
{
    private readonly Process _process;
    private readonly SafeFileHandle? _job;

    public ProcessTree(Process process)
    {
        _process = process;
        if (!OperatingSystem.IsWindows()) return;
        _job = CreateJobObject(0, 0);
        if (_job.IsInvalid) throw new Win32Exception();
        var info = new ExtendedLimits { Basic = new() { LimitFlags = 0x2000 /* JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE */ } };
        if (!SetInformationJobObject(_job, 9 /* extended limits */, ref info, Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception();
        // Fails only if the process has already ended, in which case there is nothing left to own.
        if (!AssignProcessToJobObject(_job, process.SafeHandle) && !process.HasExited) throw new Win32Exception();
    }

    public void Kill()
    {
        try
        {
            if (_job is not null) TerminateJobObject(_job, 1);
            else _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // already exited
    }

    public void Dispose() => _job?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong Io1, Io2, Io3, Io4, Io5, Io6;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeFileHandle job, uint exitCode);
}
