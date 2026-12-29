using Stratum.Core.GitHub;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>One change of a service's model, as a reviewer reads it ("añade la propiedad Order.Notes:string?").</summary>
/// <param name="Breaking">It breaks the service's API for whoever calls it (a field removed or retyped, an endpoint gone).</param>
/// <param name="Database">It changes the database (tables or columns): it needs an EF Core migration.</param>
public sealed record ModelChange(string Text, bool Breaking = false, bool Database = false);

/// <summary>What a branch changes in one service, against the base branch.</summary>
public sealed record ServiceDiff(string Name, string Folder, bool Added, bool Removed, IReadOnlyList<ModelChange> Changes)
{
    /// <summary>Its owners (stratum.json "service.owners"; else the system's): who should review it.</summary>
    public IReadOnlyList<string> Owners { get; init; } = [];

    /// <summary>The events other services listen to that the change breaks or changes.</summary>
    public IReadOnlyList<ContractImpact> Impacts { get; init; } = [];

    /// <summary>The branch adds an EF Core migration to the service.</summary>
    public bool MigrationAdded { get; init; }

    /// <summary>The service uses migrations (it has a Migrations folder): then a database change without one is a warning.</summary>
    public bool UsesMigrations { get; init; }

    /// <summary>Files of the service the branch changes (generated or not), for the summary.</summary>
    public int FilesChanged { get; init; }

    public bool MissingMigration => UsesMigrations && !MigrationAdded && Changes.Any(c => c.Database);
}

/// <summary>
/// "stratum diff": what a branch changes in the models of a system (or a service), against its base branch in git, as a
/// reviewer reads it. The CI comments it on each pull request (the plan of the change).
/// </summary>
public static class ModelDiff
{
    /// <summary>The changes of one model; <paramref name="before"/> null: a new service, <paramref name="after"/> null: removed.</summary>
    public static IReadOnlyList<ModelChange> Compare(ServiceDefinition? before, ServiceDefinition? after)
    {
        var changes = new List<ModelChange>();
        if (before is null || after is null)
        {
            return changes;
        }

        if (before.Architecture != after.Architecture)
        {
            changes.Add(new($"cambia la arquitectura: {before.Architecture} → {after.Architecture}"));
        }

        foreach (var (name, on) in Features(after.Features).Where(f => Features(before.Features).First(b => b.Name == f.Name).On != f.On))
        {
            changes.Add(new($"{(on ? "activa" : "desactiva")} la feature {name}"));
        }

        var beforeOwners = string.Join(" ", before.Service.Owners ?? []);
        var afterOwners = string.Join(" ", after.Service.Owners ?? []);
        if (beforeOwners != afterOwners)
        {
            changes.Add(new(afterOwners.Length == 0 ? "quita sus responsables" : $"responsables: {afterOwners}"));
        }

        Entities(before, after, changes);
        Enums(before, after, changes);
        ItemTypes(before, after, changes);
        Named(before.Subscriptions, after.Subscriptions, s => $"{s.Service}.{s.Event}", "escucha", "deja de escuchar", changes);
        Named(before.Replicas, after.Replicas, r => $"{r.Service}.{r.Entity}", "añade la réplica", "quita la réplica", changes, database: true);
        Named(before.Jobs, after.Jobs, j => j.Name, "añade el job", "quita el job", changes);
        foreach (var process in after.Processes ?? [])
        {
            var was = before.Processes?.FirstOrDefault(p => p.Name == process.Name);
            if (was is null || !Flows.Arguments(was).SequenceEqual(Flows.Arguments(process)))
            {
                changes.Add(new($"{(was is null ? "añade" : "cambia")} el proceso {process.Name}: {string.Join(" · ", process.Steps.Select(Flows.Format))}", Database: was is null && before.Processes is null));
            }
        }

        foreach (var gone in (before.Processes ?? []).Where(p => after.Processes?.Any(x => x.Name == p.Name) != true))
        {
            changes.Add(new($"quita el proceso {gone.Name}", Database: after.Processes is null));
        }

        return changes;
    }

