using System.Globalization;
using System.Text;
using System.Text.Json;
using Stratum.Core.Model;

namespace Stratum.Core.Generation;

/// <summary>A table of a database: its schema, its name and about how many rows it has.</summary>
public sealed record DatabaseTable(string Schema, string Name, long? Rows)
{
    public string Label => Schema is "public" or "dbo" ? Name : $"{Schema}.{Name}";
}

public sealed record TableColumn(string Name, string Type);

/// <summary>The first rows of a table (<see cref="DatabaseBrowser.Preview"/>); a null cell is SQL NULL.</summary>
public sealed record TablePreview(DatabaseTable Table, IReadOnlyList<TableColumn> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, long? Total, string? Problem);

/// <summary>
/// Read-only look into a database of the system's containers (the Studio's "Ver datos"): its tables and the first rows
/// of one. Asked to the client inside the container (psql / sqlcmd, with the container's own password): nothing to
/// install. Never writes; a stopped container is started for the moment and stopped again.
/// </summary>
public static class DatabaseBrowser
{
    /// <summary>How psql writes NULL in CSV (else it's an empty field, like an empty text).</summary>
    private const string NullMarker = "\u2400NULL\u2400";

    public const int DefaultLimit = 100;

    public static (IReadOnlyList<DatabaseTable> Tables, string? Problem) Tables(ServerDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return ContainerDatabase.WithContainer(database.Container, started =>
        {
            var sql = database.Provider == PersistenceSettings.SqlServer
                ? "SET NOCOUNT ON; SELECT s.name + CHAR(9) + t.name + CHAR(9) + CAST(SUM(p.rows) AS varchar(20)) FROM sys.tables t " +
                  "JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1) " +
                  "GROUP BY s.name, t.name ORDER BY s.name, t.name"
                : "SELECT t.table_schema || E'\\t' || t.table_name || E'\\t' || COALESCE(s.n_live_tup, 0) FROM information_schema.tables t " +
                  "LEFT JOIN pg_stat_user_tables s ON s.schemaname = t.table_schema AND s.relname = t.table_name " +
                  "WHERE t.table_type = 'BASE TABLE' AND t.table_schema NOT IN ('pg_catalog', 'information_schema') ORDER BY 1";
            var (code, output, error) = Query(database, sql, csv: false, started);
            if (code != 0)
            {
                return ((IReadOnlyList<DatabaseTable>)[], $"No se pudieron leer sus tablas: {Short(error, output)}");
            }

            var tables = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split('\t'))
                .Where(parts => parts.Length >= 2)
                .Select(parts => new DatabaseTable(parts[0], parts[1],
                    parts.Length > 2 && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) ? rows : null))
                .ToList();
            return ((IReadOnlyList<DatabaseTable>)tables, (string?)null);
        }, ([], $"No se pudo arrancar el contenedor {database.Container.Name}."));
    }

    /// <summary>The columns and the first <paramref name="limit"/> rows of a table, and how many it has.</summary>
    public static TablePreview Preview(ServerDatabase database, DatabaseTable table, int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(table);
        limit = Math.Clamp(limit, 1, 1000);
        var sqlServer = database.Provider == PersistenceSettings.SqlServer;
        return ContainerDatabase.WithContainer(database.Container, started =>
        {
            var columnsSql = sqlServer
                ? $"SET NOCOUNT ON; SELECT COLUMN_NAME + CHAR(9) + DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = {SqlServerText(table.Schema)} AND TABLE_NAME = {SqlServerText(table.Name)} ORDER BY ORDINAL_POSITION"
                : $"SELECT column_name || E'\\t' || data_type FROM information_schema.columns WHERE table_schema = {PostgresText(table.Schema)} AND table_name = {PostgresText(table.Name)} ORDER BY ordinal_position";
            var (code, output, error) = Query(database, columnsSql, csv: false, started);
            if (code != 0)
            {
                return new TablePreview(table, [], [], null, $"No se pudieron leer sus columnas: {Short(error, output)}");
            }

            var columns = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split('\t')).Where(p => p.Length == 2).Select(p => new TableColumn(p[0], p[1])).ToList();
            var name = sqlServer ? $"[{table.Schema.Replace("]", "]]", StringComparison.Ordinal)}].[{table.Name.Replace("]", "]]", StringComparison.Ordinal)}]"
                : $"\"{table.Schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".\"{table.Name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
            var total = Query(database, sqlServer ? $"SET NOCOUNT ON; SELECT COUNT_BIG(*) FROM {name}" : $"SELECT count(*) FROM {name}", csv: false, started);
            long? count = total.ExitCode == 0 && long.TryParse(total.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

            List<IReadOnlyList<string?>> rows;
            if (sqlServer)
            {
                // FOR JSON: one value per cell, nulls included; sqlcmd splits a long result into lines (joined back).
                var json = Query(database, $"SET NOCOUNT ON; SELECT TOP ({limit}) * FROM {name} FOR JSON PATH, INCLUDE_NULL_VALUES", csv: false, started);
                if (json.ExitCode != 0)
                {
                    return new TablePreview(table, columns, [], count, $"No se pudieron leer sus filas: {Short(json.Error, json.Output)}");
                }

                var text = string.Concat(json.Output.Split('\n').Select(l => l.TrimEnd('\r')));
                rows = text.Trim().Length == 0 ? [] : FromJson(text, columns);
            }
            else
            {
                var csv = Query(database, $"SELECT * FROM {name} LIMIT {limit}", csv: true, started);
                if (csv.ExitCode != 0)
                {
                    return new TablePreview(table, columns, [], count, $"No se pudieron leer sus filas: {Short(csv.Error, csv.Output)}");
                }

                var records = ParseCsv(csv.Output);
                rows = [.. records.Skip(1)];   // the first is the header
            }

            return new TablePreview(table, columns, rows, count, null);
        }, new TablePreview(table, [], [], null, $"No se pudo arrancar el contenedor {database.Container.Name}."));
    }

    private static (int ExitCode, string Output, string Error) Query(ServerDatabase database, string sql, bool csv, bool started)
    {
        IReadOnlyList<string> command = database.Provider == PersistenceSettings.SqlServer
            ?
            [
                "sh", "-c",
                "t=/opt/mssql-tools18/bin/sqlcmd; [ -x \"$t\" ] || t=/opt/mssql-tools/bin/sqlcmd; SQLCMDPASSWORD=\"$MSSQL_SA_PASSWORD\" exec \"$t\" \"$@\"",
                "sh", "-C", "-S", "localhost", "-U", "sa", "-b", "-h", "-1", "-W", "-y", "0", "-d", database.Name, "-Q", sql,
            ]
            :
            [
                "sh", "-c",
                "PGPASSWORD=\"$POSTGRES_PASSWORD\" exec psql -U \"${POSTGRES_USER:-postgres}\" -v ON_ERROR_STOP=1 -X -q \"$@\"",
                "sh", "-d", database.Name, .. csv ? new[] { "--csv", "-P", "null=" + NullMarker } : ["-At"], "-c", sql,
            ];
        var container = database.Container;
        var result = ContainerDatabase.RunSeparate(container.Runtime, ["exec", container.Id, .. command], TimeSpan.FromSeconds(30));
        if (result.ExitCode != 0 && started)
        {
            Thread.Sleep(2000);   // a server that has just started may not accept connections yet
            result = ContainerDatabase.RunSeparate(container.Runtime, ["exec", container.Id, .. command], TimeSpan.FromSeconds(30));
        }

        return result;
    }

    /// <summary>RFC 4180 (psql --csv): quoted fields with "" inside and line breaks; NULL is <see cref="NullMarker"/>, unquoted.</summary>
    internal static List<IReadOnlyList<string?>> ParseCsv(string text)
    {
        var records = new List<IReadOnlyList<string?>>();
        var record = new List<string?>();
        var field = new StringBuilder();
        bool quoted = false, inQuotes = false, any = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = quoted = any = true;
                    break;
                case ',':
                    record.Add(!quoted && field.ToString() == NullMarker ? null : field.ToString());
                    field.Clear();
                    quoted = false;
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    if (any || field.Length > 0)
                    {
                        record.Add(!quoted && field.ToString() == NullMarker ? null : field.ToString());
                        records.Add(record);
                    }

                    record = [];
                    field.Clear();
                    quoted = any = false;
                    break;
                default:
                    field.Append(c);
                    any = true;
                    break;
            }
        }

        if (any || field.Length > 0)
        {
            record.Add(!quoted && field.ToString() == NullMarker ? null : field.ToString());
            records.Add(record);
        }

        return records;
    }

    private static List<IReadOnlyList<string?>> FromJson(string json, IReadOnlyList<TableColumn> columns)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(row => (IReadOnlyList<string?>)[.. columns.Select(column =>
            row.TryGetProperty(column.Name, out var value) ? value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => value.GetString(),
                _ => value.GetRawText(),
            } : null)])];
    }

    private static string PostgresText(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string SqlServerText(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Short(string error, string output)
    {
        var text = string.IsNullOrWhiteSpace(error) ? output : error;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "sin detalles";
    }
}
