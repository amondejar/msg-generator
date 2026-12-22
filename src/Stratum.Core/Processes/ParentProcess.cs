using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Stratum.Core.Processes;

/// <summary>
/// Ends this process when the one that opened it ends. The MCP server already ends when its input is closed; this
/// covers the assistant that is killed while something else keeps that input open.
/// </summary>
public static class ParentProcess
{
    /// <summary>One that ends this soon was only a launcher (a script, "start"...): the real client is another.</summary>
    private static readonly TimeSpan Launcher = TimeSpan.FromSeconds(15);

    public static void EndWithIt()
    {
        Process parent;
        try
        {
            using var current = Process.GetCurrentProcess();
            var id = OperatingSystem.IsWindows() ? WindowsParent(current) : getppid();
            if (id <= 1)
            {
                return;
            }

            parent = Process.GetProcessById(id);
            if (parent.StartTime > current.StartTime)
            {
                parent.Dispose();   // the number was reused: the parent had already ended
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or EntryPointNotFoundException or DllNotFoundException or NotSupportedException)
        {
            return;   // it can't be watched: the end of the input is enough
        }

        _ = Task.Run(async () =>
        {
            var since = Stopwatch.StartNew();
            try
            {
                using (parent)
                {
                    await parent.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return;
            }

            if (since.Elapsed > Launcher)
            {
                Environment.Exit(0);
            }
        });
    }

    private static int WindowsParent(Process current)
    {
        var info = default(BasicInformation);
        return NtQueryInformationProcess(current.Handle, 0, ref info, Marshal.SizeOf<BasicInformation>(), out _) == 0 ? (int)info.ParentId : 0;
    }

    /// <summary>PROCESS_BASIC_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint ProcessId;
        public nint ParentId;
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationProcess(nint process, int infoClass, ref BasicInformation info, int length, out int returned);

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
#pragma warning disable IDE1006 // libc's name
    private static extern int getppid();
#pragma warning restore IDE1006
}
