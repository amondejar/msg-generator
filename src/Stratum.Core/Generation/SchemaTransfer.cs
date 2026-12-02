using System.Text.RegularExpressions;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A service's data that moves with the system's mode: its schema, from one database of the server to another.</summary>
/// <param name="Service">"Orders".</param>
/// <param name="Schema">Its tables' schema ("orders").</param>
/// <param name="From">Where its data is now ("shop-db": the monolith's shared database, or "orders-db").</param>
/// <param name="To">Where it goes.</param>
/// <param name="Migrations">Its migrations: their rows of __EFMigrationsHistory go with the tables.</param>
public sealed record SchemaMove(string Service, string Schema, string From, string To, IReadOnlyList<string> Migrations);

/// <summary>What switching modes would do with the data: the moves, and the services whose data can't move (and why).</summary>
public sealed record SchemaTransferPlan(IReadOnlyList<SchemaMove> Moves, IReadOnlyList<string> Skipped);

/// <summary>
/// Carries the data between the modular monolith and the microservices ("stratum monolith on|off --move-data"): each
/// service with its own schema keeps its tables in the monolith's shared database (shop-db) or in its own (orders-db), so
/// switching moves that schema, with its rows of the migrations history, from one to the other inside the server's
/// container. PostgreSQL (pg_dump into psql); with SQL Server, by hand.
/// </summary>
public static partial class SchemaTransfer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();

    [GeneratedRegex("^[0-9A-Za-z_]{1,150}$")]
    private static partial Regex MigrationId();

    [GeneratedRegex("^[0-9A-Za-z_.-]{1,63}$")]
    private static partial Regex DatabaseName();

    /// <summary>
    /// The moves for going to the monolith (<paramref name="toMonolith"/>: own database → shared) or back to the
    /// microservices (shared → own). <paramref name="services"/>' directories are relative to <paramref name="root"/>.
    /// </summary>
    public static SchemaTransferPlan Plan(string root, string system, IReadOnlyList<AspireService> services, bool toMonolith)
    {
        ArgumentNullException.ThrowIfNull(services);
        var moves = new List<SchemaMove>();
        var skipped = new List<string>();
        foreach (var service in services.OrderBy(s => s.ResourceName, StringComparer.Ordinal))
        {
            if (service.Definition.Persistence is not { } persistence)
            {
                continue;
            }

            if (persistence.Schema is not { } schema)
            {
                skipped.Add($"{service.Name}: sin esquema propio, usa su base de datos en los dos modos (nada que mover).");
                continue;
            }

            if (persistence.Provider != PersistenceSettings.Postgres)
            {
                skipped.Add($"{service.Name}: SQL Server, sus datos no se mueven solos. Cópialos a mano (esquema {schema}) de {Shared(system, persistence.Provider, service, !toMonolith)} a {Shared(system, persistence.Provider, service, toMonolith)}.");
                continue;
            }

            var own = $"{service.ResourceName}-db";
            var shared = GatewayGenerator.SharedDatabase(system, persistence.Provider);
            var migrations = MigrationReviewer.List(Path.Combine(root, service.RelativeDirectory), service.Definition);
            moves.Add(toMonolith
                ? new SchemaMove(service.Name, schema, own, shared, migrations)
                : new SchemaMove(service.Name, schema, shared, own, migrations));
        }

        return new SchemaTransferPlan(moves, skipped);
    }

    private static string Shared(string system, string provider, AspireService service, bool shared) =>
        shared ? GatewayGenerator.SharedDatabase(system, provider) : $"{service.ResourceName}-db";

    /// <summary>
    /// Moves <paramref name="move"/>'s schema: copies it (pg_dump | psql) over what the destination had in that schema,
    /// copies its migrations' history rows, and only then deletes it from the origin. Nothing in the origin is
    /// touched if the copy fails. Never throws.
    /// </summary>
    public static (bool Ok, string Message) Move(string? appHost, SchemaMove move)
    {
        ArgumentNullException.ThrowIfNull(move);
        if (!Identifier().IsMatch(move.Schema) || !DatabaseName().IsMatch(move.From) || !DatabaseName().IsMatch(move.To)
            || move.Migrations.Any(m => !MigrationId().IsMatch(m)))
        {
            return (false, $"{move.Service}: nombres no válidos para moverlo ({move.Schema}, {move.From} → {move.To}).");
        }

        var location = ContainerDatabase.Locate(PersistenceSettings.Postgres, move.From, appHost);
        if (location.Container is not { } container)
        {
            return (false, $"{move.Service}: {location.Problem}");
        }

        return ContainerDatabase.WithContainer(container, started => MoveIn(container, move, started),
            (false, $"{move.Service}: no se pudo arrancar el contenedor {container.Name}."));
    }

    private static (bool Ok, string Message) MoveIn(DatabaseContainer container, SchemaMove move, bool started)
    {
        string Fail(string step, string output) =>
            $"{move.Service}: {step} falló ({container.Name}): {output.Trim().Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim()}";

        // Is there anything to move? (A database that doesn't exist yet, or a schema without tables: nothing.)
        var probe = ContainerDatabase.ExecWithRetry(container, Psql("postgres", $"SELECT 1 FROM pg_database WHERE datname = '{move.From}'"), started);
        if (probe.ExitCode != 0)
        {
            return (false, Fail("leer el servidor", probe.Output));
        }

        if (probe.Output.Trim() != "1")
        {
            return (true, $"{move.Service}: {move.From} no existe todavía, nada que mover.");
        }

        var tables = Exec(container, Psql(move.From, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{move.Schema}'"));
        if (tables.ExitCode != 0)
        {
            return (false, Fail($"leer {move.From}", tables.Output));
        }

        if (!int.TryParse(tables.Output.Trim(), out var count) || count == 0)
        {
            return (true, $"{move.Service}: {move.From} no tiene tablas en el esquema {move.Schema}, nada que mover.");
        }

        // The destination: created if missing; what it had in the schema is replaced.
        var exists = Exec(container, Psql("postgres", $"SELECT 1 FROM pg_database WHERE datname = '{move.To}'"));
        if (exists.ExitCode != 0)
        {
            return (false, Fail("leer el servidor", exists.Output));
        }

        if (exists.Output.Trim() != "1")
        {
            var create = Exec(container, Psql("postgres", $"CREATE DATABASE \"{move.To}\""));
            if (create.ExitCode != 0)
            {
                return (false, Fail($"crear {move.To}", create.Output));
            }
        }

        var clear = Exec(container, Psql(move.To, $"DROP SCHEMA IF EXISTS \"{move.Schema}\" CASCADE"));
        if (clear.ExitCode != 0)
        {
            return (false, Fail($"vaciar {move.To}.{move.Schema}", clear.Output));
        }

        // The schema: tables, data, sequences and indexes (no owners or grants: the destination's user owns them).
        var copy = Exec(container,
        [
            "sh", "-c",
            "export PGPASSWORD=\"$POSTGRES_PASSWORD\"; u=\"${POSTGRES_USER:-postgres}\"; " +
            "pg_dump -U \"$u\" -d \"$1\" -n \"$2\" --no-owner --no-privileges | psql -U \"$u\" -d \"$3\" -v ON_ERROR_STOP=1 -q",
            "sh", move.From, move.Schema, move.To,
        ]);
        if (copy.ExitCode != 0)
        {
            return (false, Fail($"copiar {move.Schema} de {move.From} a {move.To}", copy.Output));
        }

        // Its migrations: their rows of the history go too (EF looks for them there to know what's applied).
        var history = string.Empty;
        var fromHasHistory = HasHistory(container, move.From);
        if (move.Migrations.Count > 0 && fromHasHistory)
        {
            var ids = string.Join(", ", move.Migrations.Select(m => $"'{m}'"));
            var rows = Exec(container, Psql(move.From,
                $"SELECT \"MigrationId\" || '|' || \"ProductVersion\" FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" IN ({ids})"));
            var applied = rows.ExitCode == 0
                ? rows.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split('|')).Where(p => p.Length == 2).ToList()
                : [];
            if (applied.Count > 0)
            {
                var values = string.Join(", ", applied.Select(p => $"('{p[0]}', '{p[1].Replace("'", "''", StringComparison.Ordinal)}')"));
                var write = Exec(container, Psql(move.To,
                    "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" (\"MigrationId\" character varying(150) NOT NULL, \"ProductVersion\" character varying(32) NOT NULL, CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY (\"MigrationId\")); " +
                    $"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" IN ({ids}); " +
                    $"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES {values};"));
                if (write.ExitCode != 0)
                {
                    return (false, Fail($"copiar su historial de migraciones a {move.To}", write.Output));
                }

                history = $", y sus {applied.Count} migración(es) aplicadas";
            }
        }

        // Copied: now it leaves the origin (its tables and its history rows).
        var drop = Exec(container, Psql(move.From,
            $"DROP SCHEMA \"{move.Schema}\" CASCADE" + (move.Migrations.Count == 0 || !fromHasHistory ? string.Empty
                : $"; DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" IN ({string.Join(", ", move.Migrations.Select(m => $"'{m}'"))})")));
        if (drop.ExitCode != 0)
        {
            return (true, $"{move.Service}: copiado a {move.To}, pero no se pudo quitar de {move.From} ({drop.Output.Trim()}): bórralo a mano cuando quieras.");
        }

        return (true, $"{move.Service}: esquema {move.Schema} movido de {move.From} a {move.To} ({count} tabla(s){history}).");
    }

    private static bool HasHistory(DatabaseContainer container, string database) =>
        Exec(container, Psql(database, "SELECT to_regclass('\"__EFMigrationsHistory\"') IS NOT NULL")) is { ExitCode: 0 } result
        && result.Output.Trim() is "t" or "true";

    private static (int ExitCode, string Output) Exec(DatabaseContainer container, IReadOnlyList<string> command) =>
        ContainerDatabase.Run(container.Runtime, ["exec", container.Id, .. command], Timeout);

    /// <summary>psql in the container, on <paramref name="database"/>; the SQL goes as one argument (no shell quoting).</summary>
    private static IReadOnlyList<string> Psql(string database, string sql) =>
    [
        "sh", "-c",
        "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -v ON_ERROR_STOP=1 -At \"$@\"",
        "sh", "-d", database, "-c", sql,
    ];
}
