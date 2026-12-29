using System.Globalization;
using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.Model;
using Stratum.Core.Templating;

namespace Stratum.Cli;

/// <summary>"stratum process": processes with several steps and time limits, usually between services (1.6).</summary>
internal static partial class Cli
{
    private const string ProcessUsage = """
        Uso: stratum process list | show <Proceso>                                        [--path <servicio>]
             stratum process set <Proceso> --entity <Entidad> --step "<paso>" ... [--on "<qué lo mueve>"] ... [--starts <Operación>]
             stratum process remove <Proceso>                                             [--path <servicio>] [--dry-run]
             stratum process running [--service <S>] [--stuck] [--id <id>]                [--path <sistema>]   (con los servicios arrancados)
             stratum process retry <Servicio> <id>                                        [--path <sistema>]

          --step "Payment: 15m -> Cancel(Reason=No se ha pagado a tiempo)"     espera 15 minutos y, si se acaban, lo hace y cancela el proceso
          --step "Payment: 15m"                                                si se acaban, lo marca como atascado
          --on "Payment: Confirm -> completed"                                 la operación lo mueve, la haga quien la haga
          --on "Payment: Payments.PaymentFailed / Cancel(Reason=Pago fallido: {Reason}) -> cancelled"
                                                                               y con un evento delante, Stratum escribe el handler que la hace
        """;

