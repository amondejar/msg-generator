using Stratum.Core;
using Stratum.Core.Adopt;
using Stratum.Core.Generation;
using Stratum.Core.Model;
using Stratum.Studio.Adopt;

namespace Stratum.Cli;

/// <summary>What the copy of a service says in the console (stratum adopt copy, tasks, load and compare).</summary>
internal static class CopyOutput
{
    public static void Plan(CopyPlan plan, bool json, TextWriter output)
    {
        var d = plan.Definition;
        if (json)
        {
            output.WriteLine(ServiceGenerator.Serialize(d));
            return;
        }

        output.WriteLine($"{plan.Service} ({plan.System}) → {plan.Name}: {d.Architecture}{(d.IsWorker ? ", worker" : string.Empty)}{(d.Persistence is null ? string.Empty : $", {d.Persistence.Provider}")}{(d.Messaging is null ? string.Empty : $", eventos por {d.Messaging.Broker}")}");
        foreach (var e in d.Enums ?? [])
        {
            output.WriteLine($"  lista {e.Name}: {string.Join(", ", e.Values)}");
        }

        foreach (var t in d.Types ?? [])
        {
            output.WriteLine($"  {(t.IsValueObject ? "value object" : "tipo")} {t.Name}: {PropertyTypes.Spec(t.Properties)}");
        }

        foreach (var e in d.Entities)
        {
            output.WriteLine($"  {e.Name}: {PropertyTypes.Spec(e.Properties)}");
            foreach (var o in e.Operations ?? [])
            {
                output.WriteLine($"    operación {o.Name}({PropertyTypes.Spec(o.Parameters)}){(o.Publishes ? $", publica {o.Event}" : string.Empty)}");
            }
        }

        output.WriteLine($"\nAPI ({plan.Endpoints.Count}): {plan.Endpoints.Count(e => e.Way == CopyWay.Generated)} hechos, {plan.Endpoints.Count(e => e.Way == CopyWay.Operation)} con la puerta hecha y su lógica por pasar, {plan.Endpoints.Count(e => e.Way == CopyWay.ByHand)} a mano");
        foreach (var e in plan.Endpoints)
        {
            output.WriteLine($"  {(e.Way switch { CopyWay.Generated => "✔", CopyWay.Operation => "◐", _ => "✎" })} {e.Method} {AdoptReport.Shown(e.Route)}{(e.Way == CopyWay.ByHand ? string.Empty : $"  →  {e.CopyMethod} {e.CopyRoute}")}");
        }

        if (plan.Notes.Count > 0)
        {
            output.WriteLine($"\nLo que cambia ({plan.Notes.Count})");
            foreach (var note in plan.Notes)
            {
                output.WriteLine($"  · {note.What}: {note.Es}{(note.At is null ? string.Empty : $"\n      {note.At}")}");
            }
        }

        output.WriteLine($"\nPor pasar a mano ({plan.Tasks.Count})");
        foreach (var task in plan.Tasks)
        {
            output.WriteLine($"  {task.Id} {task.Es}\n      {task.At}");
        }

        output.WriteLine(plan.Folder is null
            ? $"\nNo se ha escrito nada. Para crearlo: stratum adopt copy {plan.System} {plan.Service} --apply"
            : $"\n✔ Creado en {plan.Folder}. El original no se ha tocado.\n  Lo que queda a mano, con su código original: stratum adopt tasks {plan.System} {plan.Service} --task T1");
    }

    public static void Tasks(ReadSystem system, CopyPlan copy, string? id, bool code, TextWriter output)
    {
        if (id is null)
        {
            output.WriteLine($"{copy.Service} → {copy.Name}: {copy.Tasks.Count(t => t.Done)} de {copy.Tasks.Count} tareas hechas");
            foreach (var t in copy.Tasks)
            {
                output.WriteLine($"  [{(t.Done ? "x" : " ")}] {t.Id} {t.Es}\n        original: {t.At}{(t.Where is null ? string.Empty : $"\n        en la copia: {copy.Folder}/{t.Where}")}");
            }

            return;
        }

        var task = copy.Tasks.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new StratumException($"No hay ninguna tarea '{id}' en la copia de {copy.Service}.");
        output.WriteLine($"[{(task.Done ? "x" : " ")}] {task.Id} {task.Es}{(task.Where is null ? string.Empty : $"\nEn la copia: {copy.Folder}/{task.Where}")}");
        if (!code)
        {
            output.WriteLine($"Original: {task.At}");
            return;
        }

        foreach (var piece in OriginalCode.Of(system, task, system.Services.First(s => s.Name == copy.Service)))
        {
            output.WriteLine($"\n── {piece.File}:{piece.From}\n{piece.Code}");
        }
    }

    public static int Ask(string path, CopyPlan copy, bool load, string? original, string? own, string? query, IReadOnlyDictionary<string, string> values, TextWriter output)
    {
        static Uri Site(string? text, string option) => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : throw new StratumException($"Di dónde está con {option} http://localhost:5000");
        var root = Path.GetFullPath(path);
        var definition = ServicePlanner.Load(Path.Combine(root, copy.Folder!));
        var sites = new CompareSites(Site(original, "--original"), Site(own, "--copy"), query, Environment.GetEnvironmentVariable(AdoptCompare.OriginalVariable), Environment.GetEnvironmentVariable(AdoptCompare.CopyVariable)) { Values = values };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var asks = new AdoptCompare(copy, definition, sites, http);
        if (load)
        {
            var loaded = asks.LoadAsync().GetAwaiter().GetResult();
            foreach (var l in loaded)
            {
                output.WriteLine($"  {(l.Errors.Count == 0 ? "✔" : "✕")} {l.Entity}: {l.Brought} llevadas{(l.Already > 0 ? $", {l.Already} ya estaban" : string.Empty)}{(l.Errors.Count > 0 ? $", {l.Errors.Count} no" : string.Empty)}");
                foreach (var error in l.Errors.Take(5))
                {
                    output.WriteLine($"      {error}");
                }
            }

            output.WriteLine(loaded.Count == 0 ? "El original no tiene ninguna lista de la que llevar datos." : "En el original no se ha escrito nada.");
            return loaded.Any(l => l.Errors.Count > 0) ? 1 : 0;
        }

        var result = asks.RunAsync().GetAwaiter().GetResult();
        AdoptCopy.Save(root, copy with { Compared = result });
        foreach (var e in result.Endpoints)
        {
            output.WriteLine($"  {(e.State switch { ComparedState.Same => "✔", ComparedState.Different => "✕", ComparedState.Pending => "…", _ => "?" })} {e.Method} {AdoptReport.Shown(e.Route)}: {e.Es}");
            foreach (var d in e.Differences.Take(8))
            {
                output.WriteLine($"      {(d.Row.Length > 0 ? $"{d.Row} · " : string.Empty)}{d.Field}: {d.Original ?? "(nada)"} → {d.Copy ?? "(nada)"}");
            }

            if (e.Differences.Count > 8)
            {
                output.WriteLine($"      … y {e.Differences.Count - 8} más");
            }
        }

        output.WriteLine($"\n{result.Endpoints.Count(e => e.State == ComparedState.Same)} de {result.Endpoints.Count} consultas responden igual. Solo se comparan las lecturas; al original solo se le ha preguntado.");
        return result.Endpoints.Any(e => e.State == ComparedState.Different) ? 1 : 0;
    }
}
