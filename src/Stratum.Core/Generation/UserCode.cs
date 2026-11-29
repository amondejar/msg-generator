using System.Text;

namespace Stratum.Core.Generation;

/// <summary>A file of the user's in a service: its path from the service folder (with /) and its size.</summary>
public sealed record UserCodeFile(string Path, long Length);

/// <summary>
/// The user's own files of a service, to read and edit them from the Studio (also when it runs on another machine):
/// handlers, custom endpoints, repositories, appsettings, .http... Never Stratum's (*.g.cs, *.g.md, stratum.json:
/// they're regenerated from the model), nor build output, nor anything outside the service folder.
/// </summary>
public static class UserCode
{
    /// <summary>Text files that can be edited here.</summary>
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".cshtml", ".json", ".http", ".md", ".txt", ".yaml", ".yml", ".xml", ".csproj", ".props", ".targets",
        ".sql", ".css", ".js", ".html", ".editorconfig", ".gitignore", ".dockerignore", ".sh", ".ps1",
    };

    /// <summary>Bigger files are not opened here (open them in an editor).</summary>
    public const long MaxLength = 512 * 1024;

    private static readonly IReadOnlySet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", ".vscode", "node_modules", "TestResults",
    };

    /// <summary>The editable files of the service, by path.</summary>
    public static IReadOnlyList<UserCodeFile> List(string serviceRoot)
    {
        var root = Root(serviceRoot);
        var files = new List<UserCodeFile>();
        Walk(new DirectoryInfo(root));
        return [.. files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];

        void Walk(DirectoryInfo folder)
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
            foreach (var file in folder.EnumerateFiles("*", options))
            {
                var relative = Relative(root, file.FullName);
                if (Problem(relative) is null && file.Length <= MaxLength)
                {
                    files.Add(new UserCodeFile(relative, file.Length));
                }
            }

            foreach (var child in folder.EnumerateDirectories("*", options))
            {
                if (!SkippedFolders.Contains(child.Name))
                {
                    Walk(child);
                }
            }
        }
    }

    /// <summary>The content of one of the user's files.</summary>
    public static string Read(string serviceRoot, string path)
    {
        var full = Resolve(serviceRoot, path);
        if (!File.Exists(full))
        {
            throw new StratumException($"No existe {path}.");
        }

        if (new FileInfo(full).Length > MaxLength)
        {
            throw new StratumException($"{path} pasa de {MaxLength / 1024} KB: ábrelo en el editor.");
        }

        return File.ReadAllText(full);
    }

    /// <summary>
    /// Saves one of the user's files. The file keeps its line endings (CRLF or LF) and its BOM, whatever the browser
    /// sends; returns false when nothing changed.
    /// </summary>
    public static bool Save(string serviceRoot, string path, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var full = Resolve(serviceRoot, path);
        if (!File.Exists(full))
        {
            throw new StratumException($"No existe {path}: créalo primero.");
        }

        var bytes = File.ReadAllBytes(full);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var existing = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        var text = LineEndings(content, existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
        if (text == existing)
        {
            return false;
        }

        File.WriteAllText(full, text, new UTF8Encoding(bom));
        return true;
    }

    /// <summary>A new file of the user's (e.g. Features/Orders/OrderReports.cs), with a starting content.</summary>
    public static void Create(string serviceRoot, string path, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var full = Resolve(serviceRoot, path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            throw new StratumException($"Ya existe {path}.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, LineEndings(content, Environment.NewLine), new UTF8Encoding(false));
    }

    /// <summary>A starting content for a new .cs file: the namespace that goes with its folder.</summary>
    public static string Starter(string serviceRoot, string path)
    {
        var relative = Relative(Root(serviceRoot), Resolve(serviceRoot, path));
        if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        // src/Orders.Api/Features/Orders/OrderReports.cs → namespace Orders.Api.Features.Orders; class OrderReports.
        var parts = relative.Split('/');
        var folders = parts[..^1].SkipWhile(p => p is "src" or "tests").ToList();
        var name = System.IO.Path.GetFileNameWithoutExtension(parts[^1]);
        var space = folders.Count == 0 ? "App" : string.Join('.', folders.Select(f => f.Replace('-', '_').Replace(' ', '_')));
        return $"namespace {space};\n\npublic static class {name}\n{{\n}}\n";
    }

    /// <summary>Why a path (from the service folder) can't be edited here, or null when it can.</summary>
    public static string? Problem(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        var extension = name.StartsWith('.') && !name[1..].Contains('.', StringComparison.Ordinal) ? name : System.IO.Path.GetExtension(name);
        return normalized.Split('/').Any(SkippedFolders.Contains) ? "es salida de compilación o de herramientas"
            : name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.md", StringComparison.OrdinalIgnoreCase)
                ? "es de Stratum: se regenera desde el modelo (cámbialo en Entidades, Mensajería…)"
            : name.Equals(ServiceGenerator.DefinitionFileName, StringComparison.OrdinalIgnoreCase)
                ? "es el modelo del servicio: se cambia desde el Studio"
            : !Extensions.Contains(extension) && !name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ? $"no es un archivo de texto que se edite aquí ({string.Join(", ", Extensions.Order())})"
            : null;
    }

    /// <summary>The full path of a file of the service, refusing what is outside it or isn't the user's.</summary>
    private static string Resolve(string serviceRoot, string path)
    {
        var root = Root(serviceRoot);
        if (string.IsNullOrWhiteSpace(path) || System.IO.Path.IsPathRooted(path.Trim()))
        {
            throw new StratumException("Indica la ruta desde la carpeta del servicio, p. ej. src/Orders.Api/Features/Orders/OrderEndpoints.cs.");
        }

        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path.Trim().Replace('\\', '/')));
        if (!full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException($"{path} está fuera de la carpeta del servicio.");
        }

        var relative = Relative(root, full);
        if (Problem(relative) is { } problem)
        {
            throw new StratumException($"{relative} no se edita aquí: {problem}.");
        }

        // A link (junction, symlink) inside the service could lead out of it.
        for (var item = new FileInfo(full).Directory; item is not null && item.FullName.Length > root.Length; item = item.Parent)
        {
            if (item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new StratumException($"{relative} está detrás de un enlace: ábrelo en el editor.");
            }
        }

        if (File.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new StratumException($"{relative} es un enlace: ábrelo en el editor.");
        }

        return full;
    }

    private static string Root(string serviceRoot) =>
        System.IO.Path.GetFullPath(serviceRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

    private static string Relative(string root, string full) => System.IO.Path.GetRelativePath(root, full).Replace('\\', '/');

    private static string LineEndings(string text, string newline) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", newline, StringComparison.Ordinal);
}
