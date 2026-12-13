using System.Text.RegularExpressions;

namespace Stratum.Core.Generation;

/// <summary>
/// The owners of a system's services ("stratum owners") as GitHub's .github/CODEOWNERS: GitHub then asks them to review
/// each pull request that touches their service. Stratum keeps its own block in the file; the rest is yours, and lines
/// after the block win over it (in CODEOWNERS the last matching line wins).
/// </summary>
public static partial class CodeOwners
{
    public const string FilePath = ".github/CODEOWNERS";

    private const string Start = "# >>> stratum: responsables (stratum owners; editar fuera de este bloque) >>>";
    private const string End = "# <<< stratum <<<";

    /// <summary>"@alice, @acme/payments ana@acme.com" → the owners, checked; throws on one that GitHub wouldn't accept.</summary>
    public static IReadOnlyList<string> Parse(IEnumerable<string> values)
    {
        var owners = new List<string>();
        foreach (var owner in values.SelectMany(v => v.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!Owner().IsMatch(owner))
            {
                throw new StratumException($"'{owner}' no es un responsable válido: usa @usuario, @organización/equipo o un email.");
            }

            if (!owners.Contains(owner, StringComparer.OrdinalIgnoreCase))
            {
                owners.Add(owner);
            }
        }

        return owners;
    }

    /// <summary>
    /// Writes the CODEOWNERS that a service's owners belong to: the service's own (for when it has its own repository)
    /// and, inside a system, the system's. Returns the files written.
    /// </summary>
    public static IReadOnlyList<string> Update(string serviceOrSystem)
    {
        var full = Path.GetFullPath(serviceOrSystem);
        var written = new List<string>();
        if (ServiceGenerator.FindDefinition(full) is not null)
        {
            if (WriteService(full))
            {
                written.Add(Path.Combine(full, FilePath));
            }

            var parent = Path.GetDirectoryName(full);
            if (parent is not null && IsSystem(parent) && WriteSystem(parent))
            {
                written.Add(Path.Combine(parent, FilePath));
            }

            return written;
        }

        foreach (var service in AspireGenerator.Discover(full))
        {
            var folder = Path.GetFullPath(Path.Combine(full, service.RelativeDirectory));
            if (WriteService(folder))
            {
                written.Add(Path.Combine(folder, FilePath));
            }
        }

        if (WriteSystem(full))
        {
            written.Add(Path.Combine(full, FilePath));
        }

        return written;
    }

    /// <summary>The block of a system: "*" for the system's owners, then one line per service folder with owners.</summary>
    public static string SystemBlock(IReadOnlyList<string> systemOwners, IEnumerable<(string Folder, IReadOnlyList<string> Owners)> services)
    {
        var lines = new List<string> { Start };
        if (systemOwners.Count > 0)
        {
            lines.Add($"* {string.Join(' ', systemOwners)}");
        }

        lines.AddRange(services.Where(s => s.Owners.Count > 0).OrderBy(s => s.Folder, StringComparer.Ordinal)
            .Select(s => $"/{s.Folder.Replace('\\', '/').Trim('/')}/ {string.Join(' ', s.Owners)}"));
        lines.Add(End);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>The text with Stratum's block replaced (or put first, so your lines after it win); null when it ends up empty.</summary>
    public static string? Merge(string? existing, string? block)
    {
        var text = (existing ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = text.IndexOf(Start, StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = text.IndexOf(End, start, StringComparison.Ordinal);
            var after = end >= 0 ? text[(end + End.Length)..].TrimStart('\n') : string.Empty;
            text = text[..start] + (block ?? string.Empty) + after;
        }
        else if (block is not null)
        {
            text = block + (text.Length > 0 ? "\n" + text : string.Empty);
        }

        return text.Trim().Length == 0 ? null : text;
    }

    /// <summary>The services in a system folder and their owners (empty when they have none).</summary>
    public static IReadOnlyList<(string Name, string Folder, IReadOnlyList<string> Owners)> List(string system) =>
        [.. AspireGenerator.Discover(system).Select(s => (s.Definition.Service.Name, s.RelativeDirectory.Replace('\\', '/').TrimEnd('/'), s.Definition.Service.Owners ?? (IReadOnlyList<string>)[]))];

    private static bool IsSystem(string folder) =>
        File.Exists(Path.Combine(folder, WorkspaceFile.FileName))
        || (Directory.Exists(folder) && Directory.EnumerateDirectories(folder, "*.AppHost").Any());

    private static bool WriteSystem(string root)
    {
        var owners = WorkspaceFile.Load(root).Owners ?? [];
        var services = AspireGenerator.Discover(root)
            .Where(s => WorkspaceFile.IsInside(root, Path.Combine(root, s.RelativeDirectory)))
            .Select(s => (s.RelativeDirectory, s.Definition.Service.Owners ?? (IReadOnlyList<string>)[])).ToList();
        var any = owners.Count > 0 || services.Any(s => s.Item2.Count > 0);
        return Write(root, any ? SystemBlock(owners, services) : null);
    }

    private static bool WriteService(string folder)
    {
        var path = Path.Combine(folder, ServiceGenerator.DefinitionFileName);
        var owners = File.Exists(path) ? ServiceGenerator.Deserialize(File.ReadAllText(path)).Service.Owners ?? [] : [];
        return Write(folder, owners.Count > 0 ? $"{Start}\n* {string.Join(' ', owners)}\n{End}\n" : null);
    }

    private static bool Write(string folder, string? block)
    {
        var file = Path.Combine(folder, FilePath);
        var existing = File.Exists(file) ? File.ReadAllText(file) : null;
        if (existing is null && block is null)
        {
            return false;
        }

        var text = Merge(existing, block);
        if (text is null)
        {
            File.Delete(file);   // only Stratum's block was there
            return true;
        }

        if (existing?.Replace("\r\n", "\n", StringComparison.Ordinal) == text)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return true;
    }

    [GeneratedRegex(@"^(@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:/[A-Za-z0-9._-]+)?|[^@\s]+@[^@\s]+\.[^@\s]+)$")]
    private static partial Regex Owner();
}
