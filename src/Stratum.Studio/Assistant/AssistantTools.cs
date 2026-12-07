using System.Text;
using System.Text.Json.Nodes;
using Stratum.Core;
using Stratum.Studio.Editor;
using Stratum.Studio.State;

namespace Stratum.Studio.Assistant;

/// <summary>A tool the model can call: name, what it does and its parameters (JSON Schema).</summary>
public sealed record AssistantTool(string Name, string Title, string Description, JsonObject InputSchema, bool ReadOnly, bool Destructive = false);

/// <summary>
/// Stratum's tools (the same as "stratum mcp": the CLI provides them, the Studio can't reference the CLI). Those that
/// change something return a plan unless "apply" is true.
/// </summary>
public interface IStratumTools
{
    /// <summary>How to use them (the MCP server's instructions).</summary>
    string Instructions { get; }

    IReadOnlyList<AssistantTool> Tools { get; }

    /// <summary>Runs one; its text result. Throws when it fails (the message goes back to the model).</summary>
    string Call(string name, JsonObject arguments);
}

/// <summary>
/// The Studio's own tools for the assistant: reading the code of the system (files, a search) and the compiler's
/// errors of a file (IntelliSense's compilation). All read-only and inside the system's folder.
/// </summary>
public sealed class StudioTools(StudioOptions options, CodeWorkspace code)
{
    private const int MaxLines = 1500;
    private const int MaxFiles = 400;
    private const int MaxMatches = 80;

    private readonly string workspace = Path.GetFullPath(options.Workspace);

    public static IReadOnlyList<AssistantTool> Definitions { get; } =
    [
        new("read_file", "Leer un archivo",
            "Lee un archivo del sistema (código, stratum.json, appsettings, docs…), con números de línea. Ruta relativa a la carpeta del sistema o absoluta dentro de ella. Los *.g.cs los genera Stratum: se regeneran, no se editan.",
            Schema(new JsonObject
            {
                ["path"] = Text("Ruta del archivo, p. ej. \"orders/src/Orders.Api/Features/PayOrder.cs\"."),
                ["fromLine"] = Integer("Primera línea (por defecto 1)."),
                ["toLine"] = Integer("Última línea (por defecto hasta 1500 líneas después)."),
            }, "path"),
            ReadOnly: true),
        new("list_files", "Archivos de un servicio",
            "Lista los archivos de una carpeta del sistema (sin bin/obj/.git), marcando los generados (*.g.cs). Sin carpeta: la del sistema.",
            Schema(new JsonObject
            {
                ["folder"] = Text("Carpeta relativa al sistema, p. ej. \"orders\" o \"orders/src\"."),
            }),
            ReadOnly: true),
        new("search_code", "Buscar en el código",
            "Busca un texto (sin distinguir mayúsculas) en los archivos .cs, .json, .md y .razor del sistema o de una carpeta: devuelve archivo, línea y la línea.",
            Schema(new JsonObject
            {
                ["text"] = Text("Texto a buscar."),
                ["folder"] = Text("Carpeta relativa al sistema donde buscar (por defecto, todo el sistema)."),
            }, "text"),
            ReadOnly: true),
        new("code_problems", "Errores de un archivo",
            "Los errores y avisos del compilador de C# en un archivo .cs (como los subraya el editor del Studio, sin compilar). Úsala para comprobar si un archivo compila o para explicar un error.",
            Schema(new JsonObject
            {
                ["path"] = Text("Ruta del archivo .cs, relativa al sistema o absoluta."),
            }, "path"),
            ReadOnly: true),
    ];

    public bool Handles(string name) => Definitions.Any(d => d.Name == name);

    public async Task<string> CallAsync(string name, JsonObject arguments, CancellationToken cancellationToken) => name switch
    {
        "read_file" => ReadFile(Str(arguments, "path"), Int(arguments, "fromLine"), Int(arguments, "toLine")),
        "list_files" => ListFiles(arguments["folder"]?.GetValue<string>()),
        "search_code" => Search(Str(arguments, "text"), arguments["folder"]?.GetValue<string>()),
        "code_problems" => await ProblemsAsync(Str(arguments, "path"), cancellationToken).ConfigureAwait(false),
        _ => throw new StratumException($"Herramienta desconocida '{name}'."),
    };

    /// <summary>A path inside the system (relative to it, or absolute); never outside it.</summary>
    public string Resolve(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspace, path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = workspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.Equals(root, comparison) && !full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new StratumException($"'{path}' está fuera del sistema ({workspace}).");
        }

