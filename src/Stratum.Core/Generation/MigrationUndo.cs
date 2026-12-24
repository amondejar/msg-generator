using System.Text;
using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>Whether a service's newest migration is applied in the system's database, asked inside its container.</summary>
/// <param name="Migration">The newest migration ("20261202101010_Initial").</param>
/// <param name="Previous">The one before it; null when it's the first (reverting it leaves the database empty).</param>
/// <param name="Container">The server's container (null: no container of the system, or no Docker / Podman).</param>
/// <param name="Applied">Null when it couldn't be asked (see <paramref name="Note"/>).</param>
public sealed record MigrationDatabaseState(
    string Migration, string? Previous, string? Provider, string? Database, DatabaseContainer? Container, bool? Applied, string? Note);

/// <summary>
/// Undoing a service's newest migration without "dotnet ef" connecting to a database. EF 10's "migrations remove" asks
/// the database whether the migration is applied, with the connection string of appsettings.Development.json
/// (localhost:5432): the database Aspire runs is in a container on another port, with its own password, so EF fails
/// ("Failed to connect to 127.0.0.1:5432"). Here the question goes to the client inside the container (psql / sqlcmd),
/// an applied migration is reverted with its own SQL (from "dotnet ef migrations script", which doesn't connect), and
/// the files are removed as EF does: the migration, its designer and the snapshot back to the previous model.
/// </summary>
public static partial class MigrationUndo
{
    private static readonly TimeSpan RevertTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The newest migration and the one before it (null when none).</summary>
    public static (string Latest, string? Previous)? Latest(string serviceDirectory, ServiceDefinition definition)
    {
        var migrations = MigrationReviewer.List(serviceDirectory, definition);
        return migrations.Count == 0 ? null : (migrations[^1], migrations.Count > 1 ? migrations[^2] : null);
    }

    /// <summary>
    /// The database a service uses in the system: the monolith's shared one for a module with its own schema,
    /// otherwise its own ("orders-db"). Null when the service has no database.
    /// </summary>
    public static (string Provider, string Database)? DatabaseOf(string root, string? appHost, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Persistence is not { } persistence || definition.UsesMongo)
        {
            return null;
        }

        var resource = ServiceName.ToKebab(definition.Service.Name);
        if (persistence.Schema is not null && appHost is not null)
        {
            var system = appHost.EndsWith(".AppHost", StringComparison.Ordinal) ? appHost[..^".AppHost".Length] : appHost;
            if (GatewayGenerator.Monolith(root, system) && !GatewayGenerator.Extracted(root, system).Contains(resource))
            {
                return (persistence.Provider, GatewayGenerator.SharedDatabase(system, persistence.Provider));
            }
        }

