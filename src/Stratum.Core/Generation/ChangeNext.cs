namespace Stratum.Core.Generation;

public enum ChangeNextKind
{
    Proposal,
    Requirements,
    Design,
    ApplyDesign,
    Write,
    Task,
    Test,
    Check,
    Archive,

    /// <summary>Something doesn't build after applying the change (it comes before anything else).</summary>
    Build,
}

/// <summary>The next thing to do in a change: what, in which tab and, when it's a file of yours, which one.</summary>
/// <param name="Tab">The Studio's tab: proposal, req, design, tasks, check.</param>
/// <param name="Path">The file to write, relative to the root.</param>
/// <param name="Key">The requirement it's about (R2).</param>
public sealed record ChangeNext(ChangeNextKind Kind, string Tab, string Text, string English, string? Path = null, string? Key = null)
{
    /// <summary>
    /// One thing only, the first one that isn't done, in the order a change goes: proposal, requirements, design, code,
    /// tests, check, archive. Null when it's archived.
    /// </summary>
    public static ChangeNext? Of(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Archived)
        {
            return null;
        }

        if (change.Status == ChangeStatus.Verified)
        {
            return new(ChangeNextKind.Archive, "check", "Está verificado: archívalo y sus requisitos pasan a la spec viva.", "It's verified: archive it and its requirements go to the living spec.");
        }

        int Holes(string file) => change.Holes.Count(h => h.StartsWith(file, StringComparison.Ordinal));
        if (Holes("propuesta.md") is > 0 and var gaps)
        {
            return new(ChangeNextKind.Proposal, "proposal", $"Completa la propuesta: {Count(gaps, "queda un hueco", "quedan {0} huecos")}.", $"Complete the proposal: {gaps} gap(s) left.");
        }

        if (change.Services.Count == 0)
        {
            return new(ChangeNextKind.Proposal, "proposal", "Di en la propuesta qué servicios toca (**Servicios:**).", "Say in the proposal which services it touches (**Servicios:**).");
        }

        if (Requirements(change) is { } requirement)
        {
            return requirement;
        }

        var steps = ChangeDesign.Steps(change);
        if (steps.Count == 0 && change.Tasks.Count == 0)
        {
            return new(ChangeNextKind.Design, "design", "Haz el diseño: qué datos, acciones y eventos necesitan los requisitos. Si no cambia el modelo, escribe las tareas.",
                "Make the design: which data, actions and events the requirements need. If the model doesn't change, write the tasks.");
        }

        if (ChangeDesign.ToApply(change, steps) is > 0 and var pending)
        {
            var warnings = ChangeDesign.Warnings(change).Count;
            return warnings > 0
                ? new(ChangeNextKind.Design, "design", $"Revisa el diseño antes de aplicarlo: {Count(warnings, "tiene un aviso", "tiene {0} avisos")}.", $"Look at the design before applying it: it has {warnings} warning(s).")
                : new(ChangeNextKind.ApplyDesign, "design", $"Aplica el diseño: {Count(pending, "queda un paso", "quedan {0} pasos")}. Stratum genera el código y te dice qué archivos te tocan.",
                    $"Apply the design: {pending} step(s) left. Stratum generates the code and tells you which files are yours.");
        }

        var left = change.Tasks.Where(t => !t.Done).ToList();
        if (left.FirstOrDefault(t => t.Path is not null) is { } file)
        {
            var files = left.Count(t => t.Path is not null);
            var name = System.IO.Path.GetFileNameWithoutExtension(file.Path!);
            return new(ChangeNextKind.Write, "tasks", $"{Count(files, "Te falta escribir un archivo", "Te faltan {0} archivos por escribir")}: {(files == 1 ? "es" : "empieza por")} {name}.",
                $"{files} file(s) left to write: {(files == 1 ? "it's" : "start with")} {name}.", file.Path, file.Requirement);
        }

        if (left.Count > 0)
        {
            return new(ChangeNextKind.Task, "tasks", $"{Count(left.Count, "Te falta una tarea", "Te faltan {0} tareas")}: «{left[0].Text}».", $"{left.Count} task(s) left: «{left[0].Text}».", Key: left[0].Requirement);
        }

        if (Holes("diseno.md") + Holes("tareas.md") is > 0 and var rest)
        {
            return new(ChangeNextKind.Design, Holes("diseno.md") > 0 ? "design" : "tasks", $"Completa el diseño y las tareas: {Count(rest, "queda un hueco", "quedan {0} huecos")}.", $"Complete the design and the tasks: {rest} gap(s) left.");
        }

        var untested = change.Requirements.SelectMany(r => r.Scenarios.Where(s => s.Test is null).Select(s => (r.Key, s.Title))).ToList();
        if (untested.Count > 0)
        {
            return new(ChangeNextKind.Test, "check", $"{Count(untested.Count, "Falta el test de un escenario", "Faltan los tests de {0} escenarios")}: {(untested.Count == 1 ? "es" : "empieza por")} {untested[0].Key} · «{untested[0].Title}».",
                $"{untested.Count} scenario(s) without a test: start with {untested[0].Key} · «{untested[0].Title}».", Key: untested[0].Key);
        }

        return new(ChangeNextKind.Check, "check", "Está todo escrito: comprueba el cambio, que ejecuta los tests de sus escenarios.", "Everything is written: check the change, which runs the tests of its scenarios.");
    }

    private static ChangeNext? Requirements(SpecChange change)
    {
        ChangeNext At(string text, string english, string? key = null) => new(ChangeNextKind.Requirements, "req", text, english, Key: key);
        if (ChangeRequirements.Problems(change) is [var problem, ..])
        {
            return At($"Arregla los requisitos. {problem.Text} En la lista, «Arreglarlo» lo deja bien escrito.",
                $"Fix the requirements. {problem.Text}", problem.Key);
        }

        var forms = ChangeRequirements.Load(change);
        if (forms.All(f => f.Title.Length == 0))
        {
            return At("Escribe el primer requisito: qué debe hacer el sistema y cuándo.", "Write the first requirement: what the system must do, and when.", forms.FirstOrDefault()?.Key);
        }

        foreach (var form in forms)
        {
            var missing = form.Title.Length == 0 ? ("le falta el título", "it has no title")
                : form.Service is null ? ("no dice de qué servicio es", "it doesn't say its service")
                : form.Free is null && form.Must.Length == 0 ? ("no dice qué debe hacer el sistema", "it doesn't say what the system must do")
                : form.Scenarios.Count == 0 || form.Scenarios.All(s => s.Raw is null && s.Title.Length == 0) ? ("no tiene ningún escenario", "it has no scenario")
                : form.Scenarios.Select(s => s.Missing).FirstOrDefault(m => m is not null) is { } part ? ($"a un escenario le falta {part}", "one of its scenarios isn't complete")
                : default;
            if (missing != default)
            {
                return At($"Completa {form.Key}: {missing.Item1}.", $"Complete {form.Key}: {missing.Item2}.", form.Key);
            }
        }

        return null;
    }

    private static string Count(int count, string one, string many) =>
        count == 1 ? one : string.Format(System.Globalization.CultureInfo.InvariantCulture, many, count);
}
