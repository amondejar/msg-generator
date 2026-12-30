using System.Text.Json.Nodes;
using Stratum.Core.GitHub;
using Stratum.Core.Model;
using Stratum.Core.Templating;

namespace Stratum.Core.Generation;

public sealed record MergeOptions
{
    /// <summary>Where both branches changed the same thing of a model differently: stop (None) or take one side.</summary>
    public MergePreference Prefer { get; init; } = MergePreference.None;

    /// <summary>Only say what it would do.</summary>
    public bool DryRun { get; init; }

    /// <summary>Remake the EF Core model snapshot of the services whose migrations collide ("dotnet ef").</summary>
    public bool Migrations { get; init; } = true;
}

/// <summary>A model both branches changed differently: what to decide.</summary>
public sealed record ServiceModelConflicts(string Service, IReadOnlyList<MergeConflict> Conflicts);

public sealed record MergeOutcome
{
    /// <summary>The git repository (its top folder).</summary>
    public required string Root { get; init; }

    /// <summary>merge, rebase or cherry-pick (what left the conflicts); null when nothing is half-way.</summary>
    public string? Operation { get; init; }

    /// <summary>Files resolved (and added to git, unless it was a dry run), relative to <see cref="Root"/>.</summary>
    public IReadOnlyList<string> Resolved { get; init; } = [];

    /// <summary>Files still in conflict, with why: yours to resolve.</summary>
    public IReadOnlyList<(string Path, string Reason)> Remaining { get; init; } = [];

    /// <summary>Models both branches changed differently ("--prefer ours|theirs" or decide by hand).</summary>
    public IReadOnlyList<ServiceModelConflicts> ModelConflicts { get; init; } = [];

    public IReadOnlyList<string> Notes { get; init; } = [];

    public bool NothingToDo => Operation is null;

    public bool Done => !NothingToDo && Remaining.Count == 0 && ModelConflicts.Count == 0;
}

/// <summary>
/// "stratum merge": after a git merge, rebase or cherry-pick with conflicts, resolves what Stratum knows how to rebuild.
/// <list type="number">
/// <item>Each service's stratum.json, merged by meaning (<see cref="ModelMerge"/>): two developers adding different
/// entities or properties don't collide. Only the same thing changed differently is left to decide.</item>
/// <item>The service's generated code from the merged model: every *.g.cs (also those git merged by lines), and the
/// other files Stratum generates when neither branch edited them by hand. Its .csproj and Directory.Packages.props
/// keep the packages and references of both branches.</item>
/// <item>The system (AppHost, .slnx, gateway, backoffice, web) with "stratum aspire".</item>
/// <item>EF Core: when both branches added migrations, the model snapshot is remade from the merged model and both
/// migrations stay.</item>
/// </list>
/// What it resolves is added to git; the rest (your code) is listed with why.
/// </summary>
public static class MergeResolver
{
    private const string MergeMigrationPrefix = "StratumMerge";

    public static MergeOutcome Resolve(string path, MergeOptions? options = null)
    {
        options ??= new MergeOptions();
        var top = Git(path, "rev-parse", "--show-toplevel");
        if (!top.Ok)
        {
            throw new StratumException($"'{Path.GetFullPath(path)}' no está en un repositorio de git.");
        }

        var root = Path.GetFullPath(top.Output.Trim());
        var unmerged = Git(root, "-c", "core.quotePath=false", "diff", "--name-only", "--diff-filter=U").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        var (operation, otherRef) = InProgress(root);
        if (unmerged.Count == 0)
        {
            return new MergeOutcome { Root = root, Operation = null };
        }

        return new Run(root, unmerged, operation ?? "merge", otherRef, options).Execute();
    }

