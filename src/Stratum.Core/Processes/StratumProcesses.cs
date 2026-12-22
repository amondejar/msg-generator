using System.Diagnostics;
using System.Text.Json;

namespace Stratum.Core.Processes;

/// <summary>A running process of Stratum, as it was noted down when it started.</summary>
/// <param name="StartedAt">When the process started (UTC): with the pid, it tells it from another that reuses the number.</param>
/// <param name="Kind">One of <see cref="StratumProcesses"/>'s kinds.</param>
/// <param name="Parent">The Studio (or MCP server) that started it.</param>
public sealed record StratumProcess(int Pid, DateTime StartedAt, string Kind, string Title, string Workspace, string Version, int? Port = null, int? Parent = null);

/// <summary>
/// What Stratum has running on this machine: every Studio, MCP server and what they start is noted down in
/// ~/.stratum/processes (a file each). Only these are ever closed: never "every dotnet".
/// </summary>
public static class StratumProcesses
{
    public const string Studio = "studio";
    public const string Mcp = "mcp";
    public const string System = "system";
    public const string Task = "task";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string Folder => Path.Combine(
        Environment.GetEnvironmentVariable("STRATUM_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".stratum"),
        "processes");

    /// <summary>Notes down this process until it is disposed.</summary>
    public static IDisposable RegisterCurrent(string kind, string title, string workspace, int? port = null)
    {
        using var current = Process.GetCurrentProcess();
        Register(current, kind, title, workspace, port, parent: null);
        return new Registration(current.Id);
    }

    /// <summary>Notes down a process started by this one (<see cref="Forget"/> when it ends).</summary>
    public static void RegisterChild(Process process, string kind, string title, string workspace)
    {
        ArgumentNullException.ThrowIfNull(process);
        Register(process, kind, title, workspace, port: null, Environment.ProcessId);
    }

    public static void Forget(int pid)
    {
        try
        {
            File.Delete(FileOf(pid));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Stale: the next List drops it.
        }
    }

    /// <summary>The ones still running, the oldest first. The notes of those that ended are deleted.</summary>
    public static IReadOnlyList<StratumProcess> List()
    {
        var running = new List<StratumProcess>();
        if (!Directory.Exists(Folder))
        {
            return running;
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<StratumProcess>(File.ReadAllText(file)) is { } process && IsAlive(process.Pid, process.StartedAt))
                {
                    running.Add(process);
                }
                else
                {
                    File.Delete(file);
                }
            }
            catch (JsonException)
            {
                // Being written right now, or not ours.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Same.
            }
        }

        return [.. running.OrderBy(p => p.StartedAt)];
    }

    /// <summary>What an earlier Studio started and nobody is looking after any more (it was killed, the machine slept...).</summary>
    public static IReadOnlyList<StratumProcess> Leftovers()
    {
        var all = List();
        return [.. all.Where(p => IsLeftover(p, all))];
    }

    public static bool IsLeftover(StratumProcess process, IReadOnlyList<StratumProcess> running)
    {
        ArgumentNullException.ThrowIfNull(process);
        return process.Parent is { } parent && !running.Any(p => p.Pid == parent && p.StartedAt <= process.StartedAt);
    }

    /// <summary>
    /// Closes one, with what it started. A Studio's other children (the editor opened from it) are left alone: only
    /// what is noted down goes with it.
    /// </summary>
    /// <returns>Whether it ended.</returns>
    public static bool Stop(StratumProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);

        if (process.Parent is not null)
        {
            Kill(process.Pid, process.StartedAt, tree: true);
        }
        else
        {
            var children = List().Where(p => p.Parent == process.Pid && p.StartedAt >= process.StartedAt).ToList();
            if (!AskToEnd(process))
            {
                Kill(process.Pid, process.StartedAt, tree: false);
            }

            foreach (var child in children)
            {
                Kill(child.Pid, child.StartedAt, tree: true);
                Forget(child.Pid);
            }
        }

        var ended = !IsAlive(process.Pid, process.StartedAt);
        if (ended)
        {
            Forget(process.Pid);
        }

        return ended;
    }

    internal static bool IsAlive(int pid, DateTime startedAt)
    {
        using var process = Find(pid, startedAt);
        return process is not null;
    }

    internal static void Kill(int pid, DateTime startedAt, bool tree)
    {
        using var process = Find(pid, startedAt);
        if (process is null)
        {
            return;
        }

        try
        {
            process.Kill(tree);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or global::System.ComponentModel.Win32Exception or AggregateException)
        {
            // It ended meanwhile, or it isn't ours to close (another user's): the caller checks whether it is still there.
        }
    }

    /// <summary>SIGTERM where there is one, so that it closes in order (on Windows, its job object takes its children).</summary>
    private static bool AskToEnd(StratumProcess process)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        using var running = Find(process.Pid, process.StartedAt);
        if (running is null)
        {
            return true;
        }

        try
        {
            var info = new ProcessStartInfo("kill") { UseShellExecute = false, RedirectStandardError = true };
            info.ArgumentList.Add("-TERM");
            info.ArgumentList.Add(process.Pid.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
            using var kill = Process.Start(info);
            return running.WaitForExit(8000);
        }
        catch (global::System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static Process? Find(int pid, DateTime startedAt)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (!process.HasExited && (process.StartTime.ToUniversalTime() - startedAt).Duration() < TimeSpan.FromSeconds(2))
            {
                return process;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or global::System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Not running, or its number is now of a process that isn't ours.
        }

        process?.Dispose();
        return null;
    }

    private static void Register(Process process, string kind, string title, string workspace, int? port, int? parent)
    {
        try
        {
            var note = new StratumProcess(process.Id, process.StartTime.ToUniversalTime(), kind, title, Path.GetFullPath(workspace), StratumInfo.Version, port, parent);
            Directory.CreateDirectory(Folder);
            var temporary = FileOf(process.Id) + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(note, Json));
            File.Move(temporary, FileOf(process.Id), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or global::System.ComponentModel.Win32Exception)
        {
            // It already ended, or the folder can't be written: Stratum works the same, "stratum ps" just doesn't show it.
        }
    }

    private static string FileOf(int pid) => Path.Combine(Folder, $"{pid}.json");

    private sealed class Registration(int pid) : IDisposable
    {
        public void Dispose() => Forget(pid);
    }
}
