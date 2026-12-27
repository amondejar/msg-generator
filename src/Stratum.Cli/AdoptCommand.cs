using Stratum.Core;
using Stratum.Core.Adopt;
using Stratum.Studio.Adopt;

namespace Stratum.Cli;

/// <summary>"stratum adopt": reads a .NET system that wasn't made with Stratum. It never writes in it.</summary>
internal static class AdoptCommand
{
    public const string Usage = """
        Uso: stratum adopt <carpeta> [--service <nombre>]      lee un sistema .NET que ya existe y dice qué ha visto (no escribe nada)
                 [--json]                                   todo lo leído, en JSON
                 [--output <archivo>]                       lo guarda en un archivo, fuera del sistema leído
                 [--save [--path <sistema>]] [--name <n>]   lo deja en adopted/ de tu sistema de Stratum: se ve en el Studio
             stratum adopt list [--path <sistema>]             los que has guardado
             stratum adopt show <nombre> [--service <nombre>]  uno de ellos
             stratum adopt refresh <nombre>                    lo lee otra vez
             stratum adopt accept | reject <nombre> <IA-n>     lo que dice la IA de una línea que Stratum no entendió
             stratum adopt remove <nombre>                     quita la lectura (el sistema leído no se toca)

        Lee los .cs sin compilar, restaurar ni ejecutar nada. No usa ninguna IA.
        """;

    public static int Run(string[] args, TextWriter output)
    {
        string path = ".";
        string? service = null, file = null, name = null;
        bool json = false, save = false, code = true;
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new StratumException($"Falta el valor de {args[i - 1]}.");
            switch (args[i])
            {
                case "--path": path = Next(); break;
                case "--service": service = Next(); break;
                case "--output" or "-o": file = Next(); break;
                case "--name": name = Next(); break;
                case "--json": json = true; break;
                case "--no-code": code = false; break;   // for an AI: the places, without the lines
                case "--save": save = true; break;
                case "-h" or "--help": output.WriteLine(Usage); return 0;
                default:
                    words.Add(args[i].StartsWith('-') ? throw new StratumException($"Argumento inesperado '{args[i]}'.\n{Usage}") : args[i]);
                    break;
            }
        }

