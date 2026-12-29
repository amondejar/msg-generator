using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stratum.Core.Generation;

/// <summary>
/// stratum.workspace.json at the root of a system: services that live outside that folder (another disk, a shared
/// repository...). Services inside the folder are found on their own and don't need to be listed.
/// </summary>
public sealed class WorkspaceFile
{
    public const string FileName = "stratum.workspace.json";

    /// <summary>Name before Stratum 0.22: read when there is no stratum.workspace.json, replaced when saving.</summary>
    public const string LegacyFileName = "msg.workspace.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Paths relative to the workspace (with "/") or absolute (another drive).</summary>
    [JsonPropertyName("services")]
    public List<string> Services { get; init; } = [];

    /// <summary>Where the system lives on GitHub (stratum github publish); null when it isn't published.</summary>
    [JsonPropertyName("github")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GitHubSettings? GitHub { get; set; }

    /// <summary>Owners of the system's own files (AppHost, gateway, backoffice) and of the services without their own (CODEOWNERS "*").</summary>
    [JsonPropertyName("owners")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Owners { get; set; }

    /// <summary>The roles that can enter the backoffice ("stratum access backoffice"); null: whoever signs in.</summary>
    [JsonPropertyName("backofficeRoles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? BackofficeRoles { get; set; }

    public static WorkspaceFile Load(string root)
    {
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path))
        {
            path = Path.Combine(root, LegacyFileName);
        }

        if (!File.Exists(path))
        {
            return new WorkspaceFile();
        }

        try
        {
            return JsonSerializer.Deserialize<WorkspaceFile>(File.ReadAllText(path), Json) ?? new WorkspaceFile();
        }
        catch (JsonException ex)
        {
            throw new StratumException($"{FileName} no es válido: {ex.Message}");
        }
    }

    /// <summary>Full paths of the listed services that still exist (with stratum.json).</summary>
    public static IReadOnlyList<string> ExternalServices(string root) =>
        [.. Load(root).Services
            .Select(s => Path.GetFullPath(Path.Combine(root, s)))
            .Where(d => ServiceGenerator.FindDefinition(d) is not null)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>Lists a service folder outside the workspace. Folders inside it are found anyway and are not added.</summary>
    /// <returns>False when nothing had to be added.</returns>
    public static bool Add(string root, string serviceDirectory)
    {
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(serviceDirectory);
        if (ServiceGenerator.FindDefinition(full) is null)
        {
            throw new StratumException($"'{full}' no es un servicio de Stratum (no tiene stratum.json).");
        }

        if (IsInside(rootFull, full))
        {
            return false;
        }

        var file = Load(rootFull);
        var entry = Entry(rootFull, full);
        if (file.Services.Any(s => Path.GetFullPath(Path.Combine(rootFull, s)) == full))
        {
            return false;
        }

        file.Services.Add(entry);
        Save(rootFull, file);
        return true;
    }

    /// <summary>Stops listing a service (its files are not touched).</summary>
    public static bool Remove(string root, string serviceDirectory)
    {
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, serviceDirectory));
        var file = Load(rootFull);
        var removed = file.Services.RemoveAll(s => Path.GetFullPath(Path.Combine(rootFull, s)) == full) > 0;
        if (removed)
        {
            Save(rootFull, file);
        }

        return removed;
    }

    public static bool IsInside(string root, string directory)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(directory));
        return !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    /// <summary>Relative when on the same drive (the workspace can move with its neighbours), absolute otherwise.</summary>
    private static string Entry(string root, string full)
    {
        var relative = Path.GetRelativePath(root, full);
        return Path.IsPathRooted(relative) ? full.Replace('\\', '/') : relative.Replace('\\', '/');
    }

    /// <summary>Records where the system lives on GitHub (null: forgets it).</summary>
    public static void SaveGitHub(string root, GitHubSettings? settings)
    {
        var rootFull = Path.GetFullPath(root);
        var file = Load(rootFull);
        file.GitHub = settings;
        Save(rootFull, file);
    }

    /// <summary>Sets the system's owners (empty: none).</summary>
    public static void SaveOwners(string root, IReadOnlyList<string> owners)
    {
        var rootFull = Path.GetFullPath(root);
        var file = Load(rootFull);
        file.Owners = owners.Count == 0 ? null : [.. owners];
        Save(rootFull, file);
    }

    /// <summary>Sets who can enter the backoffice (empty: whoever signs in).</summary>
    public static void SaveBackofficeRoles(string root, IReadOnlyList<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var rootFull = Path.GetFullPath(root);
        var file = Load(rootFull);
        file.BackofficeRoles = roles.Count == 0 ? null : [.. roles];
        Save(rootFull, file);
    }

    private static void Save(string root, WorkspaceFile file)
    {
        File.WriteAllText(Path.Combine(root, FileName), JsonSerializer.Serialize(file, Json) + "\n");
        File.Delete(Path.Combine(root, LegacyFileName));   // moved to the new name
    }
}

/// <summary>The system's repositories on GitHub.</summary>
public sealed class GitHubSettings
{
    /// <summary>"system": one repository for the whole system (default); "service": one per service.</summary>
    [JsonPropertyName("layout")]
    public string Layout { get; set; } = GitHubLayouts.System;

    /// <summary>The system's repository ("owner/shop"): everything in "system"; the AppHost and the gateway in "service".</summary>
    [JsonPropertyName("repository")]
    public string Repository { get; set; } = string.Empty;

    /// <summary>
    /// The services with a repository of their own ("orders" → "owner/shop-orders"), by their folder relative to the
    /// system: all of them in "service"; in "system", only those that live outside its folder.
    /// </summary>
    [JsonPropertyName("services")]
    public Dictionary<string, string> Services { get; set; } = [];

    /// <summary>
    /// Whether Stratum keeps its CI workflows in the system's repository (.github/workflows/&lt;service&gt;.yml).
    /// Unset: yes (a system published by Stratum); false: a repository that already existed, which Stratum only uses.
    /// </summary>
    [JsonPropertyName("workflows")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Workflows { get; set; }

    /// <summary>The system deployed to its server from GitHub (stratum deploy github on). Unset: no.</summary>
    [JsonPropertyName("deploy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeploySettings? Deploy { get; set; }

    /// <summary>Whether Stratum writes its workflows (and the .gitignore block of the services with their own repository).</summary>
    [JsonIgnore]
    public bool ManagesFiles => Workflows != false;
}

/// <summary>When GitHub deploys the system.</summary>
public sealed class DeploySettings
{
    /// <summary>With each change of main; otherwise, only when asked.</summary>
    [JsonPropertyName("auto")]
    public bool Auto { get; set; } = true;
}

public static class GitHubLayouts
{
    public const string System = "system";
    public const string Service = "service";
}
