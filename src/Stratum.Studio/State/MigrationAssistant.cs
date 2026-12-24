using Stratum.Core;
using Stratum.Core.Generation;
using Stratum.Core.Model;

using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio.State;

public enum ModelCheck
{
    Unknown,
    Checking,
    UpToDate,
    Pending,
    Failed,
}

/// <summary>What the Studio knows about the migrations of one service.</summary>
public sealed class MigrationStatus
{
    public ModelCheck Check { get; internal set; }

    /// <summary>Output of the last failed check (usually a build error).</summary>
    public string? CheckOutput { get; internal set; }

    /// <summary>Review of a migration created (or reviewed) from the Studio. Keeps the renames it applied.</summary>
    public MigrationReview? Review { get; internal set; }

    public string? Sql { get; internal set; }

    public string? SqlFor { get; internal set; }

    public bool SqlLoading { get; internal set; }

    public string? Error { get; internal set; }

    /// <summary>The newest migration is applied in the system's database: undoing it means reverting it there first.</summary>
    public MigrationDatabaseState? AppliedIn { get; internal set; }

    /// <summary>What the last undo did besides removing the files (reverted in the database, no database to ask...).</summary>
    public string? UndoNote { get; internal set; }

    /// <summary>
    /// The migration just undone: the entities still have its changes, so the service won't start (EF refuses a model
    /// ahead of its migrations) until a new migration covers them or they're undone in the entities.
    /// </summary>
    public string? ModelAhead { get; internal set; }

    /// <summary>The database couldn't be asked: the panel offers to undo without asking it.</summary>
    public bool CanUndoOffline { get; internal set; }

    public bool Undoing { get; internal set; }
}

/// <summary>
/// Guided migrations (singleton, survives navigation): checks for model changes, creates the migration and
/// reviews it (renames → RenameColumn, data-loss warnings), shows its SQL and undoes it.
/// </summary>
public sealed class MigrationAssistant(ProcessRunner runner)
{
    private readonly Dictionary<string, MigrationStatus> _status = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    private readonly HashSet<string> _creating = new(StringComparer.Ordinal);

    public event Action? Changed;

    /// <summary>A migration of the service is being created (restore, build and "dotnet ef migrations add").</summary>
    public bool IsCreating(string serviceDirectory)
    {
        lock (_lock)
        {
            return _creating.Contains(serviceDirectory);
        }
    }

    public MigrationStatus Get(string serviceDirectory)
    {
        lock (_lock)
        {
            if (!_status.TryGetValue(serviceDirectory, out var status))
            {
                status = new MigrationStatus();
                _status[serviceDirectory] = status;
            }

            return status;
        }
    }

    public static string CreateJob(string serviceDirectory) => ServiceCommands.MigrationsJob(serviceDirectory);