    /// <summary>
    /// Files git left in conflict under <paramref name="path"/>'s repository, and the operation half-way (merge, rebase,
    /// cherry-pick). None (and null) outside a repository or without conflicts: cheap enough for the Studio to ask.
    /// </summary>
    public static (int Conflicts, string? Operation) Pending(string path)
    {
        if (!Directory.Exists(path) || !Git(path, "rev-parse", "--is-inside-work-tree").Ok)
        {
            return (0, null);
        }

        var files = Git(path, "diff", "--name-only", "--diff-filter=U").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var top = Git(path, "rev-parse", "--show-toplevel");
        return files == 0 || !top.Ok ? (0, null) : (files, InProgress(Path.GetFullPath(top.Output.Trim())).Operation ?? "merge");
    }

    /// <summary>The git operation half-way, and the commit that comes in.</summary>
    private static (string? Operation, string? OtherRef) InProgress(string root)
    {
        foreach (var (reference, operation) in new[] { ("MERGE_HEAD", "merge"), ("REBASE_HEAD", "rebase"), ("CHERRY_PICK_HEAD", "cherry-pick") })
        {
            if (Git(root, "rev-parse", "-q", "--verify", reference).Ok)
            {
                return (operation, reference);
            }
        }

        return (null, null);
    }

    private static ToolResult Git(string directory, params string[] arguments) => GitHubTools.Git(directory, arguments);

    private sealed class Run(string root, HashSet<string> unmerged, string operation, string? otherRef, MergeOptions options)
    {
        private readonly Dictionary<string, string?> writes = new(StringComparer.Ordinal);   // null: delete
        private readonly HashSet<string> resolved = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> remaining = new(StringComparer.Ordinal);
        private readonly List<ServiceModelConflicts> modelConflicts = [];
        private readonly List<string> notes = [];
        private readonly HashSet<string> blockedServices = new(StringComparer.Ordinal);
        private readonly List<(string Service, ServiceDefinition Definition, string Snapshot)> snapshots = [];

        /// <summary>The commit both sides come from: the merge base, or the parent of the commit a rebase or cherry-pick replays.</summary>
        private readonly string? commonRef = otherRef is null ? null
            : operation == "merge" ? Git(root, "merge-base", "HEAD", otherRef) is { Ok: true } mergeBase ? mergeBase.Output.Trim() : null
            : otherRef + "^";

