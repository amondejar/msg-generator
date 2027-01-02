using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.Model;
using Stratum.Core.Templating;

using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio.State;

public sealed class StudioOptions
{
    /// <summary>Folder that contains the services (the "system").</summary>
    public required string Workspace { get; init; }

    /// <summary>Service folder to open on start, relative to <see cref="Workspace"/>.</summary>
    public string? OpenService { get; init; }

    /// <summary>Local folder with packed Stratum.* packages, passed to new services (see "stratum new --package-source").</summary>
    public string? PackageSource { get; init; }

    /// <summary>The port it listens on (an update opens it again on the same one).</summary>
    public int Port { get; init; } = 5150;

    /// <summary>Stratum's tools for the assistant (the MCP's: the CLI gives them; without them, only the Studio's).</summary>
    public Assistant.IStratumTools? Tools { get; init; }
}

/// <summary>Whether there's a newer Stratum on nuget.org: asked once per Studio (and at most every hour), or now.</summary>
public sealed class StratumUpdateCheck
{
    private Task<string?> latest = StratumUpdates.LatestAsync();

    public Task<string?> LatestAsync() => latest;

    /// <summary>"Buscar actualizaciones": asks nuget.org now (null: it couldn't be asked).</summary>
    public Task<string?> RefreshAsync() => latest = StratumUpdates.LatestAsync(useCache: false);
}

public sealed record WorkspaceService(string Directory, ServiceDefinition Definition);

/// <summary>
/// State of one Studio session (one browser tab). Everything is computed with Stratum.Core:
/// the preview and the review screen show exactly what the CLI would generate.
/// </summary>
public sealed class StudioState(StudioOptions options) : IDisposable
{
    public event Action? Changed;

    /// <summary>A stratum.json changed outside the Studio (CLI, MCP, editor): raised off the UI thread, debounced.</summary>
    public event Action? ExternalChange;

    private FileSystemWatcher? watcher;
    private Timer? debounce;
    private DateTimeOffset lastOwnWrite = DateTimeOffset.MinValue;
    private bool opening;

    /// <summary>The open draft has edits not applied yet (an external change then asks before reloading).</summary>
    public bool Dirty { get; private set; }

    /// <summary>The open service changed on disk while it had edits: the layout offers to reload it.</summary>
    public bool ExternalChangePending { get; private set; }

    public string Workspace { get; } = Path.GetFullPath(options.Workspace);

    /// <summary>The team's templates (.stratum folder), looked up from the workspace upwards.</summary>
    public TeamTemplates? Team { get; private set; } = TeamTemplates.Find(options.Workspace);

    public IReadOnlyList<WorkspaceService> Services { get; private set; } = [];

    public ServiceDraft? Current { get; private set; }

    public string? SelectedEntity { get; set; }

    /// <summary>Validation problems of the current draft (shown instead of a plan).</summary>
    public IReadOnlyList<string> Errors { get; private set; } = [];

    public ChangePlan? Plan { get; private set; }

    public IReadOnlyList<GeneratedFile> Preview { get; private set; } = [];

    public string? LastMessage { get; set; }

    public void Initialize()
    {
        if (watcher is null && Directory.Exists(Workspace))
        {
            try
            {
                watcher = new FileSystemWatcher(Workspace, ServiceGenerator.DefinitionFileName)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                watcher.Changed += OnDiskChange;
                watcher.Created += OnDiskChange;
                watcher.Deleted += OnDiskChange;
                watcher.Renamed += OnDiskChange;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException)
            {
                watcher = null;   // no live reload; the rest works
            }
        }

        if (Services.Count == 0)
        {
            Reload();
            if (options.OpenService is { } open && Services.FirstOrDefault(s => s.Directory == open) is { } service)
            {
                Open(service);
            }
        }
    }

    /// <summary>The broker most services of the system use, else Kafka.</summary>
    public string SystemBroker() =>
        EventMapEditor.SystemBroker(Services.Select(s => s.Definition)) ?? MessagingSettings.Kafka;