    /// <summary>
    /// "dotnet ef" needs the projects restored (obj/project.assets.json) before it can even read them: a service that
    /// was never built (just created, just cloned) is restored first. Null when everything is ready.
    /// </summary>
    private static async Task<string?> RestoreIfNeededAsync(string serviceDirectory)
    {
        var src = Path.Combine(serviceDirectory, "src");
        var missing = Directory.Exists(src) && Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .Any(project => !File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json")));
        if (!missing)
        {
            return null;
        }

        var (exitCode, output) = await ProcessRunner.RunAsync("dotnet", ["restore"], serviceDirectory, TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        return exitCode == 0 ? null : L("No se pudieron restaurar los paquetes (dotnet restore):", "The packages couldn't be restored (dotnet restore):") + "\n" + Tail(output);
    }

    public static string RemoveJob(string serviceDirectory) => $"ef-remove:{serviceDirectory}";

    /// <summary>"dotnet ef migrations has-pending-model-changes" (builds the service, so it takes a while).</summary>
    public async Task CheckAsync(string serviceDirectory)
    {
        var status = Get(serviceDirectory);
        if (status.Check == ModelCheck.Checking)
        {
            return;
        }

        status.Check = ModelCheck.Checking;
        Notify();

        var definition = ServicePlanner.Load(serviceDirectory);
        if (await RestoreIfNeededAsync(serviceDirectory).ConfigureAwait(false) is { } restoreError)
        {
            (status.Check, status.CheckOutput) = (ModelCheck.Failed, restoreError);
            Notify();
            return;
        }

        var (exitCode, output) = await ProcessRunner.RunAsync(
            "dotnet", ServiceCommands.HasPendingModelChanges(definition), serviceDirectory, TimeSpan.FromMinutes(5)).ConfigureAwait(false);

        // EF prints "No changes have been made to the model..." (exit 0) or "Changes have been made..." (exit 1).
        (status.Check, status.CheckOutput) =
            exitCode == 0 && output.Contains("No changes", StringComparison.OrdinalIgnoreCase) ? (ModelCheck.UpToDate, null)
            : output.Contains("Changes have been made", StringComparison.OrdinalIgnoreCase) ? (ModelCheck.Pending, null)
            : exitCode == 0 ? (ModelCheck.UpToDate, null)
            : (ModelCheck.Failed, await ExplainBuildFailureAsync(serviceDirectory, definition, output).ConfigureAwait(false) ?? Tail(output));
        if (status.Check == ModelCheck.UpToDate)
        {
            status.ModelAhead = null;   // the entities were brought back: nothing pending
        }

        Notify();
    }

    /// <summary>Creates the migration, then reviews and fixes it (pending renames become RenameColumn).</summary>
    public async Task CreateAsync(string serviceDirectory, string name)
    {
        lock (_lock)
        {
            if (!_creating.Add(serviceDirectory))
            {
                return;   // one at a time per service
            }
        }

        Notify();
        try
        {
            await CreateCoreAsync(serviceDirectory, name).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _creating.Remove(serviceDirectory);
            }

            Notify();
        }
    }

    private async Task CreateCoreAsync(string serviceDirectory, string name)
    {
        var status = Get(serviceDirectory);
        var definition = ServicePlanner.Load(serviceDirectory);
        status.Error = null;
        status.Sql = null;
        if (await RestoreIfNeededAsync(serviceDirectory).ConfigureAwait(false) is { } restoreError)
        {
            status.Error = restoreError;
            Notify();
            return;
        }

        var job = runner.Start(CreateJob(serviceDirectory), L($"Migración {name}", $"Migration {name}"), serviceDirectory, "dotnet", ServiceCommands.AddMigration(definition, name));
        await job.Completion.ConfigureAwait(false);
        if (job.Status != JobStatus.Succeeded)
        {
            if (job.Status == JobStatus.Failed)
            {
                status.Error = await ExplainBuildFailureAsync(serviceDirectory, definition, string.Join('\n', job.Output)).ConfigureAwait(false);
            }

            Notify();
            return;
        }

        try
        {
            status.Review = MigrationReviewer.ReviewLatest(serviceDirectory, apply: true);
            status.Check = ModelCheck.UpToDate;
            status.ModelAhead = null;
        }
        catch (StratumException ex)
        {
            status.Error = ex.Message;
        }

        Notify();
    }

    /// <summary>Reviews (and fixes) the newest migration when it was created outside the Studio.</summary>
    public void ReviewLatest(string serviceDirectory)
    {
        var status = Get(serviceDirectory);
        try
        {
            status.Review = MigrationReviewer.ReviewLatest(serviceDirectory, apply: true);
            status.Error = null;
        }
        catch (StratumException ex)
        {
            status.Error = ex.Message;
        }

        Notify();
    }

    public async Task LoadSqlAsync(string serviceDirectory)
    {
        var status = Get(serviceDirectory);
        var definition = ServicePlanner.Load(serviceDirectory);
        var migrations = MigrationReviewer.List(serviceDirectory, definition);
        if (migrations.Count == 0 || status.SqlLoading)
        {
            return;
        }

        status.SqlLoading = true;
        Notify();

        if (await RestoreIfNeededAsync(serviceDirectory).ConfigureAwait(false) is { } restoreError)
        {
            status.SqlLoading = false;
            status.Error = restoreError;
            Notify();
            return;
        }

        var from = migrations.Count > 1 ? migrations[^2] : "0";
        var file = Path.Combine(Path.GetTempPath(), $"msg-{Guid.NewGuid():N}.sql");
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "dotnet", ServiceCommands.Script(definition, from, migrations[^1], file), serviceDirectory, TimeSpan.FromMinutes(5)).ConfigureAwait(false);

        status.SqlLoading = false;
        status.SqlFor = migrations[^1];
        status.Sql = exitCode == 0 && File.Exists(file) ? (await File.ReadAllTextAsync(file).ConfigureAwait(false)).Trim() : null;
        if (File.Exists(file))
        {
            File.Delete(file);
        }

        status.Error = exitCode == 0 ? null
            : await ExplainBuildFailureAsync(serviceDirectory, definition, output).ConfigureAwait(false)
              ?? L("No se pudo generar el SQL:", "The SQL couldn't be generated:") + "\n" + Tail(output);
        Notify();
    }

