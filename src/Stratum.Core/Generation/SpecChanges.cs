using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Where a change is in its life. Stored in the "**Estado:**" line of its propuesta.md.</summary>
public enum ChangeStatus
{
    Draft,
    Planned,
    InProgress,
    Implemented,
    Verified,
}

/// <summary>A scenario of a requirement, and the test that says it checks it.</summary>
public sealed record ChangeScenario(string Title, string Body, ScenarioTest? Test);

/// <summary>
/// A requirement of a change ("## R1 · título" in requisitos.md): what the system must do (optionally as "CUANDO …,
/// EL SISTEMA DEBE …"), the service it's about and its scenarios.
/// </summary>
public sealed record ChangeRequirement(string Key, string Title, string? Service, string Statement, IReadOnlyList<ChangeScenario> Scenarios);

/// <summary>The model commands of one service (or of the system: Service null) in diseno.md.</summary>
public sealed record ChangeModelGroup(string? Service, IReadOnlyList<string> Commands);

/// <summary>
/// Something to write by hand (tareas.md): a line of yours, done when you tick it, or one Stratum added when it applied
/// the design ("## Del plan"), done when its file stops being the skeleton Stratum created.
/// </summary>
public sealed record ChangeTask(string Text, string? Requirement, string? Path, bool FromPlan, bool Done);

/// <summary>A finding of the coherence check: Warning blocks archiving, Info doesn't.</summary>
public sealed record ChangeFinding(bool Warning, string File, string Text);

/// <summary>
/// A change of the system (0.86, spec-driven development like OpenSpec, in Stratum's own Spanish format): a folder
/// docs/cambios/ID-slug/ with propuesta.md (why and what), requisitos.md (the requirements with their scenarios),
/// diseno.md (the model commands, per service, plus your decisions) and tareas.md (what Stratum doesn't generate).
/// When it's verified it's archived and its requirements go to the living spec of each service (docs/specs).
/// </summary>
public sealed record SpecChange(
    string Id,
    string Title,
    string Folder,
    string Root,
    ChangeStatus Status,
    bool Archived,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> Holes,
    IReadOnlyList<ChangeRequirement> Requirements,
    IReadOnlyList<ChangeModelGroup> Model,
    IReadOnlyList<ChangeTask> Tasks)
{
    public int TasksDone => Tasks.Count(t => t.Done);

    public IEnumerable<ChangeScenario> Scenarios => Requirements.SelectMany(r => r.Scenarios);

    public int ScenarioCount => Requirements.Sum(r => r.Scenarios.Count);

    public int ScenariosWithTest => Scenarios.Count(s => s.Test is not null);

    public string RelativeFolder => System.IO.Path.GetRelativePath(Root, Folder).Replace('\\', '/');

    /// <summary>The state its contents point to (only a run of its tests makes it verified).</summary>
    public ChangeStatus Suggested =>
        Holes.Count > 0 ? ChangeStatus.Draft
        : Status == ChangeStatus.Verified ? ChangeStatus.Verified
        : TasksDone == 0 && Tasks.Count > 0 ? ChangeStatus.Planned
        : TasksDone < Tasks.Count || ScenariosWithTest < ScenarioCount ? ChangeStatus.InProgress
        : ChangeStatus.Implemented;
}

/// <summary>Reads, creates, checks and archives the changes of a system (docs/cambios).</summary>
public static partial class SpecChanges
{
    public const string Folder = "docs/cambios";
    public const string ArchiveFolder = "docs/cambios/archivo";
    public const string LivingSpecFolder = "docs/specs";
    public const string IdPrefix = "CAM";
    public const string SystemGroup = "sistema";

    public static readonly string[] Files = ["propuesta.md", "requisitos.md", "diseno.md", "tareas.md"];

    /// <summary>The stratum commands that work on one service (they go under ### &lt;servicio&gt;, never ### sistema).</summary>
    private static readonly HashSet<string> ServiceVerbs = new(StringComparer.Ordinal)
    {
        "add", "entity", "relation", "rule", "enum", "messaging", "events", "subscribe", "unsubscribe", "replica",
        "feature", "job", "process", "access", "operation", "scenario", "migration", "spec", "story", "model",
    };

    private static readonly (ChangeStatus Status, string Spanish)[] StatusNames =
    [
        (ChangeStatus.Draft, "borrador"),
        (ChangeStatus.Planned, "planificado"),
        (ChangeStatus.InProgress, "en curso"),
        (ChangeStatus.Implemented, "implementado"),
        (ChangeStatus.Verified, "verificado"),
    ];

