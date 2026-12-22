using System.Globalization;
using Stratum.Core;
using Stratum.Core.Processes;

namespace Stratum.Cli;

internal static partial class Cli
{
    /// <summary>"stratum ps": what Stratum has running on this machine.</summary>
    private static int ListProcesses(string[] args, TextWriter output)
    {
        if (args.Length > 0)
        {
            throw new StratumException("Uso: stratum ps");
        }

        var running = StratumProcesses.List();
        if (running.Count == 0)
        {
            output.WriteLine("Stratum no tiene nada en marcha.");
            return 0;
        }

        output.WriteLine("En marcha:");
        foreach (var process in running.Where(p => p.Parent is null))
        {
            WriteProcess(output, process, "  ", null);
            foreach (var child in running.Where(p => p.Parent == process.Pid && !StratumProcesses.IsLeftover(p, running)))
            {
                WriteProcess(output, child, "    └ ", null);
            }
        }

        foreach (var left in running.Where(p => StratumProcesses.IsLeftover(p, running)))
        {
            WriteProcess(output, left, "  ", "quedó de una sesión anterior");
        }

        output.WriteLine();
        output.WriteLine("Para cerrar uno (con lo que arrancó): stratum stop <PID>   ·   lo que quedó de otra sesión: --left   ·   todo: --all");
        return 0;
    }

    /// <summary>"stratum stop": closes them. Only what "stratum ps" shows.</summary>
    private static int StopProcesses(string[] args, TextWriter output)
    {
        const string usage = "Uso: stratum stop <PID>... | --left | --all  (los ves con stratum ps)";
        if (args.Length == 0)
        {
            throw new StratumException(usage);
        }

        var running = StratumProcesses.List();
        List<StratumProcess> chosen;
        if (args is ["--all"])
        {
            chosen = [.. running.Where(p => p.Parent is null || StratumProcesses.IsLeftover(p, running))];   // the rest go with theirs
        }
        else if (args is ["--left"])
        {
            chosen = [.. running.Where(p => StratumProcesses.IsLeftover(p, running))];
        }
        else
        {
            chosen = [.. args.Select(a => int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                ? running.FirstOrDefault(p => p.Pid == pid) ?? throw new StratumException($"{pid} no es un proceso de Stratum en marcha. Mira cuáles hay con: stratum ps")
                : throw new StratumException($"Argumento inesperado '{a}'. {usage}"))];
        }

        if (chosen.Count == 0)
        {
            output.WriteLine("No hay nada que cerrar.");
            return 0;
        }

        var failed = false;
        foreach (var process in chosen)
        {
            var ended = StratumProcesses.Stop(process);
            failed |= !ended;
            output.WriteLine(ended
                ? $"✔ Cerrado: {Describe(process)} ({process.Pid})"
                : $"✕ No se pudo cerrar: {Describe(process)} ({process.Pid}). ¿Es de otro usuario?");
        }

        return failed ? 1 : 0;
    }

    private static void WriteProcess(TextWriter output, StratumProcess process, string indent, string? note) =>
        output.WriteLine($"{indent}{process.Pid,-7} {Describe(process)}  ·  {process.Workspace}  ·  {Since(process.StartedAt)}  ·  {process.Version}{(note is null ? string.Empty : $"  ⚠ {note}")}");

    private static string Describe(StratumProcess process) => process.Kind switch
    {
        StratumProcesses.Studio => $"Studio (http://localhost:{process.Port})",
        StratumProcesses.Mcp => "Servidor MCP (lo abre tu asistente de IA)",
        _ => process.Title,
    };

    private static string Since(DateTime startedAt)
    {
        var age = DateTime.UtcNow - startedAt;
        return age.TotalMinutes < 1 ? "ahora mismo"
            : age.TotalHours < 1 ? $"hace {(int)age.TotalMinutes} min"
            : age.TotalDays < 1 ? $"hace {(int)age.TotalHours} h"
            : $"hace {(int)age.TotalDays} día(s)";
    }
}