    /// <summary>
    /// Undoes the newest migration. EF 10's "migrations remove" asks the database whether it's applied with the
    /// connection string of appsettings.Development.json (localhost:5432), not the database Aspire runs in a container:
    /// so the question goes to the system's database inside its container (<see cref="MigrationUndo"/>), and the files
    /// are removed as EF does. Applied: nothing is removed until <paramref name="revert"/> (its SQL undoes it in the
    /// database first). <paramref name="offline"/>: without asking any database (when it can't be asked).
    /// The renames the migration performed go back to stratum.json.
    /// </summary>
    public async Task RemoveLatestAsync(string serviceDirectory, string root, string? appHost, bool revert = false, bool offline = false)
    {
        var status = Get(serviceDirectory);
        var definition = ServicePlanner.Load(serviceDirectory);
        if (MigrationUndo.Latest(serviceDirectory, definition) is not var (removed, previous))
        {
            return;
        }

        status.Error = null;
        status.UndoNote = null;
        status.CanUndoOffline = false;
        status.Undoing = true;
        Notify();
        try
        {
            if (!offline)
            {
                var state = await Task.Run(() => MigrationUndo.Check(root, appHost, serviceDirectory)).ConfigureAwait(false);
                status.AppliedIn = null;
                switch (state.Applied)
                {
                    case true when !revert:
                        status.AppliedIn = state;   // the panel asks before reverting it in the database
                        return;
                    case true:
                        if (await RevertAsync(serviceDirectory, definition, state, removed, previous).ConfigureAwait(false) is { } revertError)
                        {
                            status.Error = revertError;
                            return;
                        }

                        status.UndoNote = L($"{removed} revertida en {state.Database}.", $"{removed} reverted in {state.Database}.");
                        break;
                    case null when state.Container is null:
                        // No database of the system (never run, or no Docker): "dotnet ef" with the service's own
                        // configuration (a database of compose.yaml...); unreachable too → nothing can have it applied.
                        if (await RemoveWithEfAsync(serviceDirectory, definition, removed).ConfigureAwait(false) is { } efError)
                        {
                            if (!MigrationUndo.IsConnectionFailure(efError))
                            {
                                status.Error = efError;
                                return;
                            }

                            status.UndoNote = L(
                                "No hay ninguna base de datos del sistema (no se ha ejecutado aún, o se borró): deshecha sin consultarla.",
                                "There's no database of the system (it hasn't run yet, or it was deleted): undone without asking it.");
                            break;
                        }

                        Finish(serviceDirectory, status, removed);
                        return;
                    case null:
                        status.Error = L($"No se pudo comprobar si {removed} está aplicada: ", $"Couldn't check whether {removed} is applied: ") + state.Note;
                        status.CanUndoOffline = true;
                        return;
                    default:
                        status.UndoNote = state.Note;
                        break;
                }
            }

            MigrationUndo.RemoveFiles(serviceDirectory, definition);
            Finish(serviceDirectory, status, removed);
        }
        catch (StratumException ex)
        {
            status.Error = ex.Message;
        }
        finally
        {
            status.Undoing = false;
            Notify();
        }
    }

    /// <summary>The panel's "Cancel" on an applied migration.</summary>
    public void CancelUndo(string serviceDirectory)
    {
        Get(serviceDirectory).AppliedIn = null;
        Notify();
    }