        public MergeOutcome Execute()
        {
            // Services with files in conflict, and those whose stratum.json both sides changed (git may have merged it by
            // lines without a conflict, and their generated files with it).
            var services = unmerged.Select(ServiceOf).OfType<string>()
                .Concat(ChangedOnBothSides().Where(p => p.EndsWith(ServiceGenerator.DefinitionFileName, StringComparison.Ordinal)).Select(ServiceOf).OfType<string>())
                .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
            foreach (var service in services)
            {
                ResolveService(service);
            }

            var outside = unmerged.Where(p => ServiceOf(p) is null).ToList();
            ResolveSystem(outside);

            if (!options.DryRun)
            {
                ApplyWrites();
                RemakeSnapshots();
                RegenerateSystems(outside);
                Stage();
            }
            else
            {
                foreach (var (service, _, snapshot) in snapshots)
                {
                    resolved.Add(snapshot);
                    notes.Add($"{Display(service)}: las dos ramas traen migraciones; se rehará su ModelSnapshot desde el modelo fusionado (dotnet ef).");
                }
            }

            foreach (var path in unmerged.Where(p => !resolved.Contains(p) && !remaining.ContainsKey(p)))
            {
                remaining[path] = "código tuyo: resuélvelo a mano";
            }

            return new MergeOutcome
            {
                Root = root,
                Operation = operation,
                Resolved = [.. resolved.Where(unmerged.Contains).Order(StringComparer.Ordinal)],
                Remaining = [.. remaining.Where(r => !resolved.Contains(r.Key)).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value))],
                ModelConflicts = modelConflicts,
                Notes = notes,
            };
        }

        // --- Services ------------------------------------------------------------------------------------------

        private void ResolveService(string service)
        {
            var definitionPath = Join(service, ServiceGenerator.DefinitionFileName);
            var inService = unmerged.Where(p => Under(p, service) && ServiceOf(p) == service).ToList();
            ServiceDefinition merged;
            string? oursText;
            string? theirsText;
            if (unmerged.Contains(definitionPath))
            {
                var common = Stage(1, definitionPath);
                oursText = Stage(2, definitionPath);
                theirsText = Stage(3, definitionPath);
                if (oursText is null || theirsText is null)
                {
                    Block(service, inService, $"una rama borra el servicio y la otra lo cambia ({(oursText is null ? "HEAD lo borra" : "lo que entra lo borra")}): decide tú");
                    return;
                }

                var result = ModelMerge.Merge(common, oursText, theirsText, options.Prefer);
                if (result.Conflicts.Count > 0 && !result.Ok && result.Problem is null)
                {
                    modelConflicts.Add(new ServiceModelConflicts(Display(service), result.Conflicts));
                    Block(service, inService, "su modelo tiene cambios distintos en las dos ramas (abajo)");
                    return;
                }

                if (!result.Ok)
                {
                    Block(service, inService, result.Problem ?? "no se pudo fusionar su modelo");
                    return;
                }

                if (result.Conflicts.Count > 0)
                {
                    notes.Add($"{Display(service)}: {result.Conflicts.Count} cambio(s) distintos en las dos ramas, decididos con --prefer {(options.Prefer == MergePreference.Ours ? "ours (HEAD)" : "theirs (lo que entra)")}:");
                    notes.AddRange(result.Conflicts.Select(c => "  " + c.Describe()));
                }

                merged = result.Merged!;
                writes[definitionPath] = result.MergedJson;
                resolved.Add(definitionPath);
            }
            else
            {
                try
                {
                    merged = ServiceGenerator.Deserialize(File.ReadAllText(Full(definitionPath)));
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or StratumException)
                {
                    Block(service, inService, $"{definitionPath} no se puede leer: {ex.Message}");
                    return;
                }

                oursText = AtRef("HEAD", definitionPath);
                theirsText = otherRef is null ? null : AtRef(otherRef, definitionPath);

                // Git merged it by lines: the merge by meaning decides (a line merge can leave a model neither branch meant).
                if (oursText is not null && theirsText is not null && commonRef is not null
                    && ModelMerge.Merge(AtRef(commonRef, definitionPath), oursText, theirsText) is { Ok: true, Conflicts.Count: 0, MergedJson: { } byMeaning } semantic
                    && !ServicePlanner.Same(ServiceGenerator.Serialize(merged), byMeaning))
                {
                    merged = semantic.Merged!;
                    writes[definitionPath] = byMeaning;
                    notes.Add($"{definitionPath}: git lo había fusionado por líneas de otra forma; queda la fusión por significado.");
                }
            }

            var generationOptions = new GenerationOptions { Team = TeamTemplates.Find(Full(service)) };
            var files = Render(merged, generationOptions) ?? [];
            var oursFiles = Render(Parse(oursText), generationOptions);
            var theirsFiles = Render(Parse(theirsText), generationOptions);

            // 1. Every generated *.g.cs, also those git merged by lines (they could be half of each branch).
            foreach (var (local, content) in files.Where(f => f.Key.EndsWith(".g.cs", StringComparison.Ordinal)))
            {
                var path = Join(service, local);
                if (Read(path) is not { } disk || !ServicePlanner.Same(disk, content))
                {
                    writes[path] = content;
                }

                if (unmerged.Contains(path))
                {
                    resolved.Add(path);
                    if (Stage(2, path) is { } mine && GeneratedFileHash.IsHandEdited(mine) || Stage(3, path) is { } theirs && GeneratedFileHash.IsHandEdited(theirs))
                    {
                        notes.Add($"{path}: alguien lo había editado a mano (es generado); queda como lo genera el modelo. Pasa esos cambios a la clase partial.");
                    }
                }
            }

            string[] projectFiles =
            [
                "Directory.Packages.props",
                .. new[] { "Api", "Infrastructure", "Application", "Domain" }.Select(p => $"src/{merged.Service.Name}.{p}/{merged.Service.Name}.{p}.csproj"),
                $"tests/{merged.Service.Name}.Api.Tests/{merged.Service.Name}.Api.Tests.csproj",
            ];
            var settingsDevelopment = $"src/{merged.Service.Name}.Api/appsettings.Development.json";

            foreach (var path in inService.Where(p => p != definitionPath && !resolved.Contains(p)))
            {
                var local = Local(service, path);
                if (local.EndsWith(".g.cs", StringComparison.Ordinal))
                {
                    writes[path] = null;   // no longer generated by the merged model
                    resolved.Add(path);
                }
                else if (local.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal) && local.Contains("/Migrations/", StringComparison.Ordinal))
                {
                    snapshots.Add((service, merged, path));
                }
                else if (projectFiles.Contains(local))
                {
                    if (Stage(2, path) is not { } mine || Stage(3, path) is not { } theirs)
                    {
                        remaining[path] = "una rama lo borra y la otra lo cambia";
                        continue;
                    }

                    var text = ModelMerge.MergeProjectFile(Stage(1, path), mine, theirs);
                    writes[path] = files.TryGetValue(local, out var rendered) ? ProjectFileMerger.MergeItems(text, rendered) ?? text : text;
                    resolved.Add(path);
                }
                else if (local == settingsDevelopment && MergeJson(path) is { } settings)
                {
                    writes[path] = files.TryGetValue(local, out var rendered) ? ProjectFileMerger.MergeConnectionStrings(settings, rendered) ?? settings : settings;
                    resolved.Add(path);
                }
                else if (files.TryGetValue(local, out var generated))
                {
                    var mineUntouched = Untouched(Stage(2, path), oursFiles, local);
                    var theirsUntouched = Untouched(Stage(3, path), theirsFiles, local);
                    if (mineUntouched && theirsUntouched)
                    {
                        writes[path] = generated;
                        resolved.Add(path);
                    }
                    else if (path.EndsWith(".json", StringComparison.Ordinal) && MergeJson(path) is { } json)
                    {
                        writes[path] = json;
                        resolved.Add(path);
                    }
                    else
                    {
                        remaining[path] = $"cambiado a mano en {(mineUntouched ? "lo que entra" : theirsUntouched ? "HEAD" : "las dos ramas")}: resuélvelo a mano";
                    }
                }
                else if (local.StartsWith("docs/", StringComparison.Ordinal) && local.EndsWith(".g.md", StringComparison.Ordinal) && SpecGenerator.HasDocs(Full(service))
                         && SpecGenerator.ForService(Full(service), merged).FirstOrDefault(f => f.Path == local) is { } spec)
                {
                    writes[path] = spec.Content;
                    resolved.Add(path);
                }
                else if (path.EndsWith(".json", StringComparison.Ordinal) && MergeJson(path) is { } json)
                {
                    writes[path] = json;
                    resolved.Add(path);
                }
            }
        }

        /// <summary>Files both sides changed since the common commit.</summary>
        private IEnumerable<string> ChangedOnBothSides()
        {
            if (commonRef is null || otherRef is null)
            {
                return [];
            }

            string[] Changed(string to) => Git(root, "-c", "core.quotePath=false", "diff", "--name-only", commonRef, to).Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return Changed("HEAD").Intersect(Changed(otherRef), StringComparer.Ordinal).ToList();
        }

        private static bool Untouched(string? side, Dictionary<string, string>? rendered, string local) =>
            side is null || (rendered is not null && rendered.TryGetValue(local, out var content) && ServicePlanner.Same(side, content));

        private static Dictionary<string, string>? Render(ServiceDefinition? definition, GenerationOptions options)
        {
            if (definition is null)
            {
                return null;
            }

            try
            {
                return ServiceGenerator.Generate(definition, options).ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal);
            }
            catch (StratumException)
            {
                return null;
            }
        }

        private static ServiceDefinition? Parse(string? json)
        {
            if (json is null)
            {
                return null;
            }

            try
            {
                return ServiceGenerator.Deserialize(json);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or StratumException)
            {
                return null;
            }
        }

        private void Block(string service, IEnumerable<string> paths, string reason)
        {
            blockedServices.Add(service);
            foreach (var path in paths)
            {
                remaining[path] = path.EndsWith(".g.cs", StringComparison.Ordinal) || path.EndsWith(ServiceGenerator.DefinitionFileName, StringComparison.Ordinal)
                    ? reason
                    : "código tuyo: resuélvelo a mano";
            }
        }

        // --- System (AppHost, .slnx, gateway, backoffice) -------------------------------------------------------

        private readonly Dictionary<string, List<string>> systems = new(StringComparer.Ordinal);

        private void ResolveSystem(IEnumerable<string> outside)
        {
            foreach (var path in outside)
            {
                if (SystemOf(path) is { } system)
                {
                    if (!systems.TryGetValue(system, out var list))
                    {
                        systems[system] = list = [];
                    }

                    list.Add(path);
                }
                else if (path.EndsWith(".json", StringComparison.Ordinal) && MergeJson(path) is { } json)
                {
                    writes[path] = json;
                    resolved.Add(path);
                }
            }

            foreach (var (system, paths) in systems)
            {
                if (blockedServices.Any(s => Under(s, system)))
                {
                    foreach (var path in paths)
                    {
                        remaining[path] = "es del sistema: se regenera cuando los modelos de sus servicios estén resueltos";
                    }

                    continue;
                }

                foreach (var path in paths)
                {
                    var mine = Stage(2, path);
                    var theirs = Stage(3, path);
                    if (IsWebCode(path) && (mine ?? theirs) is { } code)
                    {
                        writes[path] = code;   // Lienzo's: written again from the merged design
                    }
                    else if (mine is null || theirs is null)
                    {
                        remaining[path] = "una rama lo borra y la otra lo cambia";
                    }
                    else if (path.EndsWith(".csproj", StringComparison.Ordinal))
                    {
                        writes[path] = ModelMerge.MergeProjectFile(Stage(1, path), mine, theirs);
                    }
                    else if (path.EndsWith(".slnx", StringComparison.Ordinal) || IsGeneratedName(path))
                    {
                        writes[path] = mine;   // "stratum aspire" rewrites it whole
                    }
                    else if (path.EndsWith(".json", StringComparison.Ordinal) && MergeJson(path) is { } json)
                    {
                        writes[path] = json;
                        resolved.Add(path);
                    }
                    else
                    {
                        remaining[path] = "es del sistema y es tuyo (Stratum no lo genera): resuélvelo a mano";
                    }
                }

                if (options.DryRun)
                {
                    foreach (var path in paths.Where(p => !remaining.ContainsKey(p)))
                    {
                        resolved.Add(path);
                    }

                    notes.Add($"{Display(system)}: se regeneraría el sistema (stratum aspire) con los servicios fusionados.");
                }
            }
        }

        /// <summary>"stratum aspire" over each system with conflicts, once the services are merged.</summary>
        private void RegenerateSystems(IEnumerable<string> outside)
        {
            foreach (var (system, paths) in systems)
            {
                var pending = paths.Where(p => !remaining.ContainsKey(p)).ToList();
                if (pending.Count == 0)
                {
                    continue;
                }

                var full = Full(system);
                var appHost = Directory.EnumerateDirectories(full, "*.AppHost").Select(Path.GetFileName).OfType<string>().FirstOrDefault();
                if (appHost is null)
                {
                    foreach (var path in pending)
                    {
                        remaining[path] = "no encuentro el AppHost del sistema para regenerarlo";
                    }

                    continue;
                }

                try
                {
                    var services = AspireGenerator.Discover(full);
                    AspireGenerator.Generate(full, appHost[..^".AppHost".Length], services);
                    notes.Add($"{Display(system)}: sistema regenerado con {services.Count} servicio(s) (stratum aspire).");
                    var web = Path.Combine(full, WebGenerator.ProjectName(appHost[..^".AppHost".Length]));
                    if (WebGenerator.HasCode(web) && pending.Any(p => p.Contains(".Web/", StringComparison.Ordinal)))
                    {
                        // The design may be merged too: its code comes out of it.
                        notes.Add(LienzoTool.Generate(web) is { } failed
                            ? $"{Display(system)}: el código de la web está sin poner al día. {failed} Después: stratum web update"
                            : $"{Display(system)}: código de la web al día con el diseño fusionado (Lienzo).");
                    }

                    foreach (var path in pending)
                    {
                        resolved.Add(path);
                    }
                }
                catch (StratumException ex)
                {
                    foreach (var path in pending)
                    {
                        remaining[path] = "stratum aspire falló: " + ex.Message;
                    }
                }
            }
        }

        /// <summary>The system folder of a file of the AppHost, the gateway, the backoffice or the .slnx (relative; "" = root).</summary>
        private string? SystemOf(string path)
        {
            var parts = path.Split('/');
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (parts[i].EndsWith(".AppHost", StringComparison.Ordinal) || parts[i].EndsWith(".Gateway", StringComparison.Ordinal)
                    || parts[i].EndsWith(".Backoffice", StringComparison.Ordinal) || parts[i].EndsWith(".Web", StringComparison.Ordinal))
                {
                    var system = string.Join('/', parts[..i]);
                    return Directory.EnumerateDirectories(Full(system), "*.AppHost").Any() ? system : null;
                }
            }

            if (path.EndsWith(".slnx", StringComparison.Ordinal))
            {
                var system = string.Join('/', parts[..^1]);
                return Directory.EnumerateDirectories(Full(system), "*.AppHost").Any() ? system : null;
            }

            return null;
        }

        private static bool IsWebCode(string path) =>
            path.Contains(".Web/Lienzo/", StringComparison.Ordinal) || path.Contains(".Web/wwwroot/lienzo/", StringComparison.Ordinal);

        private static bool IsGeneratedName(string path) =>
            path.EndsWith(".Web/diseno/datos.json", StringComparison.Ordinal) ||
            path.EndsWith(".g.cs", StringComparison.Ordinal) || path.EndsWith(".g.ts", StringComparison.Ordinal)
            || path.EndsWith(".g.tsx", StringComparison.Ordinal) || path.EndsWith(".g.css", StringComparison.Ordinal);

        // --- EF Core migrations ---------------------------------------------------------------------------------

        /// <summary>
        /// Both branches added migrations: their snapshot is remade from the merged model. "dotnet ef migrations add"
        /// writes the snapshot of the current model; the migration it creates (the other branch's changes again) goes,
        /// and the migrations of both branches stay.
        /// </summary>
        private void RemakeSnapshots()
        {
            foreach (var (service, definition, snapshot) in snapshots)
            {
                var others = unmerged.Where(p => Under(p, service) && p != snapshot && !resolved.Contains(p)).ToList();
                var manual = $"rehaz el snapshot: deja el de HEAD (git checkout --ours -- \"{snapshot}\"), crea una migración " +
                             $"(dotnet {string.Join(' ', EfArguments(definition, "migrations", "add", "Temp"))}) y borra sus dos archivos _Temp: el snapshot queda con el modelo fusionado";
                if (others.Count > 0)
                {
                    remaining[snapshot] = "primero resuelve el resto del servicio y vuelve a ejecutar stratum merge (compila el servicio)";
                    continue;
                }

                var mine = Stage(2, snapshot) ?? Stage(3, snapshot);
                if (mine is null)
                {
                    remaining[snapshot] = "no encuentro su versión en ninguna rama";
                    continue;
                }

                File.WriteAllText(Full(snapshot), mine);
                var folder = Path.GetDirectoryName(Full(snapshot))!;
                if (DuplicatedMigration(folder) is { } duplicated)
                {
                    remaining[snapshot] = $"las dos ramas tienen una migración llamada {duplicated}: renombra una (archivos y clase) y vuelve a ejecutar stratum merge";
                    continue;
                }

                if (!options.Migrations)
                {
                    remaining[snapshot] = manual;
                    continue;
                }

                // "dotnet ef" reads the project before building it: without a restore (the merge can bring the other
                // branch's packages) it fails with NETSDK1004 (no project.assets.json).
                var restore = GitHubTools.Run("dotnet", Full(service), ["restore", StartupProject(definition), "-nologo", "-v", "q"], null, TimeSpan.FromMinutes(10));
                if (!restore.Ok)
                {
                    remaining[snapshot] = $"dotnet restore falló ({restore.Problem}); {manual}";
                    continue;
                }

                var name = MergeMigrationPrefix + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                var ef = GitHubTools.Run("dotnet", Full(service), EfArguments(definition, "migrations", "add", name), null, TimeSpan.FromMinutes(10));
                foreach (var file in Directory.EnumerateFiles(folder, $"*_{name}*.cs"))
                {
                    File.Delete(file);
                }

                if (ef.Ok)
                {
                    resolved.Add(snapshot);
                    notes.Add($"{Display(service)}: ModelSnapshot rehecho desde el modelo fusionado; se quedan las migraciones de las dos ramas.");
                }
                else
                {
                    var why = ef.Output.Contains("could not execute because the specified command or file was not found", StringComparison.OrdinalIgnoreCase)
                              || ef.Error.Contains("could not execute because the specified command or file was not found", StringComparison.OrdinalIgnoreCase)
                        ? "dotnet-ef no está instalado: dotnet tool install --global dotnet-ef, y vuelve a ejecutar stratum merge"
                        : $"dotnet ef falló ({ef.Problem}); {manual}";
                    remaining[snapshot] = why;
                }
            }
        }

        private static string? DuplicatedMigration(string folder) =>
            Directory.EnumerateFiles(folder, "*.cs")
                .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal) && !f.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal))
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .Select(n => n.Contains('_', StringComparison.Ordinal) ? n[(n.IndexOf('_', StringComparison.Ordinal) + 1)..] : n)
                .GroupBy(n => n, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1)?.Key;

        /// <summary>The project "dotnet ef" starts: the Api in clean-ddd, else the one with the migrations.</summary>
        private static string StartupProject(ServiceDefinition definition) =>
            definition.Architecture == Architectures.CleanDdd ? $"src/{definition.Service.Name}.Api" : MigrationReviewer.MigrationsProject(definition);

        private static string[] EfArguments(ServiceDefinition definition, params string[] verb)
        {
            var arguments = new List<string> { "ef" };
            arguments.AddRange(verb);
            arguments.AddRange(["--project", MigrationReviewer.MigrationsProject(definition)]);
            if (definition.Architecture == Architectures.CleanDdd)
            {
                arguments.AddRange(["--startup-project", StartupProject(definition)]);
            }

            return [.. arguments];
        }

        // --- Writing and git ------------------------------------------------------------------------------------

        private void ApplyWrites()
        {
            foreach (var (path, content) in writes)
            {
                var full = Full(path);
                if (content is null)
                {
                    if (File.Exists(full))
                    {
                        File.Delete(full);
                    }

                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }
        }

        /// <summary>What is resolved (and has no conflict markers left) goes to git's index.</summary>
        private void Stage()
        {
            foreach (var path in resolved.ToList())
            {
                if (File.Exists(Full(path)) && ModelMerge.HasConflictMarkers(File.ReadAllText(Full(path))))
                {
                    resolved.Remove(path);
                    remaining[path] = "aún tiene marcas de conflicto";
                }
            }

            var paths = resolved.Where(unmerged.Contains).ToList();
            foreach (var chunk in paths.Chunk(100))
            {
                var added = Git(root, ["add", "-A", "--", .. chunk]);
                if (!added.Ok)
                {
                    notes.Add("git add falló: " + added.Problem);
                }
            }

            // Generated files git had merged by lines and Stratum rewrote: in the index too.
            var rewritten = writes.Keys.Where(p => !unmerged.Contains(p) && Tracked(p)).ToList();
            foreach (var chunk in rewritten.Chunk(100))
            {
                Git(root, ["add", "-A", "--", .. chunk]);
            }
        }

        private bool Tracked(string path) => Git(root, "ls-files", "--error-unmatch", "--", path).Ok || !File.Exists(Full(path));

        /// <summary>A JSON file merged by meaning, or null when both sides changed the same thing.</summary>
        private string? MergeJson(string path)
        {
            if (Stage(2, path) is not { } mine || Stage(3, path) is not { } theirs)
            {
                return null;
            }

            try
            {
                var common = Stage(1, path) is { } text ? JsonNode.Parse(text) : null;
                var result = JsonMerge.Merge(common, JsonNode.Parse(mine), JsonNode.Parse(theirs));
                if (result.Conflicts.Count > 0 || result.Merged is null)
                {
                    remaining[path] = "las dos ramas cambian lo mismo: " + string.Join("; ", result.Conflicts.Take(3).Select(c => c.Describe()));
                    return null;
                }

                var nl = mine.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                return result.Merged.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
                    .Replace("\n", nl, StringComparison.Ordinal) + nl;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        private readonly Dictionary<string, string?> shown = new(StringComparer.Ordinal);

        /// <summary>A file as one side of the conflict has it: 1 the common version, 2 HEAD, 3 what comes in.</summary>
        private string? Stage(int stage, string path) => Show($":{stage}:{path}");

        private string? AtRef(string reference, string path) => Show($"{reference}:{path}");

        /// <summary>"git show" byte for byte (the tool runner normalizes line endings and trims).</summary>
        private string? Show(string spec)
        {
            if (shown.TryGetValue(spec, out var cached))
            {
                return cached;
            }

            var info = new System.Diagnostics.ProcessStartInfo(GitHubTools.GitExecutable)
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new System.Text.UTF8Encoding(false),
            };
            info.ArgumentList.Add("show");
            info.ArgumentList.Add(spec);
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var process = System.Diagnostics.Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var text = process.ExitCode == 0 ? output.Result : null;
            shown[spec] = text;
            return text;
        }

        private string? Read(string path) => File.Exists(Full(path)) ? File.ReadAllText(Full(path)) : null;

        private string Full(string path) => Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));

        /// <summary>The service folder (relative, "" = the repository) a file belongs to, or null.</summary>
        private string? ServiceOf(string path)
        {
            var folder = path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : string.Empty;
            while (true)
            {
                if (File.Exists(Path.Combine(Full(folder), ServiceGenerator.DefinitionFileName)))
                {
                    return folder;
                }

                if (folder.Length == 0)
                {
                    return null;
                }

                folder = folder.Contains('/', StringComparison.Ordinal) ? folder[..folder.LastIndexOf('/')] : string.Empty;
            }
        }

        private static bool Under(string path, string folder) => folder.Length == 0 || path.StartsWith(folder + "/", StringComparison.Ordinal) || path == folder;

        private static string Local(string folder, string path) => folder.Length == 0 ? path : path[(folder.Length + 1)..];

        private static string Join(string folder, string local) => folder.Length == 0 ? local : $"{folder}/{local}";

        private static string Display(string folder) => folder.Length == 0 ? "(raíz)" : folder;
    }
}
