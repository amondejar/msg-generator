using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Stratum.Core.Processes;

/// <summary>
/// The processes this Stratum starts for itself (the system, builds, "dotnet ef"...): they end when it ends, however it
/// ends. On Windows they go in a job object that the system closes with this process, even when it is killed; elsewhere
/// they are killed on the way out (and what a killed Stratum leaves is found by <see cref="StratumProcesses.Leftovers"/>).
/// What the person keeps using after closing the Studio (their editor, the browser) and Stratum's own update don't go here.
/// </summary>
public static class ChildProcesses
{
    private static readonly ConcurrentDictionary<int, DateTime> Owned = new();
    private static readonly Lazy<nint> Job = new(CreateJob);
    private static int exitHooked;
    private static volatile bool closing;

    /// <summary>Call it right after starting the process.</summary>
    public static void Own(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        if (Interlocked.Exchange(ref exitHooked, 1) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();
        }

        try
        {
            foreach (var (pid, startedAt) in Owned)
            {
                if (!StratumProcesses.IsAlive(pid, startedAt))
                {
                    Owned.TryRemove(pid, out _);
                }
            }

            Owned[process.Id] = process.StartTime.ToUniversalTime();
            if (OperatingSystem.IsWindows() && Job.Value != 0)
            {
                _ = AssignProcessToJobObject(Job.Value, process.Handle);   // its children join the job too
            }

            if (closing)
            {
                process.Kill(entireProcessTree: true);   // started while closing: nobody would stop it
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It already ended.
        }
    }

    /// <summary>Ends everything started, with its children; from here on nothing new stays running.</summary>
    public static void KillAll()
    {
        closing = true;
        foreach (var (pid, startedAt) in Owned)
        {
            StratumProcesses.Kill(pid, startedAt, tree: true);
            Owned.TryRemove(pid, out _);
        }
    }

    /// <summary>The handle is never closed on purpose: the system does it when this process ends, and that kills the job.</summary>
    private static nint CreateJob()
    {
        var job = CreateJobObject(0, null);
        if (job == 0)
        {
            return 0;
        }

        var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
        return SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) ? job : 0;
    }

    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION (with its two inner structures, in order).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
}