    private void Finish(string serviceDirectory, MigrationStatus status, string removed)
    {
        if (status.Review is { } review && review.Name == removed)
        {
            MigrationReviewer.RestoreRenames(serviceDirectory, review.Renames);
        }

        status.AppliedIn = null;
        status.Review = null;
        status.Sql = null;
        status.Check = ModelCheck.Pending;
        status.ModelAhead = removed;   // the entities still have its changes: the service won't start until a migration covers them
    }

    /// <summary>The migration's revert SQL ("dotnet ef migrations script latest previous", no connection), run in the database.</summary>
    private async Task<string?> RevertAsync(string serviceDirectory, ServiceDefinition definition, MigrationDatabaseState state, string removed, string? previous)
    {
        if (await RestoreIfNeededAsync(serviceDirectory).ConfigureAwait(false) is { } restoreError)
        {
            return restoreError;
        }

        var file = Path.Combine(Path.GetTempPath(), $"stratum-revert-{Guid.NewGuid():N}.sql");
        try
        {
            var job = runner.Start(RemoveJob(serviceDirectory), L($"SQL para revertir {removed}", $"SQL to revert {removed}"), serviceDirectory, "dotnet",
                ServiceCommands.Script(definition, removed, previous ?? "0", file));
            await job.Completion.ConfigureAwait(false);
            if (job.Status != JobStatus.Succeeded || !File.Exists(file))
            {
                var output = string.Join('\n', job.Output);
                return await ExplainBuildFailureAsync(serviceDirectory, definition, output).ConfigureAwait(false)
                    ?? L("No se pudo generar el SQL para revertirla:", "The SQL to revert it couldn't be generated:") + "\n" + Tail(output);
            }

            var (ok, message) = await Task.Run(() => MigrationUndo.RevertInDatabase(state, file)).ConfigureAwait(false);
            return ok ? null : message;
        }
        finally
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>"dotnet ef migrations remove" as it is: null when it removed the migration, else its output (explained).</summary>
    private async Task<string?> RemoveWithEfAsync(string serviceDirectory, ServiceDefinition definition, string removed)
    {
        if (await RestoreIfNeededAsync(serviceDirectory).ConfigureAwait(false) is { } restoreError)
        {
            return restoreError;
        }

        var job = runner.Start(RemoveJob(serviceDirectory), L($"Deshacer {removed}", $"Undo {removed}"), serviceDirectory, "dotnet", ServiceCommands.RemoveMigration(definition));
        await job.Completion.ConfigureAwait(false);
        if (job.Status == JobStatus.Succeeded && !MigrationReviewer.List(serviceDirectory, definition).Contains(removed))
        {
            return null;
        }

        var output = string.Join('\n', job.Output);
        return MigrationUndo.IsConnectionFailure(output) ? output
            : await ExplainBuildFailureAsync(serviceDirectory, definition, output).ConfigureAwait(false) ?? Tail(output);
    }

    private void Notify() => Changed?.Invoke();

    /// <summary>
    /// "dotnet ef" only says "Build failed. Use dotnet build to see the errors.": then the service is built here to
    /// tell why (its errors, or its files locked because it's running). Null when the failure wasn't a build.
    /// </summary>
    private static async Task<string?> ExplainBuildFailureAsync(string serviceDirectory, ServiceDefinition definition, string efOutput)
    {
        if (BuildDiagnostics.IsMixedSdk(efOutput))
        {
            return L($"{definition.Service.Name}: {BuildDiagnostics.MixedSdkEs}", $"{definition.Service.Name}: {BuildDiagnostics.MixedSdkEn}");
        }

        if (!BuildDiagnostics.IsEfBuildFailure(efOutput))
        {
            return null;
        }

        var (exitCode, output) = await ProcessRunner.RunAsync("dotnet", ServiceCommands.Build(definition), serviceDirectory, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        var (es, en) = BuildDiagnostics.Explain(definition.Service.Name, exitCode, output);
        return L(es, en);
    }

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join('\n', lines.TakeLast(15));
    }
}