        switch (words)
        {
            case ["list"]:
                var kept = AdoptStore.List(path);
                output.WriteLine(kept.Count == 0 ? "Ningún sistema leído. Lee uno con: stratum adopt <carpeta> --save" : string.Join('\n', kept.Select(s => $"{s.Name}  {s.Services.Count} servicios · leído el {s.ReadAt.LocalDateTime:yyyy-MM-dd HH:mm} · {s.Root}")));
                return 0;

            case ["show", var one]:
                Show(AdoptStore.WithAccepted(AdoptStore.Load(path, one)), service, json, output, code);
                return 0;

            case ["refresh", var one]:
                var old = AdoptStore.Load(path, one);
                Save(SystemReader.Read(old.Root) with { Name = old.Name }, path, output);
                return 0;

            case ["accept", var one, var id]:
                var accepted = AdoptStore.Accept(path, one, id);
                output.WriteLine($"✔ {accepted.Id} aceptada: {accepted.Service} · {accepted.Name}{(accepted.Detail is null ? string.Empty : $" → {accepted.Detail}")}");
                return 0;

            case ["reject", var one, var id]:
                AdoptStore.Reject(path, one, id);
                output.WriteLine($"✔ {id} quitada.");
                return 0;

            case ["remove", var one]:
                AdoptStore.Remove(path, one);
                output.WriteLine($"✔ Quitada la lectura de {one}. El sistema leído no se ha tocado.");
                return 0;

            case [var folder]:
                var system = SystemReader.Read(folder);
                system = name is null ? system : system with { Name = name };
                if (file is not null)
                {
                    AdoptStore.Outside(system, file);
                    File.WriteAllText(file, system.ToJson());
                }

                if (save)
                {
                    Save(system, path, output);
                }

                Show(system, service, json, output);
                if (file is not null && !json)
                {
                    output.WriteLine($"\n✔ Guardado en {file}");
                }

                return 0;

            default:
                throw new StratumException(Usage);
        }
    }

    private static void Save(ReadSystem system, string path, TextWriter output)
    {
        var (file, lost) = AdoptStore.Save(path, system);
        output.WriteLine($"✔ {system.Name}: {system.Services.Count} servicios, en {Path.GetRelativePath(Path.GetFullPath(path), file).Replace('\\', '/')} (fuera de git){(lost > 0 ? $". {lost} propuesta(s) de la IA quitadas: sus líneas han cambiado" : string.Empty)}\n");
    }

    private static void Show(ReadSystem system, string? service, bool json, TextWriter output, bool code = true)
    {
        if (json)
        {
            output.Write(system.ToJson());
        }
        else if (service is null)
        {
            Summary(system, output, code);
        }
        else
        {
            Detail(system.Services.FirstOrDefault(s => s.Name.Equals(service, StringComparison.OrdinalIgnoreCase))
                   ?? throw new StratumException($"No hay ningún servicio '{service}' en {system.Name}. Hay: {string.Join(", ", system.Services.Select(s => s.Name))}."), system, output, code);
        }
    }

    private static void Summary(ReadSystem system, TextWriter output, bool code)
    {
        output.WriteLine($"{system.Name} · {system.Services.Count} servicios · {system.Files} archivos, {Thousands(system.Lines)} líneas de C#{(system.Commit is { Length: > 7 } commit ? $" · commit {commit[..7]}" : string.Empty)}");
        output.WriteLine("Solo se ha leído: no se ha compilado, ejecutado ni cambiado nada.");
        if (system.FromStratum > 0)
        {
            output.WriteLine($"\n⚠ {system.FromStratum} de sus servicios ya son de Stratum (tienen stratum.json): para trabajar con ellos, abre la carpeta con stratum studio.");
        }

        foreach (var missing in system.Missing)
        {
            output.WriteLine($"\n⚠ Falta código: {missing.Path}: {missing.Es}.");
        }

        output.WriteLine();
        Table(output, [["Servicio", "API", "Entidades", "Publica", "Escucha", "Llama a", "Guarda en"],
            .. system.Services.Select(s => new[]
            {
                s.Name + Kind(s), Count(s.Endpoints.Count), Count(s.Entities.Count(e => e.PartOf is null)), Count(s.Publishes.Count), Count(s.Listens.Count),
                string.Join(", ", s.Calls.Select(c => c.Target).OfType<string>().Distinct()) is { Length: > 0 } targets ? targets : "-", s.Stores.Count > 0 ? string.Join(", ", s.Stores) : "-",
            })]);

        var findings = AdoptReport.Findings(system);
        output.WriteLine($"\nLo que no cuadra ({findings.Count})");
        foreach (var finding in findings)
        {
            output.WriteLine($"  {(finding.Weight == Weight.Problem ? "✕" : "·")} {finding.Es}");
            foreach (var at in finding.At.Take(3))
            {
                output.WriteLine($"      {at}");
            }
        }

        var doubts = system.Services.SelectMany(s => s.Doubts.Select(d => (Service: s, Doubt: d))).ToList();
        output.WriteLine($"\nLo que no he entendido ({doubts.Count})");
        foreach (var (service, doubt) in doubts.Take(20))
        {
            output.WriteLine($"  ? {service.Name}: {doubt.Es}\n      {doubt.At}{(code ? $"  {doubt.Code}" : string.Empty)}");
        }

        if (doubts.Count > 20)
        {
            output.WriteLine($"  … y {doubts.Count - 20} más (--service <nombre>)");
        }

        Suggestions(system, null, output);
        output.WriteLine("\nLo que Stratum podría generar de cada servicio");
        Table(output, [["Servicio", "Endpoints", "Datos con tipo", "Eventos", "A mano"],
            .. system.Services.Where(s => s.Kind == ReadKind.Service).Select(s =>
            {
                var e = AdoptReport.Estimate(s, system);
                return new[]
                {
                    s.Name, s.Endpoints.Count == 0 ? "-" : $"{e.Generated.Count} de {s.Endpoints.Count}", e.Fields == 0 ? "-" : $"{e.FieldsFit} de {e.Fields}", Count(s.Publishes.Count + s.Listens.Count),
                    string.Join(", ", new[] { Many(e.Endpoints.Count, "endpoint", "endpoints"), Many(s.Listens.Count, "handler de evento", "handlers de eventos"), Many(s.Entities.Sum(x => x.Behavior.Count), "método de entidad", "métodos de entidades") }.OfType<string>()) is { Length: > 0 } hand ? hand : "-",
                };
            })]);

        var tests = system.LeftOut.Count(l => l.Es == "tests");
        output.WriteLine($"\nFuera: {string.Join("; ", new[] { tests > 0 ? $"{tests} de tests" : null }.OfType<string>().Concat(system.LeftOut.Where(l => l.Es != "tests").GroupBy(l => l.Es).Select(g => $"{string.Join(", ", g.Select(l => Path.GetFileNameWithoutExtension(l.Project)))} ({g.Key})")))}");
        output.WriteLine($"\nEl detalle de uno, con sus archivos y líneas: --service {system.Services.FirstOrDefault()?.Name}");
    }

    private static void Detail(ReadService service, ReadSystem system, TextWriter output, bool code)
    {
        output.WriteLine($"{service.Name}{Kind(service)} · {service.Project} · {service.Framework} · {Thousands(service.Lines)} líneas");
        output.WriteLine($"Guarda en: {(service.Stores.Count > 0 ? string.Join(", ", service.Stores) : "nada")}{(service.Databases.Count > 0 ? $" ({string.Join(", ", service.Databases)})" : string.Empty)}{(service.Messaging.Count > 0 ? $" · Mensajes: {string.Join(", ", service.Messaging)}" : string.Empty)}");
        var estimate = AdoptReport.Estimate(service, system);
        Section("API", service.Endpoints, e => $"{(estimate.Generated.Contains(e) ? "✔" : "✎")} {e.Method} {AdoptReport.Shown(e.Route)}{(e.Request is null ? string.Empty : $"  ← {e.Request}")}{(e.Response is null ? string.Empty : $"  → {e.Response}")}{Mark(e.Certainty)}", e => e.At);
        if (service.Endpoints.Count > 0)
        {
            output.WriteLine("  ✔ con la forma de los que genera Stratum   ✎ a mano");
        }

        Section("Entidades", service.Entities, e => $"{e.Name}{(e.PartOf is null ? string.Empty : $" (parte de {e.PartOf})")}: {string.Join(", ", e.Fields.Select(f => $"{f.Name}:{f.Type}{(f.List ? "[]" : string.Empty)}{(f.Nullable ? "?" : string.Empty)}"))}{Mark(e.Certainty)}", e => e.At);
        Section("Listas de valores", service.Enums, e => $"{e.Name}: {string.Join(", ", e.Values)}", e => e.At);
        Section("Publica", service.Publishes, m => m.Name + Asks(m) + Mark(m.Certainty), m => m.At);
        Section("Escucha", service.Listens, m => m.Name + Asks(m) + (m.Class is null ? string.Empty : $"  ({m.Class})") + Mark(m.Certainty), m => m.At);
        Section("Llama a", service.Calls, c => $"{c.Target ?? (c.OneOf is null ? "no se sabe quién" : string.Join(" o ", c.OneOf))}: {c.Protocol} {AdoptReport.Shown(c.What)}{Mark(c.Certainty)}", c => c.At);
        Section("No lo he entendido", service.Doubts, d => code ? $"{d.Es}: {d.Code}" : d.Es, d => d.At);
        Suggestions(system, service.Name, output);
        if (estimate.Types.Count + estimate.Notes.Count > 0)
        {
            output.WriteLine("\nPara pasarlo a Stratum");
            foreach (var note in estimate.Types.Concat(estimate.Notes))
            {
                output.WriteLine($"  · {note.What}: {note.Es}");
            }
        }

        void Section<T>(string title, IReadOnlyList<T> items, Func<T, string> text, Func<T, SourcePlace> at)
        {
            if (items.Count == 0)
            {
                return;
            }

            output.WriteLine($"\n{title} ({items.Count})");
            foreach (var item in items)
            {
                output.WriteLine($"  {text(item)}\n      {at(item)}");
            }
        }
    }

    private static void Suggestions(ReadSystem system, string? service, TextWriter output)
    {
        var said = system.Suggestions.Where(s => !s.Accepted && (service is null || s.Service == service)).ToList();
        if (said.Count == 0)
        {
            return;
        }

        output.WriteLine($"\nLo que dice la IA, sin aceptar ({said.Count})");
        foreach (var s in said)
        {
            output.WriteLine($"  {s.Id} {s.Service} · {s.Kind} {s.Name}{(s.Detail is null ? string.Empty : $" → {s.Detail}")}: {s.Why}\n      {s.At}  {s.Code}");
        }

        output.WriteLine($"  stratum adopt accept {system.Name} {said[0].Id}   (o reject)");
    }

    private static string Kind(ReadService service) => service.Kind switch
    {
        ReadKind.Gateway => " (puerta de entrada)", ReadKind.Web => " (web)", ReadKind.Identity => " (identidad)", _ => service.Host is null ? string.Empty : " (módulo)",
    };

    private static string Asks(ReadMessage message) => message.Question ? " (espera respuesta)" : string.Empty;

    private static string Mark(Certainty certainty) => certainty switch { Certainty.Deduced => "  [deducido]", Certainty.Suggested => "  [lo dice la IA]", _ => string.Empty };

    private static string Thousands(int n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', '.');

    private static string Count(int n) => n == 0 ? "-" : n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? Many(int n, string one, string many) => n == 0 ? null : $"{n} {(n == 1 ? one : many)}";

    private static void Table(TextWriter output, IReadOnlyList<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var row in rows)
        {
            output.WriteLine("  " + string.Join("  ", row.Select((cell, c) => c == row.Length - 1 ? cell : cell.PadRight(widths[c]))).TrimEnd());
        }
    }
}