    /// <summary>
    /// Compares each service under <paramref name="path"/> (a system or a service) with its stratum.json in
    /// <paramref name="baseRef"/>; services that didn't change are left out.
    /// </summary>
    public static IReadOnlyList<ServiceDiff> Against(string path, string baseRef)
    {
        var full = Path.GetFullPath(path);
        var top = GitHubTools.Git(full, "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            throw new StratumException($"'{full}' no está en un repositorio de git: stratum diff compara con una rama.");
        }

        if (!GitHubTools.Git(full, "rev-parse", "--verify", "--quiet", baseRef + "^{commit}").Ok)
        {
            throw new StratumException($"No encuentro la rama base '{baseRef}' (en el CI: checkout con fetch-depth: 0).");
        }

        // Paths inside the repository come from git itself (its long names), never from comparing our paths with its
        // (a temp folder can be C:\Users\RUNNER~1\... for one and C:/Users/runneradmin/... for the other).
        var repository = top.Output.Trim();
        var isService = ServiceGenerator.FindDefinition(full) is not null;
        var services = isService
            ? [new AspireService(".", ServiceGenerator.Deserialize(File.ReadAllText(Path.Combine(full, ServiceGenerator.DefinitionFileName))))]
            : AspireGenerator.Discover(full);
        var system = services.Select(s => s.Definition).ToList();
        var systemOwners = isService ? [] : WorkspaceFile.Load(full).Owners ?? [];
        var result = new List<ServiceDiff>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in services)
        {
            var folder = Path.GetFullPath(Path.Combine(full, service.RelativeDirectory));
            var inRepository = Prefix(folder);
            seen.Add(inRepository);
            var before = Show(repository, baseRef, inRepository);
            var after = service.Definition;
            var changed = ChangedFiles(repository, baseRef, inRepository);
            var changes = Compare(before, after);
            if (before is not null && changes.Count == 0 && changed.Count == 0)
            {
                continue;
            }

            var impacts = before is null ? [] : ContractChanges.Impacts(before, after, system);
            result.Add(new ServiceDiff(after.Service.Name, service.RelativeDirectory.Replace('\\', '/').TrimEnd('/'), before is null, false, changes)
            {
                Owners = after.Service.Owners is { Count: > 0 } own ? own : systemOwners,
                Impacts = impacts,
                MigrationAdded = changed.Any(f => f.Added && f.Path.Contains("/Migrations/", StringComparison.Ordinal) && f.Path.EndsWith(".cs", StringComparison.Ordinal)
                                                  && !f.Path.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal) && !f.Path.EndsWith(".Designer.cs", StringComparison.Ordinal)),
                UsesMigrations = Directory.Exists(folder) && Directory.EnumerateDirectories(folder, "Migrations", SearchOption.AllDirectories).Any(d => !d.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)),
                FilesChanged = changed.Count,
            });
        }

        // Services removed by the branch: a stratum.json in the base that isn't here any more.
        var scope = Prefix(full);
        var listed = GitHubTools.Git(repository, "ls-tree", "-r", "--name-only", baseRef, "--", scope == "." ? "." : scope);
        foreach (var file in listed.Ok ? listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
        {
            if (Path.GetFileName(file) != ServiceGenerator.DefinitionFileName || file.Contains("/bin/", StringComparison.Ordinal) || file.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            var folder = Path.GetDirectoryName(file)?.Replace('\\', '/') is { Length: > 0 } f ? f : ".";
            if (seen.Contains(folder) || File.Exists(Path.Combine(repository, file)))
            {
                continue;
            }

            if (Show(repository, baseRef, folder) is { } gone)
            {
                var shown = scope == "." ? folder : folder.StartsWith(scope + "/", StringComparison.Ordinal) ? folder[(scope.Length + 1)..] : folder;
                result.Add(new ServiceDiff(gone.Service.Name, shown, false, true,
                    [new ModelChange($"quita el servicio {gone.Service.Name}{(gone.Entities.Count > 0 ? $" (entidades: {string.Join(", ", gone.Entities.Select(e => e.Name))})" : string.Empty)}", Breaking: true, Database: true)]));
            }
        }

        return result;
    }

    /// <summary>The plan as Markdown, for the pull request comment.</summary>
    public static string Markdown(IReadOnlyList<ServiceDiff> diffs, string baseRef)
    {
        var text = new System.Text.StringBuilder()
            .AppendLine(CommentMarker)
            .AppendLine("### Plan del cambio (Stratum)")
            .AppendLine();
        if (diffs.Count == 0)
        {
            return text.AppendLine($"No cambia ningún modelo de servicio respecto a `{baseRef}`.").ToString();
        }

        var alerts = Alerts(diffs).ToList();
        if (alerts.Count > 0)
        {
            foreach (var alert in alerts)
            {
                text.AppendLine($"> ⚠️ {alert}");
            }

            text.AppendLine();
        }

        foreach (var diff in diffs)
        {
            var state = diff.Added ? " — **nuevo**" : diff.Removed ? " — **eliminado**" : string.Empty;
            text.AppendLine($"#### {diff.Name} (`{diff.Folder}`){state}");
            if (diff.Owners.Count > 0)
            {
                text.AppendLine($"Revisan: {string.Join(" ", diff.Owners)}").AppendLine();
            }

            foreach (var change in diff.Changes)
            {
                var marks = (change.Breaking ? " 💥 *rompe la API*" : string.Empty) + (change.Database ? " 🗄️" : string.Empty);
                text.AppendLine($"- {change.Text}{marks}");
            }

            foreach (var impact in diff.Impacts)
            {
                text.AppendLine($"- {(impact.Breaking ? "💥" : "↪")} evento {impact.EventClass} que escucha **{impact.Consumer}**: {impact.Detail}");
            }

            if (diff.Changes.Count == 0 && diff.Impacts.Count == 0 && !diff.Added)
            {
                text.AppendLine($"- sin cambios en el modelo ({diff.FilesChanged} archivos de código)");
            }
            else if (diff.MigrationAdded)
            {
                text.AppendLine("- 🗄️ trae una migración de EF Core");
            }

            text.AppendLine();
        }

        return text.AppendLine($"<sub>`stratum diff --base {baseRef}` · 💥 rompe a quien llama a la API · 🗄️ cambia la base de datos</sub>").ToString();
    }

    /// <summary>The plan for the console.</summary>
    public static string Text(IReadOnlyList<ServiceDiff> diffs, string baseRef)
    {
        var text = new System.Text.StringBuilder();
        if (diffs.Count == 0)
        {
            return $"No cambia ningún modelo de servicio respecto a {baseRef}.\n";
        }

        foreach (var alert in Alerts(diffs))
        {
            text.AppendLine($"⚠ {alert}");
        }

        foreach (var diff in diffs)
        {
            text.AppendLine($"{diff.Name} ({diff.Folder}){(diff.Added ? ": nuevo" : diff.Removed ? ": eliminado" : string.Empty)}{(diff.Owners.Count > 0 ? "  · revisan " + string.Join(" ", diff.Owners) : string.Empty)}");
            foreach (var change in diff.Changes)
            {
                text.AppendLine($"  {(change.Breaking ? "✕" : "·")} {change.Text}{(change.Breaking ? "  (rompe la API)" : string.Empty)}{(change.Database ? "  [base de datos]" : string.Empty)}");
            }

            foreach (var impact in diff.Impacts)
            {
                text.AppendLine($"  {(impact.Breaking ? "✕" : "·")} evento {impact.EventClass} ({impact.Consumer}): {impact.Detail}");
            }

            if (diff.Changes.Count == 0 && diff.Impacts.Count == 0 && !diff.Added)
            {
                text.AppendLine($"  · sin cambios en el modelo ({diff.FilesChanged} archivos de código)");
            }
            else if (diff.MigrationAdded)
            {
                text.AppendLine("  · trae una migración de EF Core");
            }
        }

        return text.ToString();
    }

    /// <summary>Marks Stratum's comment on the pull request, so the CI edits it instead of adding one per push.</summary>
    public const string CommentMarker = "<!-- stratum:plan -->";

    private static IEnumerable<string> Alerts(IReadOnlyList<ServiceDiff> diffs)
    {
        foreach (var diff in diffs.Where(d => d.Changes.Any(c => c.Breaking)))
        {
            yield return $"{diff.Name}: rompe su API ({string.Join("; ", diff.Changes.Where(c => c.Breaking).Select(c => c.Text))}).";
        }

        foreach (var diff in diffs.Where(d => d.Impacts.Any(i => i.Breaking)))
        {
            yield return $"{diff.Name}: rompe eventos que escuchan {string.Join(", ", diff.Impacts.Where(i => i.Breaking).Select(i => i.Consumer).Distinct())}.";
        }

        foreach (var diff in diffs.Where(d => d.MissingMigration))
        {
            yield return $"{diff.Name}: cambia la base de datos y el PR no trae migración (dotnet ef migrations add …, después stratum migration review).";
        }
    }

    private static void Entities(ServiceDefinition before, ServiceDefinition after, List<ModelChange> changes)
    {
        foreach (var entity in after.Entities.Where(e => before.Entities.All(b => b.Name != e.Name)))
        {
            changes.Add(new($"añade la entidad {entity.Name} ({PropertyTypes.Spec(entity.Properties)})", Database: true));
        }

        foreach (var entity in before.Entities.Where(e => after.Entities.All(a => a.Name != e.Name)))
        {
            changes.Add(new($"quita la entidad {entity.Name}", Breaking: true, Database: true));
        }

        foreach (var old in before.Entities)
        {
            if (after.Entities.FirstOrDefault(e => e.Name == old.Name) is not { } now)
            {
                continue;
            }

            var renames = (after.PendingRenames ?? []).Where(r => r.Entity == old.Name).ToList();
            foreach (var rename in renames.Where(r => old.Properties.Any(p => p.Name == r.From) && now.Properties.Any(p => p.Name == r.To)))
            {
                changes.Add(new($"renombra {old.Name}.{rename.From} → {rename.To}", Breaking: true, Database: true));
            }

            foreach (var property in now.Properties.Where(p => old.Properties.All(o => o.Name != p.Name) && renames.All(r => r.To != p.Name)))
            {
                // A new required text or reference breaks who creates one without it; a number or a flag arrives as 0/false.
                var required = !property.Nullable && !property.IsList && (property.Type == "string" || property.References is not null);
                changes.Add(new($"añade la propiedad {old.Name}.{PropertyTypes.Spec(property)}", Breaking: required, Database: true));
            }

            foreach (var property in old.Properties.Where(p => now.Properties.All(n => n.Name != p.Name) && renames.All(r => r.From != p.Name)))
            {
                changes.Add(new($"quita la propiedad {old.Name}.{property.Name}", Breaking: true, Database: true));
            }

            foreach (var property in old.Properties)
            {
                if (now.Properties.FirstOrDefault(p => p.Name == property.Name) is not { } current)
                {
                    continue;
                }

                var was = PropertyTypes.Spec(property);
                var @is = PropertyTypes.Spec(current);
                if (was != @is)
                {
                    // Only optional → required breaks who sends it; a wider type (required → optional) doesn't.
                    var onlyNullable = was.TrimEnd('?') == @is.TrimEnd('?');
                    changes.Add(new($"cambia {old.Name}.{was} → {@is}", Breaking: !onlyNullable || !current.Nullable, Database: true));
                }
                else if (!Equals(property.Rules, current.Rules) || property.Unique != current.Unique || property.OnDelete != current.OnDelete)
                {
                    changes.Add(new($"cambia las reglas de {old.Name}.{property.Name}", Database: property.Unique != current.Unique || property.OnDelete != current.OnDelete
                        || property.Rules?.MaxLength != current.Rules?.MaxLength || (property.Rules?.Unique == true) != (current.Rules?.Unique == true)));
                }
            }

            var oldOperations = old.Operations ?? [];
            var newOperations = now.Operations ?? [];
            foreach (var operation in newOperations.Where(o => oldOperations.All(p => p.Name != o.Name)))
            {
                changes.Add(new($"añade la operación {old.Name}.{operation.Name}({PropertyTypes.Spec(operation.Parameters)})"));
            }

            foreach (var operation in oldOperations.Where(o => newOperations.All(p => p.Name != o.Name)))
            {
                changes.Add(new($"quita la operación {old.Name}.{operation.Name}", Breaking: true));
            }

            foreach (var operation in newOperations)
            {
                if (oldOperations.FirstOrDefault(o => o.Name == operation.Name) is { } was && PropertyTypes.Spec(was.Parameters) != PropertyTypes.Spec(operation.Parameters))
                {
                    changes.Add(new($"cambia los parámetros de {old.Name}.{operation.Name}: ({PropertyTypes.Spec(was.Parameters)}) → ({PropertyTypes.Spec(operation.Parameters)})", Breaking: true));
                }

                if (oldOperations.FirstOrDefault(o => o.Name == operation.Name) is { } before2 && (before2.Publish ?? false) != (operation.Publish ?? false))
                {
                    changes.Add(new($"{(operation.Publish == true ? "publica" : "deja de publicar")} el evento de {old.Name}.{operation.Name}"));
                }
            }

            if (Describe(old.Lifecycle) != Describe(now.Lifecycle))
            {
                changes.Add(new(now.Lifecycle is null ? $"quita el ciclo de vida de {old.Name}" : $"ciclo de vida de {old.Name}: {Describe(now.Lifecycle)}",
                    Breaking: old.Lifecycle is not null && now.Lifecycle is not null));
            }

            if (old.IsAudited != now.IsAudited)
            {
                changes.Add(new($"{(now.IsAudited ? "guarda" : "deja de guardar")} el historial de cambios de {old.Name}", Database: now.IsAudited));
            }

            if (Permissions.Signature(old.Access) != Permissions.Signature(now.Access))
            {
                changes.Add(new(now.Access is null ? $"quita los permisos de {old.Name}: cualquiera con sesión puede todo"
                    : $"permisos de {old.Name}: {string.Join("; ", Permissions.Describe(after, now).Except(old.Access is null ? [] : Permissions.Describe(before, old)).Select(l => l.TrimEnd('.')))}", Breaking: true));
            }

            if ((old.PublishEvents ?? false) != (now.PublishEvents ?? false))
            {
                changes.Add(new($"{(now.PublishEvents == true ? "publica" : "deja de publicar")} los eventos de {old.Name}", Breaking: now.PublishEvents != true));
            }
        }
    }

    private static string Describe(LifecycleDefinition? lifecycle) =>
        lifecycle is null ? string.Empty
            : $"{lifecycle.Property} ({string.Join("; ", lifecycle.Transitions.Select(t => $"{t.Operation}: {string.Join(", ", t.From)} → {t.To}"))})";

    private static void Enums(ServiceDefinition before, ServiceDefinition after, List<ModelChange> changes)
    {
        var old = before.Enums ?? [];
        var now = after.Enums ?? [];
        foreach (var e in now.Where(e => old.All(o => o.Name != e.Name)))
        {
            changes.Add(new($"añade el enumerado {e.Name} ({string.Join(", ", e.Values)})"));
        }

        foreach (var e in old.Where(e => now.All(n => n.Name != e.Name)))
        {
            changes.Add(new($"quita el enumerado {e.Name}", Breaking: true));
        }

        foreach (var e in old)
        {
            if (now.FirstOrDefault(n => n.Name == e.Name) is { } current && !e.Values.SequenceEqual(current.Values))
            {
                var removed = e.Values.Except(current.Values).ToList();
                changes.Add(new($"cambia el enumerado {e.Name}: {string.Join(", ", e.Values)} → {string.Join(", ", current.Values)}",
                    Breaking: removed.Count > 0, Database: removed.Count > 0));
            }
        }
    }

    private static void ItemTypes(ServiceDefinition before, ServiceDefinition after, List<ModelChange> changes)
    {
        var old = before.Types ?? [];
        var now = after.Types ?? [];
        string Kind(ItemTypeDefinition t) => t.ValueObject == true ? "el value object" : "el tipo";
        foreach (var t in now.Where(t => old.All(o => o.Name != t.Name)))
        {
            changes.Add(new($"añade {Kind(t)} {t.Name} ({PropertyTypes.Spec(t.Properties)})"));
        }

        foreach (var t in old.Where(t => now.All(n => n.Name != t.Name)))
        {
            changes.Add(new($"quita {Kind(t)} {t.Name}", Breaking: true, Database: true));
        }

        foreach (var t in old)
        {
            if (now.FirstOrDefault(n => n.Name == t.Name) is { } current && PropertyTypes.Spec(t.Properties) != PropertyTypes.Spec(current.Properties))
            {
                var removed = t.Properties.Any(p => current.Properties.All(c => PropertyTypes.Spec(c) != PropertyTypes.Spec(p)));
                changes.Add(new($"cambia {Kind(t)} {t.Name}: ({PropertyTypes.Spec(t.Properties)}) → ({PropertyTypes.Spec(current.Properties)})", Breaking: removed, Database: true));
            }
        }
    }

    private static void Named<T>(IReadOnlyList<T>? before, IReadOnlyList<T>? after, Func<T, string> key, string added, string removed, List<ModelChange> changes, bool database = false)
    {
        var old = (before ?? []).Select(key).ToHashSet(StringComparer.Ordinal);
        var now = (after ?? []).Select(key).ToHashSet(StringComparer.Ordinal);
        changes.AddRange(now.Except(old).Select(k => new ModelChange($"{added} {k}", Database: database)));
        changes.AddRange(old.Except(now).Select(k => new ModelChange($"{removed} {k}", Database: database)));
    }

    private static IEnumerable<(string Name, bool On)> Features(FeatureSet f) =>
    [
        ("observability", f.Observability), ("openapi", f.OpenApi), ("resilience", f.Resilience), ("auth", f.Auth), ("tests", f.Tests),
        ("docker", f.Docker), ("ci", f.Ci), ("mcp", f.Mcp), ("cache", f.Cache),
    ];

    private static ServiceDefinition? Show(string repository, string baseRef, string folder)
    {
        var file = folder == "." ? ServiceGenerator.DefinitionFileName : $"{folder}/{ServiceGenerator.DefinitionFileName}";
        var shown = GitHubTools.Git(repository, "show", $"{baseRef}:{file}");
        if (!shown.Ok)
        {
            return null;
        }

        try
        {
            return ServiceGenerator.Deserialize(shown.Output);
        }
        catch (Exception ex) when (ex is StratumException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>The files of a folder the branch changes against the base (committed or not), with whether each is new.</summary>
    private static List<(string Path, bool Added)> ChangedFiles(string repository, string baseRef, string folder)
    {
        var files = new Dictionary<string, bool>(StringComparer.Ordinal);
        var diff = GitHubTools.Git(repository, "diff", "--name-status", "--no-renames", baseRef, "--", folder);
        foreach (var line in diff.Ok ? diff.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
        {
            var parts = line.Split('\t');
            if (parts.Length >= 2)
            {
                files[parts[^1]] = parts[0].StartsWith('A');
            }
        }

        // Files not yet in git (a local run before committing).
        var untracked = GitHubTools.Git(repository, "ls-files", "--others", "--exclude-standard", "--", folder);
        foreach (var file in untracked.Ok ? untracked.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [])
        {
            files[file] = true;
        }

        return [.. files.Select(f => (f.Key, f.Value))];
    }

    /// <summary>A folder's path inside its repository, as git says it ("orders"; "." for the top).</summary>
    private static string Prefix(string folder)
    {
        var prefix = GitHubTools.Git(folder, "rev-parse", "--show-prefix");
        var value = prefix.Ok ? prefix.Output.Trim().TrimEnd('/') : string.Empty;
        return value.Length == 0 ? "." : value;
    }
}