    [GeneratedRegex(@"^[ \t]*#\s+(?<id>[A-Z]{2,4}-\d{2,3})\s*·\s*(?<title>.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"^[ \t]*\*\*Estado:\*\*\s*(?<value>[^\r\n]*)$", RegexOptions.Multiline)]
    private static partial Regex StatusLine();

    [GeneratedRegex(@"^[ \t]*\*\*Servicios?:\*\*\s*(?<value>[^\r\n]*)$", RegexOptions.Multiline)]
    private static partial Regex ServicesLine();

    [GeneratedRegex(@"^\s*##\s+(?<key>R\d+)\s*·\s*(?<title>.+?)\s*$")]
    private static partial Regex RequirementHeading();

    [GeneratedRegex(@"^\s*[-*]\s+\[(?<mark>[ xX])\]\s+(?<text>.+?)\s*$")]
    private static partial Regex Checkbox();

    [GeneratedRegex(@"`(?<path>[^`\s]+\.cs)`")]
    private static partial Regex CodePath();

    [GeneratedRegex(@"^(?<key>R\d+)\s*·\s*")]
    private static partial Regex TaskRequirement();

    [GeneratedRegex(@"_\([^)\n]*\)_")]
    private static partial Regex ItalicHole();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotSlug();

    [GeneratedRegex(@"^(?<id>[A-Z]{2,4})-(?<n>\d{2,3})")]
    private static partial Regex FolderId();

    public static string Name(ChangeStatus status) => StatusNames.First(s => s.Status == status).Spanish;

    public static ChangeStatus? ParseStatus(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var wanted = text.Trim().Replace('_', ' ').Replace('-', ' ');
        foreach (var (status, spanish) in StatusNames)
        {
            if (string.Equals(wanted, spanish, StringComparison.OrdinalIgnoreCase)
                || string.Equals(wanted.Replace(" ", string.Empty, StringComparison.Ordinal), status.ToString(), StringComparison.OrdinalIgnoreCase)
                || (wanted.Length > 1 && string.Equals(wanted[..^1] + "o", spanish, StringComparison.OrdinalIgnoreCase)))   // planificada → planificado
            {
                return status;
            }
        }

        return null;
    }

    /// <summary>The services of the system in <paramref name="root"/> (or the service itself): folder → definition.</summary>
    public static IReadOnlyList<AspireService> Services(string root)
    {
        var full = Path.GetFullPath(root);
        return ServiceGenerator.FindDefinition(full) is not null
            ? [new AspireService(".", ServicePlanner.Load(full))]
            : AspireGenerator.Discover(full);
    }

    /// <summary>The changes in progress (and with <paramref name="archived"/>, the archived ones too), by id.</summary>
    public static IReadOnlyList<SpecChange> List(string root, bool archived = false)
    {
        var full = Path.GetFullPath(root);
        var services = Services(full);
        var tests = new Dictionary<string, IReadOnlyDictionary<string, ScenarioTest>>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SpecChange>();
        foreach (var (folder, isArchived) in Folders(full, archived))
        {
            if (Read(folder, full, isArchived, services, tests) is { } change)
            {
                result.Add(change);
            }
        }

        return [.. result.OrderBy(c => c.Archived).ThenBy(c => c.Id, StringComparer.Ordinal)];
    }

    /// <summary>A change by id ("CAM-03"), in progress or archived.</summary>
    public static SpecChange Find(string root, string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return List(root, archived: true).FirstOrDefault(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new StratumException($"No hay ningún cambio {id}. Los cambios están en {Folder}/ del sistema (stratum change list).");
    }

    /// <summary>
    /// A new change: its folder with the four files to fill in. With <paramref name="services"/> it starts with those
    /// services (the folder or the name of each; a service that doesn't exist yet is one the change creates).
    /// </summary>
    /// <returns>The folder, relative to the root.</returns>
    public static string Create(string root, string title, IReadOnlyList<string>? services = null, string? why = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new StratumException("El cambio necesita un título: stratum change new \"Reservar y pagar una pista\".");
        }

        var full = Path.GetFullPath(root);
        var id = $"{IdPrefix}-{NextNumber(full):00}";
#pragma warning disable CA1308 // a folder name, in lower case
        var slug = NotSlug().Replace(UserStories.Fold(title).ToLowerInvariant(), "-").Trim('-');
#pragma warning restore CA1308
        var name = $"{id}-{(slug.Length == 0 ? "cambio" : slug[..Math.Min(slug.Length, 48)].TrimEnd('-'))}";
        var folder = Path.Combine(full, Folder, name);
        Directory.CreateDirectory(folder);
        var known = Services(full);
        var list = (services ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var first = list.FirstOrDefault() ?? (known.Count == 1 ? ServiceName(known[0]) : null);
        File.WriteAllText(Path.Combine(folder, "propuesta.md"), ProposalTemplate(id, title.Trim(), list, why));
        File.WriteAllText(Path.Combine(folder, "requisitos.md"), RequirementsTemplate(id, first));
        File.WriteAllText(Path.Combine(folder, "diseno.md"), DesignTemplate(id, list, known, full));
        File.WriteAllText(Path.Combine(folder, "tareas.md"), TasksTemplate(id));
        return $"{Folder}/{name}";
    }

    /// <summary>Changes the "**Estado:**" line of propuesta.md.</summary>
    public static void SetStatus(SpecChange change, ChangeStatus status)
    {
        ArgumentNullException.ThrowIfNull(change);
        var file = Path.Combine(change.Folder, "propuesta.md");
        var text = File.Exists(file) ? File.ReadAllText(file) : $"# {change.Id} · {change.Title}\n";
        var line = $"**Estado:** {Name(status)}";
        var updated = StatusLine().IsMatch(text)
            ? StatusLine().Replace(text, line, 1)
            : Heading().Replace(text, m => $"{m.Value}\n\n{line}", 1);
        File.WriteAllText(file, updated);
    }

    /// <summary>Ticks (or unticks) a task of yours in tareas.md, by its text.</summary>
    public static bool SetTask(SpecChange change, string text, bool done)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(text);
        var file = Path.Combine(change.Folder, "tareas.md");
        if (!File.Exists(file))
        {
            return false;
        }

        var lines = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (Checkbox().Match(lines[i]) is { Success: true } m && string.Equals(m.Groups["text"].Value, text.Trim(), StringComparison.Ordinal))
            {
                var mark = m.Groups["mark"];
                lines[i] = lines[i][..mark.Index] + (done ? "x" : " ") + lines[i][(mark.Index + mark.Length)..];
                File.WriteAllText(file, string.Join('\n', lines));
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The folder of a service named in a change (its folder or its name, any case), relative to the root; null when the
    /// system doesn't have it (yet).
    /// </summary>
    public static AspireService? ResolveService(IReadOnlyList<AspireService> services, string? name)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(name))
        {
            return services.Count == 1 ? services[0] : null;
        }

        var wanted = name.Trim();
        return services.FirstOrDefault(s => string.Equals(ServiceName(s), wanted, StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(s.Definition.Service.Name, wanted, StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(s.RelativeDirectory.Replace('\\', '/').TrimEnd('/'), wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The short name of a service in a change: its folder ("bookings"), or its name for a single service.</summary>
    public static string ServiceName(AspireService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var folder = service.RelativeDirectory.Replace('\\', '/').TrimEnd('/');
        return folder is "." or "" ? service.Definition.Service.Name : folder.Split('/')[^1];
    }

    /// <summary>
    /// The files of yours in the services that are still the skeleton Stratum created (an operation's rule, a handler that
    /// only logs, a job with its TODO), relative to the root. Compared before and after applying a design, they're the
    /// tasks the design adds.
    /// </summary>
    public static IReadOnlySet<string> Skeletons(string root)
    {
        var full = Path.GetFullPath(root);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in Services(full))
        {
            var src = Path.Combine(full, service.RelativeDirectory, "src");
            if (!Directory.Exists(src))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".g.cs", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!UserStories.Implemented(file, invariants: false))
                {
                    result.Add(Path.GetRelativePath(full, file).Replace('\\', '/'));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The files with the rule of an action (Booking.MarkRefunded.cs) whose action isn't in the model: they implement a
    /// partial method nobody declares, so the service doesn't compile. Relative to the root.
    /// </summary>
    public static IReadOnlyList<(string Path, string Entity, string Action)> StaleRules(string root)
    {
        var full = Path.GetFullPath(root);
        var result = new List<(string, string, string)>();
        foreach (var service in Services(full))
        {
            var src = Path.Combine(full, service.RelativeDirectory, "src");
            if (!Directory.Exists(src))
            {
                continue;
            }

            foreach (var entity in service.Definition.Entities)
            {
                var actions = (entity.Operations ?? []).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var file in Directory.EnumerateFiles(src, $"{entity.Name}.*.cs", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(file)[(entity.Name.Length + 1)..];
                    if (name.Contains('.', StringComparison.Ordinal) || name == "g" || actions.Contains(name)
                        || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // Only Stratum's: a partial method with its name. Any other file of yours called like that is yours.
                    if (File.ReadAllText(file).Contains($"public partial void {name}(", StringComparison.Ordinal))
                    {
                        result.Add((Path.GetRelativePath(full, file).Replace('\\', '/'), entity.Name, name));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Adds the files the design created to "## Del plan" of tareas.md (the ones not there yet).</summary>
    /// <returns>How many it added.</returns>
    public static int AddPlanTasks(SpecChange change, IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(files);
        var known = change.Tasks.Where(t => t.Path is not null).Select(t => t.Path!).ToHashSet(StringComparer.Ordinal);
        var added = files.Where(f => !known.Contains(f)).Order(StringComparer.Ordinal).ToList();
        if (added.Count == 0)
        {
            return 0;
        }

        var file = Path.Combine(change.Folder, "tareas.md");
        var text = File.Exists(file) ? File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() : $"# Tareas · {change.Id}";
        var builder = new StringBuilder(text).Append('\n');
        if (!text.Contains("\n## Del plan", StringComparison.Ordinal))
        {
            builder.Append("\n## Del plan\n\n> Las añade Stratum al aplicar el diseño: cada una está hecha cuando su archivo deja de ser el esqueleto.\n> Pon delante el requisito que cumple (R1 · …) si quieres verlo enlazado.\n\n");
        }

        foreach (var path in added)
        {
            builder.Append(CultureInfo.InvariantCulture, $"- [ ] {TaskText(path)} `{path}`\n");
        }

        File.WriteAllText(file, builder.ToString());
        return added.Count;
    }

    /// <summary>
    /// The coherence check (no AI): holes, requirements without scenarios, scenarios without a test, services that don't
    /// exist (and that no "stratum new" of the design creates), tasks that name a requirement that isn't there.
    /// </summary>
    public static IReadOnlyList<ChangeFinding> Analyze(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var findings = new List<ChangeFinding>();
        var services = Services(change.Root);
        var created = change.Model.SelectMany(g => g.Commands)
            .Select(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(w => w.Length > 2 && w[1] == "new")
            .SelectMany(w => new[] { w[2], OutputOf(w) ?? w[2] })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var hole in change.Holes)
        {
            findings.Add(new ChangeFinding(true, "", $"Hueco por completar: {hole}"));
        }

        foreach (var service in change.Services.Where(s => ResolveService(services, s) is null && !created.Contains(s)))
        {
            findings.Add(new ChangeFinding(true, "propuesta.md", $"El servicio {service} no existe en el sistema y el diseño no lo crea (stratum new …)."));
        }

        if (change.Requirements.Count == 0)
        {
            findings.Add(new ChangeFinding(true, "requisitos.md", "Ningún requisito todavía (## R1 · título)."));
        }

        foreach (var requirement in change.Requirements)
        {
            if (requirement.Scenarios.Count == 0)
            {
                findings.Add(new ChangeFinding(true, "requisitos.md", $"{requirement.Key} sin escenario: añade al menos uno."));
            }

            if (requirement.Service is { } service && ResolveService(services, service) is null && !created.Contains(service))
            {
                findings.Add(new ChangeFinding(true, "requisitos.md", $"{requirement.Key} es del servicio {service}, que no existe."));
            }
            else if (requirement.Service is null && services.Count > 1)
            {
                findings.Add(new ChangeFinding(true, "requisitos.md", $"{requirement.Key} no dice de qué servicio es (**Servicio:** …)."));
            }

            foreach (var scenario in requirement.Scenarios.Where(s => s.Test is null))
            {
                findings.Add(new ChangeFinding(false, "requisitos.md", $"{requirement.Key} · «{scenario.Title}» sin test: [Trait(\"Escenario\", \"{change.Id} · {scenario.Title}\")]"));
            }

            if (change.Tasks.Count > 0 && change.Tasks.All(t => t.Requirement != requirement.Key))
            {
                findings.Add(new ChangeFinding(false, "tareas.md", $"Ninguna tarea dice que cumple {requirement.Key}."));
            }
        }

        foreach (var (_, text) in ChangeRequirements.Problems(change))
        {
            findings.Add(new ChangeFinding(true, "requisitos.md", text));
        }

        // The design (0.92): commands Stratum doesn't see, states nothing leads to, names with a slip.
        foreach (var warning in ChangeDesign.Warnings(change))
        {
            findings.Add(new ChangeFinding(true, "diseno.md", (warning.Index is { } step ? $"Diseño, paso {step + 1}: " : string.Empty) + warning.Text));
        }

        // The rule of an action that isn't in the model any more: the service doesn't compile (CS0759).
        foreach (var (path, entity, action) in StaleRules(change.Root))
        {
            findings.Add(new ChangeFinding(true, "tareas.md", $"{path} tiene la regla de {entity}.{action}, pero {entity} no tiene ya esa acción: el servicio no compila. Bórralo (o vuelve a añadir la acción)."));
        }

        // A service's command under ### sistema: it would run on the system's folder, which isn't a service.
        foreach (var command in change.Model.Where(g => g.Service is null).SelectMany(g => g.Commands))
        {
            var verb = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? string.Empty;
            if (ServiceVerbs.Contains(verb))
            {
                findings.Add(new ChangeFinding(true, "diseno.md",
                    $"«{command}» es de un servicio y está bajo ### {SystemGroup}: ponlo bajo ### <servicio> (bajo ### {SystemGroup} solo va lo del sistema, como stratum new)."));
            }
        }

        // Headings with spaces in front: Stratum reads them, but other Markdown tools may not (4 or more: code).
        foreach (var file in Files)
        {
            var path = Path.Combine(change.Folder, file);
            if (!File.Exists(path))
            {
                continue;
            }

            var fence = false;
            foreach (var line in File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    fence = !fence;
                }
                else if (!fence && line.Length > 0 && char.IsWhiteSpace(line[0]) && line.TrimStart().StartsWith('#'))
                {
                    findings.Add(new ChangeFinding(false, file, $"Título con espacios delante: «{line.Trim()}». Stratum lo lee, pero quítalos: en Markdown, con 4 o más es código."));
                }
            }
        }

        var keys = change.Requirements.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var task in change.Tasks.Where(t => t.Requirement is not null && !keys.Contains(t.Requirement)))
        {
            findings.Add(new ChangeFinding(true, "tareas.md", $"La tarea «{task.Text}» habla de {task.Requirement}, que no está en requisitos.md."));
        }

        foreach (var task in change.Tasks.Where(t => t.Path is not null && !File.Exists(Path.Combine(change.Root, t.Path))))
        {
            findings.Add(new ChangeFinding(false, "tareas.md", $"{task.Path} no existe (todavía)."));
        }

        return findings;
    }

    /// <summary>
    /// Runs the tests of the change's scenarios (per service, with dotnet test) and says how each one went.
    /// </summary>
    public static IReadOnlyList<(ChangeRequirement Requirement, ScenarioResult Result)> Check(SpecChange change, out string output, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        var services = Services(change.Root);
        var log = new StringBuilder();
        var results = new List<(ChangeRequirement, ScenarioResult)>();
        foreach (var group in change.Requirements.GroupBy(r => ResolveService(services, r.Service)?.RelativeDirectory))
        {
            if (group.Key is null)
            {
                results.AddRange(group.SelectMany(r => r.Scenarios.Select(s => (r, new ScenarioResult(s.Title, (bool?)null, "su servicio no existe (todavía)")))));
                continue;
            }

            var directory = Path.GetFullPath(Path.Combine(change.Root, group.Key));
            var requirements = group.ToList();
            var scenarios = requirements.SelectMany(r => r.Scenarios)
                .Select(s => new StoryScenario(s.Title, s.Test is null ? ScenarioCoverage.Missing : ScenarioCoverage.Test, s.Test))
                .ToList();
            var story = new UserStory(change.Id, change.Title, group.Key, directory, Path.Combine(change.Folder, "requisitos.md"),
                StoryStatus.InProgress, null, [], [], scenarios, [], []);
            var check = UserStories.Check(story, timeout);
            log.AppendLine(check.Output);
            var index = 0;
            foreach (var requirement in requirements)
            {
                foreach (var _ in requirement.Scenarios)
                {
                    results.Add((requirement, check.Results[index++]));
                }
            }
        }

        output = log.ToString().Trim();
        return results;
    }

    /// <summary>
    /// What's missing for the change to be verified (and archived), in words: gaps, tasks left, scenarios without a test
    /// or not run yet. Empty when it's verified already.
    /// </summary>
    public static IReadOnlyList<string> Missing(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Archived || change.Status == ChangeStatus.Verified)
        {
            return [];
        }

        var missing = new List<string>();
        if (change.Holes.Count > 0)
        {
            missing.Add($"{change.Holes.Count} hueco(s) «por completar»");
        }

        if (change.Requirements.Count == 0)
        {
            missing.Add("ningún requisito");
        }

        if (change.Requirements.Any(r => r.Scenarios.Count == 0))
        {
            missing.Add($"{change.Requirements.Count(r => r.Scenarios.Count == 0)} requisito(s) sin escenario");
        }

        if (change.TasksDone < change.Tasks.Count)
        {
            missing.Add($"{change.Tasks.Count - change.TasksDone} tarea(s) por hacer");
        }

        if (change.ScenariosWithTest < change.ScenarioCount)
        {
            missing.Add($"{change.ScenarioCount - change.ScenariosWithTest} escenario(s) sin test");
        }

        missing.Add(missing.Count == 0
            ? "ejecutar sus tests: Comprobar el cambio (stratum change check --run)"
            : "y después, ejecutar sus tests: Comprobar el cambio");
        return missing;
    }

    /// <summary>Whether a run of its tests verifies the change: nothing to complete, every task done, every scenario green.</summary>
    public static bool Verifies(SpecChange change, IReadOnlyList<(ChangeRequirement Requirement, ScenarioResult Result)> results)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(results);
        return change.Holes.Count == 0 && change.TasksDone == change.Tasks.Count && change.Requirements.Count > 0
               && results.Count == change.ScenarioCount && results.All(r => r.Result.Passed is true);
    }

    /// <summary>
    /// Archives a verified change: each requirement goes to the living spec of its service (docs/specs/servicio.md),
    /// replacing one with the same title, and the folder moves to docs/cambios/archivo/fecha-ID-slug.
    /// </summary>
    /// <returns>The living specs it wrote and the new folder, relative to the root.</returns>
    public static (IReadOnlyList<string> Specs, string Folder) Archive(SpecChange change, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Archived)
        {
            throw new StratumException($"{change.Id} ya está archivado ({change.RelativeFolder}).");
        }

        var services = Services(change.Root);
        var specs = new List<string>();
        foreach (var group in change.Requirements.GroupBy(r => ResolveService(services, r.Service) is { } s ? ServiceName(s) : r.Service ?? "sistema", StringComparer.OrdinalIgnoreCase))
        {
            var relative = $"{LivingSpecFolder}/{group.Key}.md";
            var file = Path.Combine(change.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var text = File.Exists(file)
                ? File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal)
                : $"# Spec viva · {group.Key}\n\n> Lo que el servicio hace hoy. Stratum añade aquí los requisitos de cada cambio al archivarlo\n> (stratum change archive); un requisito con el mismo título sustituye al anterior.\n";
            foreach (var requirement in group)
            {
                text = Merge(text, requirement, change.Id, today);
            }

            File.WriteAllText(file, text.TrimEnd() + "\n");
            specs.Add(relative);
        }

        var name = $"{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}-{Path.GetFileName(change.Folder)}";
        var target = Path.Combine(change.Root, ArchiveFolder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(change.Folder, target);
        ChangeUndo.Forget(change);
        return (specs, $"{ArchiveFolder}/{name}");
    }

    /// <summary>The living specs of the system (docs/specs/*.md), relative to the root.</summary>
    public static IReadOnlyList<string> LivingSpecs(string root)
    {
        var folder = Path.Combine(Path.GetFullPath(root), LivingSpecFolder);
        return Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*.md").Order(StringComparer.Ordinal).Select(f => $"{LivingSpecFolder}/{Path.GetFileName(f)}")]
            : [];
    }

    /// <summary>The design of a change from its requirements (0.91): spec_change_design checks it on a copy and adds it.</summary>
    public const string ProposeDesignInstructions = """
        Propón el diseño de un cambio de docs/cambios a partir de sus requisitos. Solo el diseño: no apliques el plan ni escribas código.
        0. Lee las reglas de arquitectura del sistema con architecture_rules: el diseño no puede romperlas. Si un requisito
           lo pide, dímelo como pregunta; no las cambies tú.
        1. Lee el cambio con spec_change_get (propuesta, requisitos con sus escenarios, el diseño que ya tenga) y el modelo
           de cada servicio tal como lo deja ese diseño con spec_change_model. Para el sistema entero, list_services y event_map.
        2. Por cada requisito, piensa qué necesita en el modelo: datos nuevos, una lista de valores, un valor compuesto, una
           acción con sus estados, un evento que otro servicio escucha, una copia de datos de otro servicio, una regla de un
           dato, o un servicio nuevo. Reutiliza lo que ya existe; no rehagas lo que el diseño ya tiene. La lógica de los
           handlers y las reglas entre entidades no son comandos: van a las decisiones.
        3. Comprueba la propuesta con spec_change_design (sin apply): cada paso con su servicio, el comando y por qué (el
           requisito que lo pide). Corrige los ✕ y vuelve a comprobar hasta que todos sean ✓.
        4. Enséñamela en palabras, requisito por requisito, con las decisiones (qué hace cada handler, qué descartaste) y lo
           que no tengas claro como preguntas. Cuando la apruebe, añádela con spec_change_design y apply (en el Studio, el
           botón «Aplicar» lo hace). Mi sistema no cambia hasta que aplique el plan del cambio.
        Cambio:
        """;

    /// <summary>The prompt to propose a change's design with an assistant of yours (Claude Code with your account) and Stratum's MCP.</summary>
    public static string ProposeDesignPrompt(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return ProposeDesignInstructions + $"\n{change.Id} · {change.Title} ({change.RelativeFolder})";
    }

    /// <summary>
    /// The prompt to implement a change with an assistant of yours (Claude Code, Copilot…) that has Stratum's MCP server.
    /// </summary>
    public static string Prompt(SpecChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return $"""
            Implementa el cambio {change.Id} · {change.Title} de Stratum ({change.RelativeFolder}).
            1. Lee propuesta.md, requisitos.md, diseno.md y tareas.md (o spec_change_get del MCP de Stratum), y las reglas de
               arquitectura del sistema (stratum.rules.json o architecture_rules): no las rompas ni las cambies.
            2. Si el diseño tiene comandos sin aplicar, aplícalos con spec_change_plan (apply) y no edites los .g.cs.
            3. Haz las tareas pendientes de tareas.md en los archivos que nombran y márcalas con spec_change_task al terminarlas.
            4. Escribe un test por escenario con [Trait("Escenario", "{change.Id} · <título del escenario>")].
            5. Comprueba con spec_change_check (run) hasta que todos los escenarios pasen.
            """;
    }

    /// <summary>
    /// The prompt for the tests of the scenarios that don't have one (0.95): for the Studio's assistant, or for an
    /// assistant of yours (Claude Code, Copilot…) with Stratum's MCP server.
    /// </summary>
    public static string TestsPrompt(SpecChange change, bool studio)
    {
        ArgumentNullException.ThrowIfNull(change);
        var services = Services(change.Root);
        var files = change.Requirements.Where(r => r.Service is not null && r.Scenarios.Any(s => s.Test is null))
            .Select(r => ResolveService(services, r.Service!)).OfType<AspireService>().DistinctBy(s => s.RelativeDirectory)
            .Select(s => $"{s.RelativeDirectory}/{ScenarioTestWriter.PathOf(change, s.Definition)}");
        var missing = change.Requirements.SelectMany(r => r.Scenarios.Where(s => s.Test is null).Select(s => $"   - {r.Key} · {s.Title}"));
        return $"""
            Escribe los tests que faltan del cambio {change.Id} · {change.Title} de Stratum. No cambies nada más.
            1. Lee sus requisitos con spec_change_get, y el código que cumple cada uno (handlers, reglas, endpoints).
            2. Si hay tests de otro cambio (tests/*/Changes/Cam*Tests.cs), sigue su estilo: ApiFactory, el evento entregado al handler y el guardado después.
            3. Un test por escenario, con [Trait("Escenario", "{change.Id} · <título exacto del escenario>")], en:
            {string.Join('\n', files.Select(f => "   - " + f))}
               Faltan:
            {string.Join('\n', missing)}
            4. Cada test comprueba lo que dice su «Entonces». No cambies los *.g.cs, ni un handler o una regla para que un test pase: si algo no cumple el requisito, dilo.
            5. {(studio ? "Enséñame cada archivo con propose_file; yo lo guardo y compruebo el cambio." : "Compruébalo con spec_change_check (run) y enséñame el resultado.")}
            """;
    }

    /// <summary>The prompt for a file of the change that is still to be written (a handler, a rule).</summary>
    public static string FilePrompt(SpecChange change, ChangeTask task, bool studio)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(task);
        return $"""
            Escribe {task.Path} del cambio {change.Id} · {change.Title} de Stratum{(task.Requirement is null ? string.Empty : $" (cumple {task.Requirement})")}.
            Lee antes sus requisitos con spec_change_get, el esqueleto que hay en ese archivo y los que se le parecen, y sigue su estilo.
            Si necesita una consulta nueva del repositorio, añádela también. No cambies los *.g.cs. Si el requisito no aclara algo, pregúntamelo.
            {(studio ? "Enséñame cada archivo con propose_file; yo lo guardo." : "Al terminar, compila el servicio.")}
            """;
    }

    private static string Merge(string spec, ChangeRequirement requirement, string id, DateOnly today)
    {
        var block = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"## {requirement.Title}\n\n")
            .Append(CultureInfo.InvariantCulture, $"_Origen: {id} ({today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})_\n\n");
        if (requirement.Statement.Length > 0)
        {
            block.Append(requirement.Statement).Append("\n\n");
        }

        foreach (var scenario in requirement.Scenarios)
        {
            var steps = scenario.Body.TrimEnd().Split('\n');
            block.Append("```gherkin\n").Append(steps[0]).Append('\n');
            foreach (var step in steps.Skip(1))
            {
                block.Append("  ").Append(step).Append('\n');
            }

            block.Append("```\n\n");
        }

        var lines = spec.Split('\n').ToList();
        var start = lines.FindIndex(l => string.Equals(l.Trim(), $"## {requirement.Title}", StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            return spec.TrimEnd() + "\n\n" + block.ToString().TrimEnd() + "\n";
        }

        var end = lines.FindIndex(start + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
        if (end < 0)
        {
            end = lines.Count;
        }

        lines.RemoveRange(start, end - start);
        lines.InsertRange(start, (block.ToString().TrimEnd() + "\n").Split('\n'));
        return string.Join('\n', lines);
    }

    private static IEnumerable<(string Folder, bool Archived)> Folders(string root, bool archived)
    {
        var folder = Path.Combine(root, Folder);
        if (Directory.Exists(folder))
        {
            foreach (var child in Directory.EnumerateDirectories(folder).Where(d => FolderId().IsMatch(Path.GetFileName(d))).Order(StringComparer.Ordinal))
            {
                yield return (child, false);
            }
        }

        var archive = Path.Combine(root, ArchiveFolder);
        if (archived && Directory.Exists(archive))
        {
            foreach (var child in Directory.EnumerateDirectories(archive).Order(StringComparer.Ordinal))
            {
                yield return (child, true);
            }
        }
    }

    private static int NextNumber(string root)
    {
        var numbers = Folders(root, archived: true)
            .Select(f => Path.GetFileName(f.Folder))
            .Select(n => n.Length > 11 && char.IsDigit(n[0]) ? n[11..] : n)   // archivo/2026-12-19-CAM-03-…
            .Select(n => FolderId().Match(n))
            .Where(m => m.Success && m.Groups["id"].Value == IdPrefix)
            .Select(m => int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture))
            .ToList();
        return numbers.Count == 0 ? 1 : numbers.Max() + 1;
    }

    private static SpecChange? Read(string folder, string root, bool archived, IReadOnlyList<AspireService> services,
        Dictionary<string, IReadOnlyDictionary<string, ScenarioTest>> testsByService)
    {
        string Text(string name) => File.Exists(Path.Combine(folder, name))
            ? File.ReadAllText(Path.Combine(folder, name)).Replace("\r\n", "\n", StringComparison.Ordinal)
            : string.Empty;

        var proposal = Text("propuesta.md");
        if (Heading().Match(proposal) is not { Success: true } heading)
        {
            return null;
        }

        var id = heading.Groups["id"].Value;
        var status = StatusLine().Match(proposal) is { Success: true } line && ParseStatus(line.Groups["value"].Value) is { } read ? read : ChangeStatus.Draft;
        var listed = ServicesLine().Match(proposal) is { Success: true } s
            ? ItalicHole().Replace(s.Groups["value"].Value, string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)   // a hole can hold commas
                .Where(n => !n.StartsWith('_') && n != "…").ToList()
            : [];

        IReadOnlyDictionary<string, ScenarioTest> Tests(string? service)
        {
            if (ResolveService(services, service) is not { } found)
            {
                return new Dictionary<string, ScenarioTest>();
            }

            if (!testsByService.TryGetValue(found.RelativeDirectory, out var tests))
            {
                tests = UserStories.ScenarioTests(Path.GetFullPath(Path.Combine(root, found.RelativeDirectory)));
                testsByService[found.RelativeDirectory] = tests;
            }

            return tests;
        }

        var requirements = Requirements(Text("requisitos.md"), id, Tests);
        var model = Model(Text("diseno.md"));
        var tasks = Tasks(Text("tareas.md"), root);
        var holes = Files.SelectMany(f => Text(f).Split('\n')
                .Where(l => !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('>'))   // headings and notes, with spaces in front too
                .Where(l => l.Contains("por completar", StringComparison.OrdinalIgnoreCase) || ItalicHole().IsMatch(l))
                .Select(l => $"{f}: {l.Trim()}"))
            .ToList();
        var allServices = listed
            .Concat(requirements.Select(r => r.Service).OfType<string>())
            .Concat(model.Select(g => g.Service).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new SpecChange(id, heading.Groups["title"].Value, folder, root, status, archived, allServices, holes, requirements, model, tasks);
    }

    private static List<ChangeRequirement> Requirements(string text, string id, Func<string?, IReadOnlyDictionary<string, ScenarioTest>> tests)
    {
        var result = new List<ChangeRequirement>();
        var lines = text.Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            if (RequirementHeading().Match(lines[i]) is not { Success: true } heading)
            {
                i++;
                continue;
            }

            var body = new List<string>();
            for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith("## ", StringComparison.Ordinal); i++)
            {
                body.Add(lines[i]);
            }

            string? service = null;
            var statement = new StringBuilder();
            var inFence = false;
            foreach (var line in body)
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                {
                    continue;
                }

                if (ServicesLine().Match(line) is { Success: true } s)
                {
                    var value = s.Groups["value"].Value.Trim();
                    service = value.Trim('_', '…').Trim() is { Length: > 0 } v && !value.Contains("por completar", StringComparison.OrdinalIgnoreCase) ? v : null;
                }
                else if (line.Trim().Length > 0 && !line.TrimStart().StartsWith('>'))
                {
                    statement.Append(statement.Length > 0 ? " " : string.Empty).Append(line.Trim());
                }
            }

            var serviceTests = tests(service);
            var scenarios = UserStories.ScenarioBlocks(string.Join('\n', body))
                .Where(b => !b.Title.Contains("por completar", StringComparison.OrdinalIgnoreCase))
                .Select(b => new ChangeScenario(b.Title, b.Body, serviceTests.TryGetValue(UserStories.Key(id, b.Title), out var test) ? test : null))
                .ToList();
            result.Add(new ChangeRequirement(heading.Groups["key"].Value, heading.Groups["title"].Value, service, statement.ToString(), scenarios));
        }

        return result;
    }

    private static List<ChangeModelGroup> Model(string text)
    {
        var groups = new List<(string? Service, List<string> Commands)>();
        var inside = false;
        var startsGroup = true;
        string? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inside = string.Equals(line[3..].Trim(), "Modelo", StringComparison.OrdinalIgnoreCase);
                current = null;
                continue;
            }

            if (!inside)
            {
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var name = line[4..].Trim();
                current = string.Equals(name, SystemGroup, StringComparison.OrdinalIgnoreCase) ? null : name;
                startsGroup = true;
                continue;
            }

            var command = line.TrimStart('-', '*').Trim().Trim('`').Trim();
            if (!command.StartsWith("stratum ", StringComparison.Ordinal))
            {
                continue;
            }

            // Each heading is a group of its own, in its place: a service can come back further down (### bookings
            // again, to subscribe to a service the change creates in between) and its commands run then, not before.
            if (startsGroup || groups.Count == 0)
            {
                groups.Add((current, []));
                startsGroup = false;
            }

            groups[^1].Commands.Add(command);
        }

        return [.. groups.Select(g => new ChangeModelGroup(g.Service, g.Commands))];
    }

    private static List<ChangeTask> Tasks(string text, string root)
    {
        var result = new List<ChangeTask>();
        var fromPlan = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith("## ", StringComparison.Ordinal))
            {
                fromPlan = string.Equals(line.TrimStart()[3..].Trim(), "Del plan", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (Checkbox().Match(line) is not { Success: true } m || m.Groups["text"].Value.Trim().Trim('_', '…', '.', ' ').Length == 0)
            {
                continue;
            }

            var content = m.Groups["text"].Value;
            var path = CodePath().Match(content) is { Success: true } p ? p.Groups["path"].Value : null;
            var requirement = TaskRequirement().Match(content) is { Success: true } r ? r.Groups["key"].Value : null;
            var ticked = m.Groups["mark"].Value is "x" or "X";
            var done = fromPlan && path is not null
                ? ticked || UserStories.Implemented(Path.Combine(root, path), invariants: false)
                : ticked;
            result.Add(new ChangeTask(content, requirement, path, fromPlan, done));
        }

        return result;
    }

    /// <summary>The -o / --output of a command line, if it has one.</summary>
    public static string? OutputOf(string[] words)
    {
        for (var i = 0; i < words.Length - 1; i++)
        {
            if (words[i] is "-o" or "--output")
            {
                return words[i + 1];
            }
        }

        return null;
    }

    private static string TaskText(string relative)
    {
        var name = Path.GetFileNameWithoutExtension(relative);
        return name.EndsWith("Handler", StringComparison.Ordinal) ? $"Qué hace el handler {name}"
            : name.EndsWith("Job", StringComparison.Ordinal) ? $"Qué hace la tarea {name}"
            : name.Contains('.', StringComparison.Ordinal) ? $"La regla de {name.Replace('.', ' ')}"
            : $"El código de {Path.GetFileName(relative)}";
    }

    private static string ProposalTemplate(string id, string title, IReadOnlyList<string> services, string? why) =>
        $$"""
        # {{id}} · {{title}}

        **Estado:** borrador
        **Servicios:** {{(services.Count > 0 ? string.Join(", ", services) : "_(por completar: los servicios que toca, o uno nuevo)_")}}

        > Un cambio del sistema: por qué y qué cambia. Los requisitos van en requisitos.md, el modelo y las decisiones en
        > diseno.md, y lo que hay que escribir a mano en tareas.md. Al verificarlo (stratum change check {{id}} --run) se
        > archiva y sus requisitos pasan a la spec viva de cada servicio (docs/specs).

        ## Por qué

        {{(string.IsNullOrWhiteSpace(why) ? "_(por completar)_" : why.Trim())}}

        ## Qué cambia

        - _(por completar)_

        """;

    private static string RequirementsTemplate(string id, string? service) =>
        $$"""
        # Requisitos · {{id}}

        > Un requisito por sección (## R1 · título), del servicio que lo cumple. Escríbelo como prefieras; si quieres,
        > con la forma CUANDO …, EL SISTEMA DEBE … Cada requisito necesita al menos un escenario, y cada escenario un
        > test con [Trait("Escenario", "{{id}} · <título del escenario>")].

        ## R1 · _(por completar)_

        **Servicio:** {{service ?? "_(por completar)_"}}

        CUANDO _(por completar)_, EL SISTEMA DEBE _(por completar)_.

        ```gherkin
        Escenario: _(por completar)_
          Dado …
          Cuando …
          Entonces …
        ```

        """;

    private static string DesignTemplate(string id, IReadOnlyList<string> services, IReadOnlyList<AspireService> known, string root)
    {
        var builder = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"# Diseño · {id}\n\n")
            .Append("## Modelo\n\n")
            .Append("> Lo que el cambio necesita en el modelo. En el Studio (Cambios › Diseño) se añade con formularios, sin escribir\n")
            .Append("> comandos; aquí queda como comandos de Stratum, bajo el servicio que tocan (### carpeta), en el orden en que se\n")
            .Append(CultureInfo.InvariantCulture, $"> aplican. Lo del sistema (un servicio nuevo) va bajo ### sistema. El plan: stratum change plan {id}.\n\n");
        var created = services.Where(s => ResolveService(known, s) is null).ToList();
        if (created.Count > 0)
        {
            var architecture = known.GroupBy(s => s.Definition.Architecture).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
            builder.Append(CultureInfo.InvariantCulture, $"### {SystemGroup}\n\n```bash\n");
            foreach (var service in created)
            {
                builder.Append(CultureInfo.InvariantCulture, $"stratum new {char.ToUpperInvariant(service[0])}{service[1..]} -o {service}{(architecture is null ? string.Empty : $" --architecture {architecture}")}\n");
            }

            builder.Append("```\n\n");
        }

        _ = root;
        return builder
            .Append("## Decisiones\n\n")
            .Append(ChangeDesign.DecisionsPlaceholder + "\n")
            .ToString();
    }

    private static string TasksTemplate(string id) =>
        $$"""
        # Tareas · {{id}}

        > Lo que hay que escribir a mano: una línea por tarea, con el requisito que cumple delante (R1 · …) y el archivo
        > entre comillas invertidas si lo hay. Al aplicar el diseño Stratum añade abajo (## Del plan) los archivos que crea.

        - [ ] …

        """;
}
