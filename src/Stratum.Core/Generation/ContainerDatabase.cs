using System.Diagnostics;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>The container of a database server that the AppHost runs (postgres-xxxx, sqlserver-xxxx).</summary>
/// <param name="Runtime">docker or podman.</param>
public sealed record DatabaseContainer(string Runtime, string Id, string Name, bool Running)
{
    /// <summary>"docker" or "podman" (<see cref="Runtime"/> may be the full path of the executable).</summary>
    public string RuntimeName => Path.GetFileNameWithoutExtension(Runtime);
}

/// <summary>Where a service's database lives, or why it couldn't be found.</summary>
public sealed record DatabaseLocation(string Provider, string Database, DatabaseContainer? Container, string? Problem)
{
    /// <summary>The SQL that deletes it, for running it by hand (another server, or no container runtime).</summary>
    public string ManualSql => ContainerDatabase.DropSql(Provider, Database);
}

/// <summary>A database in a server container of the system: whose it is (null: no service of the system uses it).</summary>
public sealed record ServerDatabase(string Provider, string Name, long? SizeBytes, DatabaseContainer Container, string? Service)
{
    /// <summary>No service of the system uses it (a removed service's, or created by hand): it can be deleted.</summary>
    public bool Orphan => Service is null;
}

/// <summary>The databases of the system's server containers, and what couldn't be read (a stopped container...).</summary>
public sealed record DatabaseInventory(IReadOnlyList<ServerDatabase> Databases, IReadOnlyList<string> Notes, IReadOnlyList<DatabaseContainer> Stopped);