        return (persistence.Provider, $"{resource}-db");
    }

    /// <summary>Asks the system's database whether the newest migration is applied. Never throws.</summary>
    public static MigrationDatabaseState Check(string root, string? appHost, string serviceDirectory)
    {
        var definition = ServicePlanner.Load(serviceDirectory);
        var (latest, previous) = Latest(serviceDirectory, definition)
            ?? throw new StratumException("El servicio no tiene migraciones.");
        if (DatabaseOf(root, appHost, definition) is not var (provider, database))
        {
            return new(latest, previous, null, null, null, false, "El servicio no tiene base de datos.");
        }

        var location = ContainerDatabase.Locate(provider, database, appHost);
        if (location.Container is not { } container)
        {
            return new(latest, previous, provider, database, null, null, location.Problem);
        }

        return ContainerDatabase.WithContainer(container, started =>
        {
            var exists = ContainerDatabase.ExecWithRetry(container, ContainerDatabase.ListCommand(provider), started);
            if (exists.ExitCode != 0)
            {
                return new MigrationDatabaseState(latest, previous, provider, database, container, null,
                    $"No se pudo consultar el servidor ({container.Name}): {FirstLine(exists.Output)}");
            }

            if (!ContainerDatabase.ParseList(exists.Output).Any(row => row.Name == database))
            {
                return new MigrationDatabaseState(latest, previous, provider, database, container, false,
                    $"La base de datos {database} no existe todavía: la migración no se ha aplicado.");
            }

            // PostgreSQL: whether the history table exists first (a missing table fails the whole query when parsed).
            if (provider == PersistenceSettings.Postgres
                && ContainerDatabase.Run(container.Runtime, ["exec", container.Id, .. Psql(database, "SELECT to_regclass('\"__EFMigrationsHistory\"') IS NOT NULL")]) is { ExitCode: 0 } history
                && history.Output.Trim() is "f" or "false")
            {
                return new MigrationDatabaseState(latest, previous, provider, database, container, false, null);
            }

            var asked = ContainerDatabase.Run(container.Runtime, ["exec", container.Id, .. AppliedCommand(provider, database, latest)]);
            var answer = asked.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
            return asked.ExitCode != 0 || answer is null
                ? new MigrationDatabaseState(latest, previous, provider, database, container, null,
                    $"No se pudo leer __EFMigrationsHistory de {database}: {FirstLine(asked.Output)}")
                : new MigrationDatabaseState(latest, previous, provider, database, container, answer is not ("none" or "0"), null);
        }, new MigrationDatabaseState(latest, previous, provider, database, container, null,
            $"No se pudo arrancar el contenedor {container.Name}."));
    }

    /// <summary>
    /// Runs the revert SQL of the newest migration (<paramref name="sqlFile"/>, from "dotnet ef migrations script
    /// &lt;latest&gt; &lt;previous|0&gt;") in the system's database, inside its container. Never throws.
    /// </summary>
    public static (bool Ok, string Message) RevertInDatabase(MigrationDatabaseState state, string sqlFile)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state is not { Container: { } container, Provider: { } provider, Database: { } database })
        {
            return (false, "No hay base de datos del sistema en la que revertirla.");
        }

        if (!File.Exists(sqlFile))
        {
            return (false, $"No se encuentra el SQL para revertir ({sqlFile}).");
        }

        return ContainerDatabase.WithContainer(container, started =>
        {
            const string inside = "/tmp/stratum-revert.sql";
            var copied = ContainerDatabase.Run(container.Runtime, ["cp", sqlFile, $"{container.Id}:{inside}"]);
            if (copied.ExitCode != 0)
            {
                return (false, $"No se pudo copiar el SQL al contenedor: {FirstLine(copied.Output)}");
            }

            try
            {
                var run = ContainerDatabase.Run(container.Runtime, ["exec", container.Id, .. RunFileCommand(provider, database, inside)], RevertTimeout);
                return run.ExitCode == 0
                    ? (true, $"{state.Migration} revertida en {database}.")
                    : (false, $"No se pudo revertir {state.Migration} en {database}: {Tail(run.Output)}");
            }
            finally
            {
                ContainerDatabase.Run(container.Runtime, ["exec", container.Id, "rm", "-f", inside]);
            }
        }, (false, $"No se pudo arrancar el contenedor {container.Name}."));
    }

    /// <summary>
    /// Removes the newest migration as "dotnet ef migrations remove" does, without asking any database: its two files,
    /// and the model snapshot back to the previous migration's model (deleted when it was the only one).
    /// Returns the migration removed.
    /// </summary>
    public static string RemoveFiles(string serviceDirectory, ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var (latest, previous) = Latest(serviceDirectory, definition)
            ?? throw new StratumException("El servicio no tiene migraciones.");
        var folder = Path.Combine(serviceDirectory, MigrationReviewer.MigrationsProject(definition), "Migrations");
        var snapshot = Directory.EnumerateFiles(folder, "*ModelSnapshot.cs").FirstOrDefault();
        if (previous is null)
        {
            if (snapshot is not null)
            {
                File.Delete(snapshot);
            }
        }
        else
        {
            var designer = Path.Combine(folder, previous + ".Designer.cs");
            if (snapshot is null || !File.Exists(designer))
            {
                throw new StratumException($"Falta {(snapshot is null ? "el ModelSnapshot" : Path.GetFileName(designer))}: no se puede volver al modelo de {previous}.");
            }

            var model = MethodBody(File.ReadAllText(designer), "BuildTargetModel")
                ?? throw new StratumException($"No se encuentra BuildTargetModel en {Path.GetFileName(designer)}.");
            var text = File.ReadAllText(snapshot);
            var body = MethodBodyRange(text, "BuildModel")
                ?? throw new StratumException($"No se encuentra BuildModel en {Path.GetFileName(snapshot)}.");
            File.WriteAllText(snapshot, text[..body.Start] + model + text[body.End..]);
        }

        foreach (var file in new[] { latest + ".cs", latest + ".Designer.cs" })
        {
            var path = Path.Combine(folder, file);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        return latest;
    }

    /// <summary>"dotnet ef" couldn't reach the database server (the check of "migrations remove").</summary>
    public static bool IsConnectionFailure(string output) => ConnectionFailure().IsMatch(output ?? string.Empty);

    /// <summary>"dotnet ef migrations remove" refused: the migration is applied.</summary>
    public static bool IsAlreadyApplied(string output) =>
        (output ?? string.Empty).Contains("has already been applied", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"Failed to connect|Connection refused|actively refused|No such host|network-related or instance-specific|could not connect|SocketException|timeout expired|password authentication failed|Login failed for user",
        RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionFailure();

    /// <summary>The body of a method, braces included ("{ ... }"), skipping braces inside strings and comments.</summary>
    internal static string? MethodBody(string source, string method) =>
        MethodBodyRange(source, method) is { } range ? source[range.Start..range.End] : null;

    internal static (int Start, int End)? MethodBodyRange(string source, string method)
    {
        var signature = Regex.Match(source, $@"\b{Regex.Escape(method)}\s*\(\s*ModelBuilder\s+\w+\s*\)");
        if (!signature.Success)
        {
            return null;
        }

        var open = source.IndexOf('{', signature.Index + signature.Length);
        if (open < 0)
        {
            return null;
        }

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                i = source.IndexOf('\n', i) is var end and >= 0 ? end : source.Length;
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                i = source.IndexOf("*/", i + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 1 : source.Length;
            }
            else if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
            {
                i += 2;
                while (i < source.Length && !(source[i] == '"' && (i + 1 >= source.Length || source[i + 1] != '"')))
                {
                    i += source[i] == '"' ? 2 : 1;
                }
            }
            else if (c is '"' or '\'')
            {
                for (i++; i < source.Length && source[i] != c; i++)
                {
                    if (source[i] == '\\')
                    {
                        i++;
                    }
                }
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && --depth == 0)
            {
                return (open, i + 1);
            }
        }

        return null;
    }

    /// <summary>"none" (no history table) or how many rows the migration has in it: 0 or 1.</summary>
    private static IReadOnlyList<string> AppliedCommand(string provider, string database, string migration) =>
        provider == PersistenceSettings.SqlServer
            ?
            [
                "sh", "-c",
                "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
                "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-h", "-1", "-W", "-d", database, "-Q",
                $"SET NOCOUNT ON; IF OBJECT_ID(N'__EFMigrationsHistory') IS NULL SELECT 'none' ELSE SELECT CAST(COUNT(*) AS varchar(10)) FROM [__EFMigrationsHistory] WHERE [MigrationId] = N'{migration}'",
            ]
            : Psql(database, $"SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{migration}'");   // the table exists: asked before

    /// <summary>psql in the container, on <paramref name="database"/>; the SQL goes as one argument (no shell quoting).</summary>
    private static IReadOnlyList<string> Psql(string database, string sql) =>
    [
        "sh", "-c",
        "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -v ON_ERROR_STOP=1 -At \"$@\"",
        "sh", "-d", database, "-c", sql,
    ];

    private static IReadOnlyList<string> RunFileCommand(string provider, string database, string file) =>
        provider == PersistenceSettings.SqlServer
            ?
            [
                "sh", "-c",
                "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
                "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-d", database, "-i", file,
            ]
            :
            [
                "sh", "-c",
                "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -v ON_ERROR_STOP=1 \"$@\"",
                "sh", "-d", database, "-f", file,
            ];

    private static string FirstLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "sin salida";

    private static string Tail(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var text = new StringBuilder();
        foreach (var line in lines.TakeLast(6))
        {
            text.Append(line).Append(' ');
        }

        return text.ToString().Trim();
    }
}