    /// <summary>
    /// Messaging follows usage: publishing or listening to an event turns it on (with the system's broker) instead of
    /// asking the user to go to another page first.
    /// </summary>
    public void EnsureBroker(ServiceDraft draft, string reason)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Broker is null)
        {
            draft.Broker = SystemBroker();
            draft.BrokerNote = L($"Mensajería activada con {draft.Broker} para {reason}. Puedes cambiar el broker en Mensajería.", $"Messaging turned on with {draft.Broker} to {reason}. You can change the broker in Messaging.");
        }
    }

    private void OnDiskChange(object sender, FileSystemEventArgs e)
    {
        if (DateTimeOffset.UtcNow - lastOwnWrite < TimeSpan.FromSeconds(3))
        {
            return;   // our own Apply
        }

        debounce?.Dispose();
        debounce = new Timer(_ => ExternalChange?.Invoke(), null, TimeSpan.FromMilliseconds(600), Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Call on the UI thread after <see cref="ExternalChange"/>: refreshes the services and the open service (right
    /// away if it has no edits; otherwise it waits for <see cref="ReloadCurrent"/>).
    /// </summary>
    public void HandleExternalChange()
    {
        Reload();
        if (Current is { IsNew: false } open)
        {
            var refreshed = Services.FirstOrDefault(x => FullPath(x.Directory) == FullPath(open.Directory));
            if (refreshed is null)
            {
                Current = null;
            }
            else if (Dirty)
            {
                ExternalChangePending = true;
            }
            else
            {
                Open(refreshed);
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Discards the edits of the open service and loads what is on disk.</summary>
    public void ReloadCurrent()
    {
        Reload();
        ExternalChangePending = false;
        if (Current is { } open && Services.FirstOrDefault(x => FullPath(x.Directory) == FullPath(open.Directory)) is { } refreshed)
        {
            Open(refreshed);
        }

        Changed?.Invoke();
    }

    public void Dispose()
    {
        watcher?.Dispose();
        debounce?.Dispose();
    }

    public void Reload()
    {
        Services = simulated ?? [.. Discover()];
        Team = TeamTemplates.Find(Workspace);   // picks up templates edited while the Studio is open
    }

    /// <summary>Services whose Stratum.* packages aren't at this Stratum's version, with the versions they use.</summary>
    public IReadOnlyList<(WorkspaceService Service, IReadOnlyList<string> Versions)> PackagesBehind() =>
        [.. Services.Select(s => (Service: s, Versions: ServiceUpgrader.PackageVersions(FullPath(s.Directory))))
            .Where(x => x.Versions.Count > 0 && x.Versions.Any(v => v != StratumInfo.Version))];

    /// <summary>
    /// Brings the Stratum.* packages of these services to this version (same as "stratum upgrade"): only
    /// Directory.Packages.props and stratumVersion change; the code doesn't.
    /// </summary>
    public IReadOnlyList<string> UpgradePackages(IEnumerable<WorkspaceService> services)
    {
        var lines = new List<string>();
        lastOwnWrite = DateTimeOffset.UtcNow;
        foreach (var service in services)
        {
            try
            {
                var result = ServiceUpgrader.Upgrade(FullPath(service.Directory), StratumInfo.Version);
                lines.Add($"✔ {service.Definition.Service.Name}: Stratum {result.FromVersion} → {result.ToVersion} ({result.Packages.Count} {L("paquete(s)", "package(s)")}" +
                          (result.Regenerated > 0 ? L($", {result.Regenerated} archivo(s) generados de nuevo)", $", {result.Regenerated} generated file(s) rewritten)") : ")"));
                lines.AddRange(result.Hints.Select(h => "ℹ " + h));
            }
            catch (Exception e) when (e is StratumException or IOException or UnauthorizedAccessException)
            {
                lines.Add($"✘ {service.Definition.Service.Name}: {e.Message}");
            }
        }

        Reload();
        if (!Dirty && Current is { IsNew: false } current && Services.FirstOrDefault(s => s.Directory == current.Directory) is { } reopened)
        {
            Open(reopened);
        }

        Changed?.Invoke();
        return lines;
    }

    /// <summary>Copies again the contracts these services listen to (same as "stratum subscribe --sync"), on disk.</summary>
    public IReadOnlyList<string> UpdateCopies(IEnumerable<string> services)
    {
        var lines = new List<string>();
        lastOwnWrite = DateTimeOffset.UtcNow;
        foreach (var name in services)
        {
            if (Services.FirstOrDefault(s => s.Definition.Service.Name == name) is not { } service)
            {
                continue;
            }

            try
            {
                var path = FullPath(service.Directory);
                var updated = ServicePlanner.SyncSubscriptions(service.Definition, Services.Select(s => s.Definition));
                var plan = ServicePlanner.Plan(path, service.Definition, updated, new GenerationOptions { Team = Stratum.Core.Templating.TeamTemplates.Find(path) });
                plan.Apply();
                lines.Add(L($"✔ {name}: su copia está al día ({plan.Changes.Count} archivo(s)). Pasa sus tests.", $"✔ {name}: its copy is up to date ({plan.Changes.Count} file(s)). Run its tests."));
            }
            catch (Exception e) when (e is StratumException or IOException or UnauthorizedAccessException)
            {
                lines.Add($"✘ {name}: {e.Message}");
            }
        }

        Reload();
        if (!Dirty && Current is { IsNew: false } current && Services.FirstOrDefault(s => s.Directory == current.Directory) is { } reopened)
        {
            Open(reopened);
        }

        Changed?.Invoke();
        return lines;
    }

    /// <summary>A new entity as stratum.json keeps it: 1–N and "restrict" are the defaults, so they aren't written.</summary>
    private static EntityDefinition Normalized(EntityDefinition entity) => entity with
    {
        Properties = [.. entity.Properties.Select(p => p.References is null ? p : p with
        {
            Unique = p.Unique == true ? true : null,
            OnDelete = p.OnDelete is null or DeleteBehaviors.Restrict ? null : p.OnDelete,
        })],
    };

    public void Open(WorkspaceService service)
    {
        Current = ServiceDraft.ForExisting(service.Directory, service.Definition);
        // A service the change creates isn't on disk yet: it'll have Stratum's wiring.
        Current.UsesWiring = ChangeMode is not null && !File.Exists(Path.Combine(Workspace, service.Directory, ServiceGenerator.DefinitionFileName))
            || ServicePlanner.UsesStratumWiring(Path.Combine(Workspace, service.Directory), service.Definition);
        SelectedEntity = Current.Entities.FirstOrDefault()?.Name;
        ExternalChangePending = false;
        opening = true;
        try
        {
            Recompute();
        }
        finally
        {
            opening = false;
        }

        Dirty = false;
    }

    /// <param name="location">Folder where the service folder is created. Null: the workspace. Elsewhere, the
    /// service is listed in stratum.workspace.json so the Studio and the AppHost find it.</param>
    public void StartNewService(string name, string? location = null)
    {
        var normalized = ServiceName.Normalize(name);
        NameClashes.CheckServiceName(normalized);
        var parent = string.IsNullOrWhiteSpace(location) ? Workspace : Path.GetFullPath(Path.Combine(Workspace, location.Trim()));
        if (Directory.Exists(parent) && Directory.EnumerateFiles(parent, "*.csproj").Any())
        {
            throw new StratumException(L($"'{parent}' es la carpeta de un proyecto .NET: elige la carpeta donde quieres el servicio.", $"'{parent}' is the folder of a .NET project: choose the folder where you want the service."));
        }

        for (var folder = new DirectoryInfo(parent); folder is not null; folder = folder.Parent)
        {
            if (ServiceGenerator.FindDefinition(folder.FullName) is not null)
            {
                throw new StratumException(L($"'{folder.FullName}' ya es un servicio: no se crean servicios dentro de otro. Elige una carpeta del sistema que no sea un servicio.", $"'{folder.FullName}' is already a service: services aren't created inside another. Choose a folder of the system that isn't a service."));
            }

            if (string.Equals(folder.FullName.TrimEnd(Path.DirectorySeparatorChar), Workspace.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        var full = Path.Combine(parent, ServiceName.ToKebab(normalized));
        if (Directory.Exists(full))
        {
            throw new StratumException(L($"Ya existe la carpeta '{full}'.", $"The folder '{full}' already exists."));
        }

        // Inside the workspace: relative ("orders"); elsewhere: the full path.
        var directory = WorkspaceFile.IsInside(Workspace, full) ? Path.GetRelativePath(Workspace, full) : full;
        Current = new ServiceDraft { Directory = directory, IsNew = true, Name = normalized };
        SelectedEntity = null;
        Recompute();
    }

    /// <summary>
    /// A new service drafted from an OpenAPI document (file relative to the system, absolute, or URL): its entities
    /// and operations are filled in to review before applying. Returns the import report.
    /// </summary>
    public string StartFromOpenApi(string source, string? architecture, string? location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        source = source.Trim();
        string text;
        if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                text = http.GetStringAsync(new Uri(source)).GetAwaiter().GetResult();
            }
            catch (HttpRequestException ex)
            {
                throw new StratumException(L($"No se pudo descargar {source}: {ex.Message}", $"Couldn't download {source}: {ex.Message}"), ex);
            }
        }
        else
        {
            var path = Path.GetFullPath(Path.Combine(Workspace, source));
            text = File.Exists(path) ? File.ReadAllText(path) : throw new StratumException(L($"No existe el archivo '{path}'.", $"The file '{path}' doesn't exist."));
        }

        var prepared = Stratum.Core.Import.OpenApiImporter.Prepare(Stratum.Core.Import.OpenApiImporter.Load(text), null, null, architecture);
        StartNewService(prepared.ServiceName, location);
        var draft = Current!;
        draft.Architecture = prepared.Architecture;
        draft.Entities.AddRange(prepared.Entities.Select(e => EntityDraft.From(e, isNew: true)));
        draft.Enums.AddRange(prepared.Enums.Select(e => new EnumDraft { Name = e.Name, Values = string.Join(", ", e.Values) }));
        draft.Types.AddRange(prepared.Types.Select(t => new TypeDraft { Name = t.Name, Properties = PropertyTypes.Spec(t.Properties), ValueObject = t.IsValueObject }));
        SelectedEntity = prepared.Entities.FirstOrDefault()?.Name;
        Recompute();
        return prepared.Report();
    }

    public EntityDraft AddEntity()
    {
        var draft = Current ?? throw new InvalidOperationException(L("No hay servicio abierto.", "No service is open."));
        var name = "Entity";
        for (var i = 2; draft.Entities.Any(e => e.Name == name); i++)
        {
            name = $"Entity{i}";
        }

        var entity = new EntityDraft { Name = name, IsNew = true };
        entity.Properties.Add(new PropertyDraft { Name = "Name", Type = "string" });
        draft.Entities.Add(entity);
        SelectedEntity = entity.Name;
        Recompute();
        return entity;
    }

    /// <summary>A new entity disappears from the draft; an existing one is marked (and can be restored).</summary>
    public void RemoveEntity(EntityDraft entity)
    {
        if (Current is null)
        {
            return;
        }

        if (entity.IsNew)
        {
            Current.Entities.Remove(entity);
            SelectedEntity = Current.Entities.FirstOrDefault()?.Name;
        }
        else
        {
            entity.Removed = !entity.Removed;
        }

        Recompute();
    }

    /// <summary>Forgets every unapplied edit of the open service.</summary>
    public void Discard()
    {
        if (Current is { IsNew: false } draft && Services.FirstOrDefault(s => s.Directory == draft.Directory) is { } service)
        {
            var selected = SelectedEntity;
            Open(service);
            SelectedEntity = Current?.Entities.Any(e => e.Name == selected) == true ? selected : SelectedEntity;
            Changed?.Invoke();
        }
    }

    /// <summary>The open service with its unapplied changes (null when they can't be read yet).</summary>
    public ServiceDefinition? Model { get; private set; }

    /// <summary>Recalculates preview and plan after any edit.</summary>
    public void Recompute()
    {
        if (!opening)
        {
            Dirty = true;
        }

        Plan = null;
        Model = null;
        StagedChanges = [];
        Preview = [];
        var errors = new List<string>();

        if (Current is { } draft)
        {
            try
            {
                var definition = BuildDefinition(draft, errors);
                Model = definition;
                Preview = ServiceGenerator.Generate(definition, new GenerationOptions { Team = Team });

                if (errors.Count == 0 && ChangeMode is not null)
                {
                    // In change mode nothing is written: what changes is said in words, against the design so far.
                    var before = draft.IsNew ? null : Services.FirstOrDefault(s => s.Directory == draft.Directory)?.Definition;
                    StagedChanges = ModelDiff.Compare(before, definition);
                }
                else if (errors.Count == 0)
                {
                    Plan = draft.IsNew
                        ? ServicePlanner.NewService(Path.Combine(Workspace, draft.Directory), definition, PackageOptions())
                        : PlanForExisting(draft, definition);
                }
            }
            catch (StratumException ex)
            {
                errors.Add(ex.Message);
            }
        }

        Errors = errors;
        Changed?.Invoke();
    }

    /// <param name="consumers">Also the services that listen to its events (their contracts and replicas follow).</param>
    public void ApplyPlan(bool consumers = true)
    {
        if (Plan is null || Current is null)
        {
            return;
        }

        var plan = consumers ? Plan : Plan with { Consumers = [] };
        var count = plan.Changes.Count;
        lastOwnWrite = DateTimeOffset.UtcNow;
        var full = FullPath(Current.Directory);
        var before = HasEntitiesInDatabase(full);
        plan.Apply();
        WorkspaceFile.Add(Workspace, full);   // no-op inside the workspace
        CodeOwners.Update(full);              // its owners, in its CODEOWNERS and the system's
        Reload();
        LastMessage = L($"✔ {count} archivo(s) escritos en {full}", $"✔ {count} file(s) written in {full}")
            + (plan.Consumers.Count == 0 ? string.Empty
                : L($" · también {string.Join(", ", plan.Consumers.Select(c => c.Service))}", $" · also {string.Join(", ", plan.Consumers.Select(c => c.Service))}")
                  + (plan.Consumers.Any(c => c.NeedsMigration)
                      ? L($" (crea la migración de {string.Join(", ", plan.Consumers.Where(c => c.NeedsMigration).Select(c => c.Service))}: su réplica cambia)",
                          $" (create the migration of {string.Join(", ", plan.Consumers.Where(c => c.NeedsMigration).Select(c => c.Service))}: its replica changes)")
                      : string.Empty));

        LastMessage += RefreshBackoffice();

        // Its first entities: the Initial migration goes now, before the first run (ApplyPage creates it). Without it
        // the first run creates the tables with EnsureCreated, and later changes never reach the database.
        InitialMigrationFor = !before && HasEntitiesInDatabase(full) && Unmigrated(full) ? full : null;

        if (Services.FirstOrDefault(s => FullPath(s.Directory) == full) is { } service)
        {
            Open(service);
        }
    }

    /// <summary>
    /// A file of the open service by name ("Order.Ship.cs", "OrderShippedHandler.cs"), wherever Stratum put it; null
    /// when it doesn't exist yet (not applied).
    /// </summary>
    public string? FindServiceFile(string fileName)
    {
        if (Current is not { IsNew: false } open)
        {
            return null;
        }

        var root = FullPath(open.Directory);
        try
        {
            return Directory.Exists(root)
                ? Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories)
                    .FirstOrDefault(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                         && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The service whose first entities were just applied (its Initial migration is due), or null.</summary>
    public string? InitialMigrationFor { get; private set; }

    /// <summary>Services with entities in a database and no migration: their first run would create the tables without one.</summary>
    public IReadOnlyList<WorkspaceService> WithoutMigrations =>
        [.. Services.Where(s => HasTables(s.Definition) && Unmigrated(FullPath(s.Directory)))];

    /// <summary>
    /// The services with migrations whose model (stratum.json) changed after their newest migration: candidates for
    /// "pending changes" (EF would stop them at startup). Only a hint, from the files' dates: "dotnet ef migrations
    /// has-pending-model-changes" says for sure.
    /// </summary>
    public IReadOnlyList<WorkspaceService> ModelNewerThanMigrations =>
        [.. Services.Where(s => HasTables(s.Definition) && ModelNewer(FullPath(s.Directory), s.Definition)
                                && !(modelChecked.TryGetValue(FullPath(s.Directory), out var at) && at == ModelWrittenAt(FullPath(s.Directory))))];

    /// <summary>EF said the model has no pending changes: not asked again until stratum.json changes.</summary>
    public void ModelUpToDate(string serviceDirectory) => modelChecked[serviceDirectory] = ModelWrittenAt(serviceDirectory);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> modelChecked = new(StringComparer.Ordinal);

    private static DateTime ModelWrittenAt(string serviceDirectory) =>
        File.GetLastWriteTimeUtc(Path.Combine(serviceDirectory, ServiceGenerator.DefinitionFileName));

    private static bool ModelNewer(string serviceDirectory, ServiceDefinition definition)
    {
        try
        {
            var folder = Path.Combine(serviceDirectory, MigrationReviewer.MigrationsProject(definition), "Migrations");
            var model = Path.Combine(serviceDirectory, ServiceGenerator.DefinitionFileName);
            var migrations = MigrationReviewer.List(serviceDirectory, definition);
            if (!Directory.Exists(folder) || !File.Exists(model) || migrations.Count == 0)
            {
                return false;   // no migrations: the Initial one is created on its own
            }

            // The migrations themselves, not the snapshot (undoing one rewrites it).
            var newest = migrations.Select(m => Path.Combine(folder, m + ".cs")).Where(File.Exists).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            return File.GetLastWriteTimeUtc(model) > newest.AddSeconds(2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StratumException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>A database with tables of its own: the entities', or a worker's (inbox, outbox, replicas).</summary>
    private static bool HasTables(ServiceDefinition definition) =>
        definition.HasMigrations && (definition.Entities.Count > 0 || definition.IsWorker);

    private static bool HasEntitiesInDatabase(string serviceDirectory)
    {
        try
        {
            return File.Exists(Path.Combine(serviceDirectory, ServiceGenerator.DefinitionFileName))
                   && HasTables(ServicePlanner.Load(serviceDirectory));
        }
        catch (StratumException)
        {
            return false;
        }
    }

    private static bool Unmigrated(string serviceDirectory)
    {
        try
        {
            return MigrationReviewer.List(serviceDirectory, ServicePlanner.Load(serviceDirectory)).Count == 0;
        }
        catch (StratumException)
        {
            return false;
        }
    }

    public string FullPath(string serviceDirectory) => Path.GetFullPath(Path.Combine(Workspace, serviceDirectory));

    /// <summary>True for services outside the workspace folder (listed in stratum.workspace.json).</summary>
    public bool IsExternal(WorkspaceService service) => !WorkspaceFile.IsInside(Workspace, FullPath(service.Directory));

    /// <summary>Adds an existing Stratum service from another folder to this system.</summary>
    public void AddExternalService(string directory)
    {
        var full = Path.GetFullPath(Path.Combine(Workspace, directory.Trim()));
        if (!WorkspaceFile.Add(Workspace, full) && !Services.Any(s => FullPath(s.Directory) == full))
        {
            throw new StratumException(L($"'{full}' no se ha añadido: ¿tiene src/<Servicio>.Api?", $"'{full}' wasn't added: does it have src/<Service>.Api?"));
        }

        Reload();
        Changed?.Invoke();
    }

    /// <summary>Stops showing an external service (its files stay where they are).</summary>
    public void ForgetService(WorkspaceService service)
    {
        WorkspaceFile.Remove(Workspace, FullPath(service.Directory));
        Reload();
        Changed?.Invoke();
    }

    /// <summary>Events published by the other services of the system, ready to subscribe to.</summary>
    public IReadOnlyList<Subscription> AvailableEvents(ServiceDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var own = draft.IsNew ? null : FullPath(draft.Directory);
        return [.. Services
            .Where(s => FullPath(s.Directory) != own && s.Definition.Messaging is not null)
            .SelectMany(s => IntegrationEvents.Of(s.Definition).Select(e => ServicePlanner.SubscriptionTo(s.Definition, e.Entity.Name, e.Name)))
            .OrderBy(s => s.Topic, StringComparer.Ordinal)];
    }

    /// <summary>Entities of the other services a replica can copy: they publish Created, Updated and Deleted.</summary>
    public IReadOnlyList<(ServiceDefinition Publisher, string Entity, IReadOnlyList<PropertyDefinition> Fields)> ReplicaCandidates(ServiceDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var own = draft.IsNew ? null : FullPath(draft.Directory);
        return [.. Services
            .Where(s => FullPath(s.Directory) != own && s.Definition.Messaging is not null)
            .SelectMany(s => s.Definition.Entities
                .Where(e => Subscription.Events.All(e.PublishesEvent) && !draft.Replicas.Any(r => r.Entity == e.Name))
                .Select(e => (s.Definition, e.Name, Replicas.Copiable(ServicePlanner.SubscriptionTo(s.Definition, e.Name, Subscription.Created)))))
            .OrderBy(x => x.Definition.Service.Name, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal)];
    }

    /// <summary>Adds a replica to the draft (the change is applied with the rest).</summary>
    public void AddReplica(ServiceDraft draft, ServiceDefinition publisher, string entity, IReadOnlyList<PropertyDefinition> fields)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(publisher);
        draft.Replicas.Add(new ReplicaDefinition { Service = publisher.Service.Name, Entity = entity, Properties = [.. fields] });
        foreach (var name in Subscription.Events)
        {
            var subscription = ServicePlanner.SubscriptionTo(publisher, entity, name) with { Handler = false };
            draft.ReplicaSubscriptions.RemoveAll(s => s.Topic == subscription.Topic);
            draft.ReplicaSubscriptions.Add(subscription);
        }

        EnsureBroker(draft, L("la réplica de ", "the replica of ") + entity);
        Recompute();
    }

    /// <summary>Copies again the contract of the replica's events from the publisher (its fields that still exist stay).</summary>
    public void RefreshReplica(ServiceDraft draft, ReplicaDefinition replica)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(replica);
        foreach (var (subscription, latest, _) in SubscriptionProblems(draft).Where(p => p.Current is not null && draft.ReplicaSubscriptions.Contains(p.Subscription)))
        {
            draft.ReplicaSubscriptions[draft.ReplicaSubscriptions.IndexOf(subscription)] = latest! with { Handler = false };
        }

        var created = draft.ReplicaSubscriptions.First(s => s.Service == replica.Service && s.Entity == replica.Entity && s.Event == Subscription.Created);
        var copiable = Replicas.Copiable(created);
        draft.Replicas[draft.Replicas.IndexOf(replica)] = replica with
        {
            Properties = [.. replica.Properties.Select(p => copiable.FirstOrDefault(c => c.Name == p.Name)).OfType<PropertyDefinition>()],
        };
        Recompute();
    }

    /// <summary>Subscriptions of the draft whose contract changed in the publisher (or that it no longer publishes).</summary>
    public IReadOnlyList<(Subscription Subscription, Subscription? Current, string Problem)> SubscriptionProblems(ServiceDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var probe = new ServiceDefinition
        {
            Service = new ServiceInfo { Name = draft.Name },
            Architecture = draft.Architecture,
            Subscriptions = [.. draft.Subscriptions, .. draft.ReplicaSubscriptions],
        };
        return ServicePlanner.CheckSubscriptions(probe, Services.Select(s => s.Definition));
    }

    /// <summary>Everything removing the open service implies (nothing is touched).</summary>
    public ServiceRemovalPlan PlanRemoval(ServiceDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return ServiceRemoval.Plan(Workspace, FullPath(draft.Directory));
    }

    /// <summary>Removes the service (see <see cref="ServiceRemoval"/>) and closes it.</summary>
    public IReadOnlyList<string> RemoveService(ServiceRemovalPlan plan, bool deleteFolder, bool dropDatabase = false)
    {
        var done = ServiceRemoval.Apply(plan, deleteFolder, dropDatabase);
        Current = null;
        SelectedEntity = null;
        Plan = null;
        Reload();
        LastMessage = L($"✔ {plan.ServiceName} eliminado. ", $"✔ {plan.ServiceName} deleted. ") + string.Join(" ", done);
        Changed?.Invoke();
        return done;
    }

    /// <summary>Other services subscribed to the events of an entity of the open service.</summary>
    public IReadOnlyList<string> ConsumersOf(ServiceDraft draft, string entity)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return [.. Services
            .Where(s => (s.Definition.Subscriptions ?? []).Any(sub => sub.Service == draft.Name && sub.Entity == entity))
            .Select(s => s.Definition.Service.Name)];
    }

    public IReadOnlyList<EventRoute> EventRoutes() => EventMap.Build(Services.Select(s => s.Definition));

    /// <summary>AsyncAPI of the system's events, as YAML (what <c>stratum events asyncapi</c> writes).</summary>
    public string AsyncApiYaml() =>
        AsyncApiDocument.ToYaml(AsyncApiDocument.Build(Services.Select(s => s.Definition), $"{new DirectoryInfo(Workspace).Name} events"));

    /// <summary>Writes asyncapi.yaml in the system folder and returns its path.</summary>
    public string ExportAsyncApi()
    {
        var path = Path.Combine(Workspace, "asyncapi.yaml");
        File.WriteAllText(path, AsyncApiYaml());
        return path;
    }

    public AspireResult GenerateAppHost(string name)
    {
        var result = AspireGenerator.Generate(Workspace, ServiceName.Normalize(name), [.. AspireGenerator.Discover(Workspace)]);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>Where the system deploys (the AppHost's StratumDeploy): docker, azure or none.</summary>
    public IReadOnlyList<string> DeployTargets =>
        ExistingAppHost is { } appHost ? AspireGenerator.Deploy(Workspace, appHost[..^".AppHost".Length]) : [];

    /// <summary>Turns a deploy target on or off (and generates the AppHost if it doesn't exist yet).</summary>
    public AspireResult SetDeploy(string systemName, string target, bool on)
    {
        var targets = DeployTargets.Where(t => t != target).Concat(on ? [target] : []).ToList();
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], targets);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The public address of the system's server (the AppHost's StratumPublicUrl), or null.</summary>
    public string? PublicUrl =>
        ExistingAppHost is { } appHost ? AspireGenerator.PublicUrl(Workspace, appHost[..^".AppHost".Length]) : null;

    /// <summary>The backups of the system on its server ("stratum deploy backups on"), or null.</summary>
    public ServerBackups? Backups => ExistingAppHost is { } appHost ? ServerBackups.Of(Workspace, appHost[..^".AppHost".Length]) : null;

    /// <summary>Turns the backups on (or changes them), or off with <see cref="ServerBackups.Off"/>; and GitHub's look at them, if it deploys from there.</summary>
    public AspireResult SetBackups(ServerBackups backups)
    {
        lastOwnWrite = DateTimeOffset.UtcNow;
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : AspireGenerator.DefaultSystemName(Workspace);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], DeployTargets, backups: backups);
        if (Stratum.Core.GitHub.ContinuousDeploy.Auto(Workspace) is { } auto)
        {
            Stratum.Core.GitHub.ContinuousDeploy.Enable(Workspace, auto);
        }

        return result;
    }

    /// <summary>Whether Grafana goes with the system on its server (the AppHost's StratumMonitoring).</summary>
    public bool Monitoring =>
        ExistingAppHost is { } appHost && AspireGenerator.Monitoring(Workspace, appHost[..^".AppHost".Length]);

    /// <summary>Puts or takes out Grafana on the system's server.</summary>
    public AspireResult SetMonitoring(string systemName, bool on)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], DeployTargets, monitoring: on);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>Sets ("https://...") or takes out ("none") the public address of the server where the system deploys with Docker.</summary>
    public AspireResult SetPublicUrl(string systemName, string url)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], DeployTargets, publicUrl: url);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The gateway's mode (the AppHost's StratumGateway): proxy, bff, or null without a gateway.</summary>
    public string? GatewayMode =>
        ExistingAppHost is { } appHost ? GatewayGenerator.Mode(Workspace, appHost[..^".AppHost".Length]) : null;

    /// <summary>Turns the gateway on (proxy or bff) or off ("none"); generates the AppHost if it doesn't exist yet.</summary>
    public AspireResult SetGateway(string systemName, string mode)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], gateway: mode);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The system has a backoffice (the AppHost's StratumBackoffice): React + Vite, served by the gateway in /backoffice/.</summary>
    public bool HasBackoffice =>
        ExistingAppHost is { } appHost && BackofficeGenerator.Enabled(Workspace, appHost[..^".AppHost".Length]);

    /// <summary>The backoffice's project ("Shop.Backoffice"), whether it exists or not.</summary>
    public string? BackofficeProject =>
        ExistingAppHost is { } appHost ? BackofficeGenerator.ProjectName(appHost[..^".AppHost".Length]) : null;

    /// <summary>Adds the backoffice (and the gateway it needs) or takes it out of the AppHost (its folder stays).</summary>
    public AspireResult SetBackoffice(string systemName, bool on)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], backoffice: on);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The system has a public web (the AppHost's StratumWeb), designed with Lienzo.</summary>
    public bool HasWeb =>
        ExistingAppHost is { } appHost && appHost[..^".AppHost".Length] is var system && WebGenerator.Enabled(Workspace, system) && Directory.Exists(Path.Combine(Workspace, WebGenerator.ProjectName(system)));

    /// <summary>Adds the public web (and the gateway it needs) or takes it out of the AppHost (its folder stays).</summary>
    public AspireResult SetWeb(bool on)
    {
        var result = AspireGenerator.Generate(Workspace, AspireGenerator.DefaultSystemName(Workspace), [.. AspireGenerator.Discover(Workspace)], web: on);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>Makes the pages chosen in the assistant, with their names (the labels of each entity).</summary>
    public WebPagesResult CreatePages(WebHome home, IReadOnlyList<WebPageChoice> choices)
    {
        if (Dirty && Current is { } open)
        {
            throw new StratumException(L($"Tienes cambios sin aplicar en {open.Name}. Aplícalos o descártalos antes: las páginas se hacen con lo que hay en tus servicios.", $"You have changes to apply in {open.Name}. Apply or discard them first: the pages are made with what your services have."));
        }

        lastOwnWrite = DateTimeOffset.UtcNow;
        try
        {
            return WebPages.Create(Workspace, AspireGenerator.DefaultSystemName(Workspace), home, choices);
        }
        finally
        {
            lastOwnWrite = DateTimeOffset.UtcNow;
            Reload();
            if (Current is { IsNew: false } current && Services.FirstOrDefault(s => s.Directory == current.Directory) is { } reopened)
            {
                Open(reopened);
            }

            Changed?.Invoke();
        }
    }

    /// <summary>Whether customers can make their own account, and the role they get.</summary>
    public AspireResult SetRegistration(bool open, string? role)
    {
        var result = IdentityGenerator.SetRegistration(Workspace, AspireGenerator.DefaultSystemName(Workspace), open, role);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// After applying a service: the backoffice's generated files (its model, its API) and the web's data follow the change. Nothing when the
    /// system has neither; a problem is reported, never thrown (the service is already written).
    /// </summary>
    private string? RefreshBackoffice()
    {
        var web = HasWeb;
        if (!HasBackoffice && !web)
        {
            return null;
        }

        try
        {
            var name = ExistingAppHost![..^".AppHost".Length];
            var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)]);
            var touched = result.Created.Concat(result.Updated).Count(f => f.Contains("/src/stratum/", StringComparison.Ordinal));
            var said = touched == 0 ? null : L($" · backoffice al día ({touched} archivo(s))", $" · backoffice up to date ({touched} file(s))");
            if (web && result.Notes.FirstOrDefault(n => n.Contains("web", StringComparison.Ordinal)) is { } pending)
            {
                return said + " · ⚠ " + pending;
            }

            return web && result.Updated.Contains(WebGenerator.DataFile(name)) ? said + L(" · datos de la web al día", " · the website's data up to date") : said;
        }
        catch (Exception e) when (e is StratumException or IOException or UnauthorizedAccessException)
        {
            return L($" · ⚠ el sistema (backoffice, web) no se ha puesto al día: {e.Message}", $" · ⚠ the system (back office, website) wasn't brought up to date: {e.Message}");
        }
    }

    /// <summary>The system runs as a modular monolith (the AppHost's StratumMonolith): the services inside the gateway.</summary>
    public bool IsMonolith =>
        ExistingAppHost is { } appHost && GatewayGenerator.Monolith(Workspace, appHost[..^".AppHost".Length]);

    /// <summary>The services taken out of the monolith (microservices next to it).</summary>
    public IReadOnlySet<string> MonolithExtracted =>
        ExistingAppHost is { } appHost ? GatewayGenerator.Extracted(Workspace, appHost[..^".AppHost".Length]) : new HashSet<string>();

    /// <summary>What taking <paramref name="service"/> out of the monolith (or back in) would do with its data.</summary>
    public SchemaTransferPlan ExtractTransfer(string systemName, string service, bool outside)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var target = AspireGenerator.Discover(Workspace).Where(s => s.ResourceName == service).ToList();
        return SchemaTransfer.Plan(Workspace, name, target, toMonolith: !outside);
    }

    /// <summary>Takes a service out of the monolith (a microservice next to it, with its own database) or back in.</summary>
    public AspireResult SetExtracted(string systemName, string service, bool outside, bool moveData)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        if (moveData)
        {
            foreach (var move in ExtractTransfer(systemName, service, outside).Moves)
            {
                var (ok, message) = SchemaTransfer.Move(ExistingAppHost, move);
                if (!ok)
                {
                    throw new StratumException(message + L(" No se ha cambiado nada más.", " Nothing else has changed."));
                }
            }
        }

        var extracted = GatewayGenerator.Extracted(Workspace, name).ToHashSet(StringComparer.Ordinal);
        if (outside)
        {
            extracted.Add(service);
        }
        else
        {
            extracted.Remove(service);
        }

        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], extracted: extracted);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>What switching to <paramref name="on"/> would do with the data (each service's schema between databases).</summary>
    public SchemaTransferPlan MonolithTransfer(string systemName, bool on)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var outside = GatewayGenerator.Extracted(Workspace, name);   // already in their own database
        return SchemaTransfer.Plan(Workspace, name, [.. AspireGenerator.Discover(Workspace).Where(s => !outside.Contains(s.ResourceName))], toMonolith: on);
    }

    /// <summary>Modular monolith on (every service inside the gateway's process; proxy gateway if there was none) or off.</summary>
    public AspireResult SetMonolith(string systemName, bool on, bool moveData = false)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var services = AspireGenerator.Discover(Workspace);
        if (moveData)
        {
            // The data first: if a move fails, the mode doesn't change.
            foreach (var move in MonolithTransfer(systemName, on).Moves)
            {
                var (ok, message) = SchemaTransfer.Move(ExistingAppHost, move);
                if (!ok)
                {
                    throw new StratumException(message + L(" El modo del sistema no ha cambiado.", " The system's mode hasn't changed."));
                }
            }
        }

        var result = AspireGenerator.Generate(Workspace, name, [.. services], monolith: on);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The identity provider for development (the AppHost's StratumIdentity): keycloak, or null.</summary>
    public string? IdentityMode =>
        ExistingAppHost is { } appHost ? IdentityGenerator.Mode(Workspace, appHost[..^".AppHost".Length]) : null;

    /// <summary>Adds Keycloak to the AppHost ("keycloak") or takes it out ("none").</summary>
    public AspireResult SetIdentity(string systemName, string provider)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], identity: provider);
        Reload();
        Changed?.Invoke();
        return result;
    }

    /// <summary>The copies of other services that <paramref name="updated"/> changed (a permission needs one more field of them), in the draft.</summary>
    public void FollowCopies(ServiceDraft draft, ServiceDefinition before, ServiceDefinition updated)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(updated);
        foreach (var copy in updated.Replicas ?? [])
        {
            var at = draft.Replicas.FindIndex(r => r.Service == copy.Service && r.Entity == copy.Entity);
            if (at < 0 || (before.Replicas ?? []).Any(r => r.Service == copy.Service && r.Entity == copy.Entity && r.Properties.Count == copy.Properties.Count))
            {
                continue;
            }

            draft.Replicas[at] = copy;
            foreach (var subscription in (updated.Subscriptions ?? []).Where(s => s.Service == copy.Service && s.Entity == copy.Entity))
            {
                var mine = draft.ReplicaSubscriptions.FindIndex(s => s.Topic == subscription.Topic);
                if (mine >= 0)
                {
                    draft.ReplicaSubscriptions[mine] = subscription;
                }
            }
        }
    }

    /// <summary>The permissions as the draft has them: the owner's field follows a rename of this same edit; an operation that goes takes its own with it.</summary>
    private static ServiceDefinition WithAccess(ServiceDefinition definition, string name, EntityDraft draft) =>
        Permissions.Set(definition, name, Permissions.Follow(draft.Access,
            draft.Properties.Where(p => p.IsRenamed).ToDictionary(p => p.OriginalName!, p => p.Name.Trim(), StringComparer.Ordinal),
            (ServicePlanner.FindEntity(definition, name).Operations ?? []).Select(o => o.Name).ToHashSet(StringComparer.Ordinal)));

    /// <summary>The lifecycle as the draft has it (when it changed): following this edit's renames, checked like the CLI.</summary>
    private static ServiceDefinition WithLifecycle(ServiceDefinition definition, string entity, EntityDraft draft)
    {
        if (!draft.LifecycleChanged)
        {
            return definition;   // the stored one already followed this edit's renames and removed operations
        }

        var renames = draft.Properties.Where(p => p.IsRenamed).ToDictionary(p => p.OriginalName!, p => p.Name.Trim(), StringComparer.Ordinal);
        var operations = (ServicePlanner.FindEntity(definition, entity).Operations ?? []).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        var lifecycle = draft.Lifecycle is { } l
            ? l with
            {
                Property = renames.GetValueOrDefault(l.Property, l.Property),
                Transitions = [.. l.Transitions.Where(t => operations.Contains(t.Operation))],
            }
            : null;
        return ServicePlanner.SetLifecycle(definition, entity, lifecycle);
    }

    /// <summary>
    /// How the backoffice shows the entity, as the draft has it: following the renames of this same edit (UpdateEntity
    /// renamed the stored ones), and checked like the CLI does.
    /// </summary>
    private static ServiceDefinition WithBackoffice(ServiceDefinition definition, string entity, EntityDraft draft)
    {
        if (!draft.BackofficeChanged)
        {
            return definition;
        }

        var renames = draft.Properties.Where(p => p.IsRenamed).ToDictionary(p => p.OriginalName!, p => p.Name.Trim(), StringComparer.Ordinal);
        var settings = draft.Backoffice?.Renamed(renames);
        var current = ServicePlanner.FindEntity(definition, entity) with { Backoffice = settings is null || settings.IsEmpty ? null : settings };
        if (ModelRules.BackofficeProblems(current).ToList() is { Count: > 0 } problems)
        {
            throw new StratumException(string.Join(" ", problems));
        }

        return definition with { Entities = [.. definition.Entities.Select(e => e.Name == entity ? current : e)] };
    }

    /// <summary>The entity's reads cached (null: the default) or not (false) when the service has the cache.</summary>
    private static ServiceDefinition WithCache(ServiceDefinition definition, string entity, bool cache) =>
        definition with { Entities = [.. definition.Entities.Select(e => e.Name == entity ? e with { Cache = cache ? null : false } : e)] };

    /// <summary>The system's cache server (the AppHost's StratumCache): redis (also when not chosen), valkey or garnet.</summary>
    public string CacheStore =>
        (ExistingAppHost is { } appHost ? AspireGenerator.CacheStore(Workspace, appHost[..^".AppHost".Length]) : null) ?? AspireGenerator.CacheRedis;

    /// <summary>Chooses the cache server of the system (generates the AppHost if it doesn't exist yet).</summary>
    public AspireResult SetCacheStore(string systemName, string store)
    {
        var name = ExistingAppHost is { } appHost ? appHost[..^".AppHost".Length] : ServiceName.Normalize(systemName);
        var result = AspireGenerator.Generate(Workspace, name, [.. AspireGenerator.Discover(Workspace)], cache: store);
        Reload();
        Changed?.Invoke();
        return result;
    }

    public string? ExistingAppHost =>
        Directory.EnumerateDirectories(Workspace, "*.AppHost").Select(Path.GetFileName).FirstOrDefault();

    private ChangePlan PlanForExisting(ServiceDraft draft, ServiceDefinition updated)
    {
        var directory = Path.Combine(Workspace, draft.Directory);
        var current = ServicePlanner.Load(directory);
        var options = new GenerationOptions { Team = Team };
        if (!draft.ConvertWiring)
        {
            return ServicePlanner.Plan(directory, current, updated, options, draft.DeleteOwnFiles, Services.Select(s => s.Definition));
        }

        // Program.cs rewritten to use StratumWiring.g.cs, plus whatever else changed (features, entities).
        var conversion = ServicePlanner.ConvertWiring(directory, current, options);
        var plan = ServicePlanner.Plan(directory, current, updated, options, draft.DeleteOwnFiles, Services.Select(s => s.Definition));
        var converted = conversion.Changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        return plan with
        {
            Changes = [.. conversion.Changes.Select(c => plan.Changes.FirstOrDefault(p => p.Path == c.Path) is { } regenerated && c.Kind != ChangeKind.Replace ? regenerated : c),
                       .. plan.Changes.Where(c => !converted.Contains(c.Path))],
            Warnings = [.. conversion.Warnings, .. plan.Warnings],
        };
    }

    private ServiceDefinition BuildDefinition(ServiceDraft draft, List<string> errors)
    {
        var definition = draft.IsNew
            ? new ServiceDefinition
            {
                Service = new ServiceInfo { Name = ServiceName.Normalize(draft.Name) },
                Architecture = draft.Architecture,
                Features = draft.Features,
                StratumVersion = draft.StratumVersion,
                Messaging = draft.Broker is null ? null : new MessagingSettings { Broker = draft.Broker },
            }
            // In change mode, the service as the change's design leaves it: on disk it may not have what the design adds
            // (or not be there at all, if the change creates it).
            : ChangeMode is not null && Services.FirstOrDefault(s => s.Directory == draft.Directory) is { } designed ? designed.Definition
            : ServicePlanner.Load(Path.Combine(Workspace, draft.Directory));
        var unwritten = ChangeMode is not null && !File.Exists(Path.Combine(Workspace, draft.Directory, ServiceGenerator.DefinitionFileName));
        if (draft.IsNew && draft.IsWorker)
        {
            definition = ServiceKinds.AsWorker(definition, draft.Provider);
        }

        // Its processes, at the end: what they mention may be changing too.
        definition = definition with { Processes = null };

        // Its owners (CODEOWNERS, written when applying).
        try
        {
            var owners = CodeOwners.Parse([draft.Owners]);
            definition = definition with { Service = definition.Service with { Owners = owners.Count == 0 ? null : owners } };
        }
        catch (StratumException ex)
        {
            errors.Add(ex.Message);
        }

        // Enumerations first: entity properties may use them.
        try
        {
            var enums = draft.ToEnums();
            foreach (var renamed in draft.Enums.Where(e => e.OriginalName is not null && !string.Equals(e.OriginalName, e.Name.Trim(), StringComparison.Ordinal)))
            {
                if (ModelRules.EnumUsages(definition, renamed.OriginalName!) is { Count: > 0 } usages)
                {
                    errors.Add(L($"No se puede renombrar {renamed.OriginalName}: lo usan {string.Join(", ", usages)}.", $"{renamed.OriginalName} can't be renamed: it's used by {string.Join(", ", usages)}."));
                }
            }

            definition = definition with { Enums = enums };
        }
        catch (StratumException ex)
        {
            errors.Add(ex.Message);
        }

        // Item types next: they may use enumerations, and entity lists use them.
        try
        {
            var types = draft.ToTypes(definition.EnumNames);
            foreach (var renamed in draft.Types.Where(t => t.OriginalName is not null && !string.Equals(t.OriginalName, t.Name.Trim(), StringComparison.Ordinal)))
            {
                if (ModelRules.TypeUsages(definition, renamed.OriginalName!) is { Count: > 0 } usages)
                {
                    errors.Add(L($"No se puede renombrar {renamed.OriginalName}: lo usan {string.Join(", ", usages)}.", $"{renamed.OriginalName} can't be renamed: it's used by {string.Join(", ", usages)}."));
                }
            }

            definition = definition with { Types = types };
        }
        catch (StratumException ex)
        {
            errors.Add(ex.Message);
        }

        if (!draft.IsNew && draft.Features != definition.Features)
        {
            definition = draft.ConvertWiring || unwritten
                ? definition with { Features = draft.Features }
                : ServicePlanner.SetFeatures(Path.Combine(Workspace, draft.Directory), definition, draft.Features);
        }

        if (!draft.IsNew && draft.Broker != definition.Messaging?.Broker)
        {
            definition = draft.ConvertWiring || unwritten
                ? definition with { Messaging = draft.Broker is null ? null : new MessagingSettings { Broker = draft.Broker } }
                : ServicePlanner.SetMessaging(Path.Combine(Workspace, draft.Directory), definition, draft.Broker);
        }

        if (draft.Broker is null && draft.Entities.Where(e => !e.Removed).SelectMany(e => e.Operations).Any(o => o.Publish))
        {
            errors.Add(L("Hay operaciones marcadas como Publica y el servicio no tiene mensajería: elige un broker en Mensajería o desmárcalas.", "Some operations are marked Publish and the service has no messaging: choose a broker in Messaging or untick them."));
        }

        var all = draft.AllSubscriptions(definition.Subscriptions);
        var subscriptions = all.Count == 0 ? null : all;
        if (!(subscriptions ?? []).SequenceEqual(definition.Subscriptions ?? []))
        {
            if (subscriptions is not null && definition.Messaging is null)
            {
                errors.Add(L("Para escuchar eventos de otros servicios, activa la mensajería (Servicio → Mensajería).", "To listen to other services' events, turn messaging on (Service → Messaging)."));
            }
            else
            {
                definition = definition with { Subscriptions = subscriptions };
            }
        }

        if (!draft.Replicas.SequenceEqual(definition.Replicas ?? []))
        {
            if (draft.Replicas.Count > 0 && definition.Persistence is null && !draft.Entities.Any(e => !e.Removed))
            {
                errors.Add(L("Para guardar una réplica el servicio necesita base de datos: añade antes una entidad.", "To store a replica the service needs a database: add an entity first."));
            }
            else
            {
                definition = definition with { Replicas = draft.Replicas.Count == 0 ? null : [.. draft.Replicas] };
            }
        }

        // Existing entities: convert, remove or update them (same rules as "stratum entity ...").
        foreach (var entity in draft.Entities.Where(e => !e.IsNew))
        {
            try
            {
                if (entity.Removed)
                {
                    definition = ServicePlanner.RemoveEntity(definition, entity.Name);
                    continue;
                }

                if (entity.IsLegacy && !entity.Convert)
                {
                    continue;
                }

                if (entity.IsLegacy)
                {
                    definition = ServicePlanner.ConvertEntity(definition, entity.Name);
                }

                var renames = entity.Properties
                    .Where(p => p.IsRenamed)
                    .Select(p => new PropertyRename { Entity = entity.Name, From = p.OriginalName!, To = p.Name.Trim() })
                    .ToList();
                definition = ServicePlanner.UpdateEntity(definition, entity.Name, entity.ToDefinition().Properties, renames, keepRelationOptions: false);
                definition = ServicePlanner.SetOperations(definition, entity.Name, entity.ToOperations(definition.EnumNames, definition.TypeNames));
                if (entity.PublishEvents != ServicePlanner.FindEntity(definition, entity.Name).Publishes && (definition.Messaging is not null || !entity.PublishEvents))
                {
                    definition = ServicePlanner.SetPublishEvents(definition, entity.Name, entity.PublishEvents);
                }

                definition = WithCache(definition, entity.Name, entity.Cache);
                definition = WithBackoffice(definition, entity.Name, entity);
                definition = WithLifecycle(definition, entity.Name, entity);
                definition = entity.Audit == entity.OriginalAudit ? definition : ServicePlanner.SetAudit(definition, entity.Name, entity.Audit);
                definition = entity.AccessChanged ? WithAccess(definition, entity.Name, entity) : definition;
            }
            catch (StratumException ex)
            {
                errors.Add($"{entity.Name}: {ex.Message}");
            }
        }

        // New entities are validated one by one, against everything before them (same rules as the CLI).
        foreach (var entity in draft.Entities.Where(e => e.IsNew))
        {
            try
            {
                var accepted = ServicePlanner.ValidateEntity(Normalized(entity.ToDefinition()), definition) with { Operations = entity.ToOperations(definition.EnumNames, definition.TypeNames) };
                definition = definition with { Entities = [.. definition.Entities, accepted] };
                if (entity.PublishEvents && definition.Messaging is not null)
                {
                    definition = ServicePlanner.SetPublishEvents(definition, accepted.Name, publish: true);
                }

                definition = WithCache(definition, accepted.Name, entity.Cache);
                definition = WithBackoffice(definition, accepted.Name, entity);
                definition = WithLifecycle(definition, accepted.Name, entity);
                definition = entity.Audit ? ServicePlanner.SetAudit(definition, accepted.Name, audit: true) : definition;
                definition = entity.Access is not null ? WithAccess(definition, accepted.Name, entity) : definition;
            }
            catch (StratumException ex)
            {
                errors.Add($"{(string.IsNullOrWhiteSpace(entity.Name) ? L("Entidad sin nombre", "Unnamed entity") : entity.Name)}: {ex.Message}");
            }
        }

        definition = definition with
        {
            Persistence = definition.Persistence
                ?? (definition.Entities.Count > 0 ? PersistenceSettings.For(draft.Provider, definition.Service.Name) : null),
        };

        // Its tables to a schema of their own (services before 0.52): EF moves them in the next migration (RenameTable).
        if (!draft.IsNew && draft.Schema != draft.OriginalSchema && definition.Persistence is { } persistence)
        {
            definition = definition with { Persistence = persistence with { Schema = draft.Schema } };
        }

        // Scheduled jobs, one by one (same rules as "stratum job add").
        var jobs = definition with { Jobs = null };
        foreach (var job in draft.Jobs.Where(j => !string.IsNullOrWhiteSpace(j.Name) || !string.IsNullOrWhiteSpace(j.Every)))
        {
            try
            {
                if (jobs.Jobs?.Any(j => j.Name.Equals(job.Name.Trim(), StringComparison.OrdinalIgnoreCase)) == true)
                {
                    throw new StratumException(L("repetida.", "repeated."));
                }

                jobs = Jobs.Set(jobs, job.Name, job.Every);
            }
            catch (StratumException ex)
            {
                errors.Add($"{L("Tarea", "Job")} {(string.IsNullOrWhiteSpace(job.Name) ? L("sin nombre", "without a name") : job.Name.Trim())}: {ex.Message}");
            }
        }

        if (!(jobs.Jobs ?? []).SequenceEqual(definition.Jobs ?? []))
        {
            definition = definition with { Jobs = jobs.Jobs };
        }

        // Processes, one by one (same rules as "stratum process set"); the ones of an entity that goes, go with it.
        foreach (var process in draft.Processes.Where(p => !draft.Entities.Any(e => e.Removed && e.Name == p.Entity)))
        {
            try
            {
                definition = Flows.Set(definition, process, Services.Select(s => s.Definition));
            }
            catch (StratumException ex)
            {
                errors.Add(ex.Message.StartsWith("Proceso ", StringComparison.Ordinal) ? ex.Message : $"{L("Proceso", "Process")} {process.Name}: {ex.Message}");
            }
        }

        // References and operations involve several entities: checked on the whole model.
        if (errors.Count == 0)
        {
            try
            {
                ModelRules.Validate(definition);
            }
            catch (StratumException ex)
            {
                errors.Add(ex.Message);
            }
        }

        return definition;
    }

    /// <summary>Makes the copy of a service of a system that was read, as a service of this one (1.5).</summary>
    public Core.Adopt.CopyPlan MakeCopy(Core.Adopt.ReadSystem system, Core.Adopt.CopyPlan plan, string? folder)
    {
        var made = Core.Adopt.AdoptCopy.Apply(Workspace, system, plan, folder, PackageOptions());
        Reload();
        Changed?.Invoke();
        return made;
    }

    private GenerationOptions PackageOptions() =>
        new() { LocalPackageSource = options.PackageSource ?? StratumPackages.LocalSource(), Team = Team };

    // ---------- Change mode (0.90) ----------

    /// <summary>The change the Studio is designing (its pages work on the model the change's design leaves), or null.</summary>
    public sealed record ChangeModeInfo(string Id, string Title, IReadOnlyList<string> Failed);

    /// <summary>
    /// Change mode: the Studio shows the services as the change's design leaves them (run on a copy of the system) and
    /// «Revisar y aplicar» keeps the service's definition in the change instead of writing the code. Nothing in the
    /// system changes until the change's «Aplicar al modelo».
    /// </summary>
    public ChangeModeInfo? ChangeMode { get; private set; }

    /// <summary>In change mode, what the open service's edits change, in words, against the design so far.</summary>
    public IReadOnlyList<ModelChange> StagedChanges { get; private set; } = [];

    private IReadOnlyList<WorkspaceService>? simulated;
    private Stratum.Studio.Assistant.IStratumTools? changeTools;

    /// <summary>Enters change mode for a change (or refreshes it): its design runs on a copy and the pages show the result.</summary>
    /// <param name="service">The service to open (the one the change is about); null: the one that was open.</param>
    public void EnterChangeMode(SpecChange change, Stratum.Studio.Assistant.IStratumTools tools, string? service = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(tools);
        var (services, failed) = ChangeModel.Load(tools, change.Id);
        var open = Current?.Directory;
        simulated = [.. services.OrderBy(s => s.Directory, StringComparer.Ordinal)];
        changeTools = tools;
        ChangeMode = new ChangeModeInfo(change.Id, change.Title, failed);
        Reload();
        var wanted = service is null ? null : Services.FirstOrDefault(s => string.Equals(s.Directory.Replace('\\', '/').Trim('/').Split('/')[^1], service, StringComparison.OrdinalIgnoreCase)
                                                                          || string.Equals(s.Definition.Service.Name, service, StringComparison.OrdinalIgnoreCase));
        if ((wanted ?? Services.FirstOrDefault(s => s.Directory == open) ?? Services.FirstOrDefault()) is { } opened)
        {
            Open(opened);
        }
        else
        {
            Current = null;
        }

        Changed?.Invoke();
    }

    /// <summary>Leaves change mode: the pages show the system again (nothing was written to it).</summary>
    public void ExitChangeMode()
    {
        var open = Current?.Directory;
        simulated = null;
        changeTools = null;
        ChangeMode = null;
        StagedChanges = [];
        Reload();
        if (Services.FirstOrDefault(s => s.Directory == open) is { } service)
        {
            Open(service);
        }
        else
        {
            Current = null;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Change mode's «Guardar en el cambio»: the open service's definition goes to the change (docs/cambios/ID/modelo/
    /// servicio.json) and its design applies it (stratum model apply, or stratum new for a service it creates).
    /// </summary>
    public string StageCurrent()
    {
        if (ChangeMode is null || Current is not { } draft)
        {
            return string.Empty;
        }

        var errors = new List<string>();
        var definition = BuildDefinition(draft, errors);
        if (errors.Count > 0)
        {
            throw new StratumException(string.Join(" ", errors));
        }

        return StageDefinition(draft.Directory, definition, draft.IsNew);   // (a service the design creates isn't new here: it's changed after being created)
    }

    /// <summary>Keeps a service's whole definition in the change being designed (see <see cref="StageCurrent"/>).</summary>
    public string StageDefinition(string directory, ServiceDefinition definition, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(definition);
        if (ChangeMode is not { } mode || changeTools is not { } tools)
        {
            throw new StratumException(L("No hay ningún cambio en diseño.", "No change is being designed."));
        }

        var name = ChangeDesign.Stage(SpecChanges.Find(Workspace, mode.Id), directory, definition, isNew);
        EnterChangeMode(SpecChanges.Find(Workspace, mode.Id), tools, name);
        return L($"✔ Guardado en {mode.Id}: {name}. Tu sistema no ha cambiado; se aplica con «Aplicar al modelo» en el cambio.",
                 $"✔ Saved in {mode.Id}: {name}. Your system hasn't changed; it's applied with «Apply to the model» in the change.");
    }

    private IEnumerable<WorkspaceService> Discover()
    {
        foreach (var service in AspireGenerator.Discover(Workspace))
        {
            yield return new WorkspaceService(service.RelativeDirectory, service.Definition);
        }
    }
}