/// <summary>
/// Deletes a service's database from the container of its server (Docker or Podman), the one Aspire runs for the
/// system: "DROP DATABASE" through the client inside the container (psql or sqlcmd), so no password is needed here.
/// The server and its volume stay: the other services keep their databases.
/// </summary>
public static class ContainerDatabase
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The modular monolith's shared database ("shop-db"): used by the services with their own schema ("Catalog, Orders"),
    /// so it's never offered for deletion. Null for any other database.
    /// </summary>
    private static string? SharedBy(string? appHost, IReadOnlyList<AspireService> services, string provider, string database)
    {
        if (string.IsNullOrWhiteSpace(appHost))
        {
            return null;
        }

        var system = appHost.EndsWith(".AppHost", StringComparison.Ordinal) ? appHost[..^".AppHost".Length] : appHost;
        var modules = services.Where(s => s.Definition.Persistence is { Schema: not null } p && p.Provider == provider).Select(s => s.Name).ToList();
        return modules.Count > 0 && GatewayGenerator.SharedDatabase(system, provider) == database ? string.Join(", ", modules) : null;
    }

    /// <summary>The database Aspire creates for a service ("customers-db").</summary>
    public static string DatabaseName(string service) => ServiceName.ToKebab(service) + "-db";

    /// <summary>
    /// The label the AppHost puts on its database servers ("stratum.apphost=Shop.AppHost"): with it Stratum knows which
    /// container is the system's, whatever else Docker has (stopped leftovers after a restart, other systems...).
    /// </summary>
    public const string AppHostLabel = "stratum.apphost";

    /// <summary>A container as "ps" lists it.</summary>
    internal sealed record ContainerRow(string Id, string Name, string Image, bool Running, DateTimeOffset Created, string? AppHost, string Mounts);

    /// <summary>Finds the container of the server of <paramref name="provider"/> (the one of this AppHost).</summary>
    public static DatabaseLocation Locate(string provider, string database, string? appHost)
    {
        var runtime = Runtime();
        if (runtime is null)
        {
            return new(provider, database, null, "No se encuentra Docker ni Podman: bórrala a mano en tu servidor.");
        }

        var server = provider == PersistenceSettings.SqlServer ? "sqlserver" : "postgres";
        var image = provider == PersistenceSettings.SqlServer ? "mssql" : "postgres";
        var listed = Run(runtime, ["ps", "-a", "--no-trunc", "--format", "{{.ID}}\t{{.Names}}\t{{.Image}}\t{{.State}}\t{{.CreatedAt}}\t{{.Labels}}\t{{.Mounts}}" + RowEnd]);
        if (listed.ExitCode != 0)
        {
            return new(provider, database, null, $"{Path.GetFileNameWithoutExtension(runtime)} no responde ({FirstLine(listed.Output)}): ¿está arrancado?");
        }

        var (chosen, problem) = Choose(ParseRows(listed.Output), server, image, appHost);
        return chosen is null
            ? new(provider, database, null, problem!.Replace("{runtime}", Path.GetFileNameWithoutExtension(runtime), StringComparison.Ordinal))
            : new(provider, database, new DatabaseContainer(runtime, chosen.Id, chosen.Name, chosen.Running), null);
    }

    /// <summary>
    /// The system's container among <paramref name="rows"/>: the ones with its label (else, from before the label, the
    /// ones whose volume carries the AppHost's name); of several, the running one, else the newest. Null and why when
    /// it can't be told.
    /// </summary>
    internal static (ContainerRow? Container, string? Problem) Choose(IReadOnlyList<ContainerRow> rows, string server, string image, string? appHost)
    {
        var candidates = rows
            .Where(r => r.Name.StartsWith(server + "-", StringComparison.OrdinalIgnoreCase) && r.Image.Contains(image, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            return (null, $"No hay ningún contenedor de {server} en {{runtime}}: si la base de datos está en otro servidor, bórrala allí.");
        }

        var ours = false;
        if (appHost is not null)
        {
            var labelled = candidates.Where(r => string.Equals(r.AppHost, appHost, StringComparison.OrdinalIgnoreCase)).ToList();
            var byVolume = candidates.Where(r => r.AppHost is null && r.Mounts.Contains(appHost, StringComparison.OrdinalIgnoreCase)).ToList();
            if (labelled.Count > 0 || byVolume.Count > 0)
            {
                candidates = labelled.Count > 0 ? labelled : byVolume;
                ours = true;
            }
            else if (candidates.All(r => r.AppHost is not null))
            {
                // Every one belongs to another system (its label says so).
                return (null, $"Ningún contenedor de {server} es de {appHost} ({string.Join(", ", candidates.Select(r => $"{r.Name}: {r.AppHost}"))}): ejecuta el sistema (Ejecutar sistema o aspire run) para que arranque el suyo.");
            }
        }

        if (candidates.Count == 1)
        {
            return (candidates[0], null);
        }

        if (ours)
        {
            // The same system's: leftovers of earlier runs (after restarting Docker or the machine) next to the one in use.
            var running = candidates.Where(r => r.Running).ToList();
            return ((running.Count > 0 ? running : candidates).OrderByDescending(r => r.Created).First(), null);
        }

        return (null, $"Hay varios contenedores de {server} ({string.Join(", ", candidates.Select(r => r.Name))}) y no sé cuál es el de este sistema{(appHost is null ? string.Empty : $" (ninguno tiene la etiqueta {AppHostLabel}={appHost} ni un volumen de {appHost})")}. " +
                      "Ejecuta el sistema una vez con esta versión de Stratum (Ejecutar sistema o aspire run): su contenedor queda marcado y no habrá dudas.");
    }

    /// <summary>
    /// Ends each container in "ps": a label can hold line breaks (Aspire's usvc-dev.env lists the variables one per
    /// line), so a row is everything up to it, not a line.
    /// </summary>
    internal const string RowEnd = "<|stratum|>";

    /// <summary>The rows of "ps --format ID\tNames\tImage\tState\tCreatedAt\tLabels\tMounts&lt;|stratum|&gt;" (without the marker: one per line).</summary>
    internal static IReadOnlyList<ContainerRow> ParseRows(string output) =>
        [.. (output.Contains(RowEnd, StringComparison.Ordinal) ? output.Split(RowEnd) : output.Split('\n'))
            .Select(row => row.Trim())
            .Where(row => row.Length > 0)
            .Select(line => line.Split('\t'))
            .Where(c => c.Length >= 4)
            .Select(c => new ContainerRow(
                c[0],
                c[1].TrimStart('/'),
                c[2],
                c[3].Equals("running", StringComparison.OrdinalIgnoreCase),
                c.Length > 4 ? ParseCreated(c[4]) : DateTimeOffset.MinValue,
                c.Length > 5 && Regex.Match(c[5], Regex.Escape(AppHostLabel) + "[=:]([^,\\s\\]]+)") is { Success: true } label ? label.Groups[1].Value : null,
                c.Length > 6 ? c[6] : string.Empty))];

    /// <summary>"2026-12-04 10:47:15 +0100 CET" (Docker; Podman adds fractions of a second): MinValue when unreadable.</summary>
    internal static DateTimeOffset ParseCreated(string text)
    {
        var match = Regex.Match(text, @"^(\d{4}-\d{2}-\d{2}) (\d{2}:\d{2}:\d{2})(?:\.\d+)? ([+-]\d{2})(\d{2})");
        return match.Success && DateTimeOffset.TryParse(
                   $"{match.Groups[1].Value}T{match.Groups[2].Value}{match.Groups[3].Value}:{match.Groups[4].Value}",
                   System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var created)
            ? created
            : DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Deletes the database (a stopped container is started for it, and stopped again). Never throws: the result says
    /// what happened.
    /// </summary>
    public static (bool Ok, string Message) Drop(DatabaseLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (location.Container is not { } container)
        {
            return (false, $"La base de datos {location.Database} no se ha borrado: {location.Problem} SQL: {location.ManualSql}");
        }

        if (!Regex.IsMatch(location.Database, "^[A-Za-z0-9_-]+$"))
        {
            return (false, $"Nombre de base de datos inesperado: {location.Database}.");
        }

        var started = false;
        if (!container.Running)
        {
            var start = Run(container.Runtime, ["start", container.Id]);
            if (start.ExitCode != 0)
            {
                return (false, $"No se pudo arrancar {container.Name} ({FirstLine(start.Output)}). SQL: {location.ManualSql}");
            }

            started = true;
        }

        try
        {
            // Right after starting, the server needs a few seconds before it accepts connections.
            var deadline = DateTime.UtcNow + (started ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5));
            (int ExitCode, string Output) result;
            do
            {
                result = Run(container.Runtime, ["exec", container.Id, .. DropCommand(location.Provider, location.Database)]);
                if (result.ExitCode == 0 || DateTime.UtcNow > deadline)
                {
                    break;
                }

                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
            while (true);

            return result.ExitCode == 0
                ? (true, $"Base de datos {location.Database} borrada del contenedor {container.Name} ({container.RuntimeName}).")
                : (false, $"No se pudo borrar {location.Database} en {container.Name}: {FirstLine(result.Output)}. SQL: {location.ManualSql}");
        }
        finally
        {
            if (started)
            {
                Run(container.Runtime, ["stop", container.Id]);   // as it was
            }
        }
    }

    /// <summary>
    /// The databases of every server container of the system (PostgreSQL and SQL Server), with the service each one
    /// belongs to. A stopped container is only read with <paramref name="startStopped"/> (started and stopped again).
    /// Never throws.
    /// </summary>
    public static DatabaseInventory Inventory(string? appHost, IReadOnlyList<AspireService> services, bool startStopped = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        var databases = new List<ServerDatabase>();
        var notes = new List<string>();
        var stopped = new List<DatabaseContainer>();
        foreach (var provider in PersistenceSettings.Relational)
        {
            var location = Locate(provider, "-", appHost);
            if (location.Container is not { } container)
            {
                if (location.Problem is { } problem && (services.Any(s => s.Definition.Persistence?.Provider == provider) || !problem.StartsWith("No hay ningún contenedor", StringComparison.Ordinal)))
                {
                    notes.Add(problem);
                }

                continue;
            }

            if (!container.Running && !startStopped)
            {
                stopped.Add(container);
                continue;
            }

            var (ok, rows, message) = List(provider, container);
            if (!ok)
            {
                notes.Add(message);
                continue;
            }

            databases.AddRange(rows.Select(row => new ServerDatabase(provider, row.Name, row.Size, container,
                services.FirstOrDefault(s => s.Definition.Persistence?.Provider == provider && $"{s.ResourceName}-db" == row.Name)?.Name
                ?? SharedBy(appHost, services, provider, row.Name))));
        }

        return new DatabaseInventory([.. databases.OrderBy(d => d.Service is null ? 0 : 1).ThenBy(d => d.Name, StringComparer.Ordinal)], [.. notes.Distinct()], stopped);
    }

    /// <summary>
    /// Deletes a database that no service of the system uses (one of a removed service). The databases of the
    /// system's services are refused: removing the service (with its database) is the way. Never throws.
    /// </summary>
    public static (bool Ok, string Message) DropUnused(string? appHost, IReadOnlyList<AspireService> services, string name)
    {
        ArgumentNullException.ThrowIfNull(services);
        var inventory = Inventory(appHost, services, startStopped: true);
        var found = inventory.Databases.Where(d => d.Name == name).ToList();
        if (found.Count == 0)
        {
            return (false, $"No hay ninguna base de datos {name} en los contenedores del sistema"
                           + (inventory.Notes.Count > 0 ? $" ({string.Join(" ", inventory.Notes)})" : string.Empty) + ".");
        }

        if (found.FirstOrDefault(d => !d.Orphan) is { } used)
        {
            var folder = services.FirstOrDefault(s => s.Name == used.Service)?.RelativeDirectory ?? used.Service;
            return (false, $"{name} es la base de datos de {used.Service}: no se borra aquí. Para quitarla con su servicio: stratum service remove {folder} --drop-database.");
        }

        var database = found[0];
        return Drop(new DatabaseLocation(database.Provider, database.Name, database.Container with { Running = IsRunning(database.Container) }, null));
    }

    /// <summary>
    /// The databases of the system's services that have tables but no __EFMigrationsHistory: an earlier run created
    /// them without migrations (EnsureCreated). Now that the service has migrations, starting it would try to create
    /// those tables again and fail. A stopped container is started for it, and stopped again. Never throws: what can't
    /// be read is left out.
    /// </summary>
    public static IReadOnlyList<ServerDatabase> CreatedWithoutMigrations(string? appHost, IReadOnlyList<AspireService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var found = new List<ServerDatabase>();
        foreach (var provider in PersistenceSettings.Relational)
        {
            var mine = services.Where(s => s.Definition.Persistence?.Provider == provider).ToList();
            if (mine.Count == 0 || Locate(provider, "-", appHost).Container is not { } container)
            {
                continue;
            }

            found.AddRange(WithContainer(container, started =>
            {
                var listed = ExecWithRetry(container, ListCommand(provider), started);
                if (listed.ExitCode != 0)
                {
                    return [];
                }

                var names = ParseList(listed.Output).Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
                var hits = new List<ServerDatabase>();
                foreach (var service in mine)
                {
                    var name = $"{service.ResourceName}-db";
                    if (names.Contains(name)
                        && Run(container.Runtime, ["exec", container.Id, .. SchemaCommand(provider, name)]) is { ExitCode: 0 } schema
                        && ParseSchema(schema.Output) is { Tables: > 0, History: false })
                    {
                        hits.Add(new ServerDatabase(provider, name, null, container, service.Name));
                    }
                }

                return hits;
            }, []));
        }

        return found;
    }

    /// <summary>Runs <paramref name="body"/> with the container running (started for it and stopped again if it was stopped).</summary>
    internal static T WithContainer<T>(DatabaseContainer container, Func<bool, T> body, T whenNotStarted)
    {
        var started = false;
        if (!IsRunning(container))
        {
            if (Run(container.Runtime, ["start", container.Id]).ExitCode != 0)
            {
                return whenNotStarted;
            }

            started = true;
        }

        try
        {
            return body(started);
        }
        finally
        {
            if (started)
            {
                Run(container.Runtime, ["stop", container.Id]);   // as it was
            }
        }
    }

    /// <summary>Right after starting, the server needs a few seconds before it accepts connections: retried until then.</summary>
    internal static (int ExitCode, string Output) ExecWithRetry(DatabaseContainer container, IReadOnlyList<string> command, bool justStarted)
    {
        var deadline = DateTime.UtcNow + (justStarted ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = Run(container.Runtime, ["exec", container.Id, .. command]);
            if (result.ExitCode == 0 || DateTime.UtcNow > deadline)
            {
                return result;
            }

            Thread.Sleep(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>"&lt;user tables&gt; &lt;true|false&gt;" (has __EFMigrationsHistory) from the client's output; null when unreadable.</summary>
    internal static (int Tables, bool History)? ParseSchema(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(line, @"^(\d+)\s+(true|false|t|f|1|0)$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var history = match.Groups[2].Value.ToLowerInvariant() is "true" or "t" or "1";
                return (int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), history);
            }
        }

        return null;
    }

    /// <summary>
    /// The client inside the container: how many user tables the database has (not the replicas' bookkeeping table,
    /// which the service creates on its own), and whether EF's history table is one.
    /// </summary>
    internal static IReadOnlyList<string> SchemaCommand(string provider, string database) => provider == PersistenceSettings.SqlServer
        ?
        [
            "sh", "-c",
            "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
            "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-h", "-1", "-W", "-d", database, "-Q",
            "SET NOCOUNT ON; SELECT CAST((SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0 AND name <> N'__StratumReplicas') AS varchar(10)) + ' ' + CASE WHEN OBJECT_ID(N'__EFMigrationsHistory') IS NULL THEN 'false' ELSE 'true' END",
        ]
        :
        [
            "sh", "-c",
            "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -v ON_ERROR_STOP=1 -At \"$@\"",
            "sh", "-d", database, "-c",
            "SELECT (SELECT count(*) FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema') AND table_name <> '__StratumReplicas')::text || ' ' || (EXISTS (SELECT 1 FROM information_schema.tables WHERE table_name = '__EFMigrationsHistory'))::text",
        ];

    /// <summary>Deletes one database of the inventory (its container as it is now: started for it if stopped). Never throws.</summary>
    public static (bool Ok, string Message) Drop(ServerDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return Drop(new DatabaseLocation(database.Provider, database.Name, database.Container with { Running = IsRunning(database.Container) }, null));
    }

    private static bool IsRunning(DatabaseContainer container) =>
        Run(container.Runtime, ["inspect", "--format", "{{.State.Running}}", container.Id]) is { ExitCode: 0 } result
        && result.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The user databases of one server (not postgres, master, model...), with their size in bytes.</summary>
    private static (bool Ok, IReadOnlyList<(string Name, long? Size)> Rows, string Message) List(string provider, DatabaseContainer container)
    {
        var started = false;
        if (!container.Running)
        {
            var start = Run(container.Runtime, ["start", container.Id]);
            if (start.ExitCode != 0)
            {
                return (false, [], $"No se pudo arrancar {container.Name} ({FirstLine(start.Output)}).");
            }

            started = true;
        }

        try
        {
            var deadline = DateTime.UtcNow + (started ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5));
            (int ExitCode, string Output) result;
            do
            {
                result = Run(container.Runtime, ["exec", container.Id, .. ListCommand(provider)]);
                if (result.ExitCode == 0 || DateTime.UtcNow > deadline)
                {
                    break;
                }

                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
            while (true);

            if (result.ExitCode != 0)
            {
                return (false, [], $"No se pudieron leer las bases de datos de {container.Name}: {FirstLine(result.Output)}");
            }

            return (true, ParseList(result.Output), string.Empty);
        }
        finally
        {
            if (started)
            {
                Run(container.Runtime, ["stop", container.Id]);   // as it was
            }
        }
    }

    /// <summary>"name\tsize" lines (psql -At, sqlcmd -h -1 -W): blank lines, rule lines and notices are skipped.</summary>
    internal static IReadOnlyList<(string Name, long? Size)> ParseList(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length >= 1 && Regex.IsMatch(parts[0].Trim(), "^[A-Za-z0-9_-]+$"))
            .Select(parts => (parts[0].Trim(), parts.Length > 1 && long.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : (long?)null))];

    /// <summary>The client inside the container, listing the user databases as "name\tbytes".</summary>
    internal static IReadOnlyList<string> ListCommand(string provider) => provider == PersistenceSettings.SqlServer
        ?
        [
            "sh", "-c",
            "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
            "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-h", "-1", "-W", "-s", "\t", "-Q",
            "SET NOCOUNT ON; SELECT d.name, SUM(CAST(f.size AS bigint)) * 8192 FROM sys.databases d JOIN sys.master_files f ON f.database_id = d.database_id WHERE d.database_id > 4 GROUP BY d.name",
        ]
        :
        [
            "sh", "-c",
            "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -d postgres -v ON_ERROR_STOP=1 -At -F \"$(printf '\\t')\" \"$@\"",
            "sh", "-c", "SELECT datname, pg_database_size(datname) FROM pg_database WHERE NOT datistemplate AND datname <> 'postgres'",
        ];

    public static string DropSql(string provider, string database) => provider == PersistenceSettings.SqlServer
        ? $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];"
        : $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);";

    /// <summary>
    /// The client inside the server's container, with the password of the container itself (its environment): psql
    /// for PostgreSQL, sqlcmd for SQL Server. The SQL goes as an argument, never through the shell.
    /// </summary>
    internal static IReadOnlyList<string> DropCommand(string provider, string database) => provider == PersistenceSettings.SqlServer
        ?
        [
            "sh", "-c",
            "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
            "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-Q",
            $"IF DB_ID(N'{database}') IS NOT NULL BEGIN {DropSql(provider, database)} END",
        ]
        :
        [
            "sh", "-c",
            "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -d postgres -v ON_ERROR_STOP=1 \"$@\"",
            "sh", "-c", DropSql(provider, database),
        ];

    /// <summary>The container runtime Aspire uses: DOTNET_ASPIRE_CONTAINER_RUNTIME, else docker, else podman.</summary>
    private static string? Runtime()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_ASPIRE_CONTAINER_RUNTIME");
        foreach (var candidate in new[] { configured, "docker", "podman" }.OfType<string>().Where(c => c.Length > 0).Distinct())
        {
            var file = ToolLocator.Find(candidate);   // also Docker Desktop or Podman installed after the Studio started
            if (Run(file, ["version", "--format", "{{.Client.Version}}"]).ExitCode == 0 || Run(file, ["--version"]).ExitCode == 0)
            {
                return file;
            }
        }

        return null;
    }

    internal static (int ExitCode, string Output) Run(string file, IReadOnlyList<string> arguments, TimeSpan? timeout = null)
    {
        var (code, output, error) = RunSeparate(file, arguments, timeout);
        return (code, output + error);
    }

    /// <summary>Like <see cref="Run"/>, with the output apart from the errors (to parse it: psql notices go to stderr).</summary>
    internal static (int ExitCode, string Output, string Error) RunSeparate(string file, IReadOnlyList<string> arguments, TimeSpan? timeout = null)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,   // what docker relays from the container (not the console's code page)
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info)!;
            Processes.ChildProcesses.Own(process);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout ?? CommandTimeout))
            {
                process.Kill(entireProcessTree: true);
                return (-1, string.Empty, "tiempo agotado");
            }

            return (process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "sin detalles";
}
