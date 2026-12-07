using System.Text;

namespace Stratum.Core.Generation;

/// <summary>A file of the user's in a service: its path from the service folder (with /) and its size.</summary>
public sealed record UserCodeFile(string Path, long Length);

/// <summary>What a file of the service is, for the explorer of "Your code".</summary>
public enum UserCodeKind
{
    /// <summary>The user's: edited here.</summary>
    User,

    /// <summary>Stratum's (*.g.cs, *.g.md): read-only, regenerated from the model.</summary>
    Generated,

    /// <summary>The service's model (stratum.json): read-only here, changed from the Studio.</summary>
    Model,

    /// <summary>Anything else (images, binaries, too big): only shown.</summary>
    Other,
}

/// <summary>A file of the service in the explorer; <see cref="Pair"/> is its generated half (Order.cs → Order.g.cs).</summary>
public sealed record UserCodeEntry(string Path, long Length, UserCodeKind Kind, string? Pair = null);

/// <summary>The folders and files of a service (paths from its folder, with /).</summary>
public sealed record UserCodeTree(IReadOnlyList<string> Folders, IReadOnlyList<UserCodeEntry> Files);

/// <summary>The templates of a new file in the explorer.</summary>
public enum UserCodeTemplate
{
    Empty,
    Class,
    Interface,
    Record,
    Enum,
    Handler,
    Endpoints,
    Http,
    Json,
}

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
    public static string Starter(string serviceRoot, string path) =>
        path.Trim().EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? Template(serviceRoot, path, UserCodeTemplate.Class) : string.Empty;

    /// <summary>
    /// The namespace of a .cs file at that path: its project's (RootNamespace, or the .csproj's name) and the folders
    /// below it (src/Orders.Api/Features/Orders/X.cs → Orders.Api.Features.Orders). Without a project above it, its folders.
    /// </summary>
    public static string Namespace(string serviceRoot, string path)
    {
        var root = Root(serviceRoot);
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path.Trim().Replace('\\', '/')));
        var folder = System.IO.Path.GetDirectoryName(full)!;
        var below = new List<string>();
        for (var current = new DirectoryInfo(folder); current is not null && current.FullName.Length >= root.Length; current = current.Parent)
        {
            var project = current.Exists ? current.EnumerateFiles("*.csproj").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault() : null;
            if (project is not null)
            {
                below.Reverse();
                var space = RootNamespace(project) ?? System.IO.Path.GetFileNameWithoutExtension(project.Name);
                return string.Join('.', new[] { space }.Concat(below.Select(Identifier)));
            }

            below.Add(current.Name);
        }

        var parts = Relative(root, full).Split('/');
        var folders = parts[..^1].SkipWhile(p => p is "src" or "tests").ToList();
        return folders.Count == 0 ? "App" : string.Join('.', folders.Select(Identifier));
    }

    /// <summary>The starting content of a new file made from a template (New file in "Your code").</summary>
    public static string Template(string serviceRoot, string path, UserCodeTemplate template)
    {
        var name = System.IO.Path.GetFileName(path.Trim().Replace('\\', '/'));
        var type = Identifier(System.IO.Path.GetFileNameWithoutExtension(name));
        string Code(string body) => $"namespace {Namespace(serviceRoot, path)};\n\n{body}";
        switch (template)
        {
            case UserCodeTemplate.Class:
                return Code($"public sealed class {type}\n{{\n}}\n");
            case UserCodeTemplate.Interface:
                return Code($"public interface {type}\n{{\n}}\n");
            case UserCodeTemplate.Record:
                return Code($"public sealed record {type}();\n");
            case UserCodeTemplate.Enum:
                return Code($"public enum {type}\n{{\n    None,\n}}\n");
            case UserCodeTemplate.Handler:
                var message = type.EndsWith("Handler", StringComparison.Ordinal) && type.Length > "Handler".Length ? type[..^"Handler".Length] : "MyEvent";
                return "using Microsoft.Extensions.Logging;\nusing Stratum.Messaging;\n\n" + Code(
                    $"/// <summary>\n/// What this service does when it receives {message} (the service has to subscribe to it: Messaging in the Studio).\n" +
                    "/// It runs once per event (inbox); if it throws, it's retried and then goes to dead-letter.\n/// </summary>\n" +
                    $"public sealed partial class {type}(ILogger<{type}> logger) : IIntegrationEventHandler<{message}>\n{{\n" +
                    $"    public async Task HandleAsync({message} integrationEvent, MessageContext context, CancellationToken cancellationToken)\n    {{\n" +
                    "        ArgumentNullException.ThrowIfNull(integrationEvent);\n        ArgumentNullException.ThrowIfNull(context);\n\n" +
                    "        LogReceived(logger, context.Source);\n        await Task.CompletedTask;\n    }\n\n" +
                    $"    [LoggerMessage(Level = LogLevel.Information, Message = \"{message} received from {{Source}}\")]\n" +
                    "    private static partial void LogReceived(ILogger logger, string source);\n}\n");
            case UserCodeTemplate.Endpoints:
                var group = type.EndsWith("Endpoints", StringComparison.Ordinal) && type.Length > "Endpoints".Length ? type[..^"Endpoints".Length] : type;
                var route = string.Concat(group.Select((c, i) => i > 0 && char.IsUpper(c) ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
                return Code(
                    $"/// <summary>\n/// Your endpoints for /{route}. Map them in Program.cs: <c>api.Map{type}();</c>\n/// </summary>\n" +
                    $"public static class {type}\n{{\n    public static RouteGroupBuilder Map{type}(this RouteGroupBuilder group)\n    {{\n" +
                    "        ArgumentNullException.ThrowIfNull(group);\n\n" +
                    $"        var items = group.MapGroup(\"/{route}\").WithTags(\"{group}\");\n" +
                    $"        items.MapGet(string.Empty, () => TypedResults.Ok()).WithName(\"List{group}\");\n\n        return group;\n    }}\n}}\n");
            case UserCodeTemplate.Http:
                return "@baseUrl = http://localhost:5000\n\n### " + System.IO.Path.GetFileNameWithoutExtension(name) + "\nGET {{baseUrl}}/api/v1/ping\n";
            case UserCodeTemplate.Json:
                return "{\n}\n";
            default:
                return string.Empty;
        }
    }

    /// <summary>
    /// Every folder and file of the service for the explorer of "Your code" (not build output): what can be edited
    /// here, Stratum's (read-only) and the rest (only shown).
    /// </summary>
    public static UserCodeTree Tree(string serviceRoot)
    {
        var root = Root(serviceRoot);
        var folders = new List<string>();
        var files = new List<UserCodeEntry>();
        Walk(new DirectoryInfo(root));
        var names = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        return new UserCodeTree(
            [.. folders.Order(StringComparer.OrdinalIgnoreCase)],
            [.. files.Select(f => f with { Pair = PairOf(f.Path) is { } pair && names.Contains(pair) ? pair : null }).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)]);

        void Walk(DirectoryInfo folder)
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
            foreach (var file in folder.EnumerateFiles("*", options))
            {
                var relative = Relative(root, file.FullName);
                var kind = Kind(relative);
                files.Add(new UserCodeEntry(relative, file.Length, kind == UserCodeKind.User && file.Length > MaxLength ? UserCodeKind.Other : kind));
            }

            foreach (var child in folder.EnumerateDirectories("*", options))
            {
                if (!SkippedFolders.Contains(child.Name))
                {
                    folders.Add(Relative(root, child.FullName));
                    Walk(child);
                }
            }
        }
    }

    /// <summary>What a file of the service is for the explorer: the user's, Stratum's, the model, or something else.</summary>
    public static UserCodeKind Kind(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return IsGenerated(name) ? UserCodeKind.Generated
            : name.Equals(ServiceGenerator.DefinitionFileName, StringComparison.OrdinalIgnoreCase) ? UserCodeKind.Model
            : Problem(normalized) is null ? UserCodeKind.User
            : UserCodeKind.Other;
    }

    /// <summary>
    /// The content of any text file of the service the explorer shows, Stratum's included (read-only there): what
    /// <see cref="Read"/> opens, and the *.g.cs and stratum.json.
    /// </summary>
    public static string ReadAny(string serviceRoot, string path)
    {
        var relative = path.Replace('\\', '/').Trim();
        if (Kind(relative) is UserCodeKind.User or UserCodeKind.Other)
        {
            return Read(serviceRoot, path);
        }

        var full = ResolveAny(serviceRoot, path);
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

    /// <summary>A new folder of the user's (e.g. src/Orders.Api/Features/Reports).</summary>
    public static void CreateFolder(string serviceRoot, string path)
    {
        var full = ResolveChange(serviceRoot, path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            throw new StratumException($"Ya existe {Relative(Root(serviceRoot), full)}.");
        }

        Directory.CreateDirectory(full);
    }

    /// <summary>
    /// Renames or moves a file or a folder of the user's. Never Stratum's (*.g.cs, stratum.json) nor what holds them,
    /// nor a project (the solution points to it). The user's half of a generated class (Order.cs beside Order.g.cs)
    /// only with <paramref name="force"/>: Stratum looks for it by that name. Returns the new path.
    /// </summary>
    public static string Rename(string serviceRoot, string path, string newPath, bool force = false)
    {
        var root = Root(serviceRoot);
        var from = ResolveChange(serviceRoot, path);
        var to = ResolveChange(serviceRoot, newPath);
        var relative = Relative(root, from);
        var target = Relative(root, to);
        var isFolder = Directory.Exists(from);
        if (!isFolder && !File.Exists(from))
        {
            throw new StratumException($"No existe {relative}.");
        }

        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            return relative;
        }

        var sameItem = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);   // only the case changes
        if (!sameItem && (File.Exists(to) || Directory.Exists(to)))
        {
            throw new StratumException($"Ya existe {target}.");
        }

        if (isFolder && (to + System.IO.Path.DirectorySeparatorChar).StartsWith(from + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !sameItem)
        {
            throw new StratumException($"{relative} no se puede mover dentro de sí misma.");
        }

        Guard(root, from, relative, force, "renombrar");
        if (!isFolder && System.IO.Path.GetExtension(to).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException($"{target} sería un proyecto: créalo desde tu IDE (la solución tiene que incluirlo).");
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
        if (sameItem)
        {
            var step = from + ".renaming-" + Guid.NewGuid().ToString("N")[..8];
            Move(from, step, isFolder);
            Move(step, to, isFolder);
        }
        else
        {
            Move(from, to, isFolder);
        }

        return target;

        static void Move(string source, string destination, bool folder)
        {
            if (folder)
            {
                Directory.Move(source, destination);
            }
            else
            {
                File.Move(source, destination);
            }
        }
    }

    /// <summary>
    /// Deletes a file or a folder of the user's (with what it has). Never Stratum's nor what holds them, nor a project;
    /// the user's half of a generated class only with <paramref name="force"/>.
    /// </summary>
    public static void Delete(string serviceRoot, string path, bool force = false)
    {
        var root = Root(serviceRoot);
        var full = ResolveChange(serviceRoot, path);
        var relative = Relative(root, full);
        if (Directory.Exists(full))
        {
            Guard(root, full, relative, force, "borrar");
            Directory.Delete(full, recursive: true);
        }
        else if (File.Exists(full))
        {
            Guard(root, full, relative, force, "borrar");
            File.Delete(full);
        }
        else
        {
            throw new StratumException($"No existe {relative}.");
        }
    }

    /// <summary>
    /// A copy of a file of the user's beside it (OrderRules.cs → OrderRulesCopy.cs, then OrderRulesCopy2.cs…); in a
    /// .cs, the type named like the file takes the new name, so it still compiles. Returns the copy's path.
    /// </summary>
    public static string Duplicate(string serviceRoot, string path)
    {
        var root = Root(serviceRoot);
        var full = ResolveChange(serviceRoot, path);
        if (!File.Exists(full))
        {
            throw new StratumException($"No existe {Relative(root, full)}.");
        }

        var folder = System.IO.Path.GetDirectoryName(full)!;
        var name = System.IO.Path.GetFileName(full);
        var dot = name.IndexOf('.', 1);
        var (stem, extension) = dot < 0 ? (name, string.Empty) : (name[..dot], name[dot..]);
        string copy;
        var n = 1;
        do
        {
            copy = System.IO.Path.Combine(folder, $"{stem}Copy{(n == 1 ? string.Empty : n.ToString(System.Globalization.CultureInfo.InvariantCulture))}{extension}");
            n++;
        }
        while (File.Exists(copy) || Directory.Exists(copy));

        var relative = Relative(root, copy);
        if (Kind(relative) != UserCodeKind.User || !extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(full, copy);
            return relative;
        }

        var text = File.ReadAllText(full);
        var renamed = System.Text.RegularExpressions.Regex.Replace(
            text, $@"\b(class|record|struct|interface|enum)(\s+){System.Text.RegularExpressions.Regex.Escape(stem)}\b",
            m => m.Groups[1].Value + m.Groups[2].Value + System.IO.Path.GetFileNameWithoutExtension(copy).Split('.')[0], System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        var bytes = File.ReadAllBytes(full);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        File.WriteAllText(copy, renamed, new UTF8Encoding(bom));
        return relative;
    }

    /// <summary>The generated half that goes with a file of the user's (Order.cs → Order.g.cs), if it is one.</summary>
    public static string? PairOf(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !IsGenerated(path) ? path[..^".cs".Length] + ".g.cs" : null;

    private static bool IsGenerated(string name) =>
        name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.md", StringComparison.OrdinalIgnoreCase);

    /// <summary>What can't be renamed or deleted: Stratum's files, what holds them, projects, and halves without force.</summary>
    private static void Guard(string root, string full, string relative, bool force, string verb)
    {
        if (Directory.Exists(full))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var inside = Directory.EnumerateFiles(full, "*", options)
                .Select(f => Relative(root, f))
                .Where(f => !f.Split('/').Any(SkippedFolders.Contains))
                .ToList();
            if (inside.FirstOrDefault(f => Kind(f) is UserCodeKind.Generated or UserCodeKind.Model) is { } stratum)
            {
                throw new StratumException($"No se puede {verb} {relative}: tiene archivos de Stratum ({stratum}), que se regeneran en su sitio.");
            }

            if (inside.FirstOrDefault(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) is { } project)
            {
                throw new StratumException($"No se puede {verb} {relative}: tiene un proyecto ({project}) que la solución incluye; hazlo desde tu IDE.");
            }

            return;
        }

        if (relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException($"No se puede {verb} {relative}: es un proyecto que la solución incluye; hazlo desde tu IDE.");
        }

        if (!force && PairOf(relative) is { } pair && File.Exists(System.IO.Path.Combine(root, pair)))
        {
            throw new StratumException($"{relative} es tu mitad de {System.IO.Path.GetFileName(pair)}: Stratum la busca con ese nombre y la crearía otra vez. Confirma para {verb}la igualmente.");
        }
    }

    /// <summary>A path of the service to create, rename or delete: inside it, not build output, not Stratum's, no links.</summary>
    private static string ResolveChange(string serviceRoot, string path)
    {
        var root = Root(serviceRoot);
        var full = Inside(root, path);
        var relative = Relative(root, full);
        if (relative.Split('/').Any(SkippedFolders.Contains))
        {
            throw new StratumException($"{relative} es salida de compilación o de herramientas.");
        }

        if (Kind(relative) is UserCodeKind.Generated)
        {
            throw new StratumException($"{relative} es de Stratum: se regenera desde el modelo.");
        }

        if (Kind(relative) is UserCodeKind.Model)
        {
            throw new StratumException($"{relative} es el modelo del servicio: se cambia desde el Studio.");
        }

        Links(root, full, relative);
        return full;
    }

    /// <summary>Any file of the service the explorer can open (Stratum's included): inside it, not build output, no links.</summary>
    private static string ResolveAny(string serviceRoot, string path)
    {
        var root = Root(serviceRoot);
        var full = Inside(root, path);
        var relative = Relative(root, full);
        if (relative.Split('/').Any(SkippedFolders.Contains))
        {
            throw new StratumException($"{relative} es salida de compilación o de herramientas.");
        }

        Links(root, full, relative);
        return full;
    }

    private static string Inside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || System.IO.Path.IsPathRooted(path.Trim()))
        {
            throw new StratumException("Indica la ruta desde la carpeta del servicio, p. ej. src/Orders.Api/Features/Orders/OrderEndpoints.cs.");
        }

        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path.Trim().Replace('\\', '/'))).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (!full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new StratumException($"{path} está fuera de la carpeta del servicio.");
        }

        var name = System.IO.Path.GetFileName(full);
        if (name.Length == 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
        {
            throw new StratumException($"«{name}» no vale como nombre de archivo o carpeta.");
        }

        return full;
    }

    private static void Links(string root, string full, string relative)
    {
        for (var item = new DirectoryInfo(full); item is not null && item.FullName.Length > root.Length; item = item.Parent)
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
    }

    private static string? RootNamespace(FileInfo project)
    {
        try
        {
            var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(project.FullName), "<RootNamespace>\\s*([^<\\s]+)\\s*</RootNamespace>", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
            return match.Success && !match.Groups[1].Value.Contains('$', StringComparison.Ordinal) ? match.Groups[1].Value : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>A C# identifier from a file or folder name (Order-Reports → Order_Reports, 2024 → _2024).</summary>
    private static string Identifier(string name)
    {
        var text = new string([.. name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')]);
        return text.Length == 0 ? "_" : char.IsDigit(text[0]) ? "_" + text : text;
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