        return full;
    }

    private string Relative(string full) => Path.GetRelativePath(workspace, full).Replace('\\', '/');

    private string ReadFile(string path, int? fromLine, int? toLine)
    {
        var full = Resolve(path);
        if (!File.Exists(full))
        {
            throw new StratumException($"No existe '{Relative(full)}'.");
        }

        if (new FileInfo(full).Length > 2_000_000)
        {
            throw new StratumException($"'{Relative(full)}' es demasiado grande para leerlo entero.");
        }

        var lines = File.ReadAllLines(full);
        var from = Math.Max(1, fromLine ?? 1);
        var to = Math.Min(lines.Length, toLine ?? from + MaxLines - 1);
        to = Math.Min(to, from + MaxLines - 1);
        var text = new StringBuilder($"{Relative(full)} (líneas {from}-{to} de {lines.Length})");
        if (full.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
        {
            text.Append(" — generado por Stratum: no se edita, cambia el modelo");
        }

        text.Append('\n');
        for (var i = from; i <= to; i++)
        {
            text.Append(i).Append(": ").Append(lines[i - 1]).Append('\n');
        }

        if (to < lines.Length)
        {
            text.Append($"… (sigue: pide fromLine {to + 1})\n");
        }

        return text.ToString();
    }

    private string ListFiles(string? folder)
    {
        var root = Resolve(string.IsNullOrWhiteSpace(folder) ? "." : folder);
        if (!Directory.Exists(root))
        {
            throw new StratumException($"No existe la carpeta '{folder}'.");
        }

        var files = Files(root).Take(MaxFiles + 1).ToList();
        var text = new StringBuilder();
        foreach (var file in files.Take(MaxFiles))
        {
            text.Append(Relative(file));
            if (file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            {
                text.Append("  (generado)");
            }

            text.Append('\n');
        }

        if (files.Count > MaxFiles)
        {
            text.Append($"… (más de {MaxFiles}: pide una carpeta más concreta)\n");
        }

        return text.Length == 0 ? "(vacía)" : text.ToString();
    }

    private string Search(string query, string? folder)
    {
        if (query.Length < 2)
        {
            throw new StratumException("Busca al menos dos caracteres.");
        }

        var root = Resolve(string.IsNullOrWhiteSpace(folder) ? "." : folder);
        var text = new StringBuilder();
        var found = 0;
        foreach (var file in Files(root).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".cs" or ".json" or ".md" or ".razor" or ".csproj" or ".props"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }

            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (++found > MaxMatches)
                {
                    text.Append($"… (más de {MaxMatches} coincidencias: concreta la búsqueda o la carpeta)\n");
                    return text.ToString();
                }

                var line = lines[i].Trim();
                text.Append(Relative(file)).Append(':').Append(i + 1).Append(": ").Append(line.Length > 200 ? line[..200] + "…" : line).Append('\n');
            }
        }

        return found == 0 ? $"Sin coincidencias de \"{query}\"." : text.ToString();
    }

    private async Task<string> ProblemsAsync(string path, CancellationToken cancellationToken)
    {
        var full = Resolve(path);
        if (!full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            throw new StratumException($"'{path}' no es un archivo .cs del sistema.");
        }

        if (code.ProjectOf(full) is not { } project || await code.ProjectAsync(project, cancellationToken).ConfigureAwait(false) is not { } loaded)
        {
            return $"No se puede analizar ({code.LastError ?? "el archivo no pertenece a ningún proyecto"}).";
        }

        var (compilation, tree) = await loaded.SnapshotAsync(full, null, cancellationToken).ConfigureAwait(false);
        if (tree is null)
        {
            return "El archivo no forma parte del proyecto.";
        }

        var problems = CodeFeatures.Problems(compilation.GetSemanticModel(tree), cancellationToken);
        return problems.Count == 0
            ? $"{Relative(full)}: sin errores ni avisos del compilador."
            : string.Join('\n', problems.Select(p => $"{Relative(full)}:{p.Line}:{p.Column}: {(p.Error ? "error" : "aviso")} {p.Code}: {p.Message}"));
    }

    /// <summary>The files under a folder, without bin/, obj/, .git, node_modules.</summary>
    private static IEnumerable<string> Files(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            string[] files;
            string[] folders;
            try
            {
                files = Directory.GetFiles(folder);
                folders = Directory.GetDirectories(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                yield return file;
            }

            foreach (var child in folders.OrderDescending(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(child);
                if (name is not ("bin" or "obj" or "node_modules" or "TestResults") && !name.StartsWith('.'))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static string Str(JsonObject arguments, string key) =>
        arguments[key]?.GetValue<string>() is { Length: > 0 } value ? value : throw new StratumException($"Falta \"{key}\".");

    private static int? Int(JsonObject arguments, string key) =>
        arguments[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Integer(string description) => new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject Schema(JsonObject properties, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]),
    };
}