    private static int ProcessCommand(string[] args, TextWriter output)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            output.WriteLine(ProcessUsage);
            return args.Length == 0 ? 1 : 0;
        }

        var action = args[0];
        var path = ".";
        string? entity = null, starts = null, service = null, id = null;
        var steps = new List<string>();
        var moves = new List<string>();
        var words = new List<string>();
        bool dryRun = false, stuck = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--path": path = Value(args, ref i, args[i]); break;
                case "--entity": entity = Value(args, ref i, args[i]); break;
                case "--starts": starts = Value(args, ref i, args[i]); break;
                case "--step": steps.Add(Value(args, ref i, args[i])); break;
                case "--on": moves.Add(Value(args, ref i, args[i])); break;
                case "--service": service = Value(args, ref i, args[i]); break;
                case "--id": id = Value(args, ref i, args[i]); break;
                case "--stuck": stuck = true; break;
                case "--dry-run": dryRun = true; break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        throw new StratumException($"Argumento inesperado '{args[i]}'.\n{ProcessUsage}");
                    }

                    words.Add(args[i]);
                    break;
            }
        }

        switch (action)
        {
            case "running" when words.Count == 0:
                return ProcessesRunning(path, service, stuck, id, output);
            case "retry" when words.Count == 2 && Guid.TryParse(words[1], out var retry):
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
                {
                    output.WriteLine(RunningProcesses.RetryAsync(http, path, words[0], retry, CancellationToken.None).GetAwaiter().GetResult());
                }

                return 0;
            case "list" when words.Count == 0:
            case "show" when words.Count == 1:
            {
                var definition = ServicePlanner.Load(path);
                var chosen = action == "show" ? [Flows.Find(definition, words[0])] : definition.Processes ?? [];
                if (chosen.Count == 0)
                {
                    output.WriteLine(Flows.Support(definition) ?? $"{definition.Service.Name} no tiene procesos. Un ejemplo:\n" +
                        "  stratum process set BookingPayment --entity Booking --step \"Payment: 15m -> Cancel(Reason=No se ha pagado a tiempo)\" --on \"Payment: Confirm -> completed\"");
                    return 0;
                }

                foreach (var process in chosen)
                {
                    PrintProcess(output, definition, process, path, details: action == "show");
                }

                return 0;
            }

            case "set" when words.Count == 1:
            {
                var current = ServicePlanner.EnsureMessaging(path, ServicePlanner.Load(path), null, out var note);
                var before = (current.Processes ?? []).FirstOrDefault(p => p.Name.Equals(words[0], StringComparison.OrdinalIgnoreCase));
                if (steps.Count == 0)
                {
                    throw new StratumException($"Di qué espera: --step \"Payment: 15m -> Cancel\".\n{ProcessUsage}");
                }

                var updated = Flows.Set(current, Flows.From(words[0], entity ?? before?.Entity ?? throw new StratumException($"Di de qué entidad es: --entity Booking.\n{ProcessUsage}"), starts, steps, moves), Flows.System(path));
                if (note is not null)
                {
                    output.WriteLine("ℹ " + note);
                }

                Written(path, ServicePlanner.Load(path), updated, dryRun, output);
                output.WriteLine();
                PrintProcess(output, updated, Flows.Find(updated, words[0]), path, details: true, warnings: false);   // the plan has said them
                return 0;
            }

            case "remove" when words.Count == 1:
            {
                var current = ServicePlanner.Load(path);
                var updated = Flows.Remove(current, words[0]);
                Written(path, current, updated, dryRun, output);
                if (updated.Processes is null && !updated.UsesMongo)
                {
                    output.WriteLine("Era el último: la tabla msg_processes sobra. La migración que la quita la creas tú cuando quieras (en el Studio: Datos y migraciones).");
                }

                return 0;
            }

            default:
                throw new StratumException(ProcessUsage);
        }
    }

    private static void Written(string path, ServiceDefinition current, ServiceDefinition updated, bool dryRun, TextWriter output)
    {
        var plan = ServicePlanner.Plan(path, current, updated, new GenerationOptions { Team = TeamTemplates.Find(path) });
        if (!dryRun && plan.Changes.Count > 0)
        {
            plan.Apply();
        }

        PrintPlan(output, plan, dryRun);
    }

    private static void PrintProcess(TextWriter output, ServiceDefinition definition, ProcessDefinition process, string path, bool details, bool warnings = true)
    {
        output.WriteLine($"{process.Name} ({process.Entity})");
        foreach (var line in Flows.Describe(process))
        {
            output.WriteLine("  " + line);
        }

        var system = Flows.System(path);
        foreach (var warning in warnings ? Flows.Warnings(definition, process, system) : [])
        {
            output.WriteLine("  ⚠ " + warning);
        }

        if (details)
        {
            output.WriteLine($"  Código: src/{definition.Service.Name}.Application/Processes/{process.Name}Process.g.cs (lo mantiene Stratum)");
            if (process.Steps.FirstOrDefault(s => s.Limit is not null) is { } step)
            {
                output.WriteLine($"  Otro tiempo sin tocar el código: Processes__{process.Name}__{step.Name}=20m. Los que ya existían: Processes__{process.Name}__IncludeExisting=true.");
            }
        }

        output.WriteLine();
    }

    private static int ProcessesRunning(string path, string? service, bool stuck, string? id, TextWriter output)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var probes = RunningProcesses.ProbeAsync(http, path, stuck ? RunningProcess.Stuck : null, 200, CancellationToken.None).GetAwaiter().GetResult()
            .Where(p => service is null || p.Service.Equals(service, StringComparison.OrdinalIgnoreCase)).ToList();
        if (probes.Count == 0)
        {
            output.WriteLine(service is null ? "Ningún servicio tiene procesos (stratum process set)." : $"{service} no tiene procesos.");
            return 0;
        }

        var now = DateTime.UtcNow;
        foreach (var probe in probes)
        {
            output.WriteLine($"{probe.Service}  {probe.Url}");
            if (probe.Snapshot is not { } snapshot || probe.Problem is not null)
            {
                output.WriteLine($"  {probe.Problem}");
                continue;
            }

            output.WriteLine($"  {string.Join(" · ", snapshot.Counts.Where(c => c.Value > 0).Select(c => $"{c.Value} {StatusText(c.Key)}{(c.Value > 1 && c.Key is not ("running" or "ended") ? "s" : string.Empty)}").DefaultIfEmpty("ninguno todavía"))}");
            var shown = snapshot.Instances.Where(p => id is null || p.EntityId.ToString().StartsWith(id, StringComparison.OrdinalIgnoreCase) || p.Id.ToString().StartsWith(id, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var p in shown.Take(id is null ? 50 : 5))
            {
                output.WriteLine($"  {p.Process}  {p.EntityId}  {(p.Status == RunningProcess.Running ? p.Step : StatusText(p.Status))}{(p.DueAt is { } due ? $"  hasta {due.ToLocalTime():dd/MM HH:mm}{(p.IsLate(now) ? " (ya debería haber pasado)" : string.Empty)}" : string.Empty)}{(p.LastError is { } e ? $"\n      {e}" : string.Empty)}");
                foreach (var entry in id is null && p.Status != RunningProcess.Stuck ? [] : p.Entries)
                {
                    output.WriteLine($"      {entry.At.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture)}  {entry.Step}: {entry.Text}");
                }

                if (p.Status == RunningProcess.Stuck)
                {
                    output.WriteLine($"      Otra vez: stratum process retry {probe.Service} {p.Id}");
                }
            }
        }

        return 0;
    }

    private static string StatusText(string status) => status switch
    {
        "running" => "en marcha", "completed" => "terminado", "cancelled" => "cancelado", "ended" => "ya no hacía falta", "stuck" => "atascado", _ => status,
    };
}
